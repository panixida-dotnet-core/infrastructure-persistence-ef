using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Modules;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Conventions;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Repositories;

internal sealed class RepositoryImplementations(CompilationAnalysisContext context, PersistenceModule module)
{
    private const string ContractsSuffix = ".Contracts";

    private readonly Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>> _implementations = new(SymbolEqualityComparer.Default);

    private Location? _fallbackLocation;

    private Location FallbackLocation => _fallbackLocation ??=
        module.Compilation.SyntaxTrees.FirstOrDefault(module.Options.IsAuthorSource)?.GetLocation(default) ?? Location.None;

    internal static void Analyze(CompilationAnalysisContext context, PersistenceModule module)
    {
        var index = new RepositoryImplementations(context, module);
        var application = module.Reference(module.ModuleName + PersistenceConventions.ApplicationAssemblySuffix);
        index.CollectContracts(module.Domain, PersistenceConventions.DomainAssemblySuffix,
            PersistenceMetadataNames.DomainAssembly, PersistenceMetadataNames.Repository);
        index.CollectContracts(application, PersistenceConventions.ApplicationAssemblySuffix,
            PersistenceMetadataNames.ApplicationAssembly, PersistenceMetadataNames.ReadRepository);
        if (index._implementations.Count != 0)
        {
            index.CheckImplementations();
        }
    }

    private void CollectContracts(IAssemblySymbol? layer, string suffix, string library, string markerName)
    {
        if (layer is null)
        {
            if (module.Reference(module.ModuleName + ContractsSuffix) is not null)
            {
                Report($"Cannot check repository contracts in '{module.ModuleName + suffix}'. Reference this assembly from '{module.AssemblyName}'.");
            }

            return;
        }

        var marker = module.Reference(library)?.GetTypeByMetadataName(markerName);
        if (marker is null)
        {
            Report($"Cannot check repository contracts in '{layer.Name}'. Reference '{library}' from '{module.AssemblyName}'.");
            return;
        }

        var types = PersistenceSymbols.Equal(layer, module.Domain) ? module.DomainTypes : PersistenceSymbols.Types(layer.GlobalNamespace);
        foreach (var type in types)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (type.TypeKind == TypeKind.Interface && PersistenceSymbols.Contracts(type, marker).Any())
            {
                _implementations.Add(type, []);
            }
        }
    }

    private void CheckImplementations()
    {
        foreach (var type in module.ConcreteTypes)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            foreach (var contract in type.AllInterfaces)
            {
                if (_implementations.TryGetValue(contract, out var matches))
                {
                    matches.Add(type);
                }
            }
        }

        foreach (var pair in _implementations)
        {
            var contract = pair.Key;
            var matches = pair.Value;
            if (matches.Count == 1)
            {
                continue;
            }

            var details = matches.Count == 0 ? string.Empty
                : $" ({string.Join(", ", matches.Select(type => type.ToDisplayString()).OrderBy(name => name, StringComparer.Ordinal))})";
            Report($"Repository contract '{contract}' from '{contract.ContainingAssembly.Name}' requires exactly one concrete implementation in '{module.AssemblyName}', found {matches.Count}{details}.",
                matches.SelectMany(type => type.Locations));
        }
    }

    private void Report(string message, IEnumerable<Location>? locations = null)
    {
        var location = locations?.FirstOrDefault(item => module.Options.IsAuthorSource(item.SourceTree!))
            ?? FallbackLocation;
        context.ReportDiagnostic(Diagnostic.Create(PersistenceRules.RepositoryImplementation, location, message));
    }
}
