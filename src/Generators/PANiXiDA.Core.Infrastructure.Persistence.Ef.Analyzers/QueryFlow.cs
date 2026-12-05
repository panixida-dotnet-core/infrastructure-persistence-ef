using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

internal static class QueryFlow
{
    internal static QueryEvidence Analyze(ControlFlowGraph graph, QueryValue evaluator, CancellationToken cancellationToken)
    {
        var outputs = new QueryState?[graph.Blocks.Length];
        var returns = new QueryEvidence?[graph.Blocks.Length];
        var pending = new Queue<BasicBlock>(graph.Blocks.Where(block => block.IsReachable));
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var block = pending.Dequeue();
            if (GetInput(block, outputs) is not { } input)
            {
                continue;
            }

            returns[block.Ordinal] = Process(block, evaluator, input);
            if (outputs[block.Ordinal]?.SameAs(input) == true)
            {
                continue;
            }

            outputs[block.Ordinal] = input;
            Enqueue(block.FallThroughSuccessor);
            Enqueue(block.ConditionalSuccessor);
        }

        var paths = returns.OfType<QueryEvidence>().ToArray();
        return paths.Length == 0 ? QueryEvidence.None : paths.Aggregate(QueryEvidence.Both, (left, right) => left & right);

        void Enqueue(ControlFlowBranch? branch)
        {
            if (branch?.Destination is { IsReachable: true } next)
            {
                pending.Enqueue(next);
            }
        }
    }

    private static QueryState? GetInput(BasicBlock block, QueryState?[] outputs)
    {
        if (block.Predecessors.IsEmpty)
        {
            return new QueryState();
        }

        QueryState? input = null;
        foreach (var predecessor in block.Predecessors)
        {
            if (outputs[predecessor.Source.Ordinal] is not { } output)
            {
                continue;
            }

            var state = predecessor.FinallyRegions.IsEmpty ? output : new QueryState();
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

    private static QueryEvidence? Process(BasicBlock block, QueryValue evaluator, QueryState state)
    {
        QueryEvidence? result = null;
        foreach (var operation in block.Operations)
        {
            ApplyEffects(operation, evaluator, state);
            if (operation is IReturnOperation { Kind: OperationKind.YieldReturn } yielded)
            {
                result = (result ?? QueryEvidence.Both) & evaluator.Evaluate(yielded.ReturnedValue, state);
            }
        }

        if (block.BranchValue is { } value)
        {
            ApplyEffects(value, evaluator, state);
            if (block.FallThroughSuccessor?.Semantics == ControlFlowBranchSemantics.Return
                || block.ConditionalSuccessor?.Semantics == ControlFlowBranchSemantics.Return)
            {
                result = (result ?? QueryEvidence.Both) & evaluator.Evaluate(value, state);
            }
        }

        return result;
    }

    private static void ApplyEffects(IOperation operation, QueryValue evaluator, QueryState state)
    {
        if (operation is IFlowAnonymousFunctionOperation or IAnonymousFunctionOperation or ILocalFunctionOperation)
        {
            return;
        }

        foreach (var child in operation.ChildOperations)
        {
            ApplyEffects(child, evaluator, state);
        }

        switch (operation)
        {
            case IFlowCaptureOperation capture:
                state.Set(capture.Id, evaluator.Evaluate(capture.Value, state));
                break;
            case ISimpleAssignmentOperation { Target: ILocalReferenceOperation local } assignment:
                state.Set(local.Local, evaluator.Evaluate(assignment.Value, state));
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
                    state.Set(changedLocal.Local, QueryEvidence.None);
                }

                break;
        }
    }
}
