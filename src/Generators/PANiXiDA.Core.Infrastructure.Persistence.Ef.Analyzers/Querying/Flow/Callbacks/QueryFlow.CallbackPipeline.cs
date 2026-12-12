using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Values.Callbacks;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private const string ResultSelectorParameter = "resultSelector";

    private ControlFlowGraph? AnonymousFunctionGraph(IFlowAnonymousFunctionOperation function) =>
        functions.AnonymousOwners.TryGetValue(function, out var owner) ? owner.GetAnonymousFunctionControlFlowGraph(function, cancellationToken) : null;

    private bool IsIdentityProjection(IOperation target, int? tupleItem = null) => target switch
    {
        IFlowAnonymousFunctionOperation anonymous when AnonymousFunctionGraph(anonymous) is { } body =>
            IdentitySelector.ReturnsElement(body, anonymous.Symbol, tupleItem),
        IMethodReferenceOperation { Method.MethodKind: MethodKind.LocalFunction } local
            when LocalFunctionGraph(local.Method.OriginalDefinition) is { } function => IdentitySelector.ReturnsElement(function, local.Method.OriginalDefinition, tupleItem),
        IMethodReferenceOperation reference when !HasBoundExtensionReceiver(reference)
            && TryGetSourceBody(reference.Method, out var method, out var body, dispatchResolved: !reference.IsVirtual)
            => IdentitySelector.ReturnsElement(body, method, tupleItem),
        _ => false
    };

    private bool ApplyCallbackEffects(QueryValue.InvocationTarget call, QueryState state, int? count, QueryState? exceptional = null)
    {
        if (evaluator.IsKeyedAggregate(call.Method))
        {
            return ApplyKeyedAccumulatorCallbacks(call, state, count, exceptional);
        }

        var pipeline = DescribeCallbackPipeline(call);
        if (pipeline.Aggregates)
        {
            evaluator.StoreAggregateSeed(call, state);
        }

        var sorting = PrepareCallbackResult(call, state, count, pipeline);
        var returnsResult = pipeline.ConvertsCollection || (pipeline.ProjectsElements && pipeline.ProjectionSelector is null)
            || evaluator.HasTaskCallbackResult(call.Method);
        var invoked = count != 0 && ApplyPrimaryCallbacks(call, state, count, exceptional, pipeline, returnsResult);
        if ((pipeline.FlattensElements || pipeline.ProjectsGroups) && pipeline.ResultSelector is { } selector && count != 0)
        {
            invoked |= ApplyNestedResultSelector(call, state, count, exceptional, selector);
        }

        CompleteCallbackResult(call, state, pipeline, sorting);
        return pipeline.Aggregates && pipeline.ResultSelector is { } resultSelector
            ? ApplyCallbacks(call, state, [resultSelector], count: 1, exceptional, new CallbackOutputs(ReturnsResult: true)) : invoked;
    }

    private CallbackPipeline DescribeCallbackPipeline(QueryValue.InvocationTarget call)
    {
        var method = call.Method;
        var aggregates = evaluator.IsSupportedAggregate(method);
        var flattens = evaluator.IsFlatteningProjection(method);
        var groups = evaluator.IsDeferredGrouping(method);
        var result = aggregates || flattens || groups ? call.Argument(ResultSelectorParameter) : null;
        var converts = evaluator.IsCollectionConversion(method);
        var projects = evaluator.IsDeferredProjection(method);
        var projection = projects && !flattens ? call.Argument(ResultSelectorParameter) : null;
        var keyed = evaluator.IsKeyedMaterialization(method) || groups;
        var value = keyed ? call.Argument(QueryParameterNames.ElementSelector) : null;
        var key = evaluator.KeyedEqualityType(call) is not null ? call.Argument(QueryParameterNames.KeySelector) : evaluator.OrderingSelector(call);
        return new CallbackPipeline((aggregates, flattens, groups, converts, projects, keyed), (result, projection, value, key));
    }

    private readonly struct CallbackPipeline(
        (bool Aggregates, bool Flattens, bool Groups, bool Converts, bool Projects, bool Keyed) shape,
        (IArgumentOperation? Result, IArgumentOperation? Projection, IArgumentOperation? Value, IArgumentOperation? Key) selectors)
    {
        internal bool Aggregates => shape.Aggregates;
        internal bool FlattensElements => shape.Flattens;
        internal bool GroupsElements => shape.Groups;
        internal bool ConvertsCollection => shape.Converts;
        internal bool ProjectsElements => shape.Projects;
        internal bool CreatesKeyedCollection => shape.Keyed;
        internal IArgumentOperation? ResultSelector => selectors.Result;
        internal IArgumentOperation? ProjectionSelector => selectors.Projection;
        internal IArgumentOperation? ValueSelector => selectors.Value;
        internal IArgumentOperation? KeySelector => selectors.Key;
        internal bool ProjectsGroups => GroupsElements && ResultSelector is not null;
        internal bool UsesCallbackValues => ConvertsCollection || ProjectsElements || ValueSelector is not null;
    }

    private QueryGuarantees PrepareCallbackResult(QueryValue.InvocationTarget call, QueryState state, int? count, CallbackPipeline pipeline)
    {
        if (pipeline.KeySelector is not null)
        {
            state.Assign(new KeyedCollectionKeys(call.Operation), QueryGuarantees.Mapped, []);
        }

        var sorting = QueryGuarantees.None;
        if (pipeline.ConvertsCollection || (pipeline.ProjectsElements && call.Method.Name == nameof(Enumerable.Select)))
        {
            sorting = count is 0 ? QueryGuarantees.Sorted : state.Get(call.Operation) & QueryGuarantees.Sorted;
        }

        if (pipeline.UsesCallbackValues)
        {
            state.Assign(call.Operation, QueryGuarantees.Mapped, []);
        }
        else if (pipeline.CreatesKeyedCollection)
        {
            var origins = pipeline.ProjectsGroups ? evaluator.InputOrigins(call.Source, state) : [];
            state.Assign(call.Operation, evaluator.InputEvidence(call.Source, state) & QueryGuarantees.Mapped, origins);
        }

        return sorting;
    }

    private bool ApplyPrimaryCallbacks(QueryValue.InvocationTarget call, QueryState state, int? count, QueryState? exceptional,
        CallbackPipeline pipeline, bool returnsResult)
    {
        var callbacks = call.Operation.Arguments.Where(argument => argument != pipeline.ResultSelector && evaluator.IsCallbackParameter(call.Parameter(argument)));
        var outputs = new CallbackOutputs(returnsResult, pipeline.Aggregates, pipeline.ValueSelector ?? pipeline.ProjectionSelector, pipeline.KeySelector);
        var invoked = ApplyCallbacks(call, state, callbacks, count, exceptional, outputs);
        return ApplyComparers(call, state, exceptional) || invoked;
    }

    private bool ApplyNestedResultSelector(QueryValue.InvocationTarget call, QueryState state, int? count, QueryState? exceptional,
        IArgumentOperation selector)
    {
        var selection = (call.Operation, selector);
        state.Assign(selection, state.Get(call.Operation), state.GetOrigins(call.Operation));
        state.Assign(call.Operation, QueryGuarantees.Mapped, []);
        var invoked = ApplyCallbacks(call, state, [selector], count, exceptional, new CallbackOutputs(ReturnsResult: true));
        state.Forget(selection);
        return invoked;
    }

    private void CompleteCallbackResult(QueryValue.InvocationTarget call, QueryState state, CallbackPipeline pipeline, QueryGuarantees sorting)
    {
        if (pipeline.KeySelector is not null && evaluator.HasReferenceElements)
        {
            var key = new KeyedCollectionKeys(call.Operation);
            state.Assign(key, state.Get(key), evaluator.ElementCollectionOrigins(state.GetOrigins(key), state));
        }

        if (pipeline.UsesCallbackValues || pipeline.ProjectsGroups)
        {
            if (evaluator.HasReferenceElements)
            {
                state.RecordCopiedElements(call.Operation, evaluator.ElementCollectionOrigins(state.GetOrigins(call.Operation), state));
            }

            if (pipeline.ProjectsElements)
            {
                sorting &= evaluator.InputEvidence(call.Source, state);
            }

            var evidence = sorting | (state.Get(call.Operation) & QueryGuarantees.Mapped);
            state.Assign(call.Operation, evidence, [call.Operation]);
        }
        else if (pipeline.GroupsElements && call.Source is { } source)
        {
            RecordCopiedElements(call.Operation, [source], state);
        }
    }

    private readonly struct CallbackOutputs(bool ReturnsResult, bool Aggregates = false, IArgumentOperation? Value = null, IArgumentOperation? Key = null)
    {
        internal bool ReturnsValue(IArgumentOperation argument) => ReturnsResult || argument == Value;
        internal bool ReturnsKey(IArgumentOperation argument) => argument == Key;
        internal bool Accumulates => Aggregates;
    }

    private bool ApplyCallbacks(QueryValue.InvocationTarget call, QueryState state, IEnumerable<IArgumentOperation> callbacks,
        int? count, QueryState? exceptional, CallbackOutputs outputs)
    {
        var targets = callbacks.SelectMany(argument =>
            {
                var callback = new Callback(evaluator.CallbackArguments(call, argument, state), evaluator.EnumeratesCallbackResult(call, argument),
                    outputs.ReturnsValue(argument), aggregates: outputs.Accumulates, returnsKey: outputs.ReturnsKey(argument),
                    preservesTaskResult: evaluator.IsTaskContinuation(call.Method) || evaluator.IsTaskFactoryStart(call.Method));
                return evaluator.CallableOrigins(argument, state).DefaultIfEmpty().Select(target => (Target: (IOperation?)target, Callback: callback));
            });
        return ApplyCallbackTargets(call.Operation, state, targets, count, exceptional);
    }
}
