using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Modules;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Declarations;

internal static class NavigationProperties
{
    private const string MaybeNullAttribute = "System.Diagnostics.CodeAnalysis.MaybeNullAttribute";
    private const string NotNullAttribute = "System.Diagnostics.CodeAnalysis.NotNullAttribute";

    internal static IEnumerable<IPropertySymbol> PublicProperties(INamedTypeSymbol type)
    {
        var seen = new List<IPropertySymbol>();
        for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
            {
                if (property.IsStatic && !PersistenceSymbols.Equal(current, type))
                {
                    continue;
                }

                if (property.DeclaredAccessibility == Accessibility.Public && !seen.Any(other => Hides(other, property)))
                {
                    yield return property;
                }

                seen.Add(property);
            }
        }
    }

    internal static bool HasAdditionalProperties(IEnumerable<IPropertySymbol> properties)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        return properties.Any(property => property.IsStatic || property.IsIndexer || !names.Add(property.MetadataName));
    }

    internal static bool CanNavigate(IPropertySymbol property, bool generated) =>
        property.RefKind == RefKind.None && (generated || (!property.IsStatic && !property.IsIndexer));

    internal static bool IsNullableReference(IPropertySymbol property, PersistenceModule module, bool generated)
    {
        if (!CanNavigate(property, generated) || property.GetMethod is not { } getter)
        {
            return false;
        }

        var attributes = property.GetAttributes().Concat(getter.GetReturnTypeAttributes()).ToArray();
        return !HasAttribute(NotNullAttribute)
            && (property.NullableAnnotation == NullableAnnotation.Annotated || HasAttribute(MaybeNullAttribute));

        bool HasAttribute(string name) => attributes.Any(attribute => PersistenceSymbols.IsDefinition(attribute.AttributeClass, module.Type(name)));
    }

    private static bool Hides(IPropertySymbol derived, IPropertySymbol inherited) =>
        derived.MetadataName == inherited.MetadataName
        && derived.IsStatic == inherited.IsStatic
        && derived.RefKind == inherited.RefKind
        && PersistenceSymbols.Equal(derived.Type, inherited.Type)
        && derived.Parameters.Select(parameter => parameter.Type).SequenceEqual(
            inherited.Parameters.Select(parameter => parameter.Type), SymbolEqualityComparer.Default);
}
