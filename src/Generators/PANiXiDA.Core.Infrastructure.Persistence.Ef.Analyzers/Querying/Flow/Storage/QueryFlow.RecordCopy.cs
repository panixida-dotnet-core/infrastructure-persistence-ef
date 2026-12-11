using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void ApplyRecordCopy(IInvocationOperation call, IMethodSymbol clone, IOperation source, QueryState state, QueryState? exceptional)
    {
        state.Forget(call);
        var dispatches = !clone.ContainingType.IsSealed && QueryValue.DispatchesVirtually(clone);
        var dispatched = dispatches && evaluator.ExactReceiverType(source, state) is { } receiver
            ? QueryValue.VirtualImplementation(receiver, clone) : null;
        var type = (dispatched ?? clone).ContainingType;
        var opaqueCopy = dispatches && dispatched is null;
        var constructor = type.InstanceConstructors.FirstOrDefault(candidate => candidate.Parameters.Length == 1
            && candidate.Parameters[0].RefKind == RefKind.None && SymbolEqualityComparer.Default.Equals(candidate.Parameters[0].Type, type));
        if (constructor is { IsImplicitlyDeclared: true })
        {
            state.CopyMemberValues(evaluator.InputOrigins(source, state), call);
        }
        else
        {
            state.ForgetMemberValues(call);
            QueryState? copied = null;
            if (TryGetSourceBody(constructor, out var method, out var body))
            {
                copied = AnalyzeMethodEffects(body, method, call, state,
                    inputs: new FunctionInputs(receiver: call, constructedMethod: constructor, valueArguments: [source]),
                    exceptional: exceptional);
            }

            if (copied is null)
            {
                opaqueCopy = true;
            }
            else
            {
                state.ReplaceWith(copied);
            }
        }

        if (opaqueCopy)
        {
            InvalidateExposedValue(source, state);
        }
    }
}
