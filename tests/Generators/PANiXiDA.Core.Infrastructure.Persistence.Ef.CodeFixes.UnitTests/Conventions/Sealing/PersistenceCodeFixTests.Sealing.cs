using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Text;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.CodeFixes.UnitTests;

public sealed partial class PersistenceCodeFixTests
{
    [Fact(DisplayName = "A single sealing fix updates an internal repository")]
    public async Task SealsInternalRepository()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", ReadRepository);
        var action = Assert.Single(await GetActionsAsync(document, "PEF018"));
        var solution = await ApplyAsync(action);
        Assert.Contains("internal sealed class Adapter", (await solution.GetDocument(document.Id)!.GetTextAsync(TestContext.Current.CancellationToken)).ToString());
        Assert.DoesNotContain(await DiagnosticsAsync(solution.GetProject(document.Project.Id)!), diagnostic => diagnostic.Id == "PEF018");
    }

    [Fact(DisplayName = "An unresolved assembly attribute does not prevent sealing an independent declaration")]
    public async Task SealsWithAnUnresolvedAssemblyAttribute()
    {
        using var workspace = new AdhocWorkspace();
        var source = ReadRepository.Replace("namespace Sample", "[assembly: MissingAttribute]\nnamespace Sample", StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source);
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = (await document.Project.GetCompilationAsync(cancellation))!;
        Assert.Contains(compilation.GetDiagnostics(cancellation), diagnostic => diagnostic.Id == "CS0246");

        var solution = await ApplyAsync(Assert.Single(await GetActionsAsync(document, "PEF018")));
        var updated = await solution.GetDocument(document.Id)!.GetTextAsync(cancellation);

        Assert.Contains("internal sealed class Adapter", updated.ToString());
        Assert.Contains("[assembly: MissingAttribute]", updated.ToString());
    }

    [Fact(DisplayName = "An untitled source document supports sealing without a physical file")]
    public async Task SealsUntitledRepository()
    {
        using var workspace = new AdhocWorkspace();
        var original = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", ReadRepository);
        var document = original.Project.Solution.WithDocumentFilePath(original.Id, null).GetDocument(original.Id)!;
        var action = Assert.Single(await GetActionsAsync(document, "PEF018"));

        var solution = await ApplyAsync(action);

        Assert.Contains("internal sealed class Adapter",
            (await solution.GetDocument(document.Id)!.GetTextAsync(TestContext.Current.CancellationToken)).ToString());
    }

    [Theory(DisplayName = "Sealing and renaming decline public, derived, conflicting and misplaced declarations")]
    [InlineData("PEF018", "public ", "", "Adapter.cs")]
    [InlineData("PEF018", "internal ", "internal sealed class Derived : Adapter;", "Adapter.cs")]
    [InlineData("PEF001", "", "internal sealed class HeroesRepository;", "HeroesRepository.cs")]
    [InlineData("PEF001", "", "", "OldRepository.cs")]
    public async Task NoUnsafeFix(string id, string access, string extra, string fileName)
    {
        using var workspace = new AdhocWorkspace();
        var source = id == "PEF018" ? ReadRepository.Replace("internal class", access + "class", StringComparison.Ordinal) : WriteRepository;
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, fileName, source + "\n" + extra);
        Assert.Empty(await GetActionsAsync(document, id));
    }

    [Fact(DisplayName = "A partial repository is sealed without moving its partial modifier")]
    public async Task SealsAPartialRepository()
    {
        using var workspace = new AdhocWorkspace();
        var source = ReadRepository.Replace("internal class", "internal partial class", StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source);
        var action = Assert.Single(await GetActionsAsync(document, "PEF018"));
        var solution = await ApplyAsync(action);
        var updated = await solution.GetDocument(document.Id)!.GetTextAsync(TestContext.Current.CancellationToken);
        Assert.Contains("internal sealed partial class Adapter", updated.ToString());
    }

    [Fact(DisplayName = "Sealing considers declarations in every partial source document")]
    public async Task PartialRepositoryWithExtensionPoint()
    {
        using var workspace = new AdhocWorkspace();
        var source = ReadRepository.Replace("internal class", "internal partial class", StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source);
        var otherId = DocumentId.CreateNewId(document.Project.Id);
        var solution = document.Project.Solution.AddDocument(otherId, "Adapter.Extensions.cs", SourceText.From("""
            namespace Sample.Game.Infrastructure;
            internal partial class Adapter
            {
                protected internal virtual int Value => 0;
            }
            """), filePath: PersistenceWorkspace.Root + "Adapter.Extensions.cs");

        var diagnostics = await DiagnosticsAsync(solution.GetProject(document.Project.Id)!);
        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "PEF018");
        var actionProvider = new PersistenceConventionCodeFixProvider();
        foreach (var diagnostic in diagnostics.Where(diagnostic => diagnostic.Id == "PEF018"))
        {
            var part = solution.GetDocument(diagnostic.Location.SourceTree!)!;
            var actions = new List<CodeAction>();
            await actionProvider.RegisterCodeFixesAsync(new CodeFixContext(part, diagnostic, (action, _) => actions.Add(action),
                TestContext.Current.CancellationToken));
            Assert.Empty(actions);
        }
    }

    [Fact(DisplayName = "Sealing declines a repository when another partial declaration is linked")]
    public async Task LinkedPartialRepository()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs",
            ReadRepository.Replace("internal class Adapter", "internal partial class Adapter", StringComparison.Ordinal));
        const string partial = "namespace Sample.Game.Infrastructure; internal partial class Adapter;";
        const string fileName = "Adapter.Part.cs";
        var part = DocumentId.CreateNewId(document.Project.Id);
        var solution = document.Project.Solution.AddDocument(part, fileName, SourceText.From(partial),
            filePath: PersistenceWorkspace.Root + fileName);
        var other = AddProject(solution, "Sample.Other.Infrastructure", fileName, partial);

        Assert.Empty(await GetActionsAsync(other.Project.Solution.GetDocument(document.Id)!, "PEF018"));
    }

    [Fact(DisplayName = "Sealing preserves inherited overrides and existing unrelated compiler errors")]
    public async Task SealsOverrideWithExistingError()
    {
        using var workspace = new AdhocWorkspace();
        var source = ReadRepository.Replace("internal class Adapter : IReadRepository<int>", "internal class Adapter : Base, IReadRepository<int>",
            StringComparison.Ordinal).Replace("{\n    public Task<bool>", "{\n    protected override int Value => 1;\n    public Task<bool>", StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source + """

            internal abstract class Base { protected abstract int Value { get; } }
            internal class Incomplete { private MissingType? _value; }
            """);
        var action = Assert.Single(await GetActionsAsync(document, "PEF018"));

        var solution = await ApplyAsync(action);

        Assert.DoesNotContain(await DiagnosticsAsync(solution.GetProject(document.Project.Id)!), diagnostic => diagnostic.Id == "PEF018");
    }

    [Theory(DisplayName = "Sealing declines external friends and protected extension points")]
    [InlineData("friend")]
    [InlineData("protected")]
    [InlineData("protected internal")]
    [InlineData("private protected")]
    [InlineData("virtual")]
    public async Task DeclinesUnverifiedSealing(string scenario)
    {
        using var workspace = new AdhocWorkspace();
        var source = scenario switch
        {
            "friend" => ReadRepository.Replace("namespace Sample", """
                [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("External.Consumer")]
                namespace Sample
                """, StringComparison.Ordinal),
            "protected" or "protected internal" or "private protected" => ReadRepository.Replace("    public Task<bool> AnyAsync",
                $"    {scenario} int Value => 0;\n    public Task<bool> AnyAsync", StringComparison.Ordinal),
            _ => ReadRepository.Replace("    public Task<bool> AnyAsync", "    public virtual Task<bool> AnyAsync", StringComparison.Ordinal)
        };
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source);
        Assert.Empty(await GetActionsAsync(document, "PEF018"));
    }

    [Theory(DisplayName = "Sealing requires the friend assembly that the dependent project can actually reference")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task FriendAssemblyIdentity(bool signedFriend, bool verified)
    {
        using var workspace = new AdhocWorkspace();
        const string friend = "Sample.Dependent.Infrastructure";
        var publicKey = typeof(object).Assembly.GetName().GetPublicKey()!;
        var friendName = signedFriend ? friend + ", PublicKey=" + Convert.ToHexString(publicKey) : friend;
        var source = ReadRepository.Replace("namespace Sample", $$"""
            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("{{friendName}}")]
            namespace Sample
            """, StringComparison.Ordinal);
        var repository = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source);
        var consumer = AddProject(repository.Project.Solution, friend, "Consumer.cs", "internal sealed class Consumer;");
        if (signedFriend && verified)
        {
            consumer = consumer.Project.WithCompilationOptions(consumer.Project.CompilationOptions!.WithCryptoPublicKey([.. publicKey]))
                .GetDocument(consumer.Id)!;
        }

        var solution = signedFriend || verified
            ? consumer.Project.Solution.AddProjectReference(consumer.Project.Id, new ProjectReference(repository.Project.Id))
            : consumer.Project.Solution;

        var actions = await GetActionsAsync(solution.GetDocument(repository.Id)!, "PEF018");

        if (verified)
        {
            var updated = await ApplyAsync(Assert.Single(actions));
            Assert.DoesNotContain(await DiagnosticsAsync(updated.GetProject(repository.Project.Id)!), diagnostic => diagnostic.Id == "PEF018");
        }
        else
        {
            Assert.Empty(actions);
        }
    }

    [Theory(DisplayName = "Incomplete or invalid friend assembly declarations keep sealing unavailable")]
    [InlineData("null")]
    [InlineData("\"Sample.Dependent.Infrastructure, PublicKey=unexpected\"")]
    [InlineData("\"Sample.Dependent.Infrastructure, Version=1.0.0.0\"")]
    public async Task InvalidFriendAssemblyIdentity(string declaration)
    {
        using var workspace = new AdhocWorkspace();
        var source = ReadRepository.Replace("namespace Sample", $$"""
            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo({{declaration}})]
            namespace Sample
            """, StringComparison.Ordinal);
        var repository = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source);

        Assert.Empty(await GetActionsAsync(repository, "PEF018"));
    }

    [Fact(DisplayName = "A semantic rename updates a dependent project's reference to an internal repository")]
    public async Task RenamesReferencesAcrossProjects()
    {
        using var workspace = new AdhocWorkspace();
        var source = WriteRepository.Replace("namespace Sample", """
            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Sample.Dependent.Infrastructure")]
            namespace Sample
            """, StringComparison.Ordinal);
        var repository = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", source);
        var dependent = AddProject(repository.Project.Solution, "Sample.Dependent.Infrastructure", "Registration.cs", """
            using Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
            internal static class Registration
            {
                internal static System.Type Adapter => typeof(OldRepository);
            }
            """);
        var linked = dependent.Project.Solution.AddProjectReference(dependent.Project.Id, new ProjectReference(repository.Project.Id));
        var action = Assert.Single(await GetActionsAsync(linked.GetDocument(repository.Id)!, "PEF001"));
        var solution = await ApplyAsync(action);
        Assert.Contains("typeof(HeroesRepository)", (await solution.GetDocument(dependent.Id)!.GetTextAsync(TestContext.Current.CancellationToken)).ToString());
        Assert.Contains("class HeroesRepository", (await solution.GetDocument(repository.Id)!.GetTextAsync(TestContext.Current.CancellationToken)).ToString());
    }

    [Fact(DisplayName = "Sealing a handwritten partial declaration also seals the generated part in the compilation")]
    public async Task SealsWithGeneratedPartialDeclaration()
    {
        using var workspace = new AdhocWorkspace();
        var source = WriteRepository.Replace("internal class OldRepository", "internal partial class OldRepository", StringComparison.Ordinal);
        var original = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", source);
        using var generator = new GeneratedPartialFixture();
        var project = original.Project.AddAnalyzerReference(generator.Reference);
        var document = project.GetDocument(original.Id)!;
        var cancellation = TestContext.Current.CancellationToken;
        Assert.Single(await project.GetSourceGeneratedDocumentsAsync(cancellation));

        var solution = await ApplyAsync(Assert.Single(await GetActionsAsync(document, "PEF018")));
        var updated = solution.GetProject(project.Id)!;
        var compilation = (await updated.GetCompilationAsync(cancellation))!;

        Assert.True(compilation.GetTypeByMetadataName("Sample.Game.Infrastructure.Persistence.Features.Heroes.Write.OldRepository")!.IsSealed);
        Assert.DoesNotContain(await DiagnosticsAsync(updated), diagnostic => diagnostic.Id == "PEF018");
    }
}
