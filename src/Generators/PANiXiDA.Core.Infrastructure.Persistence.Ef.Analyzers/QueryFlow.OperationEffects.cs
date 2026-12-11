using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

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

    private static (INamedTypeSymbol? Type, bool FieldAccess) InitializationTarget(IOperation operation) => operation.Kind switch
    {
        OperationKind.ObjectCreation => (((IObjectCreationOperation)operation).Constructor!.ContainingType, false),
        OperationKind.Invocation => MethodInitialization(((IInvocationOperation)operation).TargetMethod),
        OperationKind.FieldReference => ((IFieldReferenceOperation)operation).Field is { IsStatic: true, IsConst: false } field
            && ReadsMember(operation) ? (field.ContainingType, true) : default,
        OperationKind.PropertyReference => ((IPropertyReferenceOperation)operation).Property is { IsStatic: true } property
            && ReadsMember(operation) ? (property.ContainingType, QueryValue.IsAutoProperty(property)) : default,
        OperationKind.EventAssignment => EventReference((IEventAssignmentOperation)operation).Event is { IsStatic: true } item
            ? (item.ContainingType, false) : default,
        _ => default
    };

    private static (INamedTypeSymbol? Type, bool FieldAccess) MethodInitialization(IMethodSymbol method) =>
        method is { MethodKind: MethodKind.Constructor } or { IsStatic: true, MethodKind: not MethodKind.LocalFunction }
            ? (method.ContainingType, false) : default;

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

    private void ApplyArrayElement(IArrayElementReferenceOperation element, QueryState state)
    {
        if (evaluator.IsArraySlice(element))
        {
            RecordCopiedElements(element, [element.ArrayReference], state);
        }
        else
        {
            StoreElement(element, element.ArrayReference, state);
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
        if (sources.Count == 1 && state.GetTaskGroup(sources.Single()) is { IsEmpty: false } tasks)
        {
            state.RecordTaskGroup(spread, tasks);
        }
    }

    private void ApplyArrayCreation(IArrayCreationOperation array, QueryState state)
    {
        if (PersistenceOperations.LiteralCollectionElements(array) is { } elements)
        {
            RecordCopiedElements(array, [], state, elements);
        }

        RecordTaskGroup(array, state);
    }

    private void ApplyPropertyRead(IPropertyReferenceOperation property, QueryState state, QueryState? exceptional)
    {
        if (property.Instance is { } instance)
        {
            if (IsRefCollectionElement(property.Property))
            {
                StoreElement(property, instance, state);
                return;
            }

            if (evaluator.IsKeyProjection(property.Property))
            {
                evaluator.CaptureKeyProjection(property, instance, state);
                return;
            }

            if (evaluator.IsTaskResult(property.Property))
            {
                CompleteTasks(instance, state, exceptional);
                return;
            }

            if (evaluator.IsLazyValue(property.Property))
            {
                ApplyLazyValue(property, instance, state, exceptional);
                return;
            }
        }

        if (property.Property.ReturnsByRef || ReadsMember(property))
        {
            ApplyDictionaryIndexerComparers(property, state, exceptional);
            if (property.Property.ContainingType.IsAnonymousType
                || (!ApplyAccessor(property, property.Property.GetMethod, property.Instance, state, exceptional: exceptional)
                    && property.Property.Type.IsReferenceType))
            {
                ReadMember(property, property.Property, property.Instance, state);
            }
        }
    }

    private void ApplyFieldRead(IFieldReferenceOperation field, QueryState state)
    {
        if (field.Instance is { } tuple && field.Field.ContainingType.IsTupleType)
        {
            ReadTupleField(field, tuple, state);
        }
        else if (field.Field.Type.IsReferenceType || UsesValueMemberStorage(field.Type))
        {
            ReadMember(field, field.Field, field.Instance, state);
        }
    }

    private void ReadTupleField(IFieldReferenceOperation field, IOperation tuple, QueryState state)
    {
        var index = QueryValue.TupleElementIndex(field.Field);
        if (index >= 0 && TryTupleElement(tuple, index, state, out var tupleEvidence, out var tupleOrigins))
        {
            state.Assign(field, tupleEvidence, tupleOrigins);
            return;
        }

        var offset = QueryValue.TupleRestOffset(field.Field);
        if (offset < 0)
        {
            return;
        }

        var tail = (INamedTypeSymbol)field.Field.Type;
        for (var component = 0; component < tail.TupleElements.Length; component++)
        {
            if (TryTupleElement(tuple, offset + component, state, out var evidence, out var origins))
            {
                state.Assign(((IOperation)field, component), evidence, origins);
            }
        }
    }

    private void ApplySimpleAssignment(ISimpleAssignmentOperation assignment, QueryState state, QueryState? exceptional)
    {
        if (assignment.IsRef && Storage(assignment.Target) is { } storage)
        {
            BindStorage(state, storage, assignment.Value, capturesReference: true);
        }
        else if (assignment.Parent is IAnonymousObjectCreationOperation instance && assignment.Target is IPropertyReferenceOperation property)
        {
            Assign(state, new ObjectMember(instance, property.Property.OriginalDefinition), assignment.Value);
        }
        else
        {
            AssignTarget(assignment.Target, assignment.Value, state, state, exceptional);
        }
    }

    private void ApplyCompoundAssignment(ICompoundAssignmentOperation compound, QueryState state, QueryState? exceptional)
    {
        if (compound.OperatorMethod is { } method)
        {
            ApplyOperator(compound, method, state, [compound.Target, compound.Value], compound.IsLifted, exceptional);
            if (!method.IsStatic)
            {
                return;
            }
        }
        else if (compound.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract
            && PersistenceSymbols.IsDelegate(compound.Type) && Storage(compound.Target) is { } destination)
        {
            RecordDelegateCombination(compound, compound.Target, compound.Value, compound.OperatorKind, state);
            state.AssignStorage(destination, QueryGuarantees.None, [compound]);
            return;
        }
        else if (HasDynamicOperand(compound.Target, compound.Value))
        {
            InvalidateDynamicInput(compound.Target, state);
            InvalidateDynamicInput(compound.Value, state);
        }
        else if (IsConcatenation(compound.OperatorKind, compound.Type))
        {
            ApplyStringConversion(compound, compound.Value, state, exceptional);
        }
        else
        {
            ForgetChangedValue(compound, compound.Target, state, exceptional);
            return;
        }

        AssignTarget(compound.Target, compound, state, state, exceptional);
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

    private void ApplyCall(IInvocationOperation invocation, QueryState state, QueryState? exceptional)
    {
        state.ForgetSourceResult(invocation);
        state.Forget(new ReturnedBoolean(invocation));
        var method = invocation.TargetMethod;
        if (method.MethodKind == MethodKind.LocalFunction)
        {
            state.Forget(invocation);
            QueryState? escaped = null;
            var completed = AnalyzeLocalFunction(method, invocation, state, exceptional: exceptional, onEscape: exit => escaped = exit);
            state.ReplaceWith(completed ?? escaped);
            return;
        }

        if (method.MethodKind == MethodKind.DelegateInvoke)
        {
            state.Forget(invocation);
            ApplyDelegate(invocation, state, exceptional);
            return;
        }

        if (invocation.IsImplicit && invocation.Syntax is WithExpressionSyntax && invocation.Instance is { } source
            && method.Name == "<Clone>$" && method.ContainingType.IsRecord)
        {
            ApplyRecordCopy(invocation, method, source, state, exceptional);
            return;
        }

        if (invocation.Instance is { } resource && evaluator.IsDisposal(method))
        {
            ApplyDisposal(invocation, resource, state, exceptional);
            return;
        }

        if (evaluator.SourceHelper(method, dispatchResolved: !invocation.IsVirtual) is { } helper)
        {
            state.Forget(invocation);
            state.ReplaceWith(AnalyzeSourceHelper(helper, invocation, state,
                inputs: new FunctionInputs(receiver: invocation.Instance, constructedMethod: method),
                exceptional: exceptional) ?? UnknownCallEffects(invocation, state));
            return;
        }

        if (invocation.IsVirtual && invocation.Instance is { } instanceReceiver
            && ApplyVirtualCall(invocation, instanceReceiver, state, exceptional))
        {
            return;
        }

        var target = new QueryValue.InvocationTarget(invocation);
        if (ApplyLazyInitialization(target, state, exceptional))
        {
            return;
        }

        ApplyCollectionMutation(target, state, exceptional);
        ForgetReferenceArguments(invocation.Arguments, state);
        ApplyInvocationEffects(target, state, exceptional);
        BindCollectionReference(target, state);
    }

    private void ApplyObjectCreation(IObjectCreationOperation creation, QueryState state, QueryState? exceptional)
    {
        var constructor = creation.Constructor!;
        if (evaluator.SourceHelper(constructor) is { } sourceConstructor)
        {
            state.ReplaceWith(AnalyzeSourceHelper(sourceConstructor, creation, state,
                inputs: new FunctionInputs(receiver: creation, constructedMethod: constructor),
                exceptional: exceptional)
                ?? UnknownCallEffects(creation, state));
        }
        else
        {
            ForgetReferenceArguments(creation.Arguments, state);
        }

        if (evaluator.IsPriorityQueue(creation.Type))
        {
            ApplyPriorityQueueCreation(creation, state, exceptional);
        }

        var collectionSource = evaluator.CollectionConstructorSource(creation);
        RecordCollectionState(creation, collectionSource, state);
        if (collectionSource is not null)
        {
            if (evaluator.UsesCollectionConstructorFastPath(creation))
            {
                ApplyCollectionFastPath(constructor, collectionSource, state, exceptional, readsElements: true, atMostOne: false);
            }
            else
            {
                ApplyDeferredEffects(collectionSource, state, exceptional);
            }

            ApplyConstructorComparers(creation, collectionSource, state, exceptional);
            RecordCopiedElements(creation, [collectionSource], state);
        }

        if (evaluator.IsLazyType(creation.Type))
        {
            var factories = QueryValue.LazyFactory(creation) is { } factory
                ? evaluator.CallableOrigins(factory, state).DefaultIfEmpty(factory).ToImmutableHashSet() : [];
            state.Assign(new LazyFactory(creation), QueryGuarantees.Both, factories);
            state.Forget(new LazyValue(creation));
            state.Forget(new LazyInitialized(creation));
        }

        if (evaluator.IsDictionary(creation.Type))
        {
            var sources = evaluator.InputOrigins(collectionSource, state);
            var evidence = collectionSource is null ? QueryGuarantees.Mapped : QueryValue.KeyEvidence(sources, state);
            state.Assign(new KeyedCollectionKeys(creation), evidence, DictionaryKeyOrigins(sources, state));
            var values = new DictionaryValues(creation);
            if (!sources.IsEmpty)
            {
                state.Assign(values, QueryGuarantees.None, state.GetOrigins(values).Union(StoredDictionaryValues(sources, state)));
            }
        }
    }

    private void ApplyTuple(ITupleOperation literal, QueryState state)
    {
        var fields = (literal.Type as INamedTypeSymbol)?.TupleElements ?? [];
        for (var componentIndex = 0; componentIndex < literal.Elements.Length; componentIndex++)
        {
            var component = literal.Elements[componentIndex];
            Assign(state, ((IOperation)literal, componentIndex), component);
            if (!fields.IsDefaultOrEmpty)
            {
                var slot = new ObjectMember(literal, TupleMember(fields[componentIndex]));
                Assign(state, slot, component);
                if (UsesValueMemberStorage(component.Type))
                {
                    CopyValueMembers([slot], component, state, state, component.Type);
                }
            }
        }
    }

    private void ApplyEventAssignment(IEventAssignmentOperation assignment, QueryState state, QueryState? exceptional)
    {
        var reference = EventReference(assignment);
        var accessor = assignment.Adds ? reference.Event.AddMethod : reference.Event.RemoveMethod;
        if (ApplyAccessor(assignment, accessor, reference.Instance, state, assignment.HandlerValue, exceptional)
            || FieldLikeEventForSubscription(reference, accessor, state) is not { } field)
        {
            return;
        }

        var slots = MemberSlots(field, reference.Instance, state);
        var previous = slots.SelectMany(slot => state.GetOrigins(slot)).ToImmutableHashSet();
        var handler = evaluator.CallableOrigins(assignment.HandlerValue, state);
        state.RecordDelegateCombination(assignment, previous, handler, removes: !assignment.Adds);
        foreach (var slot in slots)
        {
            state.Assign(slot, QueryGuarantees.None, slots.Length == 1 ? [assignment]
                : state.GetOrigins(slot).Add(assignment));
        }
    }

    private static IEventReferenceOperation EventReference(IEventAssignmentOperation assignment) =>
        (IEventReferenceOperation)assignment.EventReference;

    private void ApplyIncrement(IIncrementOrDecrementOperation increment, QueryState state, QueryState? exceptional)
    {
        if (increment.OperatorMethod is { } method)
        {
            ApplyOperator(increment, method, state, [increment.Target], increment.IsLifted, exceptional);
            if (!method.IsStatic)
            {
                return;
            }
            var previousEvidence = evaluator.InputEvidence(increment.Target, state);
            var previousOrigins = evaluator.InputOrigins(increment.Target, state);
            AssignTarget(increment.Target, increment, state, state, exceptional);
            if (increment.IsPostfix)
            {
                state.StoreSourceResult(increment, previousEvidence, previousOrigins);
            }

            return;
        }

        if (IsDynamic(increment.Target))
        {
            InvalidateDynamicInput(increment.Target, state);
            AssignTarget(increment.Target, increment, state, state, exceptional);
            return;
        }

        ForgetChangedValue(increment, increment.Target, state, exceptional);
    }

    private void ForgetChangedValue(IOperation operation, IOperation target, QueryState state, QueryState? exceptional)
    {
        if (target is IPropertyReferenceOperation property
            && ApplyAccessor(property, property.Property.SetMethod, property.Instance, state, operation, exceptional))
        {
            return;
        }

        if (Storage(target) is { } storage)
        {
            state.ForgetStorage(storage);
        }
        else
        {
            InvalidateUntrackedWrite(target, state);
        }
    }

    private void RecordTaskGroup(IOperation operation, QueryState state)
    {
        var members = TaskMembers(operation, state).ToImmutableArray();
        if (!members.IsEmpty)
        {
            state.RecordTaskGroup(operation, members);
        }
    }
}
