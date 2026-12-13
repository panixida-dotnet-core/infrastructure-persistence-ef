using System.Collections.Concurrent;

using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Components;

internal sealed class ReadModelSourceIndex(Compilation compilation)
{
    internal const string Conflict = "!";
    private const string KeyPrefix = PersistenceMetadataNames.ApplicationAssembly + ".ReadModelSource.v1:";
    private const string MetadataAttribute = "System.Reflection.AssemblyMetadataAttribute";

    private readonly INamedTypeSymbol? _metadata = compilation.GetTypeByMetadataName(MetadataAttribute);
    private readonly ConcurrentDictionary<IAssemblySymbol, Dictionary<string, string>> _locations = new(SymbolEqualityComparer.Default);

    internal string? Find(ITypeSymbol model)
    {
        var locations = _locations.GetOrAdd(model.ContainingAssembly, ReadLocations);
        return locations.TryGetValue(KeyPrefix + model.OriginalDefinition.GetDocumentationCommentId(), out var value) ? value : null;
    }

    internal static (string Feature, string Slice)? Parse(string value)
    {
        var parts = value.Split('/');
        return parts.Length == 2 && !parts.Any(string.IsNullOrWhiteSpace) ? (parts[0], parts[1]) : null;
    }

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
