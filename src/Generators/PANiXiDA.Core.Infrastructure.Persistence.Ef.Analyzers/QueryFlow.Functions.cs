using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

internal sealed partial class QueryFlow
{
    private readonly struct FunctionInputs(IOperation? receiver = null, IMethodSymbol? constructedMethod = null,
        ImmutableArray<IOperation?> valueArguments = default, Callback callback = default, bool bindArguments = true)
    {
        private readonly bool _skipBoundArguments = !bindArguments;
        internal IOperation? Receiver { get; } = receiver;
        internal IMethodSymbol? ConstructedMethod { get; } = constructedMethod;
        internal ImmutableArray<IOperation?> ValueArguments { get; } = valueArguments;
        internal Callback Callback { get; } = callback;
        internal bool BindArguments => !_skipBoundArguments;
    }

    private readonly struct FunctionEffects(QueryState? exceptional = null, Action<QueryState>? onEscape = null, bool enumerate = false)
    {
        internal QueryState? Exceptional { get; } = exceptional;
        internal Action<QueryState>? OnEscape { get; } = onEscape;
        internal bool Enumerate { get; } = enumerate;
    }

    private readonly struct FunctionExecution(ControlFlowGraph graph, IMethodSymbol method, IOperation call, FunctionInputs inputs,
        FunctionEffects effects, bool enumerate)
    {
        internal ControlFlowGraph Graph { get; } = graph;
        internal IMethodSymbol Method { get; } = method;
        internal IOperation Call { get; } = call;
        internal FunctionInputs Inputs { get; } = inputs;
        internal FunctionEffects Effects { get; } = effects;
        internal bool Enumerate { get; } = enumerate;
        internal (IOperation, InstanceReferenceKind) ReceiverSlot => (Call, InstanceReferenceKind.ContainingTypeInstance);
    }

    private QueryState? AnalyzeMethodEffects(ControlFlowGraph function, IMethodSymbol method, IOperation call, QueryState state,
        FunctionInputs inputs, QueryState? exceptional)
    {
        QueryState? escaped = null;
        return AnalyzeFunction(function, method, call, state, inputs, new FunctionEffects(exceptional: exceptional, onEscape: exit => escaped = exit))
            ?? escaped;
    }

    private QueryState? AnalyzeFunction(ControlFlowGraph function, IMethodSymbol method, IOperation call, QueryState state,
        FunctionInputs inputs = default, FunctionEffects effects = default)
    {
        var boundEvaluator = evaluator.WithMethodBinding(inputs.ConstructedMethod);
        var invocation = call as IInvocationOperation;
        var deferred = invocation is not null && IsIteratorBody(function.OriginalOperation.Syntax);
        var enumerate = effects.Enumerate || (deferred && inputs.Callback.EnumeratesResult);
        var execution = new FunctionExecution(function, method, call, inputs, effects, enumerate);
        var arguments = inputs.BindArguments ? BoundArguments(method, call) : [];
        state = BindFunctionReceiver(execution, state);
        if (deferred && !enumerate)
        {
            return CaptureDeferredFunction(execution, invocation!, state, boundEvaluator, arguments);
        }

        if (!functions.Active.Add(method))
        {
            return null;
        }

        try
        {
            var entry = PrepareFunctionEntry(execution, state, boundEvaluator, arguments);
            return entry is null ? null : CompleteFunctionExecution(execution, state, entry, boundEvaluator);
        }
        finally
        {
            functions.Active.Remove(method);
        }
    }

    private QueryState BindFunctionReceiver(FunctionExecution execution, QueryState state)
    {
        if (execution.Inputs.Callback.BoundReceiver is { } boundReceiver)
        {
            state = state.Copy();
            state.Assign(execution.ReceiverSlot, boundReceiver.Evidence, boundReceiver.Origins);
        }
        else if (execution.Inputs.Receiver is { } receiver)
        {
            state = state.Copy();
            state.Assign(execution.ReceiverSlot, evaluator.InputEvidence(receiver, state), evaluator.InputOrigins(receiver, state));
        }

        return state;
    }

    private QueryState CaptureDeferredFunction(FunctionExecution execution, IInvocationOperation invocation, QueryState state,
        QueryValue boundEvaluator, IEnumerable<(IParameterSymbol Parameter, IArgumentOperation Argument)> arguments)
    {
        var captured = state.Copy();
        if (!execution.Inputs.BindArguments)
        {
            return captured;
        }

        functions.RegisterIterator(invocation, execution.Graph, execution.Method, boundEvaluator);
        captured.Assign(execution.Call, QueryGuarantees.Both, [execution.Call]);
        foreach (var (parameter, argument) in arguments)
        {
            Assign(captured, (execution.Call, parameter), argument);
        }

        return captured;
    }

