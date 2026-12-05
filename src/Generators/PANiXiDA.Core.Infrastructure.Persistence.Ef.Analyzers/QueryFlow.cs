using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

internal sealed class QueryFlow(ControlFlowGraph graph, QueryValue evaluator, CancellationToken cancellationToken)
{
    internal static QueryEvidence Analyze(ControlFlowGraph graph, QueryValue evaluator, CancellationToken cancellationToken)
    {
        return new QueryFlow(graph, evaluator, cancellationToken).AnalyzeRegion(graph.Root, new QueryState()).Returns
            ?? QueryEvidence.None;
    }

    private (QueryEvidence? Returns, QueryState? Completed) AnalyzeRegion(ControlFlowRegion region, QueryState entry)
    {
        var outputs = new Dictionary<int, QueryState>();
        var edges = new Dictionary<ControlFlowBranch, QueryState>();
        var yields = new Dictionary<int, QueryEvidence>();
        var exceptionalInputs = new Dictionary<int, Dictionary<int, QueryState>>();
        var blocks = graph.Blocks.Skip(region.FirstBlockOrdinal).Take(region.LastBlockOrdinal - region.FirstBlockOrdinal + 1)
            .Where(block => block.IsReachable && ExecutingRegion(block) == region);
        var pending = new Queue<BasicBlock>(blocks);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var block = pending.Dequeue();
            var exceptionalStates = exceptionalInputs.TryGetValue(block.Ordinal, out var handlerInputs) ? handlerInputs.Values : null;
            var input = GetInput(block, edges, region, entry, exceptionalStates);
            if (input is null)
            {
                continue;
            }

            var handlers = GetHandlers(block, region).ToArray();
            var exceptional = handlers.Length > 0 ? input.Copy() : null;
            if (Process(block, input, exceptional) is { } proof)
            {
                yields[block.Ordinal] = proof;
            }

            foreach (var handler in handlers)
            {
                var state = CompleteCleanup(handler.Cleanup, exceptional!) ?? new QueryState();
                if (!exceptionalInputs.TryGetValue(handler.Ordinal, out var inputs))
                {
                    inputs = new Dictionary<int, QueryState>();
                    exceptionalInputs.Add(handler.Ordinal, inputs);
                }

                if (!inputs.TryGetValue(block.Ordinal, out var previousException) || !previousException.SameAs(state))
                {
                    inputs[block.Ordinal] = state;
                    pending.Enqueue(graph.Blocks[handler.Ordinal]);
                }
            }

            if (outputs.TryGetValue(block.Ordinal, out var previous) && previous.SameAs(input))
            {
                continue;
            }

            outputs[block.Ordinal] = input;
            Propagate(block.FallThroughSuccessor, input);
            Propagate(block.ConditionalSuccessor, input);
        }

        var returned = edges.Where(pair => IsValueReturn(pair.Key)).Select(pair => pair.Value.Get(pair.Key));
        var results = returned.Concat(yields.Values).ToArray();
        QueryEvidence? result = results.Length > 0
            ? results.Aggregate(QueryEvidence.Both, (left, right) => left & right) : null;
        var completed = Merge(edges.Where(pair => pair.Key.Semantics == ControlFlowBranchSemantics.StructuredExceptionHandling)
            .Select(pair => pair.Value));
        return (result, completed);

