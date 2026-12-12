using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

internal sealed partial class QueryState
{
    internal void Assign(object target, QueryGuarantees evidence, ImmutableHashSet<IOperation> origins)
    {
        if (target is ISymbol)
        {
            AssignStorage(target, evidence, origins);
        }
        else
        {
            _values[Key(target)] = new QueryValueState(evidence, origins);
        }
    }

    internal void BindStorage(object target, object? source)
    {
        if (source is null && target is CaptureId)
        {
            _references.Remove(Key(target));
        }
        else
        {
            BindStorageTargets(target, StorageTargets(source));
        }
    }

    internal void UnbindStorage(object target) => _references.Remove(Key(target));

    internal void BindStorageTargets(object target, ImmutableHashSet<object> locations) => _references[Key(target)] = locations;

    internal bool HasStorageTargets(object target) => _references.TryGetValue(Key(target), out var locations) && !locations.IsEmpty;

    internal void StoreElement(IOperation element, QueryGuarantees evidence, ImmutableHashSet<IOperation> collections)
    {
        BindStorageTargets(element, [element]);
        _values[element] = new QueryValueState(evidence, collections.Union(Read(element).Origins));
    }

    internal void StoreDictionaryReference(IInvocationOperation lookup, QueryGuarantees evidence, ImmutableHashSet<IOperation> dictionaries,
        ImmutableHashSet<IOperation> values)
    {
        BindStorageTargets(lookup, [lookup]);
        _values[lookup] = new QueryValueState(evidence, values);
        _values[new DictionaryReference(lookup)] = new QueryValueState(QueryGuarantees.None, dictionaries);
    }

    internal void AssignStorage(object target, QueryGuarantees evidence, ImmutableHashSet<IOperation> origins)
    {
        var key = Key(target);
        var value = new QueryValueState(evidence, origins);
        if (_references.TryGetValue(key, out var locations))
        {
            foreach (var location in locations)
            {
                AssignReference(location, value, locations.Count == 1);
            }
        }
        else if (target is ISymbol)
        {
            _values[key] = value;
        }
    }

    private void AssignReference(object location, QueryValueState value, bool exact)
    {
        var before = Read(location);
        var assigned = exact ? value : before.Merge(value);
        if (location is IInvocationOperation lookup && _values.TryGetValue(new DictionaryReference(lookup), out var reference))
        {
            InvalidateContents(reference.Origins, QueryGuarantees.Both);
            foreach (var dictionary in reference.Origins)
            {
                var values = new DictionaryValues(dictionary);
                Assign(values, QueryGuarantees.None, GetOrigins(values).Union(assigned.Origins));
            }
        }
        else if (location is IArrayElementReferenceOperation or IPropertyReferenceOperation or IImplicitIndexerReferenceOperation or IInvocationOperation)
        {
            InvalidateContents(before.Origins, QueryGuarantees.Both);
            assigned = new QueryValueState(assigned.Evidence & QueryGuarantees.Mapped, before.Origins);
        }

        _values[location] = assigned;
    }

    private readonly struct DictionaryReference(IInvocationOperation lookup)
    {
        internal IInvocationOperation Lookup { get; } = lookup;
    }

    internal void Forget(object target)
    {
        if (target is ISymbol or CaptureId)
        {
            ForgetStorage(target);
        }
        else
        {
            var key = Key(target);
            _values.Remove(key);
            _references.Remove(key);
        }

        if (target is IOperation operation)
        {
            _values.Remove(new KeyedCollectionKeys(operation));
            _pendingTasks.Remove(operation);
            _pendingAsyncCallbacks.Remove(operation);
            _copiedElements.Remove(operation);
            _delegateCombinations.Remove(operation);
            _taskGroups.Remove(operation);
            _forwardedTasks.Remove(operation);
        }
    }

    internal void ForgetStorage(object storage) => AssignStorage(storage, QueryGuarantees.None, []);

    internal ImmutableHashSet<object> StorageTargets(object? storage)
    {
        if (storage is not null && _references.TryGetValue(Key(storage), out var references))
        {
            return references;
        }

        return storage is ISymbol ? [storage] : [];
    }
}