    private QueryState? PrepareFunctionEntry(FunctionExecution execution, QueryState state, QueryValue boundEvaluator,
        IEnumerable<(IParameterSymbol Parameter, IArgumentOperation Argument)> arguments)
    {
        var method = execution.Method;
        var entry = state.Copy();
        if (state.HasValue(execution.ReceiverSlot))
        {
            entry.AssignReceiver(execution.Graph, state.Get(execution.ReceiverSlot), state.GetOrigins(execution.ReceiverSlot));
        }

        if (method.MethodKind == MethodKind.UserDefinedOperator && execution.Inputs.Receiver is { Type.IsValueType: true } receiver)
        {
            entry.BindStorageTargets((execution.Graph, InstanceReferenceKind.ContainingTypeInstance), StorageLocations(receiver, state));
        }

        if (!execution.Inputs.BindArguments)
        {
            BindCallbackParameters(execution, state, entry);
        }

        foreach (var (parameter, argument) in arguments)
        {
            BindFunctionParameter(execution, parameter, argument, state, entry);
        }

        BindValueParameters(method, execution.Inputs.ValueArguments, state, entry);
        if (RequiresInstanceInitializers(execution, state))
        {
            var instance = new QueryValue.CallbackArgument(state.Get(execution.ReceiverSlot), state.GetOrigins(execution.ReceiverSlot));
            return AnalyzeInstanceInitializers(method.ContainingType, boundEvaluator, entry, instance, execution.Effects.Exceptional);
        }

        return entry;
    }

