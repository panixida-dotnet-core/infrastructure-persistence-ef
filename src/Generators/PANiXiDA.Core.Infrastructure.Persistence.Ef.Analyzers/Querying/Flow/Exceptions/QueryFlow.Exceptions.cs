using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private bool CanThrowBlock(BasicBlock block, Func<IFieldSymbol, bool> mayInitialize) =>
        block.FallThroughSuccessor?.Semantics is ControlFlowBranchSemantics.Throw or ControlFlowBranchSemantics.Rethrow
        || block.Operations.Concat(block.BranchValue is { } value ? [value] : [])
            .Any(operation => CanThrowTree(operation, mayInitialize));

    private bool CanThrowTree(IOperation operation, Func<IFieldSymbol, bool> mayInitialize) => !IsOmittedPartialCall(operation)
        && (CanThrowOperation(operation, mayInitialize) || operation.ChildOperations.Any(child => CanThrowTree(child, mayInitialize)));

    private static bool IsOmittedPartialCall(IOperation operation) => operation is IInvocationOperation call && IsOmittedPartialMethod(call.TargetMethod);

    private static bool IsOmittedPartialMethod(IMethodSymbol method) => method.OriginalDefinition is
    { IsPartialDefinition: true, ReturnsVoid: true, PartialImplementationPart: null };

    private bool CanThrowOperation(IOperation operation, Func<IFieldSymbol, bool> mayInitialize) => operation.Kind switch
    {
        OperationKind.Invocation or OperationKind.DynamicInvocation or OperationKind.DynamicMemberReference
            or OperationKind.DynamicIndexerAccess or OperationKind.ObjectCreation or OperationKind.TypeParameterObjectCreation
            or OperationKind.ArrayCreation or OperationKind.Await or OperationKind.ArrayElementReference
            or OperationKind.EventAssignment or OperationKind.DeconstructionAssignment or OperationKind.Interpolation => true,
        OperationKind.CollectionExpression => ((ICollectionExpressionOperation)operation).ConstructMethod is not null,
        OperationKind.RecursivePattern => ((IRecursivePatternOperation)operation).DeconstructSymbol is not null,
        OperationKind.ListPattern => ((IListPatternOperation)operation).LengthSymbol is IPropertySymbol length
            && (length.ContainingType.TypeKind == TypeKind.Interface || !length.DeclaringSyntaxReferences.IsEmpty),
        OperationKind.FieldReference => CanReadThrowingField((IFieldReferenceOperation)operation, mayInitialize),
        OperationKind.PropertyReference => CanReadThrowingProperty((IPropertyReferenceOperation)operation),
        OperationKind.Conversion => CanThrowConversion((IConversionOperation)operation),
        OperationKind.Unary => CanThrowUnary((IUnaryOperation)operation),
        OperationKind.Binary => CanThrowBinary((IBinaryOperation)operation),
        OperationKind.CompoundAssignment => CanThrowCompoundAssignment((ICompoundAssignmentOperation)operation),
        OperationKind.Increment or OperationKind.Decrement => CanThrowIncrement((IIncrementOrDecrementOperation)operation),
        _ => false
    };

    private static bool CanReadThrowingField(IFieldReferenceOperation reference, Func<IFieldSymbol, bool> mayInitialize) =>
        reference.Instance is { } receiver
            ? !HasContainingReceiver(receiver, reference.Field.ContainingType)
            : reference.Field.IsStatic && !reference.Field.IsConst && mayInitialize(reference.Field);

    private bool CanReadThrowingProperty(IPropertyReferenceOperation reference)
    {
        var property = reference.Property.PartialImplementationPart ?? reference.Property;
        return !property.IsReadOnly || !HasContainingReceiver(reference.Instance, property.ContainingType)
            || property.GetMethod is not { } getter || QueryValue.DispatchesVirtually(getter)
            || !getter.DeclaringSyntaxReferences.Any(syntax => syntax.GetSyntax(cancellationToken) is AccessorDeclarationSyntax
            { Body: null, ExpressionBody: null, SemicolonToken.IsMissing: false });
    }

    private static bool HasContainingReceiver(IOperation? receiver, ITypeSymbol type) =>
        receiver is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } && type.IsReferenceType;

    private bool CanFailStaticFieldAccess(IFieldSymbol field, QueryState input)
    {
        var type = evaluator.ResolveBoundNamedType(field.ContainingType);
        return !type.DeclaringSyntaxReferences.IsEmpty && input.Get(new InitializedType(type)) != QueryGuarantees.Both
            && TypeInitializer(type.OriginalDefinition).MayThrow;
    }

    private static bool CanFailCast(IConversionOperation conversion)
    {
        if (UsesDynamicConversion(conversion))
        {
            return true;
        }

        if (conversion is not { IsTryCast: false, Conversion.IsImplicit: false, Operand.Type: { } source, Type: { } target })
        {
            return false;
        }

        if (conversion.Conversion.IsReference)
        {
            return !PersistenceOperations.IsNullConstant(conversion.Operand);
        }

        return (source.IsReferenceType && (target.IsValueType || target.TypeKind == TypeKind.TypeParameter))
            || (source.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
                && target.IsValueType && target.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T);
    }

    private static bool UsesDynamicConversion(IConversionOperation operation) => operation is
    { IsTryCast: false, Operand.Type.TypeKind: TypeKind.Dynamic, Type: { } target }
        && target.TypeKind != TypeKind.Dynamic && target.SpecialType != SpecialType.System_Object;

    private static bool IsDynamic(IOperation operation) => operation.Type?.TypeKind == TypeKind.Dynamic;

    private static bool HasDynamicOperand(IOperation left, IOperation right) => IsDynamic(left) || IsDynamic(right);
}
