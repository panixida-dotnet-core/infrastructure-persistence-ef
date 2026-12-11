using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private QueryState? CompleteCleanup(IEnumerable<ControlFlowRegion> regions, QueryState state, QueryState? observed, bool captureExceptions = false,
        Action<ControlFlowRegion, QueryState>? onException = null)
    {
        foreach (var cleanup in regions)
        {
            var exits = AnalyzeRegion(cleanup, state, observed, new RegionOptions(captureExceptions: captureExceptions || onException is not null));
            if (exits.EscapedException is { } escaped)
            {
                onException?.Invoke(cleanup, escaped);
            }
            var completed = captureExceptions ? Merge(new[] { exits.Completed, exits.EscapedException }.OfType<QueryState>()) : exits.Completed;
            if (completed is null)
            {
                return null;
            }

            state = completed;
        }

        return state;
    }

    private static IEnumerable<(ControlFlowRegion Region, ControlFlowRegion[] Cleanup)> GetHandlers(ControlFlowRegion start,
        ControlFlowRegion limit, List<ControlFlowRegion> finalizers)
    {
        for (var current = start; current != limit && current.EnclosingRegion is { } parent; current = parent)
        {
            if (current.Kind == ControlFlowRegionKind.Try && parent.Kind == ControlFlowRegionKind.TryAndFinally)
            {
                finalizers.Add(parent.NestedRegions[1]);
            }
            else if (current.Kind == ControlFlowRegionKind.Try && parent.Kind == ControlFlowRegionKind.TryAndCatch)
            {
                foreach (var handler in parent.NestedRegions.Skip(1))
                {
                    yield return (handler, finalizers.ToArray());
                }
            }
        }
    }

    private void ApplyDisposal(IInvocationOperation call, IOperation receiver, QueryState state, QueryState? exceptional)
    {
        receiver = PersistenceOperations.UnwrapBuiltInConversions(receiver)!;
        state.Forget(call);
        ReleaseCancellationRegistration(receiver, state);
        if (AnalyzeVirtualCall(call, receiver, state, exceptional) is { } result)
        {
            state.ReplaceWith(result);
        }
        else
        {
            InvalidateExposedValue(receiver, state);
        }
    }
}
