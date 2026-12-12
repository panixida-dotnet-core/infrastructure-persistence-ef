using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void ApplyStoredInvocationComparers(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if (call.Receiver is not { } receiver || !evaluator.IsComparerCollection(call.Method.ContainingType))
        {
            return;
        }

        var owners = evaluator.InputOrigins(receiver, state);
        if (call.Method.Name == nameof(Array.Clear) && owners.Count == 1)
        {
            ClearStoredComparerEntries(owners.Single(), call.Method.ContainingType, state);
            return;
        }

        if (!evaluator.UsesStoredComparer(call.Method) || call.Argument(0) is not { } value)
        {
            return;
        }

        var bulk = evaluator.IsBulkSetOperation(call.Method);
        if (bulk && evaluator.KnownElementCount(value) == 0)
        {
            return;
        }

        if (call.Method.Name == nameof(HashSet<>.Overlaps))
        {
            owners = [.. owners.Where(owner => state.Get(new EmptyCollection(owner)) != QueryGuarantees.Both)];
        }

        var keys = StoredComparerInputs(call, value, state);
        foreach (var key in keys)
        {
            ApplyStoredComparers(call.Operation, owners, key, state, exceptional, bulk);
        }

        if (!keys.IsEmpty && call.Method.Name is nameof(List<>.Add) or nameof(System.Collections.Concurrent.ConcurrentDictionary<,>.TryAdd) or nameof(HashSet<>.UnionWith) or nameof(HashSet<>.SymmetricExceptWith) or nameof(System.Collections.Concurrent.ConcurrentDictionary<,>.GetOrAdd) or nameof(System.Collections.Concurrent.ConcurrentDictionary<,>.AddOrUpdate))
        {
            UpdateStoredComparerEntries(owners, value, state);
            if (evaluator.IsConcurrentDictionary(call.Method.ContainingType))
            {
                AddKey(receiver, value, state);
            }
        }
    }

    private void ApplyDictionaryIndexerComparers(IPropertyReferenceOperation property, QueryState state, QueryState? exceptional, bool writes = false)
    {
        if (property is not { Instance: { } receiver, Property.IsIndexer: true, Arguments.Length: 1 }
            || !evaluator.IsDictionary(property.Property.ContainingType))
        {
            return;
        }

        var key = property.Arguments[0];
        var owners = evaluator.InputOrigins(receiver, state);
        ApplyStoredComparers(property, owners, key, state, exceptional, bulk: false);
        if (writes)
        {
            AddKey(receiver, key, state);
            foreach (var owner in owners)
            {
                state.Forget(new EmptyCollection(owner));
            }
        }
    }

    private bool ApplyCollectionSearch(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if (!evaluator.UsesCollectionSearchDispatch(call.Method) || call.Source is not { } source || call.SecondInput is not { } value)
        {
            return false;
        }

        var bufferedSources = new HashSet<IOperation>();
        state.ReplaceWith(Merge(evaluator.InputOrigins(source, state).DefaultIfEmpty(source).Select(receiver =>
            AnalyzeCollectionSearch(call, value, receiver, state.Copy(), exceptional, bufferedSources))));
        return true;
    }

    private void ApplyStoredComparers(IOperation call, ImmutableHashSet<IOperation> owners, IOperation value, QueryState state,
        QueryState? exceptional, bool bulk)
    {
        var candidate = new QueryValue.CallbackArgument(evaluator.InputEvidence(value, state) & QueryGuarantees.Mapped,
            evaluator.InputOrigins(value, state));
        ApplyCallbackTargets(call, state, owners.SelectMany(owner => StoredComparerCallbacks(owner, value, candidate, state, bulk)),
            count: null, exceptional);
    }

    private IEnumerable<(IOperation? Target, Callback Callback)> StoredComparerCallbacks(IOperation owner, IOperation value,
        QueryValue.CallbackArgument candidate, QueryState state, bool bulk)
    {
        var compare = bulk || state.Get(new EmptyCollection(owner)) != QueryGuarantees.Both;
        var entries = evaluator.IsDictionary(owner.Type) ? QueryValue.KeyOrigins([owner], state).ToImmutableHashSet() : [owner];
        var explicitCallbacks = evaluator.IsConcurrentDictionary(owner.Type)
            ? ConcurrentKeyComparerCallbacks(owner, candidate, new QueryValue.CallbackArgument(candidate.Evidence, entries), state, compare)
            : StoredExplicitComparerCallbacks(owner, new QueryValue.CallbackArgument(candidate.Evidence, candidate.Origins.Union(entries)), state, compare);
        return explicitCallbacks.Concat(evaluator.DefaultCollectionComparerMethods(owner, state, compare)
            .Select(target => (Target: (IOperation?)owner, Callback: BindStoredComparer(target, owner, value, candidate, entries, state))));
    }

    private IEnumerable<(IOperation? Target, Callback Callback)> StoredExplicitComparerCallbacks(IOperation owner,
        QueryValue.CallbackArgument item, QueryState state, bool compare)
    {
        var callback = new Callback([item, item], enumeratesResult: false, returnsResult: false);
        var equality = evaluator.ComparerCallbacks(state.GetOrigins(new CollectionComparer(owner, equality: true)), state, equality: true,
            hashesOnly: !compare);
        var explicitCallbacks = compare ? equality.Concat(evaluator.ComparerCallbacks(
            state.GetOrigins(new CollectionComparer(owner, equality: false)), state, equality: false)) : equality;
        return explicitCallbacks.Select(target => (Target: (IOperation?)target.Operation, Callback: callback.ForComparer(target.Method)));
    }

    private IEnumerable<(IOperation? Target, Callback Callback)> ConcurrentKeyComparerCallbacks(IOperation owner, QueryValue.CallbackArgument candidate,
        QueryValue.CallbackArgument incumbent, QueryState state, bool compare)
    {
        var comparer = state.GetOrigins(new CollectionComparer(owner, equality: true));
        var contract = evaluator.ConcurrentDictionaryKeyComparerContract(owner.Type!);
        var hash = new Callback([candidate], enumeratesResult: false, returnsResult: false);
        foreach (var target in evaluator.ComparerCallbacks(comparer, state, equality: true, hashesOnly: true, comparerContract: contract))
        {
            yield return (target.Operation, hash.ForComparer(target.Method));
        }

        if (compare)
        {
            var equality = new Callback([incumbent, candidate], enumeratesResult: false, returnsResult: false);
            foreach (var target in evaluator.ComparerCallbacks(comparer, state, equality: true, comparesOnly: true, comparerContract: contract))
            {
                yield return (target.Operation, equality.ForComparer(target.Method));
            }
        }
    }

    private Callback BindStoredComparer(QueryValue.DefaultComparerCallback target, IOperation owner, IOperation value,
        QueryValue.CallbackArgument candidate, ImmutableHashSet<IOperation> entries, QueryState state)
    {
        var method = target.Method;
        var equalityMethod = method.Name == nameof(object.Equals) || method.ExplicitInterfaceImplementations.Any(member => member.Name == nameof(object.Equals));
        var key = target.Components.IsDefaultOrEmpty ? candidate
            : new QueryValue.CallbackArgument(candidate.Evidence, [value]);
        var stored = target.Components.IsDefaultOrEmpty ? entries : state.GetOrigins(new KeyedCollectionKeys(owner));
        if (!target.Components.IsDefaultOrEmpty && owner is IObjectCreationOperation creation
            && evaluator.CollectionConstructorSource(creation) is { } initial)
        {
            stored = stored.Add(initial);
        }

        var incumbent = new QueryValue.CallbackArgument(candidate.Evidence, stored);
        return DefaultComparerTarget(target, equalityMethod ? incumbent : key, equalityMethod ? key : incumbent, state);
    }
}
