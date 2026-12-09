using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

[Flags]
internal enum QueryEvidence
{
    None = 0,
    Sorted = 1,
    Mapped = 2,
    Both = Sorted | Mapped
}

internal readonly struct KeyedCollectionKeys(IOperation collection)
{
    internal IOperation Collection { get; } = collection;
}

internal readonly struct DictionaryValues(IOperation collection)
{
    internal IOperation Collection { get; } = collection;
}

internal readonly struct ObjectMember(object? instance, ISymbol symbol)
{
    internal object? Instance { get; } = instance;
    internal ISymbol Symbol { get; } = symbol;
}

internal readonly struct CollectionComparer(IOperation instance, bool equality)
{
    internal IOperation Instance { get; } = instance;
    internal bool Equality { get; } = equality;
}

internal readonly struct EmptyCollection(IOperation instance)
{
    internal IOperation Instance { get; } = instance;
}

internal readonly struct YieldedElements(ControlFlowGraph scope)
{
    internal ControlFlowGraph Scope { get; } = scope;
}

internal readonly struct InitializedType(INamedTypeSymbol type)
{
    internal INamedTypeSymbol Type { get; } = type;
}

internal sealed class QueryState
{
    private readonly Dictionary<object, QueryValueState> _values;
    private readonly Dictionary<object, ImmutableHashSet<object>> _references;
    private readonly Dictionary<IOperation, TaskCompletion> _pendingTasks;
    private readonly HashSet<IOperation> _pendingAsyncCallbacks;
    private readonly Dictionary<IOperation, ImmutableHashSet<IOperation>> _copiedElements;
    private readonly Dictionary<IOperation, DelegateCombination> _delegateCombinations;
    private readonly Dictionary<IOperation, ImmutableArray<ImmutableHashSet<IOperation>>> _taskGroups;
    private readonly HashSet<IOperation> _forwardedTasks;
    private ControlFlowGraph? _scope;

    internal QueryState()
    {
        _values = [];
        _references = [];
        _pendingTasks = [];
        _pendingAsyncCallbacks = [];
        _copiedElements = [];
        _delegateCombinations = [];
        _taskGroups = [];
        _forwardedTasks = [];
    }

    private QueryState(QueryState state)
    {
        _values = new Dictionary<object, QueryValueState>(state._values);
        _references = new Dictionary<object, ImmutableHashSet<object>>(state._references);
        _pendingTasks = new Dictionary<IOperation, TaskCompletion>(state._pendingTasks);
        _pendingAsyncCallbacks = new HashSet<IOperation>(state._pendingAsyncCallbacks);
        _copiedElements = new Dictionary<IOperation, ImmutableHashSet<IOperation>>(state._copiedElements);
        _delegateCombinations = new Dictionary<IOperation, DelegateCombination>(state._delegateCombinations);
        _taskGroups = new Dictionary<IOperation, ImmutableArray<ImmutableHashSet<IOperation>>>(state._taskGroups);
        _forwardedTasks = new HashSet<IOperation>(state._forwardedTasks);
        _scope = state._scope;
    }

    internal QueryState Copy() => new(this);
    internal void UseScope(ControlFlowGraph scope) => _scope = scope;
    internal QueryEvidence Get(object storage) => ReadValue(storage).Evidence;

    internal ImmutableHashSet<IOperation> GetOrigins(object storage) => ReadValue(storage).Origins;

    internal bool HasValue(object storage) => _values.ContainsKey(Key(storage));

    internal (object Storage, int Index) TupleStorage(object storage, int index) => (Key(storage), index);

    internal bool TryGetTupleElement(object storage, int index, out QueryEvidence evidence, out ImmutableHashSet<IOperation> origins)
    {
        var found = _values.TryGetValue(TupleStorage(storage, index), out var value);
        evidence = value.Evidence;
        origins = found ? value.Origins : [];
        return found;
    }

    internal void AssignReceiver(ControlFlowGraph scope, QueryEvidence evidence, ImmutableHashSet<IOperation> origins) =>
        Assign((scope, InstanceReferenceKind.ContainingTypeInstance), evidence, origins);

