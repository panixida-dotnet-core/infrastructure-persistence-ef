using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Values.Callbacks;

internal static class IdentitySelector
{
    internal static bool ReturnsElement(ControlFlowGraph graph, IMethodSymbol selector, int? tupleItem = null)
    {
        if (selector.Parameters.Length == 0)
        {
            return false;
        }

        var element = selector.Parameters[0];
        var resultType = element.Type;
        if (tupleItem is { } index)
        {
            if (element.Type is not INamedTypeSymbol { IsTupleType: true } tuple || index >= tuple.TupleElements.Length)
            {
                return false;
            }

            resultType = tuple.TupleElements[index].Type;
        }

        if (!SymbolEqualityComparer.Default.Equals(resultType, selector.ReturnType))
        {
            return false;
        }

        var assignments = new Dictionary<object, List<IOperation>>();
        var blocks = graph.Blocks.Where(block => block.IsReachable).ToArray();
        return CollectAssignments(blocks, assignments) && ReturnsAssignedElement(blocks, element, assignments, tupleItem);
    }

    private static bool CollectAssignments(BasicBlock[] blocks, Dictionary<object, List<IOperation>> assignments)
    {
        foreach (var block in blocks)
        {
            if (block.Operations.Any(statement => !CollectAssignment(statement, assignments)))
            {
                return false;
            }

            if (block.ConditionKind != ControlFlowConditionKind.None && !IsPure(block.BranchValue))
            {
                return false;
            }
        }

        return true;
    }

    private static bool CollectAssignment(IOperation statement, Dictionary<object, List<IOperation>> assignments)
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
        return true;
    }

    private static bool ReturnsAssignedElement(BasicBlock[] blocks, IParameterSymbol element,
        Dictionary<object, List<IOperation>> assignments, int? tupleItem)
    {
        var returns = blocks.Where(block => block.FallThroughSuccessor?.Semantics == ControlFlowBranchSemantics.Return
            || block.ConditionalSuccessor?.Semantics == ControlFlowBranchSemantics.Return).ToArray();
        var active = new HashSet<object>();
        return returns.Length > 0 && returns.All(block => IsElement(block.BranchValue, tupleItem));

        bool IsElement(IOperation? value, int? component) => value switch
        {
            IParameterReferenceOperation parameter => component is null && SymbolEqualityComparer.Default.Equals(parameter.Parameter, element),
            IFieldReferenceOperation { Field.ContainingType.IsTupleType: true } field when component is not null
                => QueryValue.TupleElementIndex(field.Field) == component && IsElement(field.Instance, null),
            IConversionOperation { Conversion.IsIdentity: true } conversion => IsElement(conversion.Operand, component),
            ILocalReferenceOperation local => IsAssignedElement(local.Local, component),
            IFlowCaptureReferenceOperation capture => IsAssignedElement(capture.Id, component),
            _ => false
        };

        bool IsAssignedElement(object storage, int? component)
        {
            if (!assignments.TryGetValue(storage, out var values) || !active.Add(storage))
            {
                return false;
            }

            var result = values.All(value => IsElement(value, component));
            active.Remove(storage);
            return result;
        }
    }

    private static bool IsPure(IOperation? value) => value switch
    {
        ILiteralOperation or IParameterReferenceOperation or ILocalReferenceOperation or IFlowCaptureReferenceOperation => true,
        IConversionOperation { OperatorMethod: null } conversion => IsPure(conversion.Operand),
        IFieldReferenceOperation { Field.ContainingType.IsTupleType: true } field => IsPure(field.Instance),
        IUnaryOperation { OperatorMethod: null } unary => IsPure(unary.Operand),
        IBinaryOperation { OperatorMethod: null } binary => IsPure(binary.LeftOperand) && IsPure(binary.RightOperand),
        _ => false
    };

}
