using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Components;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Modules;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

/// <summary>
/// Checks the Application slice of concrete read model mappers and sorters, including generated components.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ReadModelComponentAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [PersistenceRules.ComponentSlice];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.RegisterCompilationStartAction(start =>
        {
            var module = new PersistenceModule(start.Compilation, new PersistenceOptions(start.Options.AnalyzerConfigOptionsProvider));
            if (module.IsInfrastructure)
            {
                var layout = new ReadModelComponentLayout(module);
                start.RegisterSymbolAction(layout.Analyze, SymbolKind.NamedType);
            }
        });
    }
}
