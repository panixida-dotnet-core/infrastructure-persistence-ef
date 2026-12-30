using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.VisualBasic;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.CodeFixes.UnitTests;

public sealed partial class PersistenceCodeFixTests
{
    [Fact(DisplayName = "Solution Fix All applies safe edits across projects and leaves SQL, layout and visibility diagnostics")]
    public async Task FixAllAcrossProjects()
    {
        using var workspace = new AdhocWorkspace();
        var repository = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", WriteRepository);
        var search = AddProject(repository.Project.Solution, "Sample.Search.Infrastructure", "Search.cs", ILike + """

                internal static class Guarded
                {
                    internal static bool Matches(string? value) => value != null && EF.Functions.ILike(value, "fixed");
                    internal static bool Reversed(string value) =>
                        EF.Functions.ILike(pattern: $"%{value.Trim()}%", matchExpression: value) && value != null;
                }
                """);
        var provider = new PersistenceConventionCodeFixProvider();
        var document = search.Project.Solution.GetDocument(repository.Id)!;
        var action = Assert.Single(await GetActionsAsync(document, "PEF001"));
        var context = new FixAllContext(document.Project, provider, FixAllScope.Solution, action.EquivalenceKey,
            provider.FixableDiagnosticIds, new DiagnosticProvider(), TestContext.Current.CancellationToken);

        var fix = await provider.GetFixAllProvider().GetFixAsync(context);
        Assert.NotNull(fix);
        var solution = await ApplyAsync(fix);
        Assert.Contains("sealed class HeroesRepository", (await solution.GetDocument(repository.Id)!.GetTextAsync(TestContext.Current.CancellationToken)).ToString());
        var updatedSearch = (await solution.GetDocument(search.Id)!.GetTextAsync(TestContext.Current.CancellationToken)).ToString();
        Assert.Contains("ILike(matchExpression: value, pattern:", updatedSearch);
        Assert.Contains("value != null", updatedSearch);
        Assert.Contains("""ILike(pattern: $"%{value.Trim()}%", matchExpression: value) && value != null""", updatedSearch);
        var diagnostics = (await Task.WhenAll(solution.Projects.Select(DiagnosticsAsync))).SelectMany(items => items).ToArray();
        Assert.Equal(["PEF003", "PEF023", "PEF023", "PEF024", "PEF024", "PEF027"], diagnostics.Select(diagnostic => diagnostic.Id).Order());
    }

