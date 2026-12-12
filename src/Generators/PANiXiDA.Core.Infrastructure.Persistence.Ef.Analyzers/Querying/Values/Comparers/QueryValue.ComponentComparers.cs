using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private const string CombineMember = "Combine";

    internal bool HashesArguments(IMethodSymbol method) =>
        method is { Name: CombineMember, IsStatic: true } or { Name: nameof(List<>.Add), IsStatic: false, Arity: 1 }
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.HashCode));

    internal IEnumerable<DefaultComparerCallback> ArgumentHashMethods(IArgumentOperation argument, QueryState state)
    {
        var type = ExactReceiverType(argument.Value, state) ?? ResolveTypeParameter(argument.Value.Type!) as INamedTypeSymbol;
        return type is null ? [] : DefaultComponentComparers(type, hashes: true, compares: false, ordered: false);
    }

    private IEnumerable<DefaultComparerCallback> DefaultComponentComparers(INamedTypeSymbol type, bool hashes, bool compares, bool ordered,
        ImmutableArray<(int Index, ISymbol? Member)> components = default, ImmutableHashSet<INamedTypeSymbol>? records = null, bool isBaseCall = false)
    {
        if (components.IsDefault)
        {
            components = [];
        }

        if (type.IsTupleType)
        {
            return type.TupleElements.SelectMany((field, index) => ResolveTypeParameter(field.Type) is INamedTypeSymbol element
                ? DefaultComponentComparers(element, hashes, compares, ordered, components.Add((index, null)), records) : []);
        }

        if (type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T && type.TypeArguments[0] is INamedTypeSymbol underlying)
        {
            return DefaultComponentComparers(underlying, hashes, compares, ordered, components, records);
        }

        var methods = ordered ? DefaultComparisonMethods(type, compares) : DefaultEqualityMethods(type, hashes, compares);
        var callbacks = methods.Select(method => new DefaultComparerCallback(method, components, isBaseCall));
        return !ordered && type.IsRecord && records?.Contains(type.OriginalDefinition) != true
            ? callbacks.Concat(RecordComponentComparers(type, hashes, compares, components, records)) : callbacks;
    }

    private IEnumerable<IMethodSymbol> DefaultComparisonMethods(INamedTypeSymbol type, bool compares) =>
        compares && SourceComparisonMethod(type) is { } comparison ? [comparison] : [];

    private IEnumerable<DefaultComparerCallback> RecordComponentComparers(INamedTypeSymbol type, bool hashes, bool compares,
        ImmutableArray<(int Index, ISymbol? Member)> components, ImmutableHashSet<INamedTypeSymbol>? records)
    {
        hashes &= type.GetMembers(nameof(object.GetHashCode)).OfType<IMethodSymbol>().Any(method => method is { IsImplicitlyDeclared: true, Parameters.IsEmpty: true });
        compares &= type.GetMembers(nameof(object.Equals)).OfType<IMethodSymbol>().Any(method => method is { IsImplicitlyDeclared: true, Parameters.Length: 1 }
            && SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, type));
        if (!hashes && !compares)
        {
            yield break;
        }

        records = (records ?? ImmutableHashSet.Create<INamedTypeSymbol>(SymbolEqualityComparer.Default)).Add(type.OriginalDefinition);
        var parent = type.BaseType!;
        if (parent.IsRecord)
        {
            foreach (var callback in DefaultComponentComparers(parent, hashes, compares, ordered: false, components, records, isBaseCall: true))
            {
                yield return callback;
            }
        }

        foreach (var field in type.GetMembers().OfType<IFieldSymbol>())
        {
            if (!field.IsStatic && ResolveTypeParameter(field.Type) is INamedTypeSymbol element)
            {
                var member = field.AssociatedSymbol as IPropertySymbol ?? (ISymbol)field;
                foreach (var callback in DefaultComponentComparers(element, hashes, compares, ordered: false, components.Add((-1, member)), records))
                {
                    yield return callback;
                }
            }
        }
    }
}
