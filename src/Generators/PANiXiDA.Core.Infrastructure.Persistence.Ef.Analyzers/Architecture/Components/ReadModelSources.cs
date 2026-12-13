using System.Collections.Concurrent;

using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Conventions;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Components;

internal sealed class ReadModelSources(string infrastructure, Compilation compilation)
{
    private const string KeyPrefix = PersistenceMetadataNames.ApplicationAssembly + ".ReadModelSource.v1:";
    private const string Conflict = "!";
    private const string MetadataAttribute = "System.Reflection.AssemblyMetadataAttribute";
    private const string FeaturesPath = PersistenceConventions.PersistenceDirectory + "." + PersistenceConventions.FeaturesDirectory;

    private static readonly SymbolDisplayFormat NamespaceFormat =
        SymbolDisplayFormat.CSharpErrorMessageFormat.WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.None);

    private readonly string _application = infrastructure.Substring(0, infrastructure.Length - PersistenceConventions.InfrastructureAssemblySuffix.Length)
        + PersistenceConventions.ApplicationAssemblySuffix;
    private readonly INamedTypeSymbol? _mapper = Contract(compilation, PersistenceMetadataNames.Mapper);
    private readonly INamedTypeSymbol? _sorting = Contract(compilation, PersistenceMetadataNames.Sorting);
    private readonly INamedTypeSymbol? _metadata = compilation.GetTypeByMetadataName(MetadataAttribute);
    private readonly ConcurrentDictionary<IAssemblySymbol, Dictionary<string, string>> _locations = new(SymbolEqualityComparer.Default);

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

        var locations = _locations.GetOrAdd(named.ContainingAssembly, ReadLocations);
        if (!locations.TryGetValue(KeyPrefix + named.OriginalDefinition.GetDocumentationCommentId(), out var value))
        {
            return $"'{component.Name}' uses '{model}' with missing source metadata. Rebuild '{_application}' with the Application read model source generator enabled.";
        }

        if (value == Conflict)
        {
            return $"'{model}' has conflicting Application source locations. Place all declarations in the same read slice.";
        }

        var parts = value.Split('/');
        if (parts.Length != 2 || parts.Any(string.IsNullOrWhiteSpace))
        {
            return $"'{model}' has an invalid Application source path. Use '<Feature>/Read/<UseCase>' or '<Feature>/Common/ReadModels'.";
        }

        var expected = $"{infrastructure}.{FeaturesPath}.{parts[0]}.{PersistenceConventions.ReadDirectory}.{parts[1]}";
        return component.ContainingNamespace.ToDisplayString(NamespaceFormat) == expected
            ? null : $"'{component.Name}' must be in '{expected}' to match the Application source path of '{model}'.";
    }

    private static bool IsReadModel(INamedTypeSymbol contract) =>
        contract.ContainingAssembly.Name == PersistenceMetadataNames.ApplicationAssembly
        && PersistenceSymbols.IsDefinition(contract, contract.ContainingAssembly.GetTypeByMetadataName(PersistenceMetadataNames.ReadModel));

    private Dictionary<string, string> ReadLocations(IAssemblySymbol assembly)
    {
        var locations = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var attribute in assembly.GetAttributes())
        {
            if (!PersistenceSymbols.IsDefinition(attribute.AttributeClass, _metadata) || attribute.ConstructorArguments.Length != 2
                || attribute.ConstructorArguments[0].Value is not string key || !key.StartsWith(KeyPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var value = attribute.ConstructorArguments[1].Value as string ?? string.Empty;
            locations[key] = locations.TryGetValue(key, out var existing) && existing != value ? Conflict : value;
        }

        return locations;
    }
}
