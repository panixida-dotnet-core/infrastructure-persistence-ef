using System.Collections.Immutable;

using Humanizer;

using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Conventions;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Modules;

internal sealed partial class PersistenceModule
{
    private readonly string _assemblyName;
    private readonly Lazy<(bool HasDomain, ImmutableArray<INamedTypeSymbol> Aggregates)> _domain;

    internal PersistenceModule(Compilation compilation, PersistenceOptions options)
    {
        Compilation = compilation;
        Options = options;
        _assemblyName = compilation.AssemblyName ?? string.Empty;
        _domain = new(FindDomainAggregates);
        _types = new(FindConcreteTypes);
    }

    internal Compilation Compilation { get; }
    internal PersistenceOptions Options { get; }
    internal bool IsInfrastructure => _assemblyName.EndsWith(PersistenceConventions.InfrastructureAssemblySuffix, StringComparison.Ordinal);
    internal string AssemblyName => _assemblyName;
    internal string ModuleName => _assemblyName.Substring(0, _assemblyName.Length - PersistenceConventions.InfrastructureAssemblySuffix.Length);
    internal string ShortName => ModuleName.Substring(ModuleName.LastIndexOf('.') + 1);
    internal bool HasDomain => _domain.Value.HasDomain;
    internal ImmutableArray<INamedTypeSymbol> Aggregates => _domain.Value.Aggregates;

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

    private (bool HasDomain, ImmutableArray<INamedTypeSymbol> Aggregates) FindDomainAggregates()
    {
        var domainName = ModuleName + PersistenceConventions.DomainAssemblySuffix;
        var domain = Compilation.SourceModule.ReferencedAssemblySymbols.FirstOrDefault(assembly => assembly.Name == domainName);
        return domain is null ? (false, []) : (true, [.. PersistenceSymbols.Types(domain.GlobalNamespace).Where(type =>
            type is { TypeKind: TypeKind.Class, IsAbstract: false } && Contracts(type, PersistenceMetadataNames.AggregateRoot).Any())]);
    }
}
