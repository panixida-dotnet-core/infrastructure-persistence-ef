using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Conventions;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Components;

internal sealed class ReadModelSlice(string feature, string name)
{
    private const string Common = "Common";
    private const string ReadModels = "ReadModels";

    internal static readonly SymbolDisplayFormat NamespaceFormat =
        SymbolDisplayFormat.CSharpErrorMessageFormat.WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.None);

    internal string Feature { get; } = feature;

    internal string[] Directory { get; } =
        [PersistenceConventions.PersistenceDirectory, PersistenceConventions.FeaturesDirectory, feature, PersistenceConventions.ReadDirectory, name];

    internal static ReadModelSlice? Resolve(ITypeSymbol model, string application)
    {
        if (model is not INamedTypeSymbol named || named.ContainingAssembly.Name != application || !named.AllInterfaces.Any(IsReadModel))
        {
            return null;
        }

        var modelNamespace = named.ContainingNamespace.ToDisplayString(NamespaceFormat);
        var prefix = application + PersistenceConventions.NamespaceSeparator;
        if (!modelNamespace.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var parts = modelNamespace.Substring(prefix.Length).Split('.');
        if (parts.Length < 3)
        {
            return null;
        }

        return parts[1] switch
        {
            PersistenceConventions.ReadDirectory => new ReadModelSlice(parts[0], parts[parts.Length - 1]),
            Common when parts[2] == ReadModels => new ReadModelSlice(parts[0], Common),
            _ => null
        };
    }

    private static bool IsReadModel(INamedTypeSymbol contract) =>
        contract.ContainingAssembly.Name == PersistenceMetadataNames.ApplicationAssembly
        && PersistenceSymbols.IsDefinition(contract, contract.ContainingAssembly.GetTypeByMetadataName(PersistenceMetadataNames.ReadModel));
}
