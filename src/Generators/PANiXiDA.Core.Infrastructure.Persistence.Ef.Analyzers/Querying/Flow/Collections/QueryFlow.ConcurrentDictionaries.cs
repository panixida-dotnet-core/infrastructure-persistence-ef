using System.Collections.Concurrent;
using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private const string AddValueParameter = "addValue";
    private const string ComparisonValueParameter = "comparisonValue";

    private QueryValue.CallbackArgument ConcurrentDictionaryAddValue(QueryValue.InvocationTarget call, IArgumentOperation? update,
        QueryValue.CallbackArgument stored, bool empty, QueryState state)
    {
        if (call.Argument(AddValueParameter) is { } add)
        {
            return CallbackValue(add, state);
        }

        return update is null && !empty ? stored
            : new QueryValue.CallbackArgument(QueryGuarantees.None, [call.Operation]);
    }

    private static QueryValue.CallbackArgument ReadConcurrentDictionaryValues(ImmutableHashSet<IOperation> owners, QueryState state)
    {
        var evidence = QueryGuarantees.Both;
        var origins = ImmutableHashSet.CreateBuilder<IOperation>();
        foreach (var owner in owners)
        {
            var slot = new DictionaryValues(owner);
            evidence &= state.Get(slot);
            origins.UnionWith(state.GetOrigins(slot));
        }

        return new QueryValue.CallbackArgument(evidence, origins.ToImmutable());
    }

    private void ApplyConcurrentDictionaryWrite(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        var method = call.Method;
        if (method.Name is not (nameof(ConcurrentDictionary<,>.GetOrAdd) or nameof(ConcurrentDictionary<,>.TryAdd) or nameof(ConcurrentDictionary<,>.TryUpdate))
            || !evaluator.IsConcurrentDictionary(method.ContainingType))
        {
            return;
        }

        var owners = ConcurrentDictionaryOwners(call, state);
        var update = method.Name == nameof(ConcurrentDictionary<,>.TryUpdate);
        if (update)
        {
            var stored = ReadConcurrentDictionaryValues(owners, state);
            if (stored.Origins.IsEmpty && stored.Evidence == QueryGuarantees.Both)
            {
                return;
            }

            ApplyConcurrentDictionaryUpdateComparison(call, stored, state, exceptional);
        }

        var value = call.Argument(update ? QueryParameterNames.NewValue : ValueParameter);
        if (value is not null)
        {
            foreach (var owner in owners)
            {
                RecordConcurrentDictionaryValue(owner, CallbackValue(value, state), state);
            }
        }
    }

    private ImmutableHashSet<IOperation> ConcurrentDictionaryOwners(QueryValue.InvocationTarget call, QueryState state) =>
        evaluator.InputOrigins(call.Receiver, state).DefaultIfEmpty(call.Receiver!).ToImmutableHashSet();

    private void ApplyConcurrentDictionaryUpdateComparison(QueryValue.InvocationTarget call, QueryValue.CallbackArgument stored,
        QueryState state, QueryState? exceptional)
    {
        var comparison = call.Argument(ComparisonValueParameter)!;
        if (AllOriginsNull(stored.Origins) || HasNullValue(comparison, state))
        {
            return;
        }

        var methods = evaluator.DefaultValueEqualityComparers(call.Method.ContainingType.TypeArguments[1]);
        var targets = DefaultComparerTargets(call.Receiver!, methods, stored, CallbackValue(comparison, state), state);
        ApplyConditionalValueComparison(call.Operation, state, targets, exceptional);
    }

    private void ApplyConcurrentDictionaryPairRemoval(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if (ConcurrentDictionaryPairRemovalType(call, state) is not { } dictionary)
        {
            return;
        }

        var stored = ReadConcurrentDictionaryValues(ConcurrentDictionaryOwners(call, state), state);
        if ((stored.Origins.IsEmpty && stored.Evidence == QueryGuarantees.Both) || AllOriginsNull(stored.Origins))
        {
            return;
        }

        var methods = evaluator.DefaultValueEqualityComparers(dictionary.TypeArguments[1]);
        var values = evaluator.InputOrigins(call.Argument(0), state)
            .Where(pair => !HasNullValue(evaluator.PairKey(pair) ?? pair, state))
            .Select(evaluator.PairValue).OfType<IArgumentOperation>()
            .Where(value => !HasNullValue(value, state));
        var targets = values.SelectMany(value => DefaultComparerTargets(call.Receiver!, methods, CallbackValue(value, state), stored, state));
        ApplyConditionalValueComparison(call.Operation, state, targets, exceptional);
    }

    private INamedTypeSymbol? ConcurrentDictionaryPairRemovalType(QueryValue.InvocationTarget call, QueryState state)
    {
        var method = call.Method;
        if (method is { Name: nameof(ConcurrentDictionary<,>.TryRemove), Parameters.Length: 1 })
        {
            return evaluator.IsConcurrentDictionary(method.ContainingType) ? method.ContainingType : null;
        }

        return method is { Name: nameof(ICollection<>.Remove), ContainingType.OriginalDefinition.SpecialType: SpecialType.System_Collections_Generic_ICollection_T }
            && evaluator.ExactReceiverType(call.Receiver!, state) is { } type && evaluator.IsConcurrentDictionary(type) ? type : null;
    }

    private void ApplyConditionalValueComparison(IOperation call, QueryState state,
        IEnumerable<(IOperation? Target, Callback Callback)> targets, QueryState? exceptional)
    {
        var noMatchingKey = state.Copy();
        ApplyCallbackTargets(call, state, targets, count: 1, exceptional);
        state.Intersect(noMatchingKey);
    }

    private static void RecordConcurrentDictionaryValue(IOperation owner, QueryValue.CallbackArgument value, QueryState state)
    {
        var slot = new DictionaryValues(owner);
        state.Assign(slot, state.Get(slot) & value.Evidence, state.GetOrigins(slot).Union(value.Origins));
    }

    private void ForgetExposedCollections(IOperation value, QueryState state)
    {
        var origins = evaluator.InputOrigins(PersistenceOperations.UnwrapBuiltInConversions(value), state);
        foreach (var owner in origins.Where(origin => evaluator.IsConcurrentDictionary(origin.Type)))
        {
            var slot = new DictionaryValues(owner);
            state.Assign(slot, QueryGuarantees.None, state.GetOrigins(slot));
        }

        foreach (var owner in origins.Where(origin => evaluator.IsPriorityQueue(origin.Type)))
        {
            SetPriorityQueueSize(owner, size: null, state);
            var elements = new PriorityQueueElements(owner);
            state.Assign(elements, QueryGuarantees.None, state.GetOrigins(elements).Add(owner));
            var slot = new KeyedCollectionKeys(owner);
            state.Assign(slot, QueryGuarantees.None, state.GetOrigins(slot));
        }
    }
}
