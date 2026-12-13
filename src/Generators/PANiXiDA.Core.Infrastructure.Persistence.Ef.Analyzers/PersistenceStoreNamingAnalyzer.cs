using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Configurations;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Modules;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

/// <summary>
/// Checks EF store names and length limits in authored and generated entity configurations.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class PersistenceStoreNamingAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [PersistenceRules.AuditableStoreName, PersistenceRules.StoreName, PersistenceRules.MaximumLength];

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
                start.RegisterOperationAction(operation => ConfigurationConventions.Analyze(operation, module), OperationKind.Invocation);
            }
        });
    }
}
