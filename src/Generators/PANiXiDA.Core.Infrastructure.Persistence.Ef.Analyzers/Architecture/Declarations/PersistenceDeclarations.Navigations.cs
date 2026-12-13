using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Modules;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Conventions;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Declarations;

internal sealed partial class PersistenceDeclarations
{
    private const string IdentifierProperty = "Id";

    internal static void AnalyzeNavigations(SymbolAnalysisContext context, PersistenceModule module)
    {
        if (context.Symbol is INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false } type
            && module.HasDomain && module.BaseType(type, PersistenceMetadataNames.ReadDbModel) is not null)
        {
            new PersistenceDeclarations(context, module).CheckNavigations();
        }
    }

    private void CheckNavigations()
    {
        var authored = Declarations().FirstOrDefault(declaration =>
            NavigationSource.IsAuthored(declaration.SyntaxTree, module.Options, context.CancellationToken));
        var generated = authored is null || context.IsGeneratedCode || NavigationSource.HasGeneratedAttribute(_type, module.Compilation);
        var properties = NavigationProperties.PublicProperties(_type).ToArray();
        if (generated && !NavigationProperties.HasAdditionalProperties(properties))
        {
            return;
        }

        CheckRelationships(authored ?? Declarations().First(), properties, generated);
    }

    private void CheckRelationships(TypeDeclarationSyntax declaration, IPropertySymbol[] properties, bool generated)
    {
        var aggregateNames = new HashSet<string>(module.Aggregates.Select(type => type.MetadataName), StringComparer.Ordinal);
        var models = module.ReadDatabaseModels.ToLookup(type => type.MetadataName, StringComparer.Ordinal);
        foreach (var name in properties.Select(property => property.MetadataName).Distinct(StringComparer.Ordinal))
        {
            if (name.Length <= IdentifierProperty.Length || !name.EndsWith(IdentifierProperty, StringComparison.Ordinal))
            {
                continue;
            }

            var aggregate = name.Substring(0, name.Length - IdentifierProperty.Length);
            if (!aggregateNames.Contains(aggregate))
            {
                continue;
            }

            var principals = models[aggregate + PersistenceConventions.ReadDbModelSuffix].Take(2).ToArray();
            var relationship = $"'{_type.Name}.{name}'";
            if (principals.Length != 1)
            {
                Report(PersistenceRules.Navigations, declaration,
                    $"{relationship} must identify one '{aggregate}{PersistenceConventions.ReadDbModelSuffix}' in '{module.AssemblyName}'.");
                continue;
            }

            var principal = principals[0];
            var references = properties.Where(property => property.RefKind == RefKind.None && PersistenceSymbols.Equal(property.Type, principal)).ToArray();
            if (references.Length != 1 || !NavigationProperties.IsNullableReference(references[0], module, generated))
            {
                Report(PersistenceRules.Navigations, declaration,
                    $"{relationship} must have one nullable reference navigation to '{principal.Name}'.");
            }

            if (!HasInverseCollection(principal, generated))
            {
                Report(PersistenceRules.Navigations, declaration,
                    $"'{principal.Name}' must have an ICollection<{_type.Name}> navigation for {relationship}.");
            }
        }
    }

    private bool HasInverseCollection(INamedTypeSymbol principal, bool generated)
    {
        var collection = module.Compilation.GetSpecialType(SpecialType.System_Collections_Generic_ICollection_T);
        return NavigationProperties.PublicProperties(principal)
            .Where(property => NavigationProperties.CanNavigate(property, generated))
            .SelectMany(property => property.Type.AllInterfaces.Prepend(property.Type))
            .OfType<INamedTypeSymbol>()
            .Any(contract => PersistenceSymbols.IsDefinition(contract, collection)
                && PersistenceSymbols.Equal(contract.TypeArguments[0], _type));
    }
}
