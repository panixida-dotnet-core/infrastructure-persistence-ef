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
    private const string CancellationTokenSourceType = "System.Threading.CancellationTokenSource";
    private const string CancellationTokenRegistrationType = "System.Threading.CancellationTokenRegistration";
    private const string TimeoutType = "System.Threading.Timeout";
    private const string CancelAsyncMethod = "CancelAsync";
    private const string UnsafeRegisterMethod = "UnsafeRegister";
    private const string UnregisterMethod = "Unregister";

    internal bool IsCancellationRegistration(IMethodSymbol method) =>
        method.Name is nameof(CancellationToken.Register) or UnsafeRegisterMethod
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(CancellationTokenType));

    internal bool IsSynchronousCancellation(IMethodSymbol method) =>
        method.Name == nameof(CancellationTokenSource.Cancel)
        && IsCancellationSource(method.ContainingType);

    internal bool SchedulesCancellation(IMethodSymbol method) =>
        method.Name is nameof(CancellationTokenSource.CancelAfter) or CancelAsyncMethod
        && IsCancellationSource(method.ContainingType);

    internal bool DisablesCancellationTimer(InvocationTarget call, QueryState state)
    {
        if (call.Method.Name != nameof(CancellationTokenSource.CancelAfter))
        {
            return false;
        }

        var delays = InputOrigins(call.Argument(0), state);
        return delays.Count > 0 && delays.All(IsInfiniteDelay);
    }

    private bool IsInfiniteDelay(IOperation delay) =>
        PersistenceOperations.IntConstant(delay) == Timeout.Infinite
        || delay is IFieldReferenceOperation { Field.Name: nameof(Timeout.InfiniteTimeSpan) } field
            && PersistenceSymbols.IsDefinition(field.Field.ContainingType, module.Type(TimeoutType));

    internal bool IsLinkedCancellationSource(IMethodSymbol method) =>
        method.Name == nameof(CancellationTokenSource.CreateLinkedTokenSource)
        && IsCancellationSource(method.ContainingType);

    internal bool IsCancellationSource(ITypeSymbol? type) =>
        PersistenceSymbols.IsDefinition(type, module.Type(CancellationTokenSourceType));

    internal bool IsCancellationToken(ITypeSymbol? type) =>
        PersistenceSymbols.IsDefinition(type, module.Type(CancellationTokenType));

    internal bool IsCancellationTokenCollection(ITypeSymbol? type) => type switch
    {
        IArrayTypeSymbol { Rank: 1 } array => IsCancellationToken(array.ElementType),
        INamedTypeSymbol { TypeArguments.Length: 1 } named => IsCancellationToken(named.TypeArguments[0]) && IsSpan(type),
        _ => false
    };

    internal bool ReleasesCancellationRegistration(IMethodSymbol method) =>
        method.Parameters.IsEmpty
        && method.Name is nameof(CancellationTokenRegistration.Dispose) or UnregisterMethod or QueryMemberNames.DisposeAsync
        && (PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(CancellationTokenRegistrationType))
            || method.Name == nameof(CancellationTokenSource.Dispose) && IsCancellationSource(method.ContainingType));

    internal ImmutableHashSet<IOperation> CancellationRegistrationSources(ImmutableHashSet<IOperation> tokens, QueryState state) =>
        [.. tokens.OfType<IPropertyReferenceOperation>()
            .Where(property => property.Property.Name == nameof(CancellationTokenSource.Token)
                && IsCancellationSource(property.Property.ContainingType))
            .SelectMany(property => InputOrigins(property.Instance, state))];

    internal IEnumerable<(ImmutableHashSet<IOperation> Tokens, bool Optional)> LinkedCancellationTokens(InvocationTarget call, QueryState state)
    {
        foreach (var argument in call.Operation.Arguments)
        {
            var origins = InputOrigins(argument, state);
            if (IsCancellationToken(argument.Value.Type))
            {
                yield return (origins, false);
                continue;
            }

            foreach (var token in origins.SelectMany(state.ArrayElements))
            {
                yield return (state.GetOrigins(token), origins.Count != 1);
            }
        }
    }

    internal bool? CancellationRequested(ImmutableHashSet<IOperation> origins)
    {
        var token = module.Type(CancellationTokenType);
        var possible = origins.Select(origin => CancellationRequested(origin, token)).Distinct().Take(2).ToArray();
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
