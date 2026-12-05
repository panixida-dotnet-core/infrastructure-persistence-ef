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
        var returns = new Dictionary<int, QueryEvidence>();
        var blocks = graph.Blocks.Skip(region.FirstBlockOrdinal).Take(region.LastBlockOrdinal - region.FirstBlockOrdinal + 1)
            .Where(block => block.IsReachable && ExecutingRegion(block) == region);
        var pending = new Queue<BasicBlock>(blocks);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var block = pending.Dequeue();
            var input = GetInput(block, edges, region, entry);
            if (input is null)
            {
                continue;
            }

            if (Process(block, input) is { } proof)
            {
                returns[block.Ordinal] = proof;
            }

            if (outputs.TryGetValue(block.Ordinal, out var previous) && previous.SameAs(input))
            {
                continue;
            }

            outputs[block.Ordinal] = input;
            Propagate(block.FallThroughSuccessor, input);
            Propagate(block.ConditionalSuccessor, input);
        }

        QueryEvidence? result = returns.Count > 0
            ? returns.Values.Aggregate(QueryEvidence.Both, (left, right) => left & right) : null;
        var completed = Merge(edges.Where(pair => pair.Key.Semantics == ControlFlowBranchSemantics.StructuredExceptionHandling)
            .Select(pair => pair.Value));
        return (result, completed);

        void Propagate(ControlFlowBranch? branch, QueryState output)
        {
            if (branch is null)
            {
                return;
            }

            foreach (var cleanup in branch.FinallyRegions)
            {
                var completion = AnalyzeRegion(cleanup, output).Completed;
                if (completion is null)
                {
                    return;
                }

                output = completion;
            }

            edges[branch] = output;
            if (branch.Destination is { IsReachable: true } next && ExecutingRegion(next) == region)
            {
                pending.Enqueue(next);
            }
        }
    }

    private ControlFlowRegion ExecutingRegion(BasicBlock block)
    {
        var region = block.EnclosingRegion;
        while (region.Kind != ControlFlowRegionKind.Finally && region.EnclosingRegion is { } parent)
        {
            region = parent;
        }

        return region;
    }

    private static QueryState? GetInput(BasicBlock block, Dictionary<ControlFlowBranch, QueryState> edges,
        ControlFlowRegion region, QueryState entry)
    {
        if (block.Ordinal == region.FirstBlockOrdinal)
        {
            return entry.Copy();
        }

        if (block.Predecessors.IsEmpty)
        {
            return new QueryState();
        }

        return Merge(block.Predecessors.Where(edges.ContainsKey).Select(branch => edges[branch]));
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

    private QueryEvidence? Process(BasicBlock block, QueryState state)
    {
        QueryEvidence? result = null;
        foreach (var operation in block.Operations)
        {
            ApplyEffects(operation, state);
            if (operation is IReturnOperation { Kind: OperationKind.YieldReturn } yielded)
            {
                result = (result ?? QueryEvidence.Both) & evaluator.Evaluate(yielded.ReturnedValue, state);
            }
        }

        if (block.BranchValue is { } value)
        {
            ApplyEffects(value, state);
            if (block.FallThroughSuccessor?.Semantics == ControlFlowBranchSemantics.Return
                || block.ConditionalSuccessor?.Semantics == ControlFlowBranchSemantics.Return)
            {
                result = (result ?? QueryEvidence.Both) & evaluator.Evaluate(value, state);
            }
        }

        return result;
    }

    private void ApplyEffects(IOperation operation, QueryState state)
    {
        if (operation is IFlowAnonymousFunctionOperation or IAnonymousFunctionOperation or ILocalFunctionOperation)
        {
            return;
        }

        foreach (var child in operation.ChildOperations)
        {
            ApplyEffects(child, state);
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
