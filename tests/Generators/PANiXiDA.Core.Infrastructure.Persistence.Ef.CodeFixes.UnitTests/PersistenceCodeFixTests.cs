using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Tests;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.CodeFixes.UnitTests;

public sealed class PersistenceCodeFixTests
{
    private const string ReadRepository = """
        using System.Threading;
        using System.Threading.Tasks;
        using PANiXiDA.Core.Application.Persistence;
        namespace Sample.Game.Infrastructure;
        internal class Adapter : IReadRepository<int>
        {
            public Task<bool> ExistsByIdAsync(int id, CancellationToken token) => Task.FromResult(false);
            public Task<bool> AnyAsync(CancellationToken token) => Task.FromResult(false);
        }
        """;

    private const string WriteRepository = """
        using System.Threading;
        using System.Threading.Tasks;
        using PANiXiDA.Core.Domain.Abstractions;
        using PANiXiDA.Core.Domain.AggregateRoots;
        using PANiXiDA.Core.Domain.Identifiers;
        namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
        public readonly record struct HeroId(System.Guid Value) : IStronglyTypedId;
        public sealed class Hero() : AggregateRoot<HeroId>(default);
        internal class OldRepository : IRepository<HeroId, Hero>
        {
            public Task<Hero?> GetByIdAsync(HeroId id, CancellationToken token) => Task.FromResult<Hero?>(null);
            public void Add(Hero entity) { }
            public void Update(Hero entity) { }
            public void Delete(Hero entity) { }
        }
        """;

    private const string ILike = """
        using Microsoft.EntityFrameworkCore;
        namespace Sample.Search.Infrastructure;
        internal static class Search
        {
            internal static bool Matches(string value) => EF.Functions.ILike(value, $"%{value.Trim()}%");
        }
        """;

