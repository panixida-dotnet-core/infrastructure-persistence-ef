using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Architecture;

public sealed class PersistenceDiagnosticsTests
{
    [Fact(DisplayName = "All persistence architecture rules are enabled as warnings by default")]
    public void DefaultWarnings()
    {
        var rules = new PersistenceArchitectureAnalyzer().SupportedDiagnostics
            .AddRange(new PersistenceStoreNamingAnalyzer().SupportedDiagnostics)
            .AddRange(new PersistenceMigrationAnalyzer().SupportedDiagnostics)
            .AddRange(new ReadModelNavigationAnalyzer().SupportedDiagnostics)
            .AddRange(new ReadModelComponentAnalyzer().SupportedDiagnostics);

        Assert.Equal(Enumerable.Range(1, 25).Select(number => $"PEF{number:000}"), rules.Select(rule => rule.Id).Order());
        Assert.All(rules, rule =>
        {
            Assert.Equal("PEf", rule.Category);
            Assert.True(rule.IsEnabledByDefault);
            Assert.Equal(DiagnosticSeverity.Warning, rule.DefaultSeverity);
        });
    }

    [Fact(DisplayName = "Roslyn can suppress one persistence rule and promote another to an error")]
    public async Task DiagnosticSeverityOverrides()
    {
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Context.cs", """
            using Microsoft.EntityFrameworkCore;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.DbContexts;
            internal sealed class GameReadDbContext(DbContextOptions<GameReadDbContext> options) : ReadDbContext<GameReadDbContext>(options)
            {
                internal static bool Match(string value) => EF.Functions.ILike(value, "literal");
            }
            """)]);
        var configuration = new PersistenceWorkspace.Configuration();
        var defaults = await PersistenceWorkspace.AnalyzeCompilationAsync(compilation, configuration, compile: true);
        Assert.Equal(["PEF015", "PEF023"], defaults.Select(diagnostic => diagnostic.Id));
        Assert.All(defaults, diagnostic => Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity));

        var options = compilation.Options.WithSpecificDiagnosticOptions(new Dictionary<string, ReportDiagnostic>
        {
            ["PEF015"] = ReportDiagnostic.Suppress,
            ["PEF023"] = ReportDiagnostic.Error
        });
        var diagnostics = await PersistenceWorkspace.AnalyzeCompilationAsync(compilation.WithOptions(options), configuration, compile: true);

        var error = Assert.Single(diagnostics);
        Assert.Equal("PEF023", error.Id);
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
    }
}