    internal void RecordYield(YieldedElements storage, QueryEvidence evidence, ImmutableHashSet<IOperation> origins)
    {
        var yielded = new QueryValueState(evidence, origins);
        _values[storage] = _values.TryGetValue(storage, out var prior) ? prior.Merge(yielded) : yielded;
    }

    internal QueryEvidence ReceiverEvidence() => ReadReceiver()?.Evidence ?? QueryEvidence.None;

    internal ImmutableHashSet<IOperation> ReceiverOrigins(IOperation instance) =>
        ReadReceiver()?.Origins ?? ImmutableHashSet.Create(instance);

    private QueryValueState? ReadReceiver()
    {
        for (var scope = _scope; scope is not null; scope = scope.Parent)
        {
            if (_values.TryGetValue((scope, InstanceReferenceKind.ContainingTypeInstance), out var receiver))
            {
                return receiver;
            }
        }

        return null;
    }

    internal QueryEvidence? GetEvaluation(IOperation operation) =>
        _values.TryGetValue(ValueTuple.Create(operation), out var evaluated) ? evaluated.Evidence : null;

    internal ImmutableHashSet<IOperation>? GetEvaluationOrigins(IOperation operation) =>
        _values.TryGetValue(ValueTuple.Create(operation), out var evaluated) ? evaluated.Origins : null;

    internal void StoreEvaluation(IOperation operation, QueryEvidence evidence, ImmutableHashSet<IOperation> origins) =>
        Assign(ValueTuple.Create(operation), evidence, origins);

