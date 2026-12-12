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
        state.ForgetMemberValues(call);
        var copied = ApplyRecordCopyConstructor(type, call, source, state, exceptional);
        if (!copied || (dispatches && dispatched is null))
        {
            InvalidateExposedValue(source, state);
        }
    }

    private bool ApplyRecordCopyConstructor(INamedTypeSymbol type, IInvocationOperation call, IOperation source,
        QueryState state, QueryState? exceptional)
    {
        var constructor = type.InstanceConstructors.FirstOrDefault(candidate => candidate.Parameters.Length == 1
            && candidate.Parameters[0].RefKind == RefKind.None && SymbolEqualityComparer.Default.Equals(candidate.Parameters[0].Type, type));
        if (constructor is { IsImplicitlyDeclared: true })
        {
            var copiedBase = type.BaseType is not { IsRecord: true } baseType || ApplyRecordCopyConstructor(baseType, call, source, state, exceptional);
            state.CopyMemberValues(evaluator.InputOrigins(source, state), call, declaringType: type);
            return copiedBase;
        }

        if (!TryGetSourceBody(constructor, out var method, out var body)
            || AnalyzeMethodEffects(body, method, call, state,
                inputs: new FunctionInputs(receiver: call, constructedMethod: constructor, valueArguments: [source]),
                exceptional: exceptional) is not { } copied)
        {
            return false;
        }

        state.ReplaceWith(copied);
        return true;
    }
}
