using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void RecordDictionaryConstruction(IObjectCreationOperation creation, IOperation? collectionSource, QueryState state)
    {
        if (!evaluator.IsDictionary(creation.Type))
        {
            return;
        }

        var sources = evaluator.InputOrigins(collectionSource, state);
        var evidence = collectionSource is null ? QueryGuarantees.Mapped : QueryValue.KeyEvidence(sources, state);
        state.Assign(new KeyedCollectionKeys(creation), evidence, DictionaryKeyOrigins(sources, state));
        if (!sources.IsEmpty)
        {
            var values = new DictionaryValues(creation);
            state.Assign(values, QueryGuarantees.None, state.GetOrigins(values).Union(StoredDictionaryValues(sources, state)));
        }
    }

    private void RecordCollectionState(IObjectCreationOperation creation, IOperation? source, QueryState state)
    {
        if (!evaluator.IsComparerCollection(creation.Type) && !evaluator.IsSequentialCollection(creation.Type))
        {
            return;
        }

        state.Assign(new EmptyCollection(creation), source is null || evaluator.KnownElementCount(source) == 0
            ? QueryGuarantees.Both : QueryGuarantees.None, []);
        foreach (var argument in evaluator.CollectionComparerArguments(creation))
        {
            Assign(state, new CollectionComparer(creation, evaluator.IsEqualityComparer(argument.Parameter)), argument);
        }
    }

    private void UpdateSequentialCollectionState(QueryValue.InvocationTarget call, QueryState state)
    {
        if (call.Receiver is not { } receiver || !evaluator.IsSequentialCollection(call.Method.ContainingType))
        {
            return;
        }

        var owners = evaluator.InputOrigins(receiver, state);
        if (call.Method.Name == nameof(Array.Clear) && owners.Count == 1)
        {
            var owner = owners.Single();
            state.Assign(new EmptyCollection(owner), QueryGuarantees.Both, []);
            state.RecordCopiedElements(owner, []);
        }
        else if (evaluator.IsQueueStackInsertion(call.Method) || evaluator.IsLinkedListInsertion(call.Method))
        {
            foreach (var owner in owners)
            {
                state.Forget(new EmptyCollection(owner));
            }
        }
    }

    private void ClearStoredComparerEntries(IOperation owner, INamedTypeSymbol type, QueryState state)
    {
        state.Assign(new EmptyCollection(owner), QueryGuarantees.Both, []);
        state.Forget(new KeyedCollectionKeys(owner));
        if (evaluator.IsDictionary(type))
        {
            var empty = evaluator.IsConcurrentDictionary(type) ? QueryGuarantees.Both : QueryGuarantees.None;
            state.Assign(new DictionaryValues(owner), empty, []);
        }
    }

    private ImmutableArray<IArgumentOperation> StoredComparerInputs(QueryValue.InvocationTarget call, IArgumentOperation value, QueryState state)
    {
        if (!evaluator.IsConcurrentDictionary(call.Method.ContainingType))
        {
            return [value];
        }

        if (HasNullValue(value, state))
        {
            return [];
        }

        return call.Method is { Name: nameof(System.Collections.Concurrent.ConcurrentDictionary<,>.TryRemove), Parameters.Length: 1 }
            ? [.. evaluator.InputOrigins(value, state).Select(evaluator.PairKey).OfType<IArgumentOperation>()
                .DefaultIfEmpty(value).Where(key => !HasNullValue(key, state))]
            : [value];
    }

    private static void UpdateStoredComparerEntries(ImmutableHashSet<IOperation> owners, IArgumentOperation value, QueryState state)
    {
        foreach (var owner in owners)
        {
            state.Forget(new EmptyCollection(owner));
            if (value.Value.Type is INamedTypeSymbol { IsTupleType: true })
            {
                var keys = new KeyedCollectionKeys(owner);
                state.Assign(keys, QueryGuarantees.Mapped, state.GetOrigins(keys).Add(value));
            }
        }
    }

    private static IEnumerable<IOperation> StoredDictionaryValues(IEnumerable<IOperation> owners, QueryState state) =>
        owners.SelectMany(owner => state.HasValue(new DictionaryValues(owner)) ? state.GetOrigins(new DictionaryValues(owner)) : [owner]);

    private void RecordDictionaryValues(IOperation owner, IOperation value, QueryState state, QueryState input)
    {
        var origins = evaluator.InputOrigins(value, input);
        foreach (var dictionary in evaluator.InputOrigins(owner, input))
        {
            if (evaluator.IsConcurrentDictionary(dictionary.Type))
            {
                RecordConcurrentDictionaryValue(dictionary, new QueryValue.CallbackArgument(evaluator.InputEvidence(value, input), origins), state);
            }
            else
            {
                var slot = new DictionaryValues(dictionary);
                state.Assign(slot, QueryGuarantees.None, state.GetOrigins(slot).Union(origins));
            }
        }
    }
}
