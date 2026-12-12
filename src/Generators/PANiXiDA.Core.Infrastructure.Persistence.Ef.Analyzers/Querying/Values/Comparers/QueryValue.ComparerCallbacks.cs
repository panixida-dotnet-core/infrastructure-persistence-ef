using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    internal IEnumerable<ComparerCallback> ComparerCallbacks(InvocationTarget call, IArgumentOperation comparer, QueryState state)
    {
        var parameter = call.Parameter(comparer)!;
        var equality = IsEqualityComparer(parameter);
        var comparesOnly = IsSpanComparison(call.Method) || IsSpanSearch(call.Method) || call.Method.Name == QueryMemberNames.Replace
            || call.Method.Name is nameof(Enumerable.Contains) or QueryMemberNames.ContainsAsync or nameof(Enumerable.SequenceEqual) or SequenceEqualAsyncMethod;
        var hashesOnly = equality && !comparesOnly && KnownElementCount(call.Source) == 1 && !HasDeferredSecondarySources(call.Method);
        var contract = call.Method is { Name: nameof(Array.BinarySearch), TypeArguments.Length: 2 } && IsMemoryExtension(call.Method)
            ? ConstructContract(ComparerContract, call.Method.TypeArguments[0]) : parameter.Type;
        return ComparerCallbacks(InputOrigins(comparer, state), state, equality, comparesOnly, hashesOnly, contract);
    }

    internal IEnumerable<ComparerCallback> ComparerCallbacks(IEnumerable<IOperation> comparerOrigins, QueryState state, bool equality,
        bool comparesOnly = false, bool hashesOnly = false, ITypeSymbol? comparerContract = null)
    {
        var factoryType = module.Type(equality ? QueryMetadataNames.EqualityComparer : ComparerType);
        var contractType = module.Type(equality ? EqualityComparerContract : ComparerContract);
        var nonGenericContract = equality ? null : module.Type(QueryMetadataNames.IComparer);
        foreach (var origin in comparerOrigins)
        {
            if (origin is IInvocationOperation { TargetMethod: { Name: nameof(Comparer<>.Create), IsStatic: true } method } factory
                && PersistenceSymbols.IsDefinition(method.ContainingType, factoryType))
            {
                foreach (var callback in FactoryComparerCallbacks(factory, state, comparesOnly, hashesOnly))
                {
                    yield return callback;
                }

                continue;
            }

            foreach (var callback in ImplementedComparerCallbacks(origin, (contractType, nonGenericContract, comparerContract), comparesOnly, hashesOnly))
            {
                yield return callback;
            }
        }
    }

    private IEnumerable<ComparerCallback> FactoryComparerCallbacks(IInvocationOperation factory, QueryState state, bool comparesOnly, bool hashesOnly)
    {
        foreach (var argument in factory.Arguments.Where(argument => (!comparesOnly || argument.Parameter!.Ordinal == 0)
            && (!hashesOnly || argument.Parameter!.Ordinal == 1)))
        {
            foreach (var callback in CallableOrigins(argument, state))
            {
                yield return new ComparerCallback(callback);
            }
        }
    }

    private IEnumerable<ComparerCallback> ImplementedComparerCallbacks(IOperation origin,
        (INamedTypeSymbol? Generic, INamedTypeSymbol? Nongeneric, ITypeSymbol? Required) comparer, bool comparesOnly, bool hashesOnly)
    {
        if (origin.Type is not INamedTypeSymbol type || (!type.IsSealed && origin is not IObjectCreationOperation))
        {
            yield break;
        }

        var contracts = type.AllInterfaces.Where(contract => comparer.Required is null
            ? PersistenceSymbols.IsDefinition(contract, comparer.Generic) || PersistenceSymbols.IsDefinition(contract, comparer.Nongeneric)
            : PersistenceSymbols.Equal(contract, comparer.Required));
        foreach (var member in contracts.SelectMany(contract => contract.GetMembers().OfType<IMethodSymbol>()))
        {
            var applicable = member.Name == nameof(object.GetHashCode) ? !comparesOnly : !hashesOnly;
            if (applicable && type.FindImplementationForInterfaceMember(member) is IMethodSymbol implementation
                && SourceHelper(implementation, dispatchResolved: true) is not null)
            {
                yield return new ComparerCallback(origin, implementation);
            }
        }
    }

    private IMethodSymbol? CallbackSignature(ITypeSymbol? type)
    {
        if (type is INamedTypeSymbol { TypeArguments.Length: 1 } expression
            && PersistenceSymbols.IsDefinition(expression, module.Type(QueryMetadataNames.Expression)))
        {
            type = expression.TypeArguments[0];
        }

        return (type as INamedTypeSymbol)?.DelegateInvokeMethod;
    }

    internal readonly struct DefaultComparerCallback(IMethodSymbol method, ImmutableArray<(int Index, ISymbol? Member)> components, bool isBaseCall = false)
    {
        internal IMethodSymbol Method { get; } = method;
        internal ImmutableArray<(int Index, ISymbol? Member)> Components { get; } = components;
        internal bool IsBaseCall { get; } = isBaseCall;
    }

    internal readonly struct ComparerCallback(IOperation operation, IMethodSymbol? method = null)
    {
        internal IOperation Operation { get; } = operation;
        internal IMethodSymbol? Method { get; } = method;
    }
}
