using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

internal sealed partial class QueryFlow
{
    private QueryValue.CallbackArgument ConcurrentDictionaryAddValue(QueryValue.InvocationTarget call, IArgumentOperation? update,
        QueryValue.CallbackArgument stored, bool empty, QueryState state)
    {
        if (call.Argument("addValue") is { } add)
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

    private void RecordConcurrentDictionaryWrite(QueryValue.InvocationTarget call, QueryState state)
    {
        var method = call.Method;
        if (method.Name is not ("GetOrAdd" or "TryAdd" or "TryUpdate")
            || !evaluator.IsConcurrentDictionary(method.ContainingType))
        {
            return;
        }

        var value = call.Argument(method.Name == "TryUpdate" ? "newValue" : ValueParameter);
        if (value is not null)
        {
            foreach (var owner in evaluator.InputOrigins(call.Receiver, state))
            {
                RecordConcurrentDictionaryValue(owner, CallbackValue(value, state), state);
            }
        }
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
