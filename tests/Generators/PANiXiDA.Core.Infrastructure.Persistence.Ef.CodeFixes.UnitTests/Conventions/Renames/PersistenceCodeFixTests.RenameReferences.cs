using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.VisualBasic;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.CodeFixes.UnitTests;

public sealed partial class PersistenceCodeFixTests
{
    [Theory(DisplayName = "Renaming preserves the values of bound nameof expressions")]
    [InlineData("nameof(OldRepository)", false)]
    [InlineData("nameof(global::Sample.Game.Infrastructure.Persistence.Features.Heroes.Write.OldRepository)", false)]
    [InlineData("nameof(OldRepository.Update)", true)]
    [InlineData("nameof(OldRepository.Nested)", true)]
    [InlineData("nameof(RepositoryAlias)", true)]
    public async Task RenamePreservesNameExpressions(string expression, bool safe)
    {
        using var workspace = new AdhocWorkspace();
        var source = WriteRepository.Replace("public void Delete", "internal sealed class Nested;\n    public void Delete", StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", source);
        var usage = DocumentId.CreateNewId(document.Project.Id);
        var solution = document.Project.Solution.AddDocument(usage, "Contract.cs", SourceText.From($$"""
            using Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
            using RepositoryAlias = Sample.Game.Infrastructure.Persistence.Features.Heroes.Write.OldRepository;
            public static class Contract
            {
                public const string Adapter = {{expression}};
            }
            """));

        var actions = await GetActionsAsync(solution.GetDocument(document.Id)!, "PEF001");

        if (safe)
        {
            var changed = await ApplyAsync(Assert.Single(actions));
            var final = await changed.GetProject(document.Project.Id)!.GetCompilationAsync(TestContext.Current.CancellationToken);
            var field = Assert.IsType<IFieldSymbol>(Assert.Single(final!.GetTypeByMetadataName("Contract")!.GetMembers("Adapter")), exactMatch: false);
            Assert.Equal(expression switch
            {
                "nameof(RepositoryAlias)" => "RepositoryAlias",
                "nameof(OldRepository.Nested)" => "Nested",
                _ => "Update"
            }, field.ConstantValue);
        }
        else
        {
            Assert.Empty(actions);
        }
    }

    [Theory(DisplayName = "A referenced Visual Basic project keeps its bound NameOf constants")]
    [InlineData("NameOf(OldRepository)", null)]
    [InlineData("NameOf(Global.Sample.Game.Infrastructure.Persistence.Features.Heroes.Write.OldRepository)", null)]
    [InlineData("NameOf(OldRepository.Update)", "Update")]
    [InlineData("NameOf(RepositoryAlias)", "RepositoryAlias")]
    [InlineData("NameOf(OldRepository)", null, true)]
    public async Task RenamePreservesVisualBasicNameExpressions(string expression, string? retainedName, bool fixAll = false)
    {
        const string assembly = "Sample.Dependent.Infrastructure";
        var source = WriteRepository.Replace("namespace Sample", $$"""
            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("{{assembly}}")]
            namespace Sample
            """, StringComparison.Ordinal);
        using var workspace = new AdhocWorkspace();
        var repository = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", source);
        var project = ProjectId.CreateNewId();
        var usage = DocumentId.CreateNewId(project);
        var solution = repository.Project.Solution.AddProject(project, assembly, assembly, LanguageNames.VisualBasic)
            .WithProjectCompilationOptions(project, new VisualBasicCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .AddMetadataReferences(project, PersistenceWorkspace.References)
            .AddProjectReference(project, new ProjectReference(repository.Project.Id))
            .AddDocument(usage, "Contract.vb", SourceText.From($$"""
                Imports Sample.Game.Infrastructure.Persistence.Features.Heroes.Write
                Imports RepositoryAlias = Sample.Game.Infrastructure.Persistence.Features.Heroes.Write.OldRepository
                Public Module Contract
                    Public Const Adapter As String = {{expression}}
                End Module
                """));
        var cancellation = TestContext.Current.CancellationToken;
        var before = await solution.GetProject(project)!.GetCompilationAsync(cancellation);
        Assert.DoesNotContain(before!.GetDiagnostics(cancellation), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        var current = solution.GetDocument(repository.Id)!;

        if (fixAll)
        {
            var provider = new PersistenceConventionCodeFixProvider();
            var context = new FixAllContext(current.Project, provider, FixAllScope.Solution, null, provider.FixableDiagnosticIds,
                new DiagnosticProvider(), cancellation);
            var mixed = await ApplyAsync(Assert.IsType<CodeAction>(await provider.GetFixAllProvider().GetFixAsync(context), exactMatch: false));
            var diagnostics = await DiagnosticsAsync(mixed.GetProject(current.Project.Id)!);
            Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "PEF001");
            Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "PEF018");
            Assert.Equal((await solution.GetDocument(usage)!.GetTextAsync(cancellation)).ToString(),
                (await mixed.GetDocument(usage)!.GetTextAsync(cancellation)).ToString());
            return;
        }

        var actions = await GetActionsAsync(current, "PEF001");
        if (retainedName is null)
        {
            Assert.Empty(actions);
            return;
        }

        var changed = await ApplyAsync(Assert.Single(actions));
        var after = await changed.GetProject(project)!.GetCompilationAsync(cancellation);
        var field = Assert.IsType<IFieldSymbol>(Assert.Single(after!.GetTypeByMetadataName("Contract")!.GetMembers("Adapter")), exactMatch: false);
        Assert.Equal(retainedName, field.ConstantValue);
    }

    [Fact(DisplayName = "A rename declines references in source linked into multiple projects")]
    public async Task DeclinesLinkedReferences()
    {
        const string usage = """
            using Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
            internal static class Registration
            {
                internal static System.Type Adapter => typeof(OldRepository);
            }
            """;
        const string firstAssembly = "Sample.Dependent.Infrastructure";
        const string secondAssembly = "Sample.Other.Infrastructure";
        using var workspace = new AdhocWorkspace();
        var source = WriteRepository.Replace("namespace Sample", $$"""
            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("{{firstAssembly}}")]
            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("{{secondAssembly}}")]
            namespace Sample
            """, StringComparison.Ordinal);
        var repository = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", source);
        var first = AddProject(repository.Project.Solution, firstAssembly, "Registration.cs", usage);
        var second = AddProject(first.Project.Solution, secondAssembly, "Registration.cs", usage);
        var reference = new ProjectReference(repository.Project.Id);
        var linked = second.Project.Solution.AddProjectReference(first.Project.Id, reference).AddProjectReference(second.Project.Id, reference);

        Assert.Empty(await GetActionsAsync(linked.GetDocument(repository.Id)!, "PEF001"));
    }

    [Fact(DisplayName = "A linked source declaration is left for manual correction")]
    public async Task LinkedRepository()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", ReadRepository);
        var other = AddProject(document.Project.Solution, "Sample.Another.Infrastructure", "Adapter.cs", ReadRepository);
        Assert.Empty(await GetActionsAsync(other.Project.Solution.GetDocument(document.Id)!, "PEF018"));
    }

