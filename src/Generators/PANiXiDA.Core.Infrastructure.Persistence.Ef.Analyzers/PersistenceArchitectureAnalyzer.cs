using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Configurations;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Declarations;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Modules;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Repositories;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.PostgreSql;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

/// <summary>
/// Checks architecture conventions in consumers of the EF persistence package.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class PersistenceArchitectureAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => PersistenceRules.AuthorSource;

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.RegisterCompilationStartAction(start =>
        {
            var options = new PersistenceOptions(start.Options.AnalyzerConfigOptionsProvider);
            var module = new PersistenceModule(start.Compilation, options);
            if (start.Compilation.SourceModule.ReferencedAssemblySymbols.Any(PersistenceSymbols.IsNpgsqlAssembly))
            {
                start.RegisterOperationAction(operation => ILikeConventions.Analyze(operation, options), OperationKind.Invocation);
            }

            if (!module.IsInfrastructure)
            {
                return;
            }

            start.RegisterCompilationEndAction(end => RepositoryImplementations.Analyze(end, module));
            start.RegisterSymbolAction(symbol => PersistenceDeclarations.Analyze(symbol, module), SymbolKind.NamedType);
            start.RegisterSymbolAction(symbol => ReadQueries.AnalyzeInherited(symbol, module), SymbolKind.NamedType);
            start.RegisterOperationAction(operation => ConfigurationConventions.AnalyzeMaximumLength(operation, module), OperationKind.Invocation);
            start.RegisterOperationAction(operation => ReadQueries.Analyze(operation, module), OperationKind.MethodBody);
        });
    }
}