    [Fact(DisplayName = "A single sealing fix updates an internal repository")]
    public async Task SealsInternalRepository()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", ReadRepository);
        var action = Assert.Single(await GetActionsAsync(document, "PANEF091"));
        var solution = await ApplyAsync(action);
        Assert.Contains("internal sealed class Adapter", (await solution.GetDocument(document.Id)!.GetTextAsync(TestContext.Current.CancellationToken)).ToString());
        Assert.DoesNotContain(await DiagnosticsAsync(solution.GetProject(document.Project.Id)!), diagnostic => diagnostic.Id == "PANEF091");
    }

    [Theory(DisplayName = "Sealing and renaming decline public, derived, conflicting and misplaced declarations")]
    [InlineData("PANEF091", "public ", "", "Adapter.cs")]
    [InlineData("PANEF091", "internal ", "internal sealed class Derived : Adapter;", "Adapter.cs")]
    [InlineData("PANEF073", "", "internal sealed class HeroesRepository;", "HeroesRepository.cs")]
    [InlineData("PANEF073", "", "", "OldRepository.cs")]
    public async Task NoUnsafeFix(string id, string access, string extra, string fileName)
    {
        using var workspace = new AdhocWorkspace();
        var source = id == "PANEF091" ? ReadRepository.Replace("internal class", access + "class", StringComparison.Ordinal) : WriteRepository;
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, fileName, source + "\n" + extra);
        Assert.Empty(await GetActionsAsync(document, id));
    }

    [Fact(DisplayName = "A single ILIKE fix preserves the receiver and argument order")]
    public async Task NamesStaticArguments()
    {
        using var workspace = new AdhocWorkspace();
        var source = ILike.Replace("EF.Functions.ILike(value,", "NpgsqlDbFunctionsExtensions.ILike(EF.Functions, value,", StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, "Sample.Search.Infrastructure", "Search.cs", source);
        var action = Assert.Single(await GetActionsAsync(document, "PANEF146"));
        var solution = await ApplyAsync(action);
        var updated = await solution.GetDocument(document.Id)!.GetTextAsync(TestContext.Current.CancellationToken);
        Assert.Contains("ILike(EF.Functions, matchExpression: value, pattern:", updated.ToString());
        Assert.DoesNotContain(await DiagnosticsAsync(solution.GetProject(document.Project.Id)!), diagnostic => diagnostic.Id == "PANEF146");
    }

    [Fact(DisplayName = "A partial repository is sealed without moving its partial modifier")]
    public async Task SealsAPartialRepository()
    {
        using var workspace = new AdhocWorkspace();
        var source = ReadRepository.Replace("internal class", "internal partial class", StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source);
        var action = Assert.Single(await GetActionsAsync(document, "PANEF091"));
        var solution = await ApplyAsync(action);
        var updated = await solution.GetDocument(document.Id)!.GetTextAsync(TestContext.Current.CancellationToken);
        Assert.Contains("internal sealed partial class Adapter", updated.ToString());
    }

    [Theory(DisplayName = "Sealing declines external friends and protected extension points")]
    [InlineData("friend")]
    [InlineData("protected")]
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
            "protected" => ReadRepository.Replace("    public Task<bool> AnyAsync", "    protected int Value => 0;\n    public Task<bool> AnyAsync", StringComparison.Ordinal),
            _ => ReadRepository.Replace("    public Task<bool> AnyAsync", "    public virtual Task<bool> AnyAsync", StringComparison.Ordinal)
        };
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source);
        Assert.Empty(await GetActionsAsync(document, "PANEF091"));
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
        var action = Assert.Single(await GetActionsAsync(linked.GetDocument(repository.Id)!, "PANEF073"));
        var solution = await ApplyAsync(action);
        Assert.Contains("typeof(HeroesRepository)", (await solution.GetDocument(dependent.Id)!.GetTextAsync(TestContext.Current.CancellationToken)).ToString());
        Assert.Contains("class HeroesRepository", (await solution.GetDocument(repository.Id)!.GetTextAsync(TestContext.Current.CancellationToken)).ToString());
    }

    [Fact(DisplayName = "Solution Fix All applies safe edits across projects and leaves SQL and layout diagnostics")]
    public async Task FixAllAcrossProjects()
    {
        using var workspace = new AdhocWorkspace();
        var repository = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", WriteRepository);
        var search = AddProject(repository.Project.Solution, "Sample.Search.Infrastructure", "Search.cs", ILike + """

                internal static class Guarded
                {
                    internal static bool Matches(string? value) => value != null && EF.Functions.ILike(value, "fixed");
                }
                """);
        var provider = new PersistenceConventionCodeFixProvider();
        var document = search.Project.Solution.GetDocument(repository.Id)!;
        var action = Assert.Single(await GetActionsAsync(document, "PANEF073"));
        var context = new FixAllContext(document.Project, provider, FixAllScope.Solution, action.EquivalenceKey,
            provider.FixableDiagnosticIds, new DiagnosticProvider(), TestContext.Current.CancellationToken);

        var fix = await provider.GetFixAllProvider().GetFixAsync(context);
        Assert.NotNull(fix);
        var solution = await ApplyAsync(fix);
        Assert.Contains("sealed class HeroesRepository", (await solution.GetDocument(repository.Id)!.GetTextAsync(TestContext.Current.CancellationToken)).ToString());
        var updatedSearch = (await solution.GetDocument(search.Id)!.GetTextAsync(TestContext.Current.CancellationToken)).ToString();
        Assert.Contains("ILike(matchExpression: value, pattern:", updatedSearch);
        Assert.Contains("value != null", updatedSearch);
        var diagnostics = (await Task.WhenAll(solution.Projects.Select(DiagnosticsAsync))).SelectMany(items => items).ToArray();
        Assert.Equal(["PANEF075", "PANEF146", "PANEF147"], diagnostics.Select(diagnostic => diagnostic.Id).Order());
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
        var registration = Assert.Single(await GetActionsAsync(document, "PANEF091"));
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

    [Fact(DisplayName = "A linked source declaration is left for manual correction")]
    public async Task LinkedRepository()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", ReadRepository);
        var other = AddProject(document.Project.Solution, "Sample.Another.Infrastructure", "Adapter.cs", ReadRepository);
        Assert.Empty(await GetActionsAsync(other.Project.Solution.GetDocument(document.Id)!, "PANEF091"));
    }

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
        Assert.Empty(await GetActionsAsync(solution.GetDocument(document.Id)!, "PANEF073"));
    }

    [Fact(DisplayName = "File-local repositories are left for manual correction")]
    public async Task FileLocalRepository()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs",
            ReadRepository.Replace("internal class Adapter", "file class Adapter", StringComparison.Ordinal));
        Assert.Empty(await GetActionsAsync(document, "PANEF091"));
    }

    [Fact(DisplayName = "A correct type name in the wrong file remains a path diagnostic")]
    public async Task FileOnlyViolation()
    {
        using var workspace = new AdhocWorkspace();
        var source = WriteRepository.Replace("class OldRepository", "class HeroesRepository", StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "OldRepository.cs", source);
        Assert.Empty(await GetActionsAsync(document, "PANEF073"));
    }

    [Theory(DisplayName = "A stale ILIKE diagnostic does not edit a changed invocation")]
    [InlineData("""EF.Functions.ILike(matchExpression: value, pattern: $"%{value.Trim()}%")""")]
    [InlineData("""EF.Functions.ILike(value, $"%{value.Trim()}%", "!")""")]
    [InlineData("string.Equals(value, value)")]
    [InlineData("Unknown(value)")]
    public async Task StaleInvocation(string expression)
    {
        using var workspace = new AdhocWorkspace();
        var source = ILike.Replace("""EF.Functions.ILike(value, $"%{value.Trim()}%")""", expression, StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, "Sample.Search.Infrastructure", "Search.cs", source);
        var root = await document.GetSyntaxRootAsync(TestContext.Current.CancellationToken);
        var target = root!.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>().First();
        Assert.Empty(await GetActionsForStaleDiagnosticAsync(document, target, "PANEF146", "NameArguments", "true"));
    }

    [Theory(DisplayName = "A stale type diagnostic is checked against the current declaration")]
    [InlineData("PANEF091", "SealType", "true")]
    [InlineData("PANEF073", "ExpectedName", "Adapter")]
    [InlineData("PANEF073", "ExpectedName", "Invalid Name")]
    public async Task StaleDeclaration(string id, string key, string value)
    {
        using var workspace = new AdhocWorkspace();
        var source = ReadRepository.Replace("internal class Adapter", "internal sealed class Adapter", StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source);
        var root = await document.GetSyntaxRootAsync(TestContext.Current.CancellationToken);
        var target = root!.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax>().Single();
        Assert.Empty(await GetActionsForStaleDiagnosticAsync(document, target, id, key, value));
    }

    private static async Task<List<CodeAction>> GetActionsForStaleDiagnosticAsync(Document document, SyntaxNode node, string id,
        string property, string value)
    {
        var descriptor = new PersistenceArchitectureAnalyzer().SupportedDiagnostics.Single(rule => rule.Id == id);
        var diagnostic = Diagnostic.Create(descriptor, node.GetLocation(), ImmutableDictionary<string, string?>.Empty.Add(property, value),
            "Stale diagnostic");
        var actions = new List<CodeAction>();
        var provider = new PersistenceConventionCodeFixProvider();
        await provider.RegisterCodeFixesAsync(new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), TestContext.Current.CancellationToken));
        return actions;
    }

    [Fact(DisplayName = "A substring violation with named arguments and a SQL null guard has no safe fix")]
    public async Task LeavesSqlBehaviorToTheAuthor()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, "Sample.Search.Infrastructure", "Search.cs",
            ILike.Replace("EF.Functions.ILike(value, $\"%{value.Trim()}%\")",
                "value != null && EF.Functions.ILike(matchExpression: value, pattern: value)", StringComparison.Ordinal));
        Assert.Empty(await GetActionsAsync(document, "PANEF146"));
        Assert.Empty(await GetActionsAsync(document, "PANEF147"));
    }

    private static Document AddProject(Solution solution, string name, string file, string source)
    {
        var projectId = ProjectId.CreateNewId();
        var documentId = DocumentId.CreateNewId(projectId);
        return solution.AddProject(ProjectInfo.Create(projectId, VersionStamp.Create(), name, name, LanguageNames.CSharp,
                compilationOptions: PersistenceWorkspace.CompilationOptions, parseOptions: PersistenceWorkspace.ParseOptions,
                metadataReferences: PersistenceWorkspace.References))
            .AddDocument(documentId, file, SourceText.From(source), filePath: PersistenceWorkspace.Root + file).GetDocument(documentId)!;
    }

    private static async Task<List<CodeAction>> GetActionsAsync(Document document, string id)
    {
        var tree = await document.GetSyntaxTreeAsync(TestContext.Current.CancellationToken);
        var diagnostic = Assert.Single(await DiagnosticsAsync(document.Project), item => item.Id == id && item.Location.SourceTree == tree);
        var actions = new List<CodeAction>();
        var provider = new PersistenceConventionCodeFixProvider();
        await provider.RegisterCodeFixesAsync(new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), TestContext.Current.CancellationToken));
        return actions;
    }

    private static async Task<Solution> ApplyAsync(CodeAction action) =>
        (await action.GetOperationsAsync(TestContext.Current.CancellationToken)).OfType<ApplyChangesOperation>().Single().ChangedSolution;

    private static async Task<ImmutableArray<Diagnostic>> DiagnosticsAsync(Project project)
    {
        var compilation = await project.GetCompilationAsync();
        return await compilation!.WithAnalyzers([new PersistenceArchitectureAnalyzer()],
            new AnalyzerOptions([], new PersistenceWorkspace.Configuration(["layout", "ilike"]))).GetAnalyzerDiagnosticsAsync();
    }

    private sealed class DiagnosticProvider : FixAllContext.DiagnosticProvider
    {
        public override async Task<IEnumerable<Diagnostic>> GetDocumentDiagnosticsAsync(Document document, CancellationToken cancellationToken) =>
            (await DiagnosticsAsync(document.Project)).Where(diagnostic => diagnostic.Location.SourceTree?.FilePath == document.FilePath);

        public override Task<IEnumerable<Diagnostic>> GetProjectDiagnosticsAsync(Project project, CancellationToken cancellationToken) =>
            Task.FromResult(Enumerable.Empty<Diagnostic>());

        public override async Task<IEnumerable<Diagnostic>> GetAllDiagnosticsAsync(Project project, CancellationToken cancellationToken) =>
            await DiagnosticsAsync(project);
    }
}
