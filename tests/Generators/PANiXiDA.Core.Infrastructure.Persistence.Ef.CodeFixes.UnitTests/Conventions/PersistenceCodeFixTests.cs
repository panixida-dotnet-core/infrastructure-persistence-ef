using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.CodeFixes.UnitTests;

public sealed partial class PersistenceCodeFixTests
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
}
