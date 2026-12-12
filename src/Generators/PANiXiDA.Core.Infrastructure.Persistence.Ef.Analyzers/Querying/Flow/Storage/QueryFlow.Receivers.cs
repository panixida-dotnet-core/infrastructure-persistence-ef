using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private static IOperation? CapturedReceiver(IOperation operation) => operation.Kind switch
    {
        OperationKind.Invocation => operation is IInvocationOperation { Arguments.Length: > 0 } call ? call.Instance : null,
        OperationKind.PropertyReference => ((IPropertyReferenceOperation)operation).Instance,
        OperationKind.EventReference => ((IEventReferenceOperation)operation).Instance,
        OperationKind.DynamicMemberReference => ((IDynamicMemberReferenceOperation)operation).Instance,
        OperationKind.DynamicIndexerAccess => ((IDynamicIndexerAccessOperation)operation).Operation,
        OperationKind.FieldReference => operation is IFieldReferenceOperation { Type.IsReferenceType: true } field ? field.Instance : null,
        OperationKind.Binary => CapturedReceiver((IBinaryOperation)operation),
        OperationKind.CompoundAssignment => CapturedReceiver((ICompoundAssignmentOperation)operation),
        OperationKind.ImplicitIndexerReference => ((IImplicitIndexerReferenceOperation)operation).Instance,
        OperationKind.ArrayElementReference => ((IArrayElementReferenceOperation)operation).ArrayReference,
        _ => null
    };

    private static IOperation? CapturedReceiver(IBinaryOperation binary) =>
        binary.OperatorMethod is not null || HasDynamicOperand(binary.LeftOperand, binary.RightOperand) || IsConcatenation(binary.OperatorKind, binary.Type)
            ? binary.LeftOperand : null;

    private static IOperation? CapturedReceiver(ICompoundAssignmentOperation assignment) =>
        assignment.OperatorMethod is not null || HasDynamicOperand(assignment.Target, assignment.Value) ? assignment.Target : null;
}
