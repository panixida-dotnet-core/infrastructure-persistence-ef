using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Conventions;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Declarations;

internal sealed partial class PersistenceDeclarations
{
    private const string IdentifierProperty = "Id";

    private void CheckNavigations(TypeDeclarationSyntax declaration)
    {
        if (!module.HasDomain)
        {
            return;
        }

        var aggregateNames = new HashSet<string>(module.Aggregates.Select(type => type.Name), StringComparer.Ordinal);
        var models = module.ReadDatabaseModels.ToLookup(type => type.Name, StringComparer.Ordinal);
        var properties = PublicProperties(_type).ToArray();
        foreach (var name in properties.Select(property => property.Name))
        {
            if (name.Length <= 2 || !name.EndsWith(IdentifierProperty, StringComparison.Ordinal))
            {
                continue;
            }

            var aggregate = name.Substring(0, name.Length - 2);
            if (!aggregateNames.Contains(aggregate))
            {
                continue;
            }

            var principals = models[aggregate + PersistenceConventions.ReadDbModelSuffix].Take(2).ToArray();
            var relationship = $"'{_type.Name}.{name}'";
            if (principals.Length != 1)
            {
                Report(PersistenceRules.Navigations, declaration,
                    $"{relationship} must identify one '{aggregate}ReadDbModel' in '{module.AssemblyName}'.");
                continue;
            }

            var principal = principals[0];
            var references = properties.Where(property => PersistenceSymbols.Equal(property.Type, principal)).ToArray();
            if (references.Length != 1 || references[0].NullableAnnotation != NullableAnnotation.Annotated)
            {
                Report(PersistenceRules.Navigations, declaration,
                    $"{relationship} must have one nullable reference navigation to '{principal.Name}'.");
            }

            var collection = module.Compilation.GetSpecialType(SpecialType.System_Collections_Generic_ICollection_T);
            if (!PublicProperties(principal).Any(property => property.Type.AllInterfaces.Prepend(property.Type)
                .OfType<INamedTypeSymbol>().Any(contract => PersistenceSymbols.IsDefinition(contract, collection)
                    && PersistenceSymbols.Equal(contract.TypeArguments[0], _type))))
            {
                Report(PersistenceRules.Navigations, declaration,
                    $"'{principal.Name}' must have an ICollection<{_type.Name}> navigation for {relationship}.");
            }
        }
    }

    private static IEnumerable<IPropertySymbol> PublicProperties(INamedTypeSymbol type)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
            {
                if (!property.IsStatic && !property.IsIndexer && property.DeclaredAccessibility == Accessibility.Public && seen.Add(property.Name))
                {
                    yield return property;
                }
            }
        }
    }
}
