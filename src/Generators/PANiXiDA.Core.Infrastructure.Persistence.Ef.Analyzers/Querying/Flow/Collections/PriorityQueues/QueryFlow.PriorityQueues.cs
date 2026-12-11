using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private const string EnqueueRangeMember = "EnqueueRange";
    private const string EqualityComparerParameter = "equalityComparer";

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
        if (creation.Arguments.FirstOrDefault(argument => argument.Parameter!.Name == QueryParameterNames.Comparer) is { } comparer)
        {
            Assign(state, new CollectionComparer(creation, equality: false), comparer);
        }

        var items = creation.Arguments.FirstOrDefault(argument => argument.Parameter!.Name == QueryParameterNames.Items);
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

        if (method.Name == EnqueueRangeMember)
        {
            ApplyPriorityQueueRange(call, state, exceptional);
            return;
        }

        var owners = evaluator.InputOrigins(call.Receiver, state);
        var priority = call.Argument(QueryParameterNames.Priority);
        var hasInput = priority is not null && call.Parameter(priority)!.RefKind == RefKind.None;
        var incoming = hasInput ? (CallbackValue(call.Argument(QueryParameterNames.Element), state), CallbackValue(priority, state))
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

    private void ApplyPriorityQueueOperation(QueryValue.InvocationTarget call, IOperation owner,
        (QueryValue.CallbackArgument Element, QueryValue.CallbackArgument Priority)? incoming,
        QueryState state, QueryState? exceptional)
    {
        var method = call.Method.Name;
        var size = GetPriorityQueueSize(owner, state);
        if (method == nameof(List<>.Remove) && size != 0)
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

        if (incoming is { } value && (method == nameof(Queue<>.Enqueue) || size != 0))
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
        var searched = call.Argument(QueryParameterNames.Element)!;
        var left = CallbackValue(searched, state);
        var slot = new PriorityQueueElements(owner);
        var right = new QueryValue.CallbackArgument(state.Get(slot), state.GetOrigins(slot));
        var comparer = call.Argument(EqualityComparerParameter);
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
        if (method == nameof(Queue<>.Enqueue))
        {
            return (size + 1, size is > 0 ? 1 : size);
        }

        if (method is EnqueueDequeueMethod or DequeueEnqueueMethod)
        {
            return (size, size is <= 1 ? size : null);
        }

        if (method is nameof(Queue<>.Dequeue) or QueryMemberNames.TryDequeue)
        {
            return PriorityQueueDequeue(size);
        }

        if (method == nameof(Array.Clear))
        {
            return (0, 0);
        }

        return method == nameof(List<>.Remove) ? PriorityQueueRemove(size) : (size, 0);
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
}
