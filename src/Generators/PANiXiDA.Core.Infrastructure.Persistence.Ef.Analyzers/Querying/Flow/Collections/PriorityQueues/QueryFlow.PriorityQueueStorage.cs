using System.Collections.Immutable;

using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private const string ElementsParameter = "elements";
    private const string RemovedElementParameter = "removedElement";

    private static PriorityQueueRead? CapturePriorityQueueRead(QueryValue.InvocationTarget call, ImmutableHashSet<IOperation> owners,
        QueryValue.CallbackArgument? incoming, QueryState state)
    {
        var method = call.Method.Name;
        var output = method switch
        {
            QueryMemberNames.TryPeek or QueryMemberNames.TryDequeue => call.Argument(QueryParameterNames.Element),
            nameof(List<>.Remove) => call.Argument(RemovedElementParameter),
            _ => null
        };
        if (output is null && method is not (nameof(Queue<>.Peek) or nameof(Queue<>.Dequeue) or DequeueEnqueueMethod or EnqueueDequeueMethod))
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
        WriteFrameworkOutput(call.Argument(QueryParameterNames.Priority)!.Value, result.Priority.Evidence, result.Priority.Origins, state);
    }

    private void ApplyPriorityQueueRange(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        var items = call.Argument(QueryParameterNames.Items) ?? call.Argument(ElementsParameter)!;
        var size = evaluator.KnownElementCount(items);
        if (size == 0)
        {
            return;
        }

        ApplyDeferredEffects(items, state, exceptional);
        var priority = call.Argument(QueryParameterNames.Priority);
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
