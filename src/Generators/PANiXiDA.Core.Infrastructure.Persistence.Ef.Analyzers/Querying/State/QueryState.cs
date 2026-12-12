using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

internal sealed partial class QueryState
{
    private readonly Dictionary<object, QueryValueState> _values;
    private readonly Dictionary<object, ImmutableHashSet<object>> _references;
    private readonly Dictionary<IOperation, TaskCompletion> _pendingTasks;
    private readonly HashSet<IOperation> _pendingAsyncCallbacks;
    private readonly Dictionary<IOperation, ImmutableHashSet<IOperation>> _copiedElements;
    private readonly Dictionary<IOperation, DelegateCombination> _delegateCombinations;
    private readonly Dictionary<IOperation, ImmutableSortedDictionary<int, ImmutableHashSet<IOperation>>> _taskGroups;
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
        _pendingAsyncCallbacks = [.. state._pendingAsyncCallbacks];
        _copiedElements = new Dictionary<IOperation, ImmutableHashSet<IOperation>>(state._copiedElements);
        _delegateCombinations = new Dictionary<IOperation, DelegateCombination>(state._delegateCombinations);
        _taskGroups = new Dictionary<IOperation, ImmutableSortedDictionary<int, ImmutableHashSet<IOperation>>>(state._taskGroups);
        _forwardedTasks = [.. state._forwardedTasks];
        _cancellationRegistrations = state._cancellationRegistrations;
        _scope = state._scope;
    }

    internal QueryState Copy() => new(this);
    internal void UseScope(ControlFlowGraph scope) => _scope = scope;
    internal QueryGuarantees Get(object storage) => ReadValue(storage).Evidence;

    internal ImmutableHashSet<IOperation> GetOrigins(object storage) => ReadValue(storage).Origins;

    internal bool HasValue(object storage) => _values.ContainsKey(Key(storage));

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
        _cancellationRegistrations = state?._cancellationRegistrations ?? EmptyCancellationRegistrations;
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
        MergeCancellationRegistrations(other);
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
        && _forwardedTasks.SetEquals(other._forwardedTasks)
        && SameEntries(_cancellationRegistrations, other._cancellationRegistrations, SameCancellationRegistrations);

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

    private static bool SameTaskGroup(ImmutableSortedDictionary<int, ImmutableHashSet<IOperation>> first,
        ImmutableSortedDictionary<int, ImmutableHashSet<IOperation>> second) =>
        SameEntries(first, second, static (left, right) => left.SetEquals(right));

    private static bool SameChanges(ImmutableDictionary<object, CompletionChange> first, ImmutableDictionary<object, CompletionChange> second) =>
        first == second || SameEntries(first, second,
            static (left, right) => left.Pending.SameAs(right.Pending) && left.Completed.SameAs(right.Completed));

    private static bool SameChanges(TaskCompletion first, TaskCompletion second) =>
        SameChanges(first.Successful, second.Successful) && SameChanges(first.Suppressing, second.Suppressing)
        && SameChanges(first.Faulting, second.Faulting);

    private object Key(object storage) => storage is CaptureId capture ? (_scope, capture) : storage;

    private readonly struct QueryValueState(QueryGuarantees evidence, ImmutableHashSet<IOperation> origins)
    {
        internal static QueryValueState Unknown { get; } = new(QueryGuarantees.None, []);
        internal QueryGuarantees Evidence { get; } = evidence;
        internal ImmutableHashSet<IOperation> Origins { get; } = origins;

        internal QueryValueState Merge(QueryValueState other) => new(Evidence & other.Evidence, Origins.Union(other.Origins));

        internal bool SameAs(QueryValueState other) => Evidence == other.Evidence && Origins.SetEquals(other.Origins);
    }
}
