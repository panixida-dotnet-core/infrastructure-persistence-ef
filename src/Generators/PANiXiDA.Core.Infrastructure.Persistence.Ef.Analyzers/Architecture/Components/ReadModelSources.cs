using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Conventions;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Components;

internal sealed class ReadModelSources(string infrastructure, Compilation compilation)
{
    private const string FeaturesPath = PersistenceConventions.PersistenceDirectory + "." + PersistenceConventions.FeaturesDirectory;

    internal static readonly SymbolDisplayFormat NamespaceFormat =
        SymbolDisplayFormat.CSharpErrorMessageFormat.WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.None);

    private readonly string _application = infrastructure.Substring(0, infrastructure.Length - PersistenceConventions.InfrastructureAssemblySuffix.Length)
        + PersistenceConventions.ApplicationAssemblySuffix;
    private readonly INamedTypeSymbol? _mapper = Contract(compilation, PersistenceMetadataNames.Mapper);
    private readonly INamedTypeSymbol? _sorting = Contract(compilation, PersistenceMetadataNames.Sorting);
    private readonly ReadModelSourceIndex _sources = new(compilation);

    internal bool IsComponentContract(INamedTypeSymbol contract) =>
        PersistenceSymbols.IsDefinition(contract, _mapper) || PersistenceSymbols.IsDefinition(contract, _sorting);

    private static INamedTypeSymbol? Contract(Compilation compilation, string name) =>
        compilation.GetTypesByMetadataName(name).FirstOrDefault(type => type.ContainingAssembly.Name == PersistenceMetadataNames.EfAssembly);

    internal string? Violation(INamedTypeSymbol component, ITypeSymbol model)
    {
        model = PersistenceSymbols.UnwrapNullable(model);
        if (model is not INamedTypeSymbol named || named.ContainingAssembly.Name != _application || !named.AllInterfaces.Any(IsReadModel))
        {
            return $"'{component.Name}' must use an IReadModel declared in '{_application}', but references '{model}'.";
        }

        if (_sources.Find(named) is not { } value)
        {
            return $"'{component.Name}' uses '{model}' with missing source metadata. Rebuild '{_application}' with the Application read model source generator enabled.";
        }

        if (value == ReadModelSourceIndex.Conflict)
        {
            return $"'{model}' has conflicting Application source locations. Place all declarations in the same read slice.";
        }

        if (ReadModelSourceIndex.Parse(value) is not { } slice)
        {
            return $"'{model}' has an invalid Application source path. Use '<Feature>/Read/<UseCase>' or '<Feature>/Common/ReadModels'.";
        }

        var expected = $"{infrastructure}.{FeaturesPath}.{slice.Feature}.{PersistenceConventions.ReadDirectory}.{slice.Slice}";
        return component.ContainingNamespace.ToDisplayString(NamespaceFormat) == expected
            ? null : $"'{component.Name}' must be in '{expected}' to match the Application source path of '{model}'.";
    }

    private static bool IsReadModel(INamedTypeSymbol contract) =>
        contract.ContainingAssembly.Name == PersistenceMetadataNames.ApplicationAssembly
        && PersistenceSymbols.IsDefinition(contract, contract.ContainingAssembly.GetTypeByMetadataName(PersistenceMetadataNames.ReadModel));
}