    [Theory(DisplayName = "Document and project Fix All apply changes only within their selected scope")]
    [InlineData(FixAllScope.Document, false, false)]
    [InlineData(FixAllScope.Project, true, false)]
    [InlineData(FixAllScope.Solution, true, true)]
    public async Task FixAllScopes(FixAllScope scope, bool secondInSameProject, bool otherProject)
    {
        using var workspace = new AdhocWorkspace();
        var first = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", ReadRepository);
        var sameId = DocumentId.CreateNewId(first.Project.Id);
        var sameProject = first.Project.Solution.AddDocument(sameId, "OtherAdapter.cs",
            SourceText.From(ReadRepository.Replace("class Adapter", "class OtherAdapter", StringComparison.Ordinal)),
            filePath: PersistenceWorkspace.Root + "OtherAdapter.cs");
        var another = AddProject(sameProject, "Sample.Search.Infrastructure", "Search.cs", ILike);
        var document = another.Project.Solution.GetDocument(first.Id)!;
        var provider = new PersistenceConventionCodeFixProvider();
        var registration = Assert.Single(await GetActionsAsync(document, "PEF018"));
        var context = new FixAllContext(document, provider, scope, registration.EquivalenceKey,
            provider.FixableDiagnosticIds, new DiagnosticProvider(), TestContext.Current.CancellationToken);
        var fix = await provider.GetFixAllProvider().GetFixAsync(context);
        Assert.NotNull(fix);

        var solution = await ApplyAsync(fix);
        var updatedFirst = await solution.GetDocument(first.Id)!.GetTextAsync(TestContext.Current.CancellationToken);
        var updatedSecond = await solution.GetDocument(sameId)!.GetTextAsync(TestContext.Current.CancellationToken);
        var updatedOther = await solution.GetDocument(another.Id)!.GetTextAsync(TestContext.Current.CancellationToken);
        Assert.Contains("sealed class Adapter", updatedFirst.ToString());
        Assert.Equal(secondInSameProject, updatedSecond.ToString().Contains("sealed class OtherAdapter", StringComparison.Ordinal));
        Assert.Equal(otherProject, updatedOther.ToString().Contains("matchExpression: value", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Fix All declines an unrecognized equivalence key")]
    public async Task UnknownEquivalenceKey()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", ReadRepository);
        var provider = new PersistenceConventionCodeFixProvider();
        var context = new FixAllContext(document, provider, FixAllScope.Solution, "OtherProvider",
            provider.FixableDiagnosticIds, new DiagnosticProvider(), TestContext.Current.CancellationToken);
        Assert.Null(await provider.GetFixAllProvider().GetFixAsync(context));
    }

    [Fact(DisplayName = "Solution Fix All is unavailable when all reported changes are unsafe")]
    public async Task FixAllDeclinesUnsafeChanges()
    {
        using var workspace = new AdhocWorkspace();
        var source = ReadRepository.Replace("internal class", "public class", StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source);
        var provider = new PersistenceConventionCodeFixProvider();
        var context = new FixAllContext(document, provider, FixAllScope.Solution, null,
            provider.FixableDiagnosticIds, new DiagnosticProvider(), TestContext.Current.CancellationToken);

        Assert.Empty(await GetActionsAsync(document, "PEF018"));
        Assert.Null(await provider.GetFixAllProvider().GetFixAsync(context));
    }

    [Fact(DisplayName = "Solution Fix All skips diagnostics from removed trees and stale locations alongside a valid edit")]
    public async Task FixAllSkipsStaleDiagnostics()
    {
        using var workspace = new AdhocWorkspace();
        var token = TestContext.Current.CancellationToken;
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", ReadRepository);
        var current = Assert.Single(await DiagnosticsAsync(document.Project), diagnostic => diagnostic.Id == "PEF018");
        var root = (await document.GetSyntaxRootAsync(token))!;
        var unrelated = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText("internal class Other;",
            path: PersistenceWorkspace.Root + "Deleted.cs", cancellationToken: token);
        var staleTree = Diagnostic.Create(current.Descriptor, unrelated.GetRoot(token).GetLocation(), current.Properties, "Other");
        var staleSpan = Diagnostic.Create(current.Descriptor, root.ChildNodes().First().GetLocation(), current.Properties, "Adapter");
        var provider = new PersistenceConventionCodeFixProvider();
        var context = new FixAllContext(document.Project, provider, FixAllScope.Solution, null, provider.FixableDiagnosticIds,
            new DiagnosticProvider([staleTree, staleSpan, current]), token);

        var solution = await ApplyAsync(Assert.IsType<CodeAction>(await provider.GetFixAllProvider().GetFixAsync(context), exactMatch: false));

        Assert.Contains("internal sealed class Adapter", (await solution.GetDocument(document.Id)!.GetTextAsync(token)).ToString());
    }

    private sealed class DiagnosticProvider(ImmutableArray<Diagnostic> snapshot = default) : FixAllContext.DiagnosticProvider
    {
        public override async Task<IEnumerable<Diagnostic>> GetDocumentDiagnosticsAsync(Document document, CancellationToken cancellationToken) =>
            (await DiagnosticsAsync(document.Project)).Where(diagnostic => diagnostic.Location.SourceTree?.FilePath == document.FilePath);

        public override Task<IEnumerable<Diagnostic>> GetProjectDiagnosticsAsync(Project project, CancellationToken cancellationToken) =>
            Task.FromResult(Enumerable.Empty<Diagnostic>());

        public override async Task<IEnumerable<Diagnostic>> GetAllDiagnosticsAsync(Project project, CancellationToken cancellationToken) =>
            snapshot.IsDefault ? await DiagnosticsAsync(project) : snapshot;
    }
}
