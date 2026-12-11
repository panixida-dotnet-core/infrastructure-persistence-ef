using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

/// <summary>
/// Checks opt-in architecture conventions in consumers of the EF persistence package.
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
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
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

            start.RegisterSymbolAction(symbol => PersistenceDeclarations.Analyze(symbol, module), SymbolKind.NamedType);
            start.RegisterSymbolAction(symbol => ReadQueries.AnalyzeInherited(symbol, module), SymbolKind.NamedType);
            start.RegisterOperationAction(operation => ConfigurationConventions.Analyze(operation, module), OperationKind.Invocation);
            start.RegisterOperationAction(operation => ReadQueries.Analyze(operation, module), OperationKind.MethodBody);
        });
    }
}
