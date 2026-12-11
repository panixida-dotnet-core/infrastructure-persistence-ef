using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private bool CanCompareInOrder(InvocationTarget call, int? count, bool binarySearch)
    {
        if (binarySearch)
        {
            return BinarySearchCanCompare(call);
        }

        if (call.Method.Name == SequenceCompareToMethod)
        {
            return count is not 0;
        }

        var rangeLength = call.Argument(QueryParameterNames.Count) ?? call.Argument(QueryParameterNames.Length);
        return count is not < 2 && PersistenceOperations.IntConstant(rangeLength?.Value) is not < 2;
    }

    private IEnumerable<DefaultComparerCallback> DefaultOrderingComparers(InvocationTarget call, QueryState state, int? count)
    {
        var method = call.Method;
        var name = method.Name;
        var binarySearch = name == nameof(Array.BinarySearch);
        if (!CanCompareInOrder(call, count, binarySearch))
        {
            yield break;
        }

        IEnumerable<INamedTypeSymbol> genericTypes;
        if (method.ContainingType.SpecialType == SpecialType.System_Array && !method.IsGenericMethod && (binarySearch || name == nameof(Array.Sort)))
        {
            var comparer = call.Argument(QueryParameterNames.Comparer);
            var origins = InputOrigins(comparer, state);
            foreach (var callback in LegacyArrayOrderingComparers(call, state, binarySearch, comparer is not null, origins))
            {
                yield return callback;
            }

            var factory = module.Type(ComparerType);
            genericTypes = origins.OfType<IPropertyReferenceOperation>().Where(origin => IsDefaultComparer(origin, factory))
                .Select(origin => ResolveTypeParameter(origin.Property.ContainingType.TypeArguments[0]))
                .OfType<INamedTypeSymbol>().Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        }
        else if (DefaultOrderingType(call) is { } declared && ResolveTypeParameter(declared) is INamedTypeSymbol type
            && UsesDefaultComparer(call, state, equality: false))
        {
            genericTypes = [type];
        }
        else
        {
            yield break;
        }

        foreach (var comparisonType in genericTypes)
        {
            foreach (var callback in DefaultComponentComparers(comparisonType, hashes: false, compares: true, ordered: true))
            {
                yield return callback;
            }
        }
    }

    private IEnumerable<DefaultComparerCallback> LegacyArrayOrderingComparers(InvocationTarget call, QueryState state, bool binarySearch,
        bool explicitComparer, ImmutableHashSet<IOperation> origins)
    {
        if (!explicitComparer || origins.Any(origin => PersistenceOperations.IsNullConstant(origin) || IsLegacyDefaultComparer(origin)))
        {
            var minimumCount = binarySearch ? 1 : 2;
            var types = InputOrigins(call.Source, state).Where(origin => (KnownElementCount(origin) ?? minimumCount) >= minimumCount)
                .SelectMany(origin => state.CopiedElementOrigins(origin).Prepend(origin))
                .Select(origin => origin.Type).OfType<IArrayTypeSymbol>()
                .Where(type => type.Rank == 1).Select(type => ResolveTypeParameter(type.ElementType)).OfType<INamedTypeSymbol>()
                .Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var arrayElement in types)
            {
                if (SourceComparisonMethod(arrayElement, nongenericOnly: true) is { } comparison)
                {
                    yield return new DefaultComparerCallback(comparison, []);
                }
            }
        }

    }

    private IMethodSymbol? SourceComparisonMethod(INamedTypeSymbol type, bool nongenericOnly = false)
    {
        var generic = nongenericOnly ? null : ConstructContract(QueryMetadataNames.GenericIComparable, type);
        var nongeneric = module.Type(QueryMetadataNames.IComparable);
        var contract = generic is not null && type.AllInterfaces.Any(implemented => PersistenceSymbols.Equal(implemented, generic))
            ? generic : nongeneric;
        var member = InterfaceMethod(contract, nameof(System.IComparable.CompareTo));
        var implementation = VirtualImplementation(type, member);
        return SourceHelper(implementation, dispatchResolved: true) is null ? null : implementation;
    }

    private ITypeSymbol? DefaultOrderingType(InvocationTarget call)
    {
        var method = call.Method;
        var name = method.Name;
        if (name == SequenceCompareToMethod && IsSpanComparison(method))
        {
            return method.TypeArguments[0];
        }

        if (IsLinq(method.ContainingType) && (IsLinqOrdering(name) || IsOrderingExtremum(name))
            && !method.Parameters.Any(parameter => parameter.Name == SelectorParameter))
        {
            return method.TypeArguments.IsEmpty ? null : method.TypeArguments[method.TypeArguments.Length - 1];
        }

        if (name is not (nameof(Array.Sort) or nameof(Array.BinarySearch)) || !IsCollectionCallbackApi(method)
            || method.Parameters.Any(parameter => parameter.Type.TypeKind == TypeKind.Delegate)
            || (name == nameof(Array.BinarySearch) && IsMemoryExtension(method)))
        {
            return null;
        }

        return method.ContainingType.TypeArguments.FirstOrDefault() ?? method.TypeArguments.FirstOrDefault();
    }

    private bool BinarySearchCanCompare(InvocationTarget call)
    {
        var length = call.Argument(QueryParameterNames.Count) ?? call.Argument(QueryParameterNames.Length);
        return PersistenceOperations.IntConstant(length?.Value) is not 0 && KnownElementCount(call.Source) is not 0;
    }
}
