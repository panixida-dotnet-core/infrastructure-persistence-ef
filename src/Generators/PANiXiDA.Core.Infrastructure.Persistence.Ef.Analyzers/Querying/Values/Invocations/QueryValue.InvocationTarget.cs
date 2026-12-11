using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    internal readonly struct InvocationTarget(IInvocationOperation operation, IMethodReferenceOperation? reference = null, bool reducedExtension = false)
    {
        internal IInvocationOperation Operation { get; } = operation;

        internal IMethodSymbol Method => reference?.Method ?? Operation.TargetMethod;

        internal IOperation? Receiver
        {
            get
            {
                if (reference is null)
                {
                    return Operation.Instance;
                }

                return reference.Instance is not null || reducedExtension ? reference : null;
            }
        }

        internal IOperation? Source => Receiver ?? Argument(0);

        internal IArgumentOperation? SecondInput => Argument(Receiver is null ? 1 : 0);

        internal bool UsesBaseReceiver
        {
            get
            {
                var syntax = reference?.Syntax ?? Operation.Syntax;
                var access = syntax is InvocationExpressionSyntax invocation ? invocation.Expression : syntax;
                return access is MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax };
            }
        }

        internal IArgumentOperation? Argument(int ordinal) =>
            Operation.Arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == ordinal);

        internal IArgumentOperation? Argument(string name)
        {
            var offset = reducedExtension ? 1 : 0;
            return Method.Parameters.FirstOrDefault(parameter => parameter.Name == name) is { } parameter
                ? Argument(parameter.Ordinal - offset) : null;
        }

        internal IParameterSymbol? Parameter(IArgumentOperation argument)
        {
            if (argument.Parameter is not { Ordinal: var ordinal })
            {
                return null;
            }

            return Method.Parameters[ordinal + (reducedExtension ? 1 : 0)];
        }
    }
}
