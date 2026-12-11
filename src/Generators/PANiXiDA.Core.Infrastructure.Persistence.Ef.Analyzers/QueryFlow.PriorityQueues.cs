using System.Collections.Immutable;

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

    private readonly struct PriorityQueueElements(IOperation queue)
    {
        internal IOperation Queue { get; } = queue;
    }

    private readonly struct PriorityQueueRead(QueryValue.CallbackArgument element, QueryValue.CallbackArgument priority, IArgumentOperation? output)
    {
        internal QueryValue.CallbackArgument Element { get; } = element;
        internal QueryValue.CallbackArgument Priority { get; } = priority;
        internal IArgumentOperation? Output { get; } = output;
    }

    private const int MaximumTrackedPriorityQueueSize = 3;
    private const string EnqueueDequeueMethod = "EnqueueDequeue";
    private const string DequeueEnqueueMethod = "DequeueEnqueue";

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
        var priorities = ReadPriorityQueueItems(items, index: 1, state);
        SetPriorityQueueSize(creation, size, state);
        if (size is not (0 or 1))
        {
            ApplyPriorityQueueComparisons(creation, creation, priorities, priorities, size == 2 ? 1 : null, state, exceptional);
        }

        RecordPriorityQueueEntry(creation, ReadPriorityQueueItems(items, index: 0, state), priorities, state);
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
        var incoming = hasInput ? (CallbackValue(call.Argument("element"), state), CallbackValue(priority, state))
            : ((QueryValue.CallbackArgument Element, QueryValue.CallbackArgument Priority)?)null;
        var read = CapturePriorityQueueRead(call, owners, incoming?.Element, state);
        foreach (var owner in owners)
        {
            ApplyPriorityQueueOperation(call, owner, incoming, state, exceptional);
        }

        if (read is { } result)
        {
            StorePriorityQueueRead(call, result, state);
        }
    }

    private static PriorityQueueRead? CapturePriorityQueueRead(QueryValue.InvocationTarget call, ImmutableHashSet<IOperation> owners,
        QueryValue.CallbackArgument? incoming, QueryState state)
    {
        var method = call.Method.Name;
        var output = method switch
        {
            "TryPeek" or "TryDequeue" => call.Argument("element"),
            "Remove" => call.Argument("removedElement"),
            _ => null
        };
        if (output is null && method is not ("Peek" or "Dequeue" or DequeueEnqueueMethod or EnqueueDequeueMethod))
        {
            return null;
        }

        var nonempty = owners.Where(owner => GetPriorityQueueSize(owner, state) != 0).ToArray();
        var elements = ReadPriorityQueueValues(nonempty.Select(owner => (object)new PriorityQueueElements(owner)), state);
        if (method == EnqueueDequeueMethod)
        {
            var offered = incoming!.Value;
            elements = nonempty.Length == 0 && !owners.IsEmpty ? offered
                : new QueryValue.CallbackArgument(elements.Evidence & offered.Evidence, elements.Origins.Union(offered.Origins));
        }

        var priorities = output is null ? default : ReadPriorityQueueValues(nonempty.Select(owner => (object)new KeyedCollectionKeys(owner)), state);
        return new PriorityQueueRead(elements, priorities, output);
    }

    private static QueryValue.CallbackArgument ReadPriorityQueueValues(IEnumerable<object> slots, QueryState state)
    {
        var evidence = QueryGuarantees.Both;
        var origins = ImmutableHashSet.CreateBuilder<IOperation>();
        foreach (var slot in slots)
        {
            evidence &= state.Get(slot);
            origins.UnionWith(state.GetOrigins(slot));
        }

        return new QueryValue.CallbackArgument(origins.Count == 0 ? QueryGuarantees.None : evidence, origins.ToImmutable());
    }

    private void StorePriorityQueueRead(QueryValue.InvocationTarget call, PriorityQueueRead result, QueryState state)
    {
        var element = result.Element;
        if (result.Output is not { } output)
        {
            state.Assign(call.Operation, element.Evidence, element.Origins);
            state.StoreSourceResult(call.Operation, element.Evidence, element.Origins);
            return;
        }

        WriteFrameworkOutput(output.Value, element.Evidence, element.Origins, state);
        WriteFrameworkOutput(call.Argument("priority")!.Value, result.Priority.Evidence, result.Priority.Origins, state);
    }

    private void ApplyPriorityQueueOperation(QueryValue.InvocationTarget call, IOperation owner,
        (QueryValue.CallbackArgument Element, QueryValue.CallbackArgument Priority)? incoming,
        QueryState state, QueryState? exceptional)
    {
        var method = call.Method.Name;
        var size = GetPriorityQueueSize(owner, state);
        if (method == "Remove" && size != 0)
        {
            ApplyPriorityQueueRemovalEquality(call, owner, size, state, exceptional);
        }

        var (nextSize, comparisons) = PriorityQueueOperation(method, size);
        var stored = PriorityQueuePriorities(owner, state);
        SetPriorityQueueSize(owner, nextSize, state);
        if (comparisons != 0)
        {
            ApplyPriorityQueueComparisons(call.Operation, owner, incoming?.Priority ?? stored, stored, comparisons, state, exceptional);
            if (size is not (1 or 2) && method is EnqueueDequeueMethod or DequeueEnqueueMethod)
            {
                ApplyPriorityQueueComparisons(call.Operation, owner, stored, stored, count: null, state, exceptional);
            }
        }

        if (incoming is { } value && (method == "Enqueue" || size != 0))
        {
            if (method == DequeueEnqueueMethod && size == 1)
            {
                state.Assign(new PriorityQueueElements(owner), value.Element.Evidence, value.Element.Origins);
                state.Assign(new KeyedCollectionKeys(owner), value.Priority.Evidence, value.Priority.Origins);
                return;
            }

            RecordPriorityQueueEntry(owner, value.Element, value.Priority, state);
        }
    }

    private void ApplyPriorityQueueRemovalEquality(QueryValue.InvocationTarget call, IOperation owner, int? size,
        QueryState state, QueryState? exceptional)
    {
        var searched = call.Argument("element")!;
        var left = CallbackValue(searched, state);
        var slot = new PriorityQueueElements(owner);
        var right = new QueryValue.CallbackArgument(state.Get(slot), state.GetOrigins(slot));
        var comparer = call.Argument("equalityComparer");
        var callback = new Callback([left, right], enumeratesResult: false, returnsResult: false);
        var targets = evaluator.ComparerCallbacks(evaluator.InputOrigins(comparer, state), state, equality: true, comparesOnly: true,
                comparerContract: call.Method.Parameters[3].Type)
            .Select(target => (Target: (IOperation?)target.Operation, Callback: callback.ForComparer(target.Method)));
        if (!HasNullValue(searched, state) && !AllOriginsNull(right.Origins))
        {
            targets = targets.Concat(DefaultComparerTargets(owner, evaluator.DefaultPriorityQueueElementComparers(call, comparer, state),
                left, right, state));
        }

        ApplyCallbackTargets(call.Operation, state, targets, size == 1 ? 1 : null, exceptional, maySkip: size is null);
    }

    private static (int? NextSize, int? Comparisons) PriorityQueueOperation(string method, int? size)
    {
        if (method == "Enqueue")
        {
            return (size + 1, size is > 0 ? 1 : size);
        }

        if (method is EnqueueDequeueMethod or DequeueEnqueueMethod)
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
        var incoming = priority is null ? ReadPriorityQueueItems(items, index: 1, state) : CallbackValue(priority, state);
        var elements = priority is null ? ReadPriorityQueueItems(items, index: 0, state) : CollectionElementArgument(items, state);
        foreach (var owner in evaluator.InputOrigins(call.Receiver, state))
        {
            var currentSize = GetPriorityQueueSize(owner, state);
            var nextSize = currentSize + size;
            if (nextSize is not (0 or 1) && (priority is null || currentSize != 0))
            {
                var stored = PriorityQueueRangePriorities(owner, currentSize, size, incoming, state);
                ApplyPriorityQueueComparisons(call.Operation, owner, incoming, stored, nextSize == 2 ? 1 : null, state, exceptional);
            }

            RecordPriorityQueueEntry(owner, elements, incoming, state);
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

    private QueryValue.CallbackArgument ReadPriorityQueueItems(IOperation items, int index, QueryState state) =>
        TryTupleElement(items, index, state, out var evidence, out var origins)
            ? new QueryValue.CallbackArgument(evidence, origins) : new QueryValue.CallbackArgument(QueryGuarantees.None, []);

    private static QueryValue.CallbackArgument PriorityQueuePriorities(IOperation owner, QueryState state)
    {
        var key = new KeyedCollectionKeys(owner);
        return new QueryValue.CallbackArgument(state.Get(key), state.GetOrigins(key));
    }

    private static void RecordPriorityQueueEntry(IOperation owner, QueryValue.CallbackArgument element,
        QueryValue.CallbackArgument priority, QueryState state)
    {
        RecordPriorityQueueValue(new PriorityQueueElements(owner), element, state);
        RecordPriorityQueueValue(new KeyedCollectionKeys(owner), priority, state);
    }

    private static void RecordPriorityQueueValue(object slot, QueryValue.CallbackArgument value, QueryState state) =>
        state.Assign(slot, value.Evidence & state.Get(slot), state.GetOrigins(slot).Union(value.Origins));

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
            state.Assign(new PriorityQueueElements(owner), QueryGuarantees.Both, []);
            state.Assign(new KeyedCollectionKeys(owner), QueryGuarantees.Both, []);
        }
    }
}
