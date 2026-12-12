using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private const string CollectionSelectorParameter = "collectionSelector";

    internal bool IsDeferredCallbackApi(IMethodSymbol method) => IsLinq(method.ContainingType)
        && (IsLinqOrdering(method.Name) || (IsDeferredLinqSequence(method)
            && (UsesDefaultEquality(method.Name, method) || method.Parameters.Any(parameter => IsCallbackParameter(parameter) || IsEqualityComparer(parameter)))));

    internal bool ExecutesCallbacksLocally(InvocationTarget call, QueryState state)
    {
        if (!IsQueryable(call.Method.ContainingType))
        {
            return true;
        }

        var pending = new Queue<IOperation>(InputOrigins(call.Source, state));
        var visited = new HashSet<IOperation>();
        var materialized = false;
        while (pending.Count > 0)
        {
            var origin = pending.Dequeue();
            if (!visited.Add(origin))
            {
                continue;
            }

            if (IsMaterializedCollection(origin.Type) || (origin is IInvocationOperation repeat && IsRepeat(repeat.TargetMethod)))
            {
                materialized = true;
                continue;
            }

            if (origin is not IInvocationOperation invocation)
            {
                return false;
            }

            if (!EnqueueQueryableInputs(invocation, state, pending))
            {
                return false;
            }
        }

        return materialized;
    }

    private bool EnqueueQueryableInputs(IInvocationOperation invocation, QueryState state, Queue<IOperation> pending)
    {
        var sequence = ProducesTupleElements(invocation, state) || IsChunk(invocation.TargetMethod);
        var buffered = GetBufferedInput(invocation, state);
        if (!sequence && buffered.IsEmpty && !IsDeferredCallbackApi(invocation.TargetMethod))
        {
            return false;
        }

        foreach (var input in buffered)
        {
            pending.Enqueue(input);
        }

        if ((sequence || IsDeferredProjection(invocation.TargetMethod)) && new InvocationTarget(invocation).Source is { } projected)
        {
            foreach (var input in InputOrigins(projected, state))
            {
                pending.Enqueue(input);
            }
        }

        return true;
    }

    internal bool EnumeratesCallbackResult(InvocationTarget call, IArgumentOperation argument) =>
        IsFlatteningProjection(call.Method) && call.Parameter(argument)!.Name is SelectorParameter or CollectionSelectorParameter;
}
