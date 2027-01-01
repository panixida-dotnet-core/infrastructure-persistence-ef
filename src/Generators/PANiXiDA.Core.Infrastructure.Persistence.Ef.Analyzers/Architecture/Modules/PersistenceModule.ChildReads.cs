using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Conventions;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Modules;

internal sealed partial class PersistenceModule
{
    private const string EntitiesNamespaceSegment = "Entities";

    internal IEnumerable<(string Feature, string RepositoryStem, string ModelName)> ChildReadTargets(ITypeSymbol databaseModel)
    {
        var modelNamespace = databaseModel.ContainingNamespace.ToDisplayString();
        return _childReadTargets.Value.Where(target => target.ModelName == databaseModel.Name
            && modelNamespace == string.Join(PersistenceConventions.NamespaceSeparator,
                AssemblyName,
                PersistenceConventions.PersistenceDirectory,
                PersistenceConventions.FeaturesDirectory,
                target.Feature,
                PersistenceConventions.ReadDirectory,
                PersistenceConventions.DbModelsDirectory));
    }

    private IEnumerable<(string Feature, string RepositoryStem, string ModelName)> DiscoverChildReadTargets(INamedTypeSymbol aggregate)
    {
        var feature = Pluralize(aggregate.Name);
        for (INamedTypeSymbol? owner = aggregate; owner is not null; owner = owner.BaseType)
        {
            foreach (var property in owner.GetMembers().OfType<IPropertySymbol>()
                         .Where(property => property is { IsStatic: false, IsIndexer: false, GetMethod.DeclaredAccessibility: Accessibility.Public }))
            {
                foreach (var child in CollectionElements(property.Type).OfType<INamedTypeSymbol>().Where(IsChild))
                {
                    yield return (feature, aggregate.Name + property.Name,
                        child.Name + PersistenceConventions.ReadDbModelSuffix);
                }
            }
        }

        bool IsChild(INamedTypeSymbol child) => child is { TypeKind: TypeKind.Class, IsAbstract: false }
            && Contracts(child, PersistenceMetadataNames.Entity).Any()
            && !Contracts(child, PersistenceMetadataNames.AggregateRoot).Any()
            && child.ContainingNamespace.ContainingNamespace is { Name: EntitiesNamespaceSegment } entities
            && PersistenceSymbols.Equal(entities.ContainingNamespace, aggregate.ContainingNamespace);
    }

    private static IEnumerable<ITypeSymbol> CollectionElements(ITypeSymbol type) =>
        type is IArrayTypeSymbol array
            ? [array.ElementType]
            : type.AllInterfaces.Cast<ITypeSymbol>().Prepend(type).OfType<INamedTypeSymbol>()
                .Where(candidate => candidate.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)
                .Select(candidate => candidate.TypeArguments[0]);

}
