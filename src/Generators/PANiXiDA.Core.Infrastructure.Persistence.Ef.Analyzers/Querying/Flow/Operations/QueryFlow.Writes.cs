using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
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
}
