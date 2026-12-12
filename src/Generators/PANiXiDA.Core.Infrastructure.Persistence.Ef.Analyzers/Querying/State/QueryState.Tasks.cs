using System.Collections.Immutable;

using Microsoft.CodeAnalysis;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

internal sealed partial class QueryState
{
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

    internal void RecordTaskGroup(IOperation task, ImmutableArray<ImmutableHashSet<IOperation>> members) =>
        _taskGroups[task] = members.Select((origins, index) => new KeyValuePair<int, ImmutableHashSet<IOperation>>(index, origins))
            .ToImmutableSortedDictionary();

    internal void AssignTaskElement(IOperation array, int index, ImmutableHashSet<IOperation> origins)
    {
        var members = _taskGroups.TryGetValue(array, out var current)
            ? current : ImmutableSortedDictionary<int, ImmutableHashSet<IOperation>>.Empty;
        InvalidateContents([array], QueryGuarantees.Both);
        _taskGroups[array] = members.SetItem(index, origins);
    }

    internal void RecordAsyncCallbacks(IOperation task) => _pendingAsyncCallbacks.Add(task);

    internal bool TakeAsyncCallbacks(IOperation task) => _pendingAsyncCallbacks.Remove(task);

    internal void RecordForwardedTask(IOperation call) => _forwardedTasks.Add(call);

    internal bool ForwardsTask(IOperation call) => _forwardedTasks.Contains(call);

    internal ImmutableArray<ImmutableHashSet<IOperation>> GetTaskGroup(IOperation task) =>
        _taskGroups.TryGetValue(task, out var members) ? [.. members.Values] : [];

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
