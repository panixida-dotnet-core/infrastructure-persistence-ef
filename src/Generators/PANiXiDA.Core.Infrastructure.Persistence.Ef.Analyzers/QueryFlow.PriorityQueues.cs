using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

internal sealed partial class QueryFlow
{
    private readonly struct PriorityQueueSize(IOperation queue, int count)
    {
        internal IOperation Queue { get; } = queue;
        internal int Count { get; } = count;
    }

    private const int MaximumTrackedPriorityQueueSize = 3;

    private void ApplyPriorityQueueCreation(IObjectCreationOperation creation, QueryState state, QueryState? exceptional)
    {
        SetPriorityQueueSize(creation, 0, state);
        if (creation.Arguments.FirstOrDefault(argument => argument.Parameter!.Name == "comparer") is { } comparer)
        {
            Assign(state, new CollectionComparer(creation, equality: false), comparer);
        }

        var items = creation.Arguments.FirstOrDefault(argument => argument.Parameter!.Name == "items");
        if (items is null)
        {
            return;
        }

        ApplyDeferredEffects(items, state, exceptional);
        var size = evaluator.KnownElementCount(items);
        var priorities = ReadPriorityQueueItems(items, state);
        SetPriorityQueueSize(creation, size, state);
        if (size is not (0 or 1))
        {
            ApplyPriorityQueueComparisons(creation, creation, priorities, priorities, size == 2 ? 1 : null, state, exceptional);
        }

        RecordPriorityQueuePriorities(creation, priorities, state);
    }

    private void ApplyPriorityQueueCall(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        var method = call.Method;
        if (!evaluator.IsPriorityQueue(method.ContainingType))
        {
            return;
        }

        if (method.Name == "EnqueueRange")
        {
            ApplyPriorityQueueRange(call, state, exceptional);
            return;
        }

        var owners = evaluator.InputOrigins(call.Receiver, state);
        var priority = call.Argument("priority");
        var hasInput = priority is not null && call.Parameter(priority)!.RefKind == RefKind.None;
        var incoming = hasInput ? CallbackValue(priority, state) : (QueryValue.CallbackArgument?)null;
        foreach (var owner in owners)
        {
            ApplyPriorityQueueOperation(call, owner, incoming, state, exceptional);
        }
    }

    private void ApplyPriorityQueueOperation(QueryValue.InvocationTarget call, IOperation owner, QueryValue.CallbackArgument? incoming,
        QueryState state, QueryState? exceptional)
    {
        var method = call.Method.Name;
        var size = GetPriorityQueueSize(owner, state);
        var (nextSize, comparisons) = PriorityQueueOperation(method, size);
        var stored = PriorityQueuePriorities(owner, state);
        SetPriorityQueueSize(owner, nextSize, state);
        if (comparisons != 0)
        {
            ApplyPriorityQueueComparisons(call.Operation, owner, incoming ?? stored, stored, comparisons, state, exceptional);
            if (size is not (1 or 2) && method is "EnqueueDequeue" or "DequeueEnqueue")
            {
                ApplyPriorityQueueComparisons(call.Operation, owner, stored, stored, count: null, state, exceptional);
            }
        }

        if (incoming is { } value && (method == "Enqueue" || size != 0))
        {
            RecordPriorityQueuePriorities(owner, value, state);
        }
    }

    private static (int? NextSize, int? Comparisons) PriorityQueueOperation(string method, int? size)
    {
        if (method == "Enqueue")
        {
            return (size + 1, size is > 0 ? 1 : size);
        }

        if (method is "EnqueueDequeue" or "DequeueEnqueue")
        {
            return (size, size is <= 1 ? size : null);
        }

        if (method is "Dequeue" or "TryDequeue")
        {
            return PriorityQueueDequeue(size);
        }

        if (method == "Clear")
        {
            return (0, 0);
        }

        return method == "Remove" ? PriorityQueueRemove(size) : (size, 0);
    }

    private static (int? NextSize, int? Comparisons) PriorityQueueDequeue(int? size)
    {
        if (size is not { } count)
        {
            return (null, null);
        }

        return (Math.Max(0, count - 1), count == 3 ? 1 : 0);
    }

