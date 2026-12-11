using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.CodeFixes.UnitTests;

public sealed partial class PersistenceCodeFixTests
{
    [Theory(DisplayName = "A stale type diagnostic is checked against the current declaration")]
    [InlineData("PEF018", "SealType", "true")]
    [InlineData("PEF001", "ExpectedName", "Adapter")]
    [InlineData("PEF001", "ExpectedName", "Invalid Name")]
    public async Task StaleDeclaration(string id, string key, string value)
    {
        using var workspace = new AdhocWorkspace();
        var source = ReadRepository.Replace("internal class Adapter", "internal sealed class Adapter", StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source);
        var root = await document.GetSyntaxRootAsync(TestContext.Current.CancellationToken);
        var target = root!.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax>().Single();
        Assert.Empty(await GetActionsForStaleDiagnosticAsync(document, target.GetLocation(), id, key, value));
    }

    [Theory(DisplayName = "A stale sealing diagnostic declines a nested, abstract or value declaration")]
    [InlineData("internal abstract class Adapter;")]
    [InlineData("internal sealed class Container { internal class Adapter; }")]
    [InlineData("internal readonly struct Adapter;")]
    public async Task StaleSealingForUnsupportedDeclaration(string source)
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source);
        var root = (await document.GetSyntaxRootAsync(TestContext.Current.CancellationToken))!;
        var target = Assert.Single(root.DescendantNodes().OfType<TypeDeclarationSyntax>(), node => node.Identifier.ValueText == "Adapter");

        Assert.Empty(await GetActionsForStaleDiagnosticAsync(document, target.Identifier.GetLocation(), "PEF018", "SealType", "true"));
    }

    [Theory(DisplayName = "A stale declaration diagnostic ignores locations outside the declaration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleDiagnosticOutsideDeclaration(bool pastEnd)
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", ReadRepository);
        var root = (await document.GetSyntaxRootAsync(TestContext.Current.CancellationToken))!;
        var directive = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.UsingDirectiveSyntax>().First();
        var location = pastEnd ? Location.Create(root.SyntaxTree, new TextSpan(root.FullSpan.End + 1, 1)) : directive.GetLocation();

        Assert.Empty(await GetActionsForStaleDiagnosticAsync(document, location, "PEF018", "SealType", "true"));
    }

    [Fact(DisplayName = "A stale diagnostic on a text-only workspace document offers no code fix")]
    public async Task DeclinesDocumentWithoutSyntaxTree()
    {
        using var fallback = new AdhocWorkspace();
        using var workspace = new AdhocWorkspace(new HostWithoutCompilation(fallback.Services, HostWithoutCompilation.PlainText));
        var project = workspace.AddProject("Text project", HostWithoutCompilation.PlainText);
        var document = workspace.AddDocument(project.Id, "Input.txt", SourceText.From("Adapter"));
        var location = Location.Create(document.Name, new TextSpan(0, 7),
            new LinePositionSpan(new LinePosition(0, 0), new LinePosition(0, 7)));

        Assert.False(document.SupportsSyntaxTree);
        Assert.Empty(await GetActionsForStaleDiagnosticAsync(document, location, "PEF018", "SealType", "true"));
    }

    [Fact(DisplayName = "A stale fix requires a semantic model even when the source can be parsed")]
    public async Task DeclinesDocumentWithoutSemanticModel()
    {
        using var fallback = new AdhocWorkspace();
        using var workspace = new AdhocWorkspace(new HostWithoutCompilation(fallback.Services, LanguageNames.CSharp));
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", ReadRepository);
        var cancellation = TestContext.Current.CancellationToken;
        var root = await document.GetSyntaxRootAsync(cancellation);
        Assert.NotNull(root);
        var repository = Assert.Single(root.DescendantNodes().OfType<ClassDeclarationSyntax>());
        Assert.Null(await document.GetSemanticModelAsync(cancellation));

        Assert.Empty(await GetActionsForStaleDiagnosticAsync(document, repository.Identifier.GetLocation(), "PEF018", "SealType", "true"));
    }

    private static async Task<List<CodeAction>> GetActionsForStaleDiagnosticAsync(Document document, Location location, string id,
        string property, string value)
    {
        var descriptor = new PersistenceArchitectureAnalyzer().SupportedDiagnostics.Single(rule => rule.Id == id);
        var diagnostic = Diagnostic.Create(descriptor, location, ImmutableDictionary<string, string?>.Empty.Add(property, value),
            "Stale diagnostic");
        var actions = new List<CodeAction>();
        var provider = new PersistenceConventionCodeFixProvider();
        await provider.RegisterCodeFixesAsync(new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), TestContext.Current.CancellationToken));
        return actions;
    }
}
