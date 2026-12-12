using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.VisualBasic;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.CodeFixes.UnitTests;

public sealed partial class PersistenceCodeFixTests
{
    [Fact(DisplayName = "A rename cannot introduce a type that collides with an existing namespace")]
    public async Task RenameNamespaceCollision()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", WriteRepository);
        var otherId = DocumentId.CreateNewId(document.Project.Id);
        var solution = document.Project.Solution.AddDocument(otherId, "Extension.cs", SourceText.From("""
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write.HeroesRepository;
            internal sealed class Extension;
            """), filePath: PersistenceWorkspace.Root + "Extension.cs");
        Assert.Empty(await GetActionsAsync(solution.GetDocument(document.Id)!, "PEF001"));
    }

    [Theory(DisplayName = "Renaming cannot take over an existing reference in the declaring or a dependent project")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenameReferencedTypeCollision(bool dependentProject)
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var workspace = new AdhocWorkspace();
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
            public sealed class HeroesRepository { public int Marker => 1; }
            """);
        const string use = """
            internal static class Use
            {
                internal static int Marker => new HeroesRepository().Marker;
            }
            """;
        var source = WriteRepository.Replace("    public void Update", "    public int Marker => 2;\n    public void Update", StringComparison.Ordinal);
        source = dependentProject
            ? source.Replace("namespace Sample.Game", "[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"Sample.Dependent\")]\nnamespace Sample.Game",
                StringComparison.Ordinal)
            : source + "\n" + use;
        var original = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", source);
        var usage = original.Project.AddMetadataReference(reference).GetDocument(original.Id)!;
        if (dependentProject)
        {
            var consumer = AddProject(original.Project.Solution, "Sample.Dependent", "Use.cs",
                "namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;\n" + use);
            usage = consumer.Project.AddMetadataReference(reference).AddProjectReference(new ProjectReference(original.Project.Id))
                .GetDocument(consumer.Id)!;
        }

        var model = await usage.GetSemanticModelAsync(cancellation);
        var root = await usage.GetSyntaxRootAsync(cancellation);
        var constructor = Assert.Single(root!.DescendantNodes().OfType<ObjectCreationExpressionSyntax>());
        Assert.Equal("Sample.External", model!.GetSymbolInfo(constructor, cancellation).Symbol?.ContainingAssembly.Name);

        var document = usage.Project.Solution.GetDocument(original.Id)!;
        Assert.Empty(await GetActionsAsync(document, "PEF001"));
    }

    [Theory(DisplayName = "Safe renaming matches metadata names for global and generic repository types")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RenameNonConflictingMetadataName(bool globalNamespace)
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var workspace = new AdhocWorkspace();
        var source = globalNamespace
            ? WriteRepository.Replace("namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;", "", StringComparison.Ordinal)
                + "\ninternal static class Use { internal static OldRepository Create() => new(); }"
            : WriteRepository.Replace("class OldRepository", "class OldRepository<T>", StringComparison.Ordinal) + "\n" + """
                internal sealed class HeroesRepository;
                internal static class Use { internal static OldRepository<int> Create() => new(); }
                """;
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", source);
        var action = Assert.Single(await GetActionsAsync(document, "PEF001"));

        var updated = (await ApplyAsync(action)).GetDocument(document.Id)!;
        var updatedText = (await updated.GetTextAsync(cancellation)).ToString();

        Assert.DoesNotContain("OldRepository", updatedText);
        Assert.Contains(globalNamespace ? "HeroesRepository Create()" : "HeroesRepository<int> Create()", updatedText);
        Assert.DoesNotContain(await DiagnosticsAsync(updated.Project), diagnostic => diagnostic.Id == "PEF001");
    }

    [Theory(DisplayName = "A rename cannot introduce another member with its enclosing type's name")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenameMemberCollision(bool existingError)
    {
        using var workspace = new AdhocWorkspace();
        var source = WriteRepository.Replace("    public void Update", "    public void HeroesRepository() { }\n    public void Update",
            StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", source);
        if (existingError)
        {
            var id = DocumentId.CreateNewId(document.Project.Id);
            var solution = document.Project.Solution.AddDocument(id, "ExistingError.cs", SourceText.From("""
                namespace Sample.Other;
                internal sealed class HeroesRepository
                {
                    public void HeroesRepository() { }
                }
                """), filePath: PersistenceWorkspace.Root + "ExistingError.cs");
            document = solution.GetDocument(document.Id)!;
        }

        Assert.Empty(await GetActionsAsync(document, "PEF001"));
    }

    [Fact(DisplayName = "Renaming a repository cannot collide with an existing child namespace")]
    public async Task RenameChildNamespaceCollision()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", WriteRepository + "\n" + """
            namespace HeroesRepository
            {
                internal sealed class Settings;
            }
            internal static class Use
            {
                internal static OldRepository Create() => new();
                internal static HeroesRepository.Settings ReadSettings() => new();
            }
            """);

        Assert.Empty(await GetActionsAsync(document, "PEF001"));
    }

    [Fact(DisplayName = "A semantic rename respects an unresolved conflict already marked by the workspace")]
    public async Task RenameWithWorkspaceConflict()
    {
        using var workspace = new AdhocWorkspace();
        var cancellation = TestContext.Current.CancellationToken;
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", WriteRepository);
        var root = (await document.GetSyntaxRootAsync(cancellation))!;
        var marker = Assert.Single(root.DescendantNodes().OfType<ClassDeclarationSyntax>(), node => node.Identifier.ValueText == "Hero");
        var conflicting = document.WithSyntaxRoot(root.ReplaceNode(marker,
            marker.WithAdditionalAnnotations(ConflictAnnotation.Create("Unresolved workspace conflict"))));

        Assert.Empty(await GetActionsAsync(conflicting, "PEF001"));
    }

    [Theory(DisplayName = "A source edit requires a compilable dependent project even without friend access")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeclinesUnvalidatedDependentProject(bool friend)
    {
        using var fallback = new AdhocWorkspace();
        using var workspace = new AdhocWorkspace(new HostWithoutCompilation(fallback.Services, HostWithoutCompilation.PlainText));
        var consumer = workspace.AddProject("Consumer", HostWithoutCompilation.PlainText);
        var source = friend ? ReadRepository.Replace("namespace Sample", """
            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Consumer")]
            namespace Sample
            """, StringComparison.Ordinal) : ReadRepository;
        var repository = AddProject(consumer.Solution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source);
        var solution = repository.Project.Solution.AddProjectReference(consumer.Id, new ProjectReference(repository.Project.Id));
        var document = solution.GetDocument(repository.Id)!;
        var cancellation = TestContext.Current.CancellationToken;

        Assert.Null(await solution.GetProject(consumer.Id)!.GetCompilationAsync(cancellation));
        Assert.NotNull(await document.GetSemanticModelAsync(cancellation));
        Assert.Empty(await GetActionsAsync(document, "PEF018"));
    }
}
