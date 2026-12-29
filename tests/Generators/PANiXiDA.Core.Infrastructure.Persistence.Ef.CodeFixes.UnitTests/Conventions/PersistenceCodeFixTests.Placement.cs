using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Diagnostics;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.CodeFixes.UnitTests;

public sealed partial class PersistenceCodeFixTests
{
    [Fact(DisplayName = "A misplaced partial declaration has no automatic move or solution-wide fix")]
    public async Task MigrationSourcePlacement()
    {
        using var workspace = new AdhocWorkspace();
        var cancellation = TestContext.Current.CancellationToken;
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Migrations/Model.cs", """
            internal sealed partial class Model : PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models.ReadDbModel<int>;
            """);
        var compilation = await document.Project.GetCompilationAsync(cancellation);
        var diagnostics = await compilation!.WithAnalyzers([new PersistenceMigrationAnalyzer()],
            new AnalyzerOptions([], new PersistenceWorkspace.Configuration())).GetAnalyzerDiagnosticsAsync(cancellation);
        var diagnostic = Assert.Single(diagnostics);
        var provider = new PersistenceConventionCodeFixProvider();
        var actions = new List<CodeAction>();

        await provider.RegisterCodeFixesAsync(new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), cancellation));

        Assert.Equal("PEF026", diagnostic.Id);
        Assert.DoesNotContain(diagnostic.Id, provider.FixableDiagnosticIds);
        Assert.Empty(actions);
    }
}
