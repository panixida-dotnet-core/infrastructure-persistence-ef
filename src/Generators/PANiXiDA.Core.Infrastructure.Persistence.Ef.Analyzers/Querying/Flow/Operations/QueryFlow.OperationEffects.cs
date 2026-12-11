using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void ApplyOperation(IOperation operation, QueryState state, QueryState? exceptional, QueryState? observed)
    {
        if (operation is IIncrementOrDecrementOperation update)
        {
            ApplyIncrement(update, state, exceptional);
            return;
        }

        switch (operation.Kind)
        {
            case OperationKind.FlowCapture:
                var capture = (IFlowCaptureOperation)operation;
                CopyTupleValues(capture.Id, capture.Value.Type, capture.Value, state, state);
                Assign(state, capture.Id, capture.Value);
                BindStorage(state, capture.Id, capture.Value);
                break;
            case OperationKind.Argument:
                ApplyArgument((IArgumentOperation)operation, state);
                break;
            case OperationKind.ArrayElementReference:
                ApplyArrayElement((IArrayElementReferenceOperation)operation, state);
                break;
            case OperationKind.PropertyReference:
                ApplyPropertyRead((IPropertyReferenceOperation)operation, state, exceptional);
                break;
            case OperationKind.FieldReference:
                ApplyFieldRead((IFieldReferenceOperation)operation, state);
                break;
            case OperationKind.EventReference:
                ApplyEventRead((IEventReferenceOperation)operation, state);
                break;
            case OperationKind.ImplicitIndexerReference:
                ApplyIndexerRead((IImplicitIndexerReferenceOperation)operation, state);
                break;
            case OperationKind.SimpleAssignment:
                ApplySimpleAssignment((ISimpleAssignmentOperation)operation, state, exceptional);
                break;
            case OperationKind.DeconstructionAssignment:
                ApplyDeconstruction((IDeconstructionAssignmentOperation)operation, state, exceptional);
                break;
            case OperationKind.IsPattern:
                var match = (IIsPatternOperation)operation;
                BindPattern(match.Pattern, match.Value, state, exceptional, observed);
                break;
            case OperationKind.CompoundAssignment:
                ApplyCompoundAssignment((ICompoundAssignmentOperation)operation, state, exceptional);
                break;
            case OperationKind.Binary:
                ApplyBinaryOperation((IBinaryOperation)operation, state, exceptional);
                break;
            case OperationKind.MethodReference:
                CaptureMethodReceiver((IMethodReferenceOperation)operation, state, exceptional, observed);
                break;
            case OperationKind.Invocation:
                ApplyCall((IInvocationOperation)operation, state, exceptional);
                break;
            case OperationKind.DynamicInvocation:
                ApplyDynamicInvocation((IDynamicInvocationOperation)operation, state);
                break;
            case OperationKind.TypeParameterObjectCreation:
                ApplyTypeParameterCreation((ITypeParameterObjectCreationOperation)operation, state, exceptional);
                break;
            case OperationKind.ObjectCreation:
                ApplyObjectCreation((IObjectCreationOperation)operation, state, exceptional);
                break;
            case OperationKind.Await:
                ApplyAwait((IAwaitOperation)operation, state, exceptional);
                break;
            case OperationKind.DynamicMemberReference:
                ApplyDynamicMember((IDynamicMemberReferenceOperation)operation, state, exceptional);
                break;
            case OperationKind.EventAssignment:
                ApplyEventAssignment((IEventAssignmentOperation)operation, state, exceptional);
                break;
            case OperationKind.Conversion:
                ApplyConversion((IConversionOperation)operation, state, exceptional);
                break;
            case OperationKind.Unary:
                ApplyUnary((IUnaryOperation)operation, state, exceptional);
                break;
            case OperationKind.Interpolation:
                ApplyInterpolation((IInterpolationOperation)operation, state, exceptional);
                break;
            case OperationKind.Spread:
                ApplySpread((ISpreadOperation)operation, state, exceptional);
                break;
            case OperationKind.Tuple:
                if (ReadsMember(operation))
                {
                    ApplyTuple((ITupleOperation)operation, state);
                }

                break;
            case OperationKind.ArrayCreation:
                ApplyArrayCreation((IArrayCreationOperation)operation, state);
                break;
            case OperationKind.CollectionExpression:
                var expression = (ICollectionExpressionOperation)operation;
                RecordCopiedElements(expression, expression.Elements.OfType<ISpreadOperation>().Select(spread => spread.Operand),
                    state, expression.Elements.Where(element => element is not ISpreadOperation));
                RecordDelegateElements(expression, expression.Elements, state);
                ApplyCollectionBuilder(expression, state, exceptional);
                RecordTaskGroup(expression, state);
                break;
        }
    }

    private void ApplyArgument(IArgumentOperation argument, QueryState state)
    {
        evaluator.CaptureEvaluation(argument, state);
        if (argument.Parameter is { RefKind: not (RefKind.Ref or RefKind.Out) } parameter && UsesValueMemberStorage(parameter.Type))
        {
            CopyValueMembers([argument], argument.Value, state, state, parameter.Type);
        }
    }

    private void ApplyEventRead(IEventReferenceOperation reference, QueryState state)
    {
        if (ReadsMember(reference) && evaluator.GetFieldLikeEvent(reference.Event) is not null)
        {
            ReadMember(reference, reference.Event, reference.Instance, state);
        }
    }

    private void ApplyIndexerRead(IImplicitIndexerReferenceOperation indexer, QueryState state)
    {
        if (indexer.IndexerSymbol is IPropertySymbol property && IsRefCollectionElement(property))
        {
            StoreElement(indexer, indexer.Instance, state);
        }
        else if (indexer.IndexerSymbol is IMethodSymbol method && evaluator.IsListSlice(method))
        {
            RecordCopiedElements(indexer, [indexer.Instance], state);
        }
    }

    private void ApplyTypeParameterCreation(ITypeParameterObjectCreationOperation creation, QueryState state, QueryState? exceptional)
    {
        if (evaluator.ResolveTypeParameter(creation.Type!) is INamedTypeSymbol constructedType)
        {
            state.ReplaceWith(AnalyzeDefaultConstruction(constructedType, creation, state.Copy(), exceptional) ?? UnknownCallEffects(creation, state));
        }
    }

    private void ApplyDynamicMember(IDynamicMemberReferenceOperation member, QueryState state, QueryState? exceptional)
    {
        if (member.Instance is { } owner && ReadsMember(member)
            && (member.Parent is not IDynamicInvocationOperation invoke || invoke.Operation != member))
        {
            ApplyDynamicMemberRead(member, owner, state, exceptional);
        }
    }

    private void ApplyConversion(IConversionOperation conversion, QueryState state, QueryState? exceptional)
    {
        if (conversion.OperatorMethod is { } conversionOperator && !evaluator.IsStorageViewConversion(conversion))
        {
            var operatorParameterType = conversionOperator.Parameters[0].Type;
            var lifted = PersistenceSymbols.IsNullable(conversion.Operand.Type) && operatorParameterType.IsValueType
                && !PersistenceSymbols.IsNullable(operatorParameterType);
            ApplyOperator(conversion, conversionOperator, state, [conversion.Operand], lifted, exceptional);
        }
        else if (UsesDynamicConversion(conversion) && !evaluator.IsStandardDynamicConversion(conversion, state))
        {
            InvalidateDynamicInput(conversion.Operand, state);
        }
    }

    private void ApplyUnary(IUnaryOperation unary, QueryState state, QueryState? exceptional)
    {
        if (unary.OperatorMethod is { } unaryOperator)
        {
            ApplyOperator(unary, unaryOperator, state, [unary.Operand], unary.IsLifted, exceptional);
        }
        else if (IsDynamic(unary.Operand))
        {
            InvalidateDynamicInput(unary.Operand, state);
        }
    }

    private void ApplyInterpolation(IInterpolationOperation interpolation, QueryState state, QueryState? exceptional)
    {
        if (evaluator.FormatsInterpolation(interpolation))
        {
            ApplyStringConversion(interpolation, interpolation.Expression, state, exceptional, formatting: true);
        }
    }

    private void ApplySpread(ISpreadOperation spread, QueryState state, QueryState? exceptional)
    {
        evaluator.CaptureEvaluation(spread.Operand, state);
        ApplyDeferredEffects(spread.Operand, state, exceptional);
        var sources = evaluator.InputOrigins(spread.Operand, state);
        CaptureDelegateSpread(spread, sources, state);
        if (sources.Count == 1 && state.GetTaskGroup(sources.Single()) is { IsEmpty: false } tasks)
        {
            state.RecordTaskGroup(spread, tasks);
        }
    }

    private void ApplyArrayCreation(IArrayCreationOperation array, QueryState state)
    {
        var elements = PersistenceOperations.LiteralCollectionElements(array);
        if (elements is not null)
        {
            RecordCopiedElements(array, [], state, elements);
        }

        RecordDelegateElements(array, elements ?? [], state);
        RecordTaskGroup(array, state);
    }

    private void ApplyBinaryOperation(IBinaryOperation binary, QueryState state, QueryState? exceptional)
    {
        if (binary.OperatorMethod is { } method)
        {
            ApplyOperator(binary, method, state, [binary.LeftOperand, binary.RightOperand], binary.IsLifted, exceptional);
        }
        else if (binary.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract && PersistenceSymbols.IsDelegate(binary.Type))
        {
            RecordDelegateCombination(binary, binary.LeftOperand, binary.RightOperand, binary.OperatorKind, state);
        }
        else if (HasDynamicOperand(binary.LeftOperand, binary.RightOperand))
        {
            InvalidateDynamicInput(binary.LeftOperand, state);
            InvalidateDynamicInput(binary.RightOperand, state);
        }
        else if (IsConcatenation(binary.OperatorKind, binary.Type))
        {
            ApplyStringConversion(binary, binary.LeftOperand, state, exceptional);
            ApplyStringConversion(binary, binary.RightOperand, state, exceptional);
        }
    }
}
