using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    internal IEnumerable<DefaultComparerCallback> DefaultComparerMethods(InvocationTarget call, QueryState state)
    {
        var name = call.Method.Name;
        var count = KnownElementCount(call.Source);
        foreach (var callback in DefaultOrderingComparers(call, state, count))
        {
            yield return callback;
        }

        var collectionType = CollectionEqualitySearchType(call.Method);
        var equalityType = collectionType ?? KeyedEqualityType(call) ?? (UsesDefaultEquality(name, call.Method) ? call.Method.TypeArguments[0] : null);
        if (equalityType is null || (count == 0 && !HasDeferredSecondarySources(call.Method))
            || ResolveTypeParameter(equalityType) is not INamedTypeSymbol type || !UsesDefaultComparer(call, state, equality: true))
        {
            yield break;
        }

        if (collectionType is not null && (PersistenceOperations.IntConstant(call.Argument(QueryParameterNames.Count)?.Value) == 0
            || PersistenceOperations.IsNullConstant(call.SecondInput!.Value)))
        {
            yield break;
        }

        var comparesOnly = collectionType is not null || IsSpanComparison(call.Method)
            || name is nameof(Enumerable.Contains) or QueryMemberNames.ContainsAsync or nameof(Enumerable.SequenceEqual) or SequenceEqualAsyncMethod;
        foreach (var callback in DefaultComponentComparers(type, hashes: !comparesOnly,
            compares: comparesOnly || count != 1 || HasDeferredSecondarySources(call.Method), ordered: false))
        {
            yield return callback;
        }
    }

    internal IEnumerable<DefaultComparerCallback> DefaultReplacementComparers(InvocationTarget call, QueryState state) =>
        ResolveTypeParameter(call.Method.TypeArguments[0]) is INamedTypeSymbol type && UsesDefaultComparer(call, state, equality: true)
            ? DefaultComponentComparers(type, hashes: false, compares: true, ordered: false) : [];

    internal IEnumerable<DefaultComparerCallback> DirectDefaultComparerMethods(InvocationTarget call, IArgumentOperation first, QueryState state)
    {
        var method = call.Method;
        var hashes = method is { Name: nameof(object.GetHashCode), Parameters.Length: 1 };
        var ordered = method is { Name: nameof(System.Collections.IComparer.Compare), Parameters.Length: 2 };
        var equals = method is { Name: nameof(object.Equals), Parameters.Length: 2 };
        if (method.IsStatic || (!hashes && !ordered && !equals) || call.Receiver is not { } receiver)
        {
            yield break;
        }

        var factory = module.Type(ordered ? ComparerType : QueryMetadataNames.EqualityComparer);
        var generic = module.Type(ordered ? ComparerContract : EqualityComparerContract);
        var nongeneric = module.Type(ordered ? QueryMetadataNames.IComparer : QueryMetadataNames.IEqualityComparer);
        if (!PersistenceSymbols.IsDefinition(method.ContainingType, factory) && !PersistenceSymbols.IsDefinition(method.ContainingType, generic)
            && !PersistenceSymbols.IsDefinition(method.ContainingType, nongeneric))
        {
            yield break;
        }

        foreach (var origin in InputOrigins(receiver, state).OfType<IPropertyReferenceOperation>())
        {
            if (!IsDefaultComparer(origin, factory) || ResolveTypeParameter(origin.Property.ContainingType.TypeArguments[0]) is not INamedTypeSymbol declared)
            {
                continue;
            }

            var actual = ExactReceiverType(first.Value, state);
            foreach (var callback in ResolveDirectComparerMethods(declared, actual, hashes, ordered))
            {
                yield return callback;
            }
        }
    }

    private IEnumerable<DefaultComparerCallback> ResolveDirectComparerMethods(INamedTypeSymbol declared, INamedTypeSymbol? actual,
        bool hashes, bool ordered)
    {
        foreach (var callback in DefaultComponentComparers(hashes && actual is not null ? actual : declared, hashes, !hashes, ordered))
        {
            var implementation = !callback.IsBaseCall && callback.Components.IsDefaultOrEmpty && actual is not null
                ? VirtualImplementation(actual, callback.Method) : null;
            yield return implementation is null ? callback : new DefaultComparerCallback(implementation, callback.Components);
        }
    }

    private IEnumerable<IMethodSymbol> DefaultEqualityMethods(INamedTypeSymbol type, bool hashes, bool compares)
    {
        if (hashes && SourceEqualityCallback(ObjectVirtualMethod(type, nameof(object.GetHashCode), parameterCount: 0)) is { } hash)
        {
            yield return hash;
        }

        if (compares)
        {
            var contract = ConstructContract(QueryMetadataNames.IEquatable, type);
            var member = InterfaceMethod(contract, nameof(object.Equals));
            var equals = member is not null && type.FindImplementationForInterfaceMember(member) is IMethodSymbol implementation
                ? implementation : ObjectVirtualMethod(type, nameof(object.Equals), parameterCount: 1);
            if (SourceEqualityCallback(equals) is { } callback)
            {
                yield return callback;
            }
        }
    }

    private IMethodSymbol? SourceEqualityCallback(IMethodSymbol? method) =>
        method is { IsImplicitlyDeclared: false } && SourceHelper(method, dispatchResolved: true) is not null ? method : null;
}
