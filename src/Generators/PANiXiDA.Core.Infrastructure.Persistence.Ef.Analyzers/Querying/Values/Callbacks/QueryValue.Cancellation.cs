using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private const string CancellationTokenType = "System.Threading.CancellationToken";
    private const string UnsafeRegisterMethod = "UnsafeRegister";

    internal bool IsCancellationRegistration(IMethodSymbol method) =>
        method.Name is nameof(CancellationToken.Register) or UnsafeRegisterMethod
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(CancellationTokenType));

    internal bool? CancellationRequested(IOperation receiver, QueryState state)
    {
        var token = module.Type(CancellationTokenType);
        var possible = InputOrigins(receiver, state).Select(origin => CancellationRequested(origin, token)).Distinct().Take(2).ToArray();
        return possible.Length == 1 ? possible[0] : null;
    }

    private static bool? CancellationRequested(IOperation origin, INamedTypeSymbol? token)
    {
        if (!PersistenceSymbols.IsDefinition(origin.Type, token))
        {
            return null;
        }

        return origin switch
        {
            IDefaultValueOperation => false,
            IObjectCreationOperation creation => creation.Arguments.IsEmpty
                ? false : PersistenceOperations.ConstantValue(creation.Arguments[0].Value) as bool?,
            IPropertyReferenceOperation { Property.Name: nameof(CancellationToken.None), Property.IsStatic: true } property
                when PersistenceSymbols.IsDefinition(property.Property.ContainingType, token) => false,
            _ => null
        };
    }

    private ImmutableArray<CallbackArgument> CancellationRegistrationArguments(InvocationTarget call, IMethodSymbol signature, QueryState state) =>
        [.. signature.Parameters.Select(parameter =>
        {
            var argument = parameter.Ordinal == 0 ? call.Argument(QueryParameterNames.State) : call.Receiver;
            return new CallbackArgument(InputEvidence(argument, state), InputOrigins(argument, state));
        })];
}