        void Propagate(ControlFlowBranch? branch, QueryState output)
        {
            if (branch is null)
            {
                return;
            }

            if (IsValueReturn(branch))
            {
                var value = branch.Source.BranchValue!;
                output = output.Copy();
                output.Assign(branch, value, evaluator.Evaluate(value, output));
            }

            if (CompleteCleanup(branch.FinallyRegions, output) is not { } completedOutput)
            {
                return;
            }

            edges[branch] = completedOutput;
            if (branch.Destination is { IsReachable: true } next && ExecutingRegion(next) == region)
            {
                pending.Enqueue(next);
            }
        }
    }

    private QueryState? CompleteCleanup(IEnumerable<ControlFlowRegion> regions, QueryState state)
    {
        foreach (var cleanup in regions)
        {
            if (AnalyzeRegion(cleanup, state).Completed is not { } completed)
            {
                return null;
            }

            state = completed;
        }

        return state;
    }

    private static IEnumerable<(int Ordinal, ControlFlowRegion[] Cleanup)> GetHandlers(BasicBlock block, ControlFlowRegion limit)
    {
        var finalizers = new List<ControlFlowRegion>();
        for (var current = block.EnclosingRegion; current != limit && current.EnclosingRegion is { } parent; current = parent)
        {
            if (current.Kind != ControlFlowRegionKind.Try)
            {
                continue;
            }

            if (parent.Kind == ControlFlowRegionKind.TryAndFinally)
            {
                finalizers.Add(parent.NestedRegions[1]);
            }
            else if (parent.Kind == ControlFlowRegionKind.TryAndCatch)
            {
                foreach (var handler in parent.NestedRegions.Skip(1))
                {
                    yield return (handler.FirstBlockOrdinal, finalizers.ToArray());
                }
            }
        }
    }

    private static bool IsValueReturn(ControlFlowBranch branch) =>
        branch.Semantics == ControlFlowBranchSemantics.Return && branch.Source.BranchValue is not null;

    private static ControlFlowRegion ExecutingRegion(BasicBlock block)
    {
        var region = block.EnclosingRegion;
        while (region.Kind != ControlFlowRegionKind.Finally && region.EnclosingRegion is { } parent)
        {
            region = parent;
        }

        return region;
    }

    private static QueryState? GetInput(BasicBlock block, Dictionary<ControlFlowBranch, QueryState> edges,
        ControlFlowRegion region, QueryState entry, IEnumerable<QueryState>? exceptional)
    {
        if (block.Ordinal == region.FirstBlockOrdinal)
        {
            return entry.Copy();
        }

        var ordinary = block.Predecessors.Where(edges.ContainsKey).Select(branch => edges[branch]);
        return Merge(ordinary.Concat(exceptional ?? []));
    }

    private static QueryState? Merge(IEnumerable<QueryState> states)
    {
        QueryState? input = null;
        foreach (var state in states)
        {
            if (input is null)
            {
                input = state.Copy();
            }
            else
            {
                input.Intersect(state);
            }
        }

        return input;
    }

    private QueryEvidence? Process(BasicBlock block, QueryState state, QueryState? exceptional)
    {
        QueryEvidence? result = null;
        foreach (var operation in block.Operations)
        {
            ApplyEffects(operation, state, exceptional);
            if (operation is IReturnOperation { Kind: OperationKind.YieldReturn } yielded)
            {
                result = (result ?? QueryEvidence.Both) & evaluator.Evaluate(yielded.ReturnedValue, state);
            }
        }

        if (block.BranchValue is { } value)
        {
            ApplyEffects(value, state, exceptional);
        }

        return result;
    }

    private void ApplyEffects(IOperation operation, QueryState state, QueryState? exceptional)
    {
        if (operation is IFlowAnonymousFunctionOperation or IAnonymousFunctionOperation or ILocalFunctionOperation)
        {
            return;
        }

        foreach (var child in operation.ChildOperations)
        {
            ApplyEffects(child, state, exceptional);
        }

        switch (operation)
        {
            case IFlowCaptureOperation capture:
                state.Assign(capture.Id, capture.Value, evaluator.Evaluate(capture.Value, state));
                break;
            case ISimpleAssignmentOperation { Target: ILocalReferenceOperation local } assignment:
                state.Assign(local.Local, assignment.Value, evaluator.Evaluate(assignment.Value, state));
                break;
            case ISimpleAssignmentOperation { Target: IArrayElementReferenceOperation element }:
                state.InvalidateContents(element.ArrayReference, QueryEvidence.Both);
                break;
            case ISimpleAssignmentOperation { Target: IPropertyReferenceOperation { Property.IsIndexer: true, Instance: { } collection } }:
                state.InvalidateContents(collection, QueryEvidence.Both);
                break;
            case IInvocationOperation invocation:
                ApplyCollectionMutation(invocation, state);
                break;
            default:
                var changed = operation switch
                {
                    ICompoundAssignmentOperation compound => compound.Target,
                    IIncrementOrDecrementOperation increment => increment.Target,
                    IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } argument => argument.Value,
                    _ => null
                };
                if (changed is ILocalReferenceOperation changedLocal)
                {
                    state.Forget(changedLocal.Local);
                }

                break;
        }

        exceptional?.Intersect(state);
    }

    private static void ApplyCollectionMutation(IInvocationOperation call, QueryState state)
    {
        var method = call.TargetMethod;
        if (method.ContainingType.SpecialType == SpecialType.System_Array && method.Name is "Reverse" or "Sort"
            && call.Arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == 0) is { } array)
        {
            state.InvalidateContents(array.Value, QueryEvidence.Sorted);
        }
        else if (call.Instance is { } collection && method.ContainingNamespace.ToDisplayString() == "System.Collections.Generic")
        {
            switch (method.Name)
            {
                case "Add" or "AddRange" or "Insert" or "InsertRange":
                    state.InvalidateContents(collection, QueryEvidence.Both);
                    break;
                case "Reverse" or "Sort":
                    state.InvalidateContents(collection, QueryEvidence.Sorted);
                    break;
            }
        }
    }
}
