using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

internal static class IdentitySelector
{
    internal static bool ReturnsElement(ControlFlowGraph graph, IMethodSymbol selector)
    {
        if (selector.Parameters.Length == 0
            || !SymbolEqualityComparer.Default.Equals(selector.Parameters[0].Type, selector.ReturnType))
        {
            return false;
        }

        var element = selector.Parameters[0];
        var assignments = new Dictionary<object, List<IOperation>>();
        var blocks = graph.Blocks.Where(block => block.IsReachable).ToArray();
        foreach (var block in blocks)
        {
            foreach (var statement in block.Operations)
            {
                var operation = statement is IExpressionStatementOperation expression ? expression.Operation : statement;
                var (storage, value) = operation switch
                {
                    IFlowCaptureOperation capture => ((object?)capture.Id, capture.Value),
                    ISimpleAssignmentOperation { IsRef: false, Target: ILocalReferenceOperation local } assignment => (local.Local, assignment.Value),
                    _ => (null, null)
                };
                if (storage is null || value is null || !IsPure(value))
                {
                    return false;
                }

                if (!assignments.TryGetValue(storage, out var assigned))
                {
                    assigned = [];
                    assignments.Add(storage, assigned);
                }

                assigned.Add(value);
            }

            if (block.ConditionKind != ControlFlowConditionKind.None && !IsPure(block.BranchValue))
            {
                return false;
            }
        }

        var returns = blocks.Where(block => block.FallThroughSuccessor?.Semantics == ControlFlowBranchSemantics.Return
            || block.ConditionalSuccessor?.Semantics == ControlFlowBranchSemantics.Return).ToArray();
        var active = new HashSet<object>();
        return returns.Length > 0 && returns.All(block => IsElement(block.BranchValue));

        bool IsElement(IOperation? value) => value switch
        {
            IParameterReferenceOperation parameter => SymbolEqualityComparer.Default.Equals(parameter.Parameter, element),
            IConversionOperation { Conversion.IsIdentity: true } conversion => IsElement(conversion.Operand),
            ILocalReferenceOperation local => IsAssignedElement(local.Local),
            IFlowCaptureReferenceOperation capture => IsAssignedElement(capture.Id),
            _ => false
        };

        bool IsAssignedElement(object storage)
        {
            if (!assignments.TryGetValue(storage, out var values) || !active.Add(storage))
            {
                return false;
            }

            var result = values.All(IsElement);
            active.Remove(storage);
            return result;
        }
    }

    private static bool IsPure(IOperation? value) => value switch
    {
        ILiteralOperation or IParameterReferenceOperation or ILocalReferenceOperation or IFlowCaptureReferenceOperation => true,
        IConversionOperation { OperatorMethod: null } conversion => IsPure(conversion.Operand),
        IUnaryOperation { OperatorMethod: null } unary => IsPure(unary.Operand),
        IBinaryOperation { OperatorMethod: null } binary => IsPure(binary.LeftOperand) && IsPure(binary.RightOperand),
        _ => false
    };

}