    private static bool RequiresInstanceInitializers(FunctionExecution execution, QueryState state)
    {
        var method = execution.Method;
        return method.MethodKind == MethodKind.Constructor && state.HasValue(execution.ReceiverSlot)
            && execution.Graph.OriginalOperation.Syntax is not ConstructorDeclarationSyntax
            { Initializer.RawKind: (int)SyntaxKind.ThisConstructorInitializer }
            && !(method.ContainingType.IsRecord && method.Parameters.Length == 1
                && SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, method.ContainingType));
    }

    private static void BindCallbackParameters(FunctionExecution execution, QueryState state, QueryState entry)
    {
        var callback = execution.Inputs.Callback;
        foreach (var parameter in execution.Method.Parameters)
        {
            entry.UnbindStorage(parameter);
            if (callback.Arguments.IsDefault || parameter.Ordinal >= callback.Arguments.Length)
            {
                entry.Assign(parameter, QueryGuarantees.None, []);
            }
            else if (callback.Aggregates && parameter.Ordinal == 0 && !callback.IsInitialInvocation)
            {
                entry.Assign(parameter, state.Get(execution.Call), state.GetOrigins(execution.Call));
            }
            else
            {
                var argument = callback.Arguments[parameter.Ordinal];
                entry.Assign(parameter, callback.IsInitialInvocation ? argument.InitialEvidence : argument.Evidence, argument.Origins);
            }
        }
    }

    private void BindFunctionParameter(FunctionExecution execution, IParameterSymbol parameter, IArgumentOperation argument, QueryState state,
        QueryState entry)
    {
        if (execution.Enumerate)
        {
            var storage = (execution.Call, parameter);
            entry.Assign(parameter, state.Get(storage), state.GetOrigins(storage));
            return;
        }

        if (CanBindArgumentStorage(argument, parameter.RefKind) && StorageLocations(argument.Value, state) is var locations && !locations.IsEmpty)
        {
            entry.BindStorageTargets(parameter, locations);
            return;
        }

        entry.UnbindStorage(parameter);
        if (parameter.RefKind == RefKind.Out)
        {
            entry.Forget(parameter);
        }
        else if (parameter.RefKind == RefKind.Ref)
        {
            Assign(entry, parameter, argument.Value);
        }
        else
        {
            Assign(entry, parameter, argument);
            if (UsesValueMemberStorage(parameter.Type))
            {
                entry.CopyMemberValues([argument], parameter, state);
            }
        }
    }

    private void BindValueParameters(IMethodSymbol method, ImmutableArray<IOperation?> values, QueryState state, QueryState entry)
    {
        if (values.IsDefaultOrEmpty)
        {
            return;
        }

        var position = method.Parameters.Length - values.Length;
        foreach (var value in values)
        {
            var parameter = method.Parameters[position++];
            entry.UnbindStorage(parameter);
            if (value is null)
            {
                entry.Forget(parameter);
                continue;
            }

            Assign(entry, parameter, value);
            if (UsesValueMemberStorage(parameter.Type))
            {
                CopyValueMembers([parameter], value, entry, state, parameter.Type);
            }
        }
    }

    private QueryState? CompleteFunctionExecution(FunctionExecution execution, QueryState state, QueryState entry, QueryValue boundEvaluator)
    {
        var method = execution.Method;
        var call = execution.Call;
        var callback = execution.Inputs.Callback;
        var observed = execution.Enumerate ? state.Copy() : null;
        var deferredCompletion = method.IsAsync && call is IInvocationOperation asyncCall
            && (callback.PreservesTaskResult || !evaluator.IsAwaited(asyncCall));
        var trackTaskFault = method.IsAsync && !method.ReturnsVoid && call is IInvocationOperation && !execution.Enumerate && !callback.PreservesTaskResult;
        var possibleCompletion = deferredCompletion && !execution.Enumerate ? state.Copy() : null;
        var returnsReference = method.ReturnsByRef || method.ReturnsByRefReadonly;
        var options = new RegionOptions(returnsReference: returnsReference, consumeReturnedSequences: callback.EnumeratesResult,
            captureExceptions: trackTaskFault || execution.Effects.OnEscape is not null || (execution.Effects.Exceptional is not null && !method.IsAsync),
            returnsBoolean: method.ReturnType.SpecialType == SpecialType.System_Boolean);
        var result = new QueryFlow(execution.Graph, boundEvaluator, functions, cancellationToken)
            .AnalyzeRegion(execution.Graph.Root, entry, observed ?? possibleCompletion, options);
        RecordEscapedException(execution, result);
        if (observed is not null)
        {
            return RecordObservedIterator(execution, result, observed);
        }

        var completion = FunctionCompletionState(execution, result, state, possibleCompletion, deferredCompletion, trackTaskFault);
        RecordFunctionResult(execution, result, completion, returnsReference);
        return completion;
    }

    private static void RecordEscapedException(FunctionExecution execution, RegionResult result)
    {
        if (result.EscapedException is not { } escaped)
        {
            return;
        }

        if (!execution.Method.IsAsync)
        {
            execution.Effects.Exceptional?.Intersect(escaped);
        }

        execution.Effects.OnEscape?.Invoke(escaped);
    }

    private QueryState RecordObservedIterator(FunctionExecution execution, RegionResult result, QueryState observed)
    {
        var evidence = result.Returns ?? QueryGuarantees.Both;
        if (!ReadQueries.PreservesIteratorOrder(execution.Graph.OriginalOperation, cancellationToken))
        {
            evidence &= QueryGuarantees.Mapped;
        }

        observed.Assign(execution.Call, evidence, [execution.Call]);
        observed.RecordCopiedElements(execution.Call, result.Origins);
        return observed;
    }

    private static QueryState? FunctionCompletionState(FunctionExecution execution, RegionResult result, QueryState state,
        QueryState? possibleCompletion, bool deferredCompletion, bool trackTaskFault)
    {
        var completion = result.Completed;
        if (deferredCompletion)
        {
            var possible = state.Copy();
            possible.Intersect(completion ?? possibleCompletion!);
            if (!execution.Inputs.Callback.PreservesTaskResult)
            {
                possible.RecordCompletion(execution.Call, state, completion, possibleCompletion, trackTaskFault ? result.EscapedException : null);
            }

            return possible;
        }

        if (trackTaskFault && result.EscapedException is { } faulted)
        {
            completion ??= state.Copy();
            completion.RecordCompletion(execution.Call, state, completed: null, observed: null, faulted);
        }

        return completion;
    }

    private void RecordFunctionResult(FunctionExecution execution, RegionResult result, QueryState? completion, bool returnsReference)
    {
        var callback = execution.Inputs.Callback;
        var call = execution.Call;
        if (callback.ReturnsKey && completion is not null)
        {
            completion.Assign(new KeyedCollectionKeys(call), result.Returns ?? QueryGuarantees.None, result.Origins);
        }

        var bindArguments = execution.Inputs.BindArguments;
        if (!(bindArguments || callback.ReturnsResult || callback.Aggregates) || completion is null)
        {
            return;
        }

        completion.Assign(call, result.Returns ?? QueryGuarantees.None, result.Origins);
        if (bindArguments && PersistenceSymbols.IsSpecialType(call.Type, SpecialType.System_Boolean))
        {
            var boolean = result.ConstantBoolean switch
            {
                true => QueryGuarantees.Sorted,
                false => QueryGuarantees.Mapped,
                null => QueryGuarantees.None
            };
            completion.Assign(new ReturnedBoolean(call), boolean, []);
        }

        if (bindArguments && !execution.Method.IsAsync && evaluator.IsTaskExpression(call) && result.Origins.Any(evaluator.IsTaskExpression))
        {
            completion.RecordForwardedTask(call);
        }

        if (returnsReference)
        {
            completion.BindStorageTargets(call, result.Storage);
        }
    }
}