    internal (QueryEvidence Evidence, ImmutableHashSet<IOperation> Origins)? GetSourceResult(IOperation operation) =>
        operation is IAwaitOperation or IInvocationOperation or IPropertyReferenceOperation or IEventReferenceOperation or IDynamicMemberReferenceOperation
            or IFieldReferenceOperation
            or ICollectionExpressionOperation { ConstructMethod.IsStatic: true }
            or IPatternOperation or IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.PatternInput }
            or IConversionOperation { OperatorMethod: not null }
            or IUnaryOperation { OperatorMethod: not null } or IBinaryOperation { OperatorMethod: not null }
            or ICompoundAssignmentOperation { OperatorMethod: not null } or IIncrementOrDecrementOperation { OperatorMethod: not null }
        && _values.TryGetValue(new SourceResult(operation), out var result) ? (result.Evidence, result.Origins) : null;

    internal void StoreSourceResult(IOperation operation, QueryEvidence evidence, ImmutableHashSet<IOperation> origins)
    {
        _values.Remove(ValueTuple.Create(operation));
        Assign(new SourceResult(operation), evidence, origins);
    }

    internal void ForgetSourceResult(IOperation operation)
    {
        _values.Remove(ValueTuple.Create(operation));
        _values.Remove(new SourceResult(operation));
    }

    internal void ForgetMemberValues(object instance)
    {
        foreach (var member in _values.Keys.OfType<ObjectMember>().Where(member => BelongsTo(member, instance)).ToArray())
        {
            _values.Remove(member);
        }

        static bool BelongsTo(ObjectMember member, object instance) => Equals(member.Instance, instance)
            || member.Instance is ObjectMember parent && BelongsTo(parent, instance);
    }

    internal void CopyMemberValues(IEnumerable<object> sources, object instance, QueryState? input = null, bool replaces = true)
    {
        input ??= this;
        var owners = sources.ToImmutableHashSet();
        var members = input._values.Keys.OfType<ObjectMember>()
            .Select(member => (Source: member, Target: CopyMemberSlot(member, owners, instance)))
            .Where(member => member.Target.HasValue)
            .GroupBy(member => member.Target.GetValueOrDefault(), member => member.Source);
        var values = members.Select(group =>
        {
            var evidence = group.Aggregate(QueryEvidence.Both, (known, member) => known & input.Get(member));
            var origins = group.SelectMany(member => input.GetOrigins(member)).ToImmutableHashSet();
            return (Target: group.Key, Evidence: group.Count() == owners.Count ? evidence : QueryEvidence.None, Origins: origins);
        }).ToArray();

        if (replaces)
        {
            ForgetMemberValues(instance);
        }

        foreach (var value in values)
        {
            Assign(value.Target, replaces ? value.Evidence : Get(value.Target) & value.Evidence,
                replaces ? value.Origins : GetOrigins(value.Target).Union(value.Origins));
        }
    }

    private static ObjectMember? CopyMemberSlot(ObjectMember member, ImmutableHashSet<object> owners, object destination)
    {
        if (member.Instance is { } owner && owners.Contains(owner))
        {
            return new ObjectMember(destination, member.Symbol);
        }

        return member.Instance is ObjectMember parent && CopyMemberSlot(parent, owners, destination) is { } copied
            ? new ObjectMember(copied, member.Symbol) : null;
    }

    internal void Assign(object target, QueryEvidence evidence, ImmutableHashSet<IOperation> origins)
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

    internal void StoreElement(IOperation element, QueryEvidence evidence, ImmutableHashSet<IOperation> collections)
    {
        BindStorageTargets(element, ImmutableHashSet.Create<object>(element));
        _values[element] = new QueryValueState(evidence, collections.Union(Read(element).Origins));
    }

    internal void StoreDictionaryReference(IInvocationOperation lookup, QueryEvidence evidence, ImmutableHashSet<IOperation> dictionaries,
        ImmutableHashSet<IOperation> values)
    {
        BindStorageTargets(lookup, ImmutableHashSet.Create<object>(lookup));
        _values[lookup] = new QueryValueState(evidence, values);
        _values[new DictionaryReference(lookup)] = new QueryValueState(QueryEvidence.None, dictionaries);
    }

    internal void AssignStorage(object target, QueryEvidence evidence, ImmutableHashSet<IOperation> origins)
    {
        var key = Key(target);
        var value = new QueryValueState(evidence, origins);
        if (_references.TryGetValue(key, out var locations))
        {
            foreach (var location in locations)
            {
                var before = Read(location);
                var assigned = locations.Count == 1 ? value : before.Merge(value);
                if (location is IInvocationOperation lookup && _values.TryGetValue(new DictionaryReference(lookup), out var reference))
                {
                    InvalidateContents(reference.Origins, QueryEvidence.Both);
                    foreach (var dictionary in reference.Origins)
                    {
                        var values = new DictionaryValues(dictionary);
                        Assign(values, QueryEvidence.None, GetOrigins(values).Union(assigned.Origins));
                    }
                }
                else if (location is IArrayElementReferenceOperation or IPropertyReferenceOperation or IImplicitIndexerReferenceOperation or IInvocationOperation)
                {
                    InvalidateContents(before.Origins, QueryEvidence.Both);
                    assigned = new QueryValueState(assigned.Evidence & QueryEvidence.Mapped, before.Origins);
                }

                _values[location] = assigned;
            }
        }
        else if (target is ISymbol)
        {
            _values[key] = value;
        }
    }

    private readonly struct DictionaryReference(IInvocationOperation lookup)
    {
        internal IInvocationOperation Lookup { get; } = lookup;
    }

    internal void ReplaceWith(QueryState? state)
    {
        _values.Clear();
        _references.Clear();
        _pendingTasks.Clear();
        _pendingAsyncCallbacks.Clear();
        _copiedElements.Clear();
        _delegateCombinations.Clear();
        _taskGroups.Clear();
        _forwardedTasks.Clear();
        if (state is not null)
        {
            foreach (var pair in state._values)
            {
                _values.Add(pair.Key, pair.Value);
            }

            foreach (var pair in state._references)
            {
                _references.Add(pair.Key, pair.Value);
            }

            foreach (var pair in state._pendingTasks)
            {
                _pendingTasks.Add(pair.Key, pair.Value);
            }

            _pendingAsyncCallbacks.UnionWith(state._pendingAsyncCallbacks);
            MergeCopiedElements(state);
            MergeDelegateCombinations(state);
            foreach (var pair in state._taskGroups)
            {
                _taskGroups.Add(pair.Key, pair.Value);
            }

            _forwardedTasks.UnionWith(state._forwardedTasks);
        }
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

    internal void ForgetStorage(object storage) => AssignStorage(storage, QueryEvidence.None, ImmutableHashSet<IOperation>.Empty);

    internal void RecordCompletion(IOperation task, QueryState started, QueryState? completed, QueryState? observed, QueryState? faulted)
    {
        var successful = ChangesTo(completed);
        var suppressing = ChangesTo(observed);
        var faulting = ChangesTo(faulted);
        if (successful.Count > 0 || suppressing.Count > 0 || faulting.Count > 0)
        {
            _pendingTasks[task] = new TaskCompletion(successful, suppressing, faulting);
        }

        ImmutableDictionary<object, CompletionChange> ChangesTo(QueryState? result) => result is null
            ? ImmutableDictionary<object, CompletionChange>.Empty
            : started._values.Where(pair => !pair.Value.SameAs(result.Read(pair.Key)))
                .ToImmutableDictionary(pair => pair.Key, pair => new CompletionChange(Read(pair.Key), result.Read(pair.Key)));
    }

    internal void CompleteTask(IOperation task, bool suppressThrowing, QueryState? exceptional)
    {
        if (!_pendingTasks.TryGetValue(task, out var completion))
        {
            return;
        }

        _pendingTasks.Remove(task);
        if (!suppressThrowing && exceptional is not null && completion.Faulting.Count > 0)
        {
            var faulted = Copy();
            faulted.ApplyCompletion(completion.Faulting);
            exceptional.Intersect(faulted);
        }

        ApplyCompletion(suppressThrowing ? completion.Suppressing : completion.Successful);
    }

    private void ApplyCompletion(ImmutableDictionary<object, CompletionChange> changes)
    {
        foreach (var pair in changes)
        {
            var current = Read(pair.Key);
            _values[pair.Key] = current.SameAs(pair.Value.Pending) ? pair.Value.Completed : current.Merge(pair.Value.Completed);
        }
    }

    internal void RecordTaskGroup(IOperation task, ImmutableArray<ImmutableHashSet<IOperation>> members) => _taskGroups[task] = members;

    internal void RecordAsyncCallbacks(IOperation task) => _pendingAsyncCallbacks.Add(task);

    internal bool TakeAsyncCallbacks(IOperation task) => _pendingAsyncCallbacks.Remove(task);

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
            InvalidateContents(sharedElements.Union(affected), QueryEvidence.Sorted, includeYieldedElements: true);
        }
    }

    private ImmutableHashSet<IOperation> ElementSources(IOperation collection) =>
        _copiedElements.TryGetValue(collection, out var sources) ? sources : ImmutableHashSet.Create(collection);

    private void MergeCopiedElements(QueryState other)
    {
        foreach (var pair in other._copiedElements)
        {
            _copiedElements[pair.Key] = ElementSources(pair.Key).Union(pair.Value);
        }
    }

    internal void RecordDelegateCombination(IOperation operation, ImmutableHashSet<IOperation> first, ImmutableHashSet<IOperation> second, bool removes) =>
        _delegateCombinations[operation] = new DelegateCombination(first, second, removes);

    internal DelegateCombination? GetDelegateCombination(IOperation operation) =>
        _delegateCombinations.TryGetValue(operation, out var combination) ? combination : null;

    private void MergeDelegateCombinations(QueryState other)
    {
        foreach (var pair in other._delegateCombinations)
        {
            _delegateCombinations[pair.Key] = _delegateCombinations.TryGetValue(pair.Key, out var existing) ? existing.Merge(pair.Value) : pair.Value;
        }
    }

    internal void RecordForwardedTask(IOperation call) => _forwardedTasks.Add(call);

    internal bool ForwardsTask(IOperation call) => _forwardedTasks.Contains(call);

    internal ImmutableArray<ImmutableHashSet<IOperation>> GetTaskGroup(IOperation task) =>
        _taskGroups.TryGetValue(task, out var members) ? members : [];

    internal ImmutableArray<ImmutableHashSet<IOperation>> TakeTaskGroup(IOperation task)
    {
        var members = GetTaskGroup(task);
        _taskGroups.Remove(task);
        return members;
    }

    internal void ApplyConcurrentCompletions(IEnumerable<QueryState> completions)
    {
        var changes = new Dictionary<object, QueryValueState>();
        foreach (var completion in completions)
        {
            foreach (var pair in _values)
            {
                var value = completion.Read(pair.Key);
                if (!value.SameAs(pair.Value))
                {
                    changes[pair.Key] = changes.TryGetValue(pair.Key, out var previous) ? previous.Merge(value) : value;
                }
            }

            foreach (var task in _pendingTasks.Keys.Where(task => !completion._pendingTasks.ContainsKey(task)).ToArray())
            {
                _pendingTasks.Remove(task);
            }

            _pendingAsyncCallbacks.IntersectWith(completion._pendingAsyncCallbacks);
            MergeCopiedElements(completion);
            MergeDelegateCombinations(completion);
            foreach (var group in _taskGroups.Keys.Where(group => !completion._taskGroups.ContainsKey(group)).ToArray())
            {
                _taskGroups.Remove(group);
            }
        }

        foreach (var change in changes)
        {
            _values[change.Key] = change.Value;
        }
    }

    internal void InvalidateContents(ImmutableHashSet<IOperation> origins, QueryEvidence invalidated, bool includeYieldedElements = false)
    {
        if (invalidated.HasFlag(QueryEvidence.Mapped))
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

    internal void Intersect(QueryState other)
    {
        foreach (var storage in _values.Keys.Union(other._values.Keys).ToArray())
        {
            _values[storage] = storage is IMethodReferenceOperation or KeyedCollectionKeys or YieldedElements
                or ValueTuple<IOperation> or ValueTuple<IOperation, int>
                or ObjectMember { Symbol.ContainingType.IsAnonymousType: true }
                ? MergeObservedValue(storage, other)
                : Read(storage).Merge(other.Read(storage));
        }

        foreach (var pair in other._references)
        {
            _references[pair.Key] = _references.TryGetValue(pair.Key, out var previous) ? previous.Union(pair.Value) : pair.Value;
        }

        foreach (var task in _pendingTasks.Keys.ToArray())
        {
            if (!other._pendingTasks.TryGetValue(task, out var changes) || !SameChanges(_pendingTasks[task], changes))
            {
                _pendingTasks.Remove(task);
            }
        }

        _pendingAsyncCallbacks.UnionWith(other._pendingAsyncCallbacks);
        MergeCopiedElements(other);
        MergeDelegateCombinations(other);
        foreach (var group in _taskGroups.Keys.ToArray())
        {
            if (!other._taskGroups.TryGetValue(group, out var members) || !SameTaskGroup(_taskGroups[group], members))
            {
                _taskGroups.Remove(group);
            }
        }

        _forwardedTasks.IntersectWith(other._forwardedTasks);
    }

    private QueryValueState MergeObservedValue(object storage, QueryState other)
    {
        if (!_values.TryGetValue(storage, out var observed))
        {
            return other.Read(storage);
        }

        return other._values.TryGetValue(storage, out var alternative) ? observed.Merge(alternative) : observed;
    }

    internal bool SameAs(QueryState other) => SameEntries(_values, other._values, static (left, right) => left.SameAs(right))
        && SameEntries(_references, other._references, static (left, right) => left.SetEquals(right))
        && SameEntries(_pendingTasks, other._pendingTasks, SameChanges)
        && _pendingAsyncCallbacks.SetEquals(other._pendingAsyncCallbacks)
        && SameEntries(_copiedElements, other._copiedElements, static (left, right) => left.SetEquals(right))
        && SameEntries(_delegateCombinations, other._delegateCombinations, static (left, right) => left.SameAs(right))
        && SameEntries(_taskGroups, other._taskGroups, SameTaskGroup)
        && _forwardedTasks.SetEquals(other._forwardedTasks);

    internal static bool SameEntries<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> first, IReadOnlyDictionary<TKey, TValue> second,
        Func<TValue, TValue, bool> equal) where TKey : notnull
    {
        if (first.Count != second.Count)
        {
            return false;
        }

        foreach (var pair in first)
        {
            if (!second.TryGetValue(pair.Key, out var other) || !equal(pair.Value, other))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameTaskGroup(ImmutableArray<ImmutableHashSet<IOperation>> first, ImmutableArray<ImmutableHashSet<IOperation>> second) =>
        first.Length == second.Length && first.Zip(second, (left, right) => left.SetEquals(right)).All(equal => equal);

    private static bool SameChanges(ImmutableDictionary<object, CompletionChange> first, ImmutableDictionary<object, CompletionChange> second) =>
        first == second || SameEntries(first, second,
            static (left, right) => left.Pending.SameAs(right.Pending) && left.Completed.SameAs(right.Completed));

    private static bool SameChanges(TaskCompletion first, TaskCompletion second) =>
        SameChanges(first.Successful, second.Successful) && SameChanges(first.Suppressing, second.Suppressing)
        && SameChanges(first.Faulting, second.Faulting);

    private object Key(object storage) => storage is CaptureId capture ? (_scope, capture) : storage;

    private QueryValueState Read(object storage) =>
        _values.TryGetValue(storage, out var value) ? value : QueryValueState.Unknown;

    private QueryValueState ReadValue(object storage)
    {
        var key = Key(storage);
        if (storage is CaptureId || !_references.TryGetValue(key, out var locations))
        {
            return Read(key);
        }

        QueryValueState? result = null;
        foreach (var location in locations)
        {
            var value = Read(location);
            result = result?.Merge(value) ?? value;
        }

        return result ?? QueryValueState.Unknown;
    }

    internal ImmutableHashSet<object> StorageTargets(object? storage)
    {
        if (storage is not null && _references.TryGetValue(Key(storage), out var references))
        {
            return references;
        }

        return storage is ISymbol ? ImmutableHashSet.Create(storage) : ImmutableHashSet<object>.Empty;
    }

    private readonly struct SourceResult(IOperation operation)
    {
        internal IOperation Operation { get; } = operation;
    }

    private readonly struct QueryValueState(QueryEvidence evidence, ImmutableHashSet<IOperation> origins)
    {
        internal static QueryValueState Unknown { get; } = new(QueryEvidence.None, ImmutableHashSet<IOperation>.Empty);
        internal QueryEvidence Evidence { get; } = evidence;
        internal ImmutableHashSet<IOperation> Origins { get; } = origins;

        internal QueryValueState Merge(QueryValueState other) => new(Evidence & other.Evidence, Origins.Union(other.Origins));

        internal bool SameAs(QueryValueState other) => Evidence == other.Evidence && Origins.SetEquals(other.Origins);
    }

    internal readonly struct DelegateCombination(ImmutableHashSet<IOperation> first, ImmutableHashSet<IOperation> second, bool removes)
    {
        internal ImmutableHashSet<IOperation> First { get; } = first;
        internal ImmutableHashSet<IOperation> Second { get; } = second;
        internal bool Removes { get; } = removes;

        internal DelegateCombination Merge(DelegateCombination other) => new(First.Union(other.First), Second.Union(other.Second), Removes);

        internal bool SameAs(DelegateCombination other) => Removes == other.Removes && First.SetEquals(other.First) && Second.SetEquals(other.Second);
    }

    private readonly struct TaskCompletion(ImmutableDictionary<object, CompletionChange> successful,
        ImmutableDictionary<object, CompletionChange> suppressing, ImmutableDictionary<object, CompletionChange> faulting)
    {
        internal ImmutableDictionary<object, CompletionChange> Successful { get; } = successful;
        internal ImmutableDictionary<object, CompletionChange> Suppressing { get; } = suppressing;
        internal ImmutableDictionary<object, CompletionChange> Faulting { get; } = faulting;
    }

    private readonly struct CompletionChange(QueryValueState pending, QueryValueState completed)
    {
        internal QueryValueState Pending { get; } = pending;
        internal QueryValueState Completed { get; } = completed;
    }
}
