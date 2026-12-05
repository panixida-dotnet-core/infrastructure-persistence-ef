using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

internal sealed partial class PersistenceDeclarations
{
    private void CheckNavigations(TypeDeclarationSyntax declaration)
    {
        if (module.Aggregates.IsDefault)
        {
            return;
        }

        var aggregateNames = new HashSet<string>(module.Aggregates.Select(type => type.Name), StringComparer.Ordinal);
        var models = module.ReadDatabaseModels.ToLookup(type => type.Name, StringComparer.Ordinal);
        var properties = PublicProperties(_type).ToArray();
        foreach (var foreignKey in properties)
        {
            if (foreignKey.Name.Length <= 2 || !foreignKey.Name.EndsWith("Id", StringComparison.Ordinal))
            {
                continue;
            }

            var aggregate = foreignKey.Name.Substring(0, foreignKey.Name.Length - 2);
            if (!aggregateNames.Contains(aggregate))
            {
                continue;
            }

            var principals = models[aggregate + PersistenceSymbols.ReadDbModelSuffix].Take(2).ToArray();
            var relationship = $"'{_type.Name}.{foreignKey.Name}'";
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
