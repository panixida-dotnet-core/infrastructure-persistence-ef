using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private bool ApplyVirtualCall(IInvocationOperation call, IOperation receiver, QueryState state, QueryState? exceptional)
    {
        state.ForgetSourceResult(call);
        if (AnalyzeVirtualCall(call, receiver, state, exceptional) is { } result)
        {
            state.ReplaceWith(result);
            state.StoreSourceResult(call, state.Get(call), state.GetOrigins(call));
            return true;
        }

        if (evaluator.CanRepresentElement(receiver.Type))
        {
            InvalidateExposedValue(receiver, state);
        }

        return false;
    }

    private QueryState? AnalyzeVirtualCall(IInvocationOperation call, IOperation receiver, QueryState state, QueryState? exceptional)
    {
        if (evaluator.ExactReceiverType(receiver, state) is not { } type)
        {
            return null;
        }

        var implementation = QueryValue.VirtualImplementation(type, call.TargetMethod);
        return TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true)
            ? AnalyzeFunction(body, method, call, state,
                inputs: new FunctionInputs(receiver: receiver, constructedMethod: implementation),
                effects: new FunctionEffects(exceptional: exceptional)) : null;
    }

    private bool ApplyAccessor(IOperation call, IMethodSymbol? accessor, IOperation? receiver, QueryState state, IOperation? assignedValue = null,
        QueryState? exceptional = null)
    {
        var implementation = accessor;
        var virtualDispatch = receiver is not null && receiver.Syntax is not BaseExpressionSyntax && QueryValue.DispatchesVirtually(accessor);
        var resolved = !virtualDispatch;
        if (virtualDispatch && evaluator.ExactReceiverType(receiver!, state) is { } type
            && QueryValue.VirtualImplementation(type, accessor!) is { } target)
        {
            implementation = target;
            resolved = true;
        }

        if (!TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: resolved))
        {
            if (virtualDispatch && (!resolved || implementation!.AssociatedSymbol is not IPropertySymbol property || !QueryValue.IsAutoProperty(property))
                && evaluator.CanRepresentElement(receiver!.Type))
            {
                InvalidateExposedValue(receiver, state);
            }

            return false;
        }

        var values = method.MethodKind == MethodKind.PropertyGet ? [] : ImmutableArray.Create(assignedValue);
        var result = AnalyzeMethodEffects(body, method, call, state,
            inputs: new FunctionInputs(receiver: receiver, constructedMethod: implementation, valueArguments: values),
            exceptional: exceptional);
        if (result is null)
        {
            result = UnknownCallEffects(call, state);
            if (receiver is not null)
            {
                InvalidateExposedValue(receiver, result);
            }

            if (assignedValue is not null)
            {
                InvalidateExposedValue(assignedValue, result);
            }
        }

        state.ReplaceWith(result);
        if (method.MethodKind == MethodKind.PropertyGet)
        {
            state.StoreSourceResult(call, state.Get(call), state.GetOrigins(call));
        }

        return true;
    }

    private void ApplyOperator(IOperation operation, IMethodSymbol symbol, QueryState state, ImmutableArray<IOperation?> operands,
        bool lifted, QueryState? exceptional)
    {
        if (lifted && operands.OfType<IOperation>().Any(operand => HasNullValue(operand, state)))
        {
            state.ForgetSourceResult(operation);
            return;
        }

        if (symbol.IsStatic)
        {
            ApplyTypeInitializer(symbol.ContainingType, state, exceptional);
        }

        var receiver = symbol.IsStatic ? null : operands[0];
        var arguments = symbol.IsStatic ? operands : operands.RemoveAt(0);
        if (TryGetSourceBody(symbol, out var method, out var body)
            && AnalyzeMethodEffects(body, method, operation, state,
                inputs: new FunctionInputs(receiver: receiver, constructedMethod: symbol, valueArguments: arguments),
                exceptional: exceptional) is { } result)
        {
            state.ReplaceWith(result);
        }
        else
        {
            state.Forget(operation);
            foreach (var operand in operands.OfType<IOperation>())
            {
                InvalidateExposedValue(operand, state);
            }
        }

        if (receiver is null)
        {
            state.StoreSourceResult(operation, state.Get(operation), state.GetOrigins(operation));
        }
        else
        {
            state.StoreSourceResult(operation, evaluator.InputEvidence(receiver, state), evaluator.InputOrigins(receiver, state));
        }
    }

    private static bool ReadsMember(IOperation target)
    {
        while (target.Parent is ITupleOperation or IDeclarationExpressionOperation)
        {
            target = target.Parent;
        }

        return target.Parent is not IAssignmentOperation assignment
            || assignment.Target != target || assignment is not (ISimpleAssignmentOperation or IDeconstructionAssignmentOperation);
    }

    private IEventSymbol? FieldLikeEventForSubscription(IEventReferenceOperation reference, IMethodSymbol? accessor, QueryState state)
    {
        var symbol = reference.Event;
        if (reference.Instance is { } instance && instance.Syntax is not BaseExpressionSyntax
            && QueryValue.DispatchesVirtually(accessor)
            && evaluator.ExactReceiverType(instance, state) is { } receiver
            && QueryValue.VirtualImplementation(receiver, accessor)?.AssociatedSymbol is IEventSymbol implementation)
        {
            symbol = implementation;
        }

        return evaluator.GetFieldLikeEvent(symbol);
    }

    private void ApplyDynamicMemberRead(IDynamicMemberReferenceOperation operation, IOperation receiver, QueryState state, QueryState? exceptional)
    {
        switch (evaluator.DynamicInstanceMember(receiver, operation.MemberName, state))
        {
            case IFieldSymbol field:
                ReadMember(operation, field, receiver, state);
                return;
            case IPropertySymbol property when ApplyAccessor(operation, property.GetMethod, receiver, state, exceptional: exceptional):
                return;
            case IPropertySymbol property when QueryValue.IsAutoProperty(property):
                ReadMember(operation, property, receiver, state);
                return;
        }

        InvalidateDynamicInput(receiver, state);
    }
}
