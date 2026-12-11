using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

internal sealed partial class QueryState
{
    internal IEnumerable<DelegateArrayElement> DelegateElements(IOperation array) =>
        _values.Keys.OfType<DelegateArrayElement>().Where(element => element.Array == array);

    internal void ResetDelegateElements(IOperation array)
    {
        foreach (var element in DelegateElements(array).ToArray())
        {
            Forget(element);
        }
    }

    internal bool HasCopiedElements(IOperation collection) => _copiedElements.ContainsKey(collection);

    internal IEnumerable<IOperation> CopiedElementOrigins(IOperation collection) =>
        _copiedElements.TryGetValue(collection, out var sources) ? sources : [];

    internal void RecordCopiedElements(IOperation collection, IEnumerable<IOperation> sources)
    {
        var elements = sources.SelectMany(ElementSources).ToImmutableHashSet();
        if (elements.IsEmpty)
        {
            _copiedElements.Remove(collection);
        }
        else
        {
            _copiedElements[collection] = elements.Add(collection);
        }
    }

    internal void AddCopiedElements(IEnumerable<IOperation> collections, ImmutableHashSet<IOperation> sources)
    {
        if (!sources.IsEmpty)
        {
            foreach (var collection in collections)
            {
                RecordCopiedElements(collection, ElementSources(collection).Union(sources));
            }
        }
    }

    internal void InvalidateElementOrdering(ImmutableHashSet<IOperation> collections)
    {
        if (!collections.IsEmpty)
        {
            var sharedElements = collections.SelectMany(ElementSources).ToImmutableHashSet();
            var affected = _copiedElements.Where(pair => pair.Value.Overlaps(sharedElements)).Select(pair => pair.Key);
            InvalidateContents(sharedElements.Union(affected), QueryGuarantees.Sorted, includeYieldedElements: true);
        }
    }

    private ImmutableHashSet<IOperation> ElementSources(IOperation collection) =>
        _copiedElements.TryGetValue(collection, out var sources) ? sources : [collection];

    private void MergeCopiedElements(QueryState other)
    {
        foreach (var pair in other._copiedElements)
        {
            _copiedElements[pair.Key] = ElementSources(pair.Key).Union(pair.Value);
        }
    }

    internal void InvalidateContents(ImmutableHashSet<IOperation> origins, QueryGuarantees invalidated, bool includeYieldedElements = false)
    {
        if (invalidated.HasFlag(QueryGuarantees.Mapped))
        {
            foreach (var origin in origins.Where(origin => origin is IArrayCreationOperation or ICollectionExpressionOperation))
            {
                _taskGroups.Remove(origin);
            }
        }

        foreach (var storage in _values.Keys.ToArray())
        {
            var value = _values[storage];
            if ((includeYieldedElements || storage is not YieldedElements) && value.Origins.Overlaps(origins))
            {
                _values[storage] = new QueryValueState(value.Evidence & ~invalidated, value.Origins);
            }
        }
    }
}
