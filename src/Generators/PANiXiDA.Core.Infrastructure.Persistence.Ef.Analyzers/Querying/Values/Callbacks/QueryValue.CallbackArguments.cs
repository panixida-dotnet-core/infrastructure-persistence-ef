using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    internal bool IsEagerCallbackApi(IMethodSymbol method)
    {
        var type = method.ContainingType;
        var name = method.Name;
        if (PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.Enumerable)) || IsQueryable(type))
        {
            return s_eagerSequenceOperators.Contains(name) || s_elementOperators.Contains(name)
                || (!IsDeferredLinqSequence(method) && (UsesDefaultEquality(name, method) || method.Parameters.Any(IsEqualityComparer)));
        }

        return IsSynchronousParallel(method) || IsCollectionCallbackApi(method);
    }

    internal bool IsSynchronousParallel(IMethodSymbol method) => method.Name is nameof(System.Threading.Tasks.Parallel.Invoke) or nameof(System.Threading.Tasks.Parallel.For) or nameof(System.Threading.Tasks.Parallel.ForEach)
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.Parallel));

    private bool IsCollectionCallbackApi(IMethodSymbol method) =>
        (s_collectionCallbackOperators.Contains(method.Name)
            && (method.ContainingType.SpecialType == SpecialType.System_Array || IsList(method.ContainingType)))
        || (method.Name == nameof(HashSet<>.RemoveWhere) && IsSet(method.ContainingType))
        || CollectionEqualitySearchType(method) is not null
        || IsSpanComparison(method) || (method.Name is nameof(Array.Sort) or nameof(Array.BinarySearch) or nameof(Enumerable.Contains) && IsMemoryExtension(method));

    internal ImmutableArray<CallbackArgument> CallbackArguments(InvocationTarget call, IArgumentOperation argument, QueryState state)
    {
        var callbackParameter = call.Parameter(argument)?.OriginalDefinition;
        if (callbackParameter is null || CallbackSignature(callbackParameter.Type) is not { } signature)
        {
            return [];
        }

        if (IsCancellationRegistration(call.Method))
        {
            return CancellationRegistrationArguments(call, signature, state);
        }

        var continuation = IsTaskContinuation(call.Method);
        if (continuation || IsTaskFactoryStart(call.Method))
        {
            return TaskCallbackArguments(call, signature, state, continuation);
        }

        if (callbackParameter.Name == ResultSelectorParameter && IsSupportedAggregate(call.Method))
        {
            return [new CallbackArgument(state.Get(call.Operation), state.GetOrigins(call.Operation))];
        }

        if (callbackParameter.Name == ResultSelectorParameter && (IsFlatteningProjection(call.Method) || IsDeferredGrouping(call.Method)))
        {
            return ResultSelectorArguments(call, argument, state);
        }

        if (IsKeyedAggregate(call.Method))
        {
            if (callbackParameter.Name == QueryParameterNames.SeedSelector)
            {
                var key = new KeyedCollectionKeys(call.Operation);
                return [new CallbackArgument(state.Get(key), state.GetOrigins(key))];
            }

            if (callbackParameter.Name == QueryParameterNames.Func)
            {
                return [new CallbackArgument(state.Get(call.Operation), state.GetOrigins(call.Operation)), ElementArgument(call.Source, state)];
            }
        }

        return CollectionCallbackArguments(call, callbackParameter, signature, state);
    }

    private ImmutableArray<CallbackArgument> TaskCallbackArguments(InvocationTarget call, IMethodSymbol signature, QueryState state, bool continuation) =>
        [.. signature.Parameters.Select(parameter =>
        {
            var input = continuation && parameter.Ordinal == 0 ? call.Receiver : call.Argument(QueryParameterNames.State);
            return new CallbackArgument(InputEvidence(input, state), InputOrigins(input, state));
        })];

    private ImmutableArray<CallbackArgument> CollectionCallbackArguments(InvocationTarget call, IParameterSymbol callbackParameter,
        IMethodSymbol signature, QueryState state)
    {
        if (IsCollectionCallbackApi(call.Method) || IsEfAsyncAction(call.Method))
        {
            var element = ElementArgument(call.Source, state);
            return [.. signature.Parameters.Select(_ => element)];
        }

        if (call.Method.Name == nameof(System.Threading.Tasks.Parallel.ForEach) && IsSynchronousParallel(call.Method)
            && callbackParameter.Name == QueryParameterNames.Body && call.Argument(QueryParameterNames.Source) is { } parallelSource)
        {
            var element = ElementArgument(parallelSource, state);
            return [.. signature.Parameters.Select(parameter => parameter.Ordinal == 0 ? element : new CallbackArgument(QueryGuarantees.None, []))];
        }

        return SequenceCallbackArguments(call, callbackParameter, signature, state);
    }

    private ImmutableArray<CallbackArgument> ResultSelectorArguments(InvocationTarget call, IArgumentOperation argument, QueryState state)
    {
        var selection = (call.Operation, argument);
        var inner = new CallbackArgument(state.Get(selection) & QueryGuarantees.Mapped, state.GetOrigins(selection));
        if (IsDeferredGrouping(call.Method))
        {
            var keys = new KeyedCollectionKeys(call.Operation);
            return [new CallbackArgument(state.Get(keys) & QueryGuarantees.Mapped, state.GetOrigins(keys)), inner];
        }

        return [ElementArgument(call.Source, state), inner];
    }

    private ImmutableArray<CallbackArgument> SequenceCallbackArguments(InvocationTarget call, IParameterSymbol callbackParameter,
        IMethodSymbol signature, QueryState state)
    {
        var method = call.Method.OriginalDefinition;
        if (!IsLinq(method.ContainingType) && !IsKeyedMaterialization(method))
        {
            return [];
        }

        var inputs = call.Operation.Arguments.Select(argument => (call.Parameter(argument)!.OriginalDefinition.Type, Source: (IOperation)argument));
        if (call.Receiver is { } receiver)
        {
            inputs = inputs.Prepend((method.Parameters[0].Type, receiver));
        }

        var sequences = inputs.Where(input => IsLinqSequence(input.Type))
            .Select(input => (Type: (INamedTypeSymbol)input.Type, input.Source))
            .ToArray();
        var aggregates = IsAggregate(method) && callbackParameter.Name == QueryParameterNames.Func;
        return [.. signature.Parameters.Select(parameter => BindSequenceCallbackArgument(parameter, call, state, sequences, aggregates))];
    }

    private CallbackArgument BindSequenceCallbackArgument(IParameterSymbol parameter, InvocationTarget call, QueryState state,
        (INamedTypeSymbol Type, IOperation Source)[] sequences, bool aggregates)
    {
        var isAccumulator = parameter.Ordinal == 0 && aggregates;
        if (isAccumulator && call.Argument(QueryParameterNames.Seed) is { } seed)
        {
            return new CallbackArgument(QueryGuarantees.None, Origins(seed, state), Evaluate(seed, state));
        }

        var matches = sequences.Where(input => PersistenceSymbols.Equal(input.Type.TypeArguments[0], parameter.Type)
            || PersistenceSymbols.Equal(input.Type, parameter.Type)).ToArray();
        var evidence = matches.Select(input => InputEvidence(input.Source, state) & QueryGuarantees.Mapped)
            .DefaultIfEmpty(QueryGuarantees.None).Aggregate((left, right) => left & right);
        var origins = matches.SelectMany(input => PersistenceSymbols.Equal(input.Type, parameter.Type)
            ? InputOrigins(input.Source, state) : [input.Source]).ToImmutableHashSet();
        return isAccumulator ? new CallbackArgument(QueryGuarantees.None, origins, evidence) : new CallbackArgument(evidence, origins);
    }

    internal CallbackArgument ElementArgument(IOperation? source, QueryState state) =>
        new(InputEvidence(source, state) & QueryGuarantees.Mapped, source is null ? [] : [source]);

    internal bool IsCallbackParameter(IParameterSymbol? parameter) => CallbackSignature(parameter?.Type) is not null;

    internal readonly struct CallbackArgument(QueryGuarantees evidence, ImmutableHashSet<IOperation> origins, QueryGuarantees? initialEvidence = null)
    {
        internal QueryGuarantees Evidence { get; } = evidence;
        internal ImmutableHashSet<IOperation> Origins { get; } = origins;
        internal QueryGuarantees InitialEvidence { get; } = initialEvidence ?? evidence;
    }
}
