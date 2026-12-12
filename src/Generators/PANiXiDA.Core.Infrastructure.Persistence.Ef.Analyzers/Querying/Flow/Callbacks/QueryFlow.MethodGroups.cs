using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void RecordDelegateCombination(IOperation combined, IOperation first, IOperation second, BinaryOperatorKind operation, QueryState state) =>
        state.RecordDelegateCombination(combined, evaluator.CallableOrigins(first, state), evaluator.CallableOrigins(second, state),
            operation == BinaryOperatorKind.Subtract);

    private void CaptureMethodReceiver(IMethodReferenceOperation reference, QueryState state, QueryState? exceptional, QueryState? observed)
    {
        if (reference.Instance is { } receiver)
        {
            Assign(state, reference, receiver);
        }
        else if (reference.Method.IsExtensionMethod && ReducedReceiver(reference) is { } bound)
        {
            ApplyEffects(bound, state, exceptional, observed);
            Assign(state, reference, bound);
        }
    }

    private IOperation? ReducedReceiver(IMethodReferenceOperation reference)
    {
        if (!functions.ReducedReceivers.TryGetValue(reference, out var receiver))
        {
            receiver = evaluator.ReducedMethodReceiver(reference, cancellationToken);
            functions.ReducedReceivers.Add(reference, receiver);
        }

        return receiver;
    }

    private bool HasBoundExtensionReceiver(IMethodReferenceOperation reference) =>
        reference.Method.IsExtensionMethod && ReducedReceiver(reference) is not null;

    private QueryState ApplyMethodGroup(IMethodReferenceOperation reference, IInvocationOperation call, QueryState state, bool bindArguments,
        Callback callback, QueryState? exceptional)
    {
        var effects = bindArguments ? state.Copy() : UnknownCallback(call, state, callback);
        var mutation = CollectionMutation(reference.Method);
        if (mutation != QueryGuarantees.None)
        {
            effects.InvalidateContents(state.GetOrigins(reference), mutation);
        }

        if (bindArguments)
        {
            var invocation = BindMethodGroup(call, reference);
            if (ApplyLazyInitialization(invocation, effects, exceptional))
            {
                return effects;
            }

            ApplyArrayMutation(invocation, effects, exceptional);
            ForgetReferenceArguments(call.Arguments, effects);
            ApplyInvocationEffects(invocation, effects, exceptional);
            if (!BindCollectionReference(invocation, effects) && effects.GetSourceResult(call) is null)
            {
                evaluator.StoreMethodGroupValue(invocation, effects);
            }

            if (evaluator.IsDeferredCallbackApi(reference.Method) || evaluator.HasDeferredSecondarySources(reference.Method)
                || evaluator.IsAsyncSequenceTerminal(reference.Method) || evaluator.RunsCallbackAsTask(reference.Method)
                || evaluator.IsChunk(reference.Method) || evaluator.ProducesTupleElements(reference.Method))
            {
                if (!functions.DeferredMethods.TryGetValue(call, out var references))
                {
                    references = [];
                    functions.DeferredMethods.Add(call, references);
                }

                references.Add(reference);
            }
        }

        return effects;
    }

    private QueryValue.InvocationTarget BindMethodGroup(IInvocationOperation call, IMethodReferenceOperation reference) =>
        new(call, reference, HasBoundExtensionReceiver(reference));
}
