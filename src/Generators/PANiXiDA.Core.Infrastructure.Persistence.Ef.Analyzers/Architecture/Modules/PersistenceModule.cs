using System.Collections.Immutable;

using Humanizer;

using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Components;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Conventions;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Modules;

internal sealed partial class PersistenceModule
{
    private readonly string _assemblyName;
    private readonly Lazy<ReadModelSourceIndex> _modelSources;
    private readonly Lazy<(IAssemblySymbol? Assembly, ImmutableArray<INamedTypeSymbol> Types)> _domain;
    private readonly Lazy<ImmutableArray<INamedTypeSymbol>> _aggregates;

    internal PersistenceModule(Compilation compilation, PersistenceOptions options)
    {
        Compilation = compilation;
        Options = options;
        _assemblyName = compilation.AssemblyName ?? string.Empty;
        _modelSources = new(() => new ReadModelSourceIndex(compilation));
        _domain = new(FindDomain);
        _aggregates = new(FindDomainAggregates);
        _types = new(FindConcreteTypes);
    }

    internal Compilation Compilation { get; }
    internal PersistenceOptions Options { get; }
    internal ReadModelSourceIndex ModelSources => _modelSources.Value;
    internal bool IsInfrastructure => _assemblyName.EndsWith(PersistenceConventions.InfrastructureAssemblySuffix, StringComparison.Ordinal);
    internal string AssemblyName => _assemblyName;
    internal string ModuleName => _assemblyName.Substring(0, _assemblyName.Length - PersistenceConventions.InfrastructureAssemblySuffix.Length);
    internal string ShortName => ModuleName.Substring(ModuleName.LastIndexOf('.') + 1);
    internal IAssemblySymbol? Domain => _domain.Value.Assembly;
    internal bool HasDomain => Domain is not null;
    internal ImmutableArray<INamedTypeSymbol> DomainTypes => _domain.Value.Types;
    internal ImmutableArray<INamedTypeSymbol> ConcreteTypes => _types.Value;
    internal ImmutableArray<INamedTypeSymbol> Aggregates => _aggregates.Value;

    internal IAssemblySymbol? Reference(string name) =>
        Compilation.SourceModule.ReferencedAssemblySymbols.FirstOrDefault(assembly => assembly.Name == name);

    internal INamedTypeSymbol? Type(string name) => Compilation.GetTypeByMetadataName(name);

    internal static string Pluralize(string name) => name.Pluralize(inputIsKnownToBeSingular: true);

    internal IEnumerable<INamedTypeSymbol> Contracts(ITypeSymbol type, string name) =>
        PersistenceSymbols.Contracts(type, Type(name));

    internal INamedTypeSymbol? BaseType(ITypeSymbol type, string name) =>
        PersistenceSymbols.BaseType(type, Type(name));

    internal string? ReadFeature(ITypeSymbol databaseModel)
    {
        if (!HasDomain)
        {
            return null;
        }

        var name = databaseModel.Name;
        if (name.EndsWith(PersistenceConventions.ReadDbModelSuffix, StringComparison.Ordinal))
        {
            name = name.Substring(0, name.Length - PersistenceConventions.ReadDbModelSuffix.Length);
        }

        var matches = Aggregates.Where(type => type.Name == name).Take(2).ToArray();
        return matches.Length == 1 ? Pluralize(matches[0].Name) : null;
    }

    private (IAssemblySymbol? Assembly, ImmutableArray<INamedTypeSymbol> Types) FindDomain()
    {
        var domain = Reference(ModuleName + PersistenceConventions.DomainAssemblySuffix);
        return (domain, domain is null ? [] : [.. PersistenceSymbols.Types(domain.GlobalNamespace)]);
    }

    private ImmutableArray<INamedTypeSymbol> FindDomainAggregates() =>
        [.. DomainTypes.Where(type => type is { TypeKind: TypeKind.Class, IsAbstract: false }
            && Contracts(type, PersistenceMetadataNames.AggregateRoot).Any())];
}
