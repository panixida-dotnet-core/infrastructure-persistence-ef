using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Declarations;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Modules;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Conventions;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Components;

internal sealed class ReadModelComponentLayout(PersistenceModule module)
{
    private readonly string _application = module.ModuleName + PersistenceConventions.ApplicationAssemblySuffix;
    private readonly INamedTypeSymbol? _mapper = PersistenceContracts.EfContract(module.Compilation, PersistenceMetadataNames.Mapper);
    private readonly INamedTypeSymbol? _sorting = PersistenceContracts.EfContract(module.Compilation, PersistenceMetadataNames.Sorting);

    internal void Analyze(SymbolAnalysisContext context)
    {
        if (context.Symbol is not INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false } component)
        {
            return;
        }

        var contracts = component.AllInterfaces.Where(IsComponentContract).ToArray();
        if (contracts.Length == 0)
        {
            return;
        }

        var locations = component.DeclaringSyntaxReferences
            .Where(reference => DeclarationSource.IsAuthored(reference.SyntaxTree, module.Options, context))
            .Select(reference => reference.GetSyntax(context.CancellationToken)).OfType<TypeDeclarationSyntax>()
            .Where(part => !DeclarationSource.HasGeneratedAttribute(component, module.Compilation, part))
            .Select(part => part.Identifier.GetLocation()).ToArray();
        if (locations.Length == 0)
        {
            Check(context, component, contracts, component.Locations[0], generated: true);
            return;
        }

        foreach (var location in locations)
        {
            Check(context, component, contracts, location, generated: false);
        }
    }

    private void Check(SymbolAnalysisContext context, INamedTypeSymbol component, INamedTypeSymbol[] contracts, Location location, bool generated)
    {
        var directory = generated ? null : module.Options.RelativeDirectory(location.SourceTree!.FilePath);
        var violations = contracts
            .Select(contract => Violation(component, contract, directory, generated))
            .Where(message => message is not null)
            .Distinct(StringComparer.Ordinal);
        foreach (var message in violations)
        {
            context.ReportDiagnostic(Diagnostic.Create(PersistenceRules.ComponentSlice, location, message));
        }
    }

    private string? Violation(INamedTypeSymbol component, INamedTypeSymbol contract, string[]? directory, bool generated)
    {
        var model = PersistenceSymbols.UnwrapNullable(contract.TypeArguments[contract.Arity - 1]);
        var slice = ReadModelSlice.Resolve(model, _application);
        if (slice is null)
        {
            return $"'{component.Name}' must use an IReadModel declared in '{_application}' under '<Feature>.Read.<Slice>' or '<Feature>.Common.ReadModels'. Found '{model}'.";
        }

        if (!generated && PersistenceSymbols.IsDefinition(contract, _mapper) && module.HasDomain
            && !MapsToFeature(contract.TypeArguments[1], slice.Feature))
        {
            return $"'{component.Name}' maps '{contract.TypeArguments[1]}', which must correspond to the aggregate or one of its children for '{slice.Feature}' in '{module.ModuleName}'.";
        }

        var expected = module.AssemblyName + PersistenceConventions.NamespaceSeparator
            + string.Join(PersistenceConventions.NamespaceSeparator, slice.Directory);
        if (component.ContainingNamespace.ToDisplayString(ReadModelSlice.NamespaceFormat) != expected)
        {
            return $"'{component.Name}' must use namespace '{expected}' for '{model}'.";
        }

        return directory is not null && !slice.Directory.SequenceEqual(directory, StringComparer.OrdinalIgnoreCase)
            ? $"'{component.Name}' must be declared in '{string.Join("/", slice.Directory)}'." : null;
    }

    private bool MapsToFeature(ITypeSymbol model, string feature) =>
        (module.ChildReadTargets(model).Select(child => child.Feature).FirstOrDefault() ?? module.ReadFeature(model)) == feature;

    private bool IsComponentContract(INamedTypeSymbol contract) =>
        PersistenceSymbols.IsDefinition(contract, _mapper) || PersistenceSymbols.IsDefinition(contract, _sorting);
}
