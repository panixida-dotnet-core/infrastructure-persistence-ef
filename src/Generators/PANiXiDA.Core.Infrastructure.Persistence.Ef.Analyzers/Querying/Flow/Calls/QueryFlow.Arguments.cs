using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private static ImmutableArray<IArgumentOperation> CallArguments(IOperation call) => call.Kind switch
    {
        OperationKind.Invocation => ((IInvocationOperation)call).Arguments,
        OperationKind.ObjectCreation => ((IObjectCreationOperation)call).Arguments,
        OperationKind.PropertyReference => ((IPropertyReferenceOperation)call).Arguments,
        _ => []
    };

    private static IEnumerable<(IParameterSymbol Parameter, IArgumentOperation Argument)> BoundArguments(IMethodSymbol method, IOperation call)
    {
        foreach (var argument in CallArguments(call))
        {
            if (argument.Parameter is { Ordinal: var index } && index < method.Parameters.Length)
            {
                yield return (method.Parameters[index], argument);
            }
        }
    }

    private QueryState UnknownCallEffects(IOperation call, QueryState state)
    {
        var result = state.Copy();
        result.Forget(call);
        var arguments = CallArguments(call);
        ForgetReferenceArguments(arguments, result);
        foreach (var argument in arguments)
        {
            InvalidateExposedValue(argument, result);
        }

        return result;
    }
}
