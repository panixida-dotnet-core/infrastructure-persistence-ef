using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Components;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Conventions;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

/// <summary>
/// Checks concrete mapper and sorting namespaces against the source locations recorded by Application.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ReadModelSourceAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [PersistenceRules.ComponentSource];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.RegisterCompilationStartAction(start =>
        {
            var assembly = start.Compilation.Assembly.Name;
            if (!assembly.EndsWith(PersistenceConventions.InfrastructureAssemblySuffix, StringComparison.Ordinal))
            {
                return;
            }

            var sources = new ReadModelSources(assembly, start.Compilation);
            var options = new PersistenceOptions(start.Options.AnalyzerConfigOptionsProvider);
            start.RegisterSymbolAction(symbol => Analyze(symbol, sources, options), SymbolKind.NamedType);
        });
    }

    private static void Analyze(SymbolAnalysisContext context, ReadModelSources sources, PersistenceOptions options)
    {
        if (context.Symbol is not INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false } component)
        {
            return;
        }

        foreach (var contract in component.AllInterfaces)
        {
            if (!sources.IsComponentContract(contract) || sources.Violation(component, contract.TypeArguments[contract.Arity - 1]) is not { } message)
            {
                continue;
            }

            var location = component.Locations.FirstOrDefault(item => options.IsAuthorSource(item.SourceTree!)) ?? component.Locations[0];
            context.ReportDiagnostic(Diagnostic.Create(PersistenceRules.ComponentSource, location, message));
        }
    }
}
