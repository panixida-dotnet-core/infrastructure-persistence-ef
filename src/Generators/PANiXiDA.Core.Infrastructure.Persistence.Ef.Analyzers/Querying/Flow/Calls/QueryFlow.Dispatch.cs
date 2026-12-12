using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private const string RecordCloneMethod = "<Clone>$";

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
            && method.Name == RecordCloneMethod && method.ContainingType.IsRecord)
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
}
