using System.Collections.Immutable;

using Humanizer;

using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

internal sealed partial class PersistenceModule
{
    private readonly string _assemblyName;
    private readonly Lazy<ImmutableArray<INamedTypeSymbol>> _aggregates;

    internal PersistenceModule(Compilation compilation, PersistenceOptions options)
    {
        Compilation = compilation;
        Options = options;
        _assemblyName = compilation.AssemblyName ?? string.Empty;
        _aggregates = new(FindAggregates);
        _types = new(FindConcreteTypes);
    }

    internal Compilation Compilation { get; }
    internal PersistenceOptions Options { get; }
    internal bool IsInfrastructure => _assemblyName.EndsWith(PersistenceSymbols.Infrastructure, StringComparison.Ordinal);
    internal string AssemblyName => _assemblyName;
    internal string ModuleName => _assemblyName.Substring(0, _assemblyName.Length - PersistenceSymbols.Infrastructure.Length);
    internal string ShortName => ModuleName.Substring(ModuleName.LastIndexOf('.') + 1);
    internal ImmutableArray<INamedTypeSymbol> Aggregates => _aggregates.Value;

    internal INamedTypeSymbol? Type(string name) => Compilation.GetTypeByMetadataName(name);

    internal static string Pluralize(string name) => name.Pluralize(inputIsKnownToBeSingular: true);

    internal IEnumerable<INamedTypeSymbol> Contracts(ITypeSymbol type, string name) =>
        PersistenceSymbols.Contracts(type, Type(name));

    internal INamedTypeSymbol? BaseType(ITypeSymbol type, string name) =>
        PersistenceSymbols.BaseType(type, Type(name));

    internal string? ReadFeature(ITypeSymbol databaseModel)
    {
        if (Aggregates.IsDefault)
        {
            return null;
        }

        var name = databaseModel.Name;
        if (name.EndsWith(PersistenceSymbols.ReadDbModelSuffix, StringComparison.Ordinal))
        {
            name = name.Substring(0, name.Length - PersistenceSymbols.ReadDbModelSuffix.Length);
        }

        var matches = Aggregates.Where(type => type.Name == name).Take(2).ToArray();
        return matches.Length == 1 ? Pluralize(matches[0].Name) : null;
    }

    private ImmutableArray<INamedTypeSymbol> FindAggregates()
    {
        var domainName = ModuleName + PersistenceSymbols.Domain;
        var domain = Compilation.SourceModule.ReferencedAssemblySymbols.FirstOrDefault(assembly => assembly.Name == domainName);
        return domain is null ? default : [.. PersistenceSymbols.Types(domain.GlobalNamespace).Where(type =>
            type is { TypeKind: TypeKind.Class, IsAbstract: false } && Contracts(type, PersistenceSymbols.AggregateRoot).Any())];
    }
}