    [Fact(DisplayName = "A partial repository cannot be renamed when its declarations have different file names")]
    public async Task RenamePartialAcrossDifferentFiles()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs",
            WriteRepository.Replace("internal class OldRepository", "internal partial class OldRepository", StringComparison.Ordinal));
        var part = DocumentId.CreateNewId(document.Project.Id);
        var solution = document.Project.Solution.AddDocument(part, "RepositoryPart.cs", SourceText.From("""
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
            internal partial class OldRepository;
            """), filePath: PersistenceWorkspace.Root + "RepositoryPart.cs");

        Assert.Empty(await GetActionsAsync(solution.GetDocument(document.Id)!, "PEF001"));
    }

    [Fact(DisplayName = "Renaming leaves a partial declaration in generated source for manual correction")]
    public async Task RenameWithGeneratedPartialDeclaration()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var workspace = new AdhocWorkspace();
        var source = WriteRepository.Replace("internal class OldRepository", "internal partial class OldRepository", StringComparison.Ordinal);
        var original = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", source);
        using var generator = new GeneratedPartialFixture();
        var project = original.Project.AddAnalyzerReference(generator.Reference);
        var document = project.GetDocument(original.Id)!;

        var generated = Assert.Single(await project.GetSourceGeneratedDocumentsAsync(cancellation));
        Assert.Equal("HeroesRepository.cs", Path.GetFileName(generated.FilePath));
        Assert.Empty(await GetActionsAsync(document, "PEF001"));
    }

    [Fact(DisplayName = "A rename is declined when a source generator still refers to the original type name")]
    public async Task RenameWithGeneratedReference()
    {
        using var workspace = new AdhocWorkspace();
        var original = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", WriteRepository);
        using var generator = new GeneratedPartialFixture("""
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
            internal static class Registration
            {
                internal static System.Type Registered => typeof(OldRepository);
            }
            """);
        var project = original.Project.AddAnalyzerReference(generator.Reference);
        var document = project.GetDocument(original.Id)!;
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = (await project.GetCompilationAsync(cancellation))!;
        Assert.DoesNotContain(compilation.GetDiagnostics(cancellation), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

        Assert.Empty(await GetActionsAsync(document, "PEF001"));
    }

    [Fact(DisplayName = "An untitled source document cannot satisfy the file convention through a rename")]
    public async Task RenameDeclinesUntitledRepository()
    {
        using var workspace = new AdhocWorkspace();
        var original = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", WriteRepository);
        var document = original.WithFilePath(null);

        Assert.Null(document.FilePath);
        Assert.Empty(await GetActionsAsync(document, "PEF001"));
    }

    [Fact(DisplayName = "File-local repositories are left for manual correction")]
    public async Task FileLocalRepository()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs",
            ReadRepository.Replace("internal class Adapter", "file class Adapter", StringComparison.Ordinal));
        Assert.Empty(await GetActionsAsync(document, "PEF018"));
    }

    [Fact(DisplayName = "A correct type name in the wrong file remains a path diagnostic")]
    public async Task FileOnlyViolation()
    {
        using var workspace = new AdhocWorkspace();
        var source = WriteRepository.Replace("class OldRepository", "class HeroesRepository", StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "OldRepository.cs", source);
        Assert.Empty(await GetActionsAsync(document, "PEF001"));
    }
}