    private static (int? NextSize, int? Comparisons) PriorityQueueRemove(int? size) =>
        (size == 0 ? 0 : null, size is < 2 ? 0 : null);

    private void ApplyPriorityQueueRange(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        var items = call.Argument("items") ?? call.Argument("elements")!;
        var size = evaluator.KnownElementCount(items);
        if (size == 0)
        {
            return;
        }

        ApplyDeferredEffects(items, state, exceptional);
        var priority = call.Argument("priority");
        var incoming = priority is null ? ReadPriorityQueueItems(items, state) : CallbackValue(priority, state);
        foreach (var owner in evaluator.InputOrigins(call.Receiver, state))
        {
            var currentSize = GetPriorityQueueSize(owner, state);
            var nextSize = currentSize + size;
            if (nextSize is not (0 or 1) && (priority is null || currentSize != 0))
            {
                var stored = PriorityQueueRangePriorities(owner, currentSize, size, incoming, state);
                ApplyPriorityQueueComparisons(call.Operation, owner, incoming, stored, nextSize == 2 ? 1 : null, state, exceptional);
            }

            RecordPriorityQueuePriorities(owner, incoming, state);
            SetPriorityQueueSize(owner, nextSize, state);
        }
    }

    private static QueryValue.CallbackArgument PriorityQueueRangePriorities(IOperation owner, int? currentSize, int? added,
        QueryValue.CallbackArgument incoming, QueryState state)
    {
        if (currentSize == 0)
        {
            return incoming;
        }

        var stored = PriorityQueuePriorities(owner, state);
        return added == 1 ? stored
            : new QueryValue.CallbackArgument(stored.Evidence & incoming.Evidence, stored.Origins.Union(incoming.Origins));
    }

    private QueryValue.CallbackArgument ReadPriorityQueueItems(IOperation items, QueryState state) =>
        TryTupleElement(items, 1, state, out var evidence, out var origins)
            ? new QueryValue.CallbackArgument(evidence, origins) : new QueryValue.CallbackArgument(QueryGuarantees.None, []);

    private static QueryValue.CallbackArgument PriorityQueuePriorities(IOperation owner, QueryState state)
    {
        var key = new KeyedCollectionKeys(owner);
        return new QueryValue.CallbackArgument(state.Get(key), state.GetOrigins(key));
    }

    private static void RecordPriorityQueuePriorities(IOperation owner, QueryValue.CallbackArgument priorities, QueryState state)
    {
        var key = new KeyedCollectionKeys(owner);
        state.Assign(key, priorities.Evidence & state.Get(key), state.GetOrigins(key).Union(priorities.Origins));
    }

    private void ApplyPriorityQueueComparisons(IOperation call, IOperation owner, QueryValue.CallbackArgument left, QueryValue.CallbackArgument right,
        int? count, QueryState state, QueryState? exceptional)
    {
        var callback = new Callback([left, right], enumeratesResult: false, returnsResult: false);
        var targets = evaluator.StoredPriorityQueueComparers(owner, state)
            .Select(target => (Target: (IOperation?)target.Operation, Callback: callback.ForComparer(target.Method)))
            .Concat(DefaultComparerTargets(owner, evaluator.DefaultPriorityQueueComparers(owner, state), left, right, state));
        ApplyCallbackTargets(call, state, targets, count, exceptional);
    }

    private static int? GetPriorityQueueSize(IOperation owner, QueryState state)
    {
        for (var count = 0; count <= MaximumTrackedPriorityQueueSize; count++)
        {
            if (state.Get(new PriorityQueueSize(owner, count)) == QueryGuarantees.Both)
            {
                return count;
            }
        }

        return null;
    }

    private static void SetPriorityQueueSize(IOperation owner, int? size, QueryState state)
    {
        for (var count = 0; count <= MaximumTrackedPriorityQueueSize; count++)
        {
            state.Assign(new PriorityQueueSize(owner, count), size == count ? QueryGuarantees.Both : QueryGuarantees.None, []);
        }

        if (size == 0)
        {
            state.Assign(new KeyedCollectionKeys(owner), QueryGuarantees.Both, []);
        }
    }
}
