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
        if (method.Name is not (nameof(System.Collections.Concurrent.ConcurrentDictionary<,>.GetOrAdd) or nameof(System.Collections.Concurrent.ConcurrentDictionary<,>.TryAdd) or nameof(System.Collections.Concurrent.ConcurrentDictionary<,>.TryUpdate))
            || !evaluator.IsConcurrentDictionary(method.ContainingType))
        {
            return;
        }

        var owners = evaluator.InputOrigins(call.Receiver, state).DefaultIfEmpty(call.Receiver!).ToImmutableHashSet();
        var update = method.Name == nameof(System.Collections.Concurrent.ConcurrentDictionary<,>.TryUpdate);
        if (update)
        {
            var stored = ReadConcurrentDictionaryValues(owners, state);
            if (stored.Origins.IsEmpty && stored.Evidence == QueryGuarantees.Both)
            {
                return;
            }

            ApplyConcurrentDictionaryValueComparison(call, stored, state, exceptional);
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

    private void ApplyConcurrentDictionaryValueComparison(QueryValue.InvocationTarget call, QueryValue.CallbackArgument stored,
        QueryState state, QueryState? exceptional)
    {
        var comparison = call.Argument(ComparisonValueParameter)!;
        if (AllOriginsNull(stored.Origins) || HasNullValue(comparison, state))
        {
            return;
        }

        var methods = evaluator.DefaultValueEqualityComparers(call.Method.ContainingType.TypeArguments[1]);
        var targets = DefaultComparerTargets(call.Receiver!, methods, stored, CallbackValue(comparison, state), state);
        var noMatchingKey = state.Copy();
        ApplyCallbackTargets(call.Operation, state, targets, count: 1, exceptional);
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
