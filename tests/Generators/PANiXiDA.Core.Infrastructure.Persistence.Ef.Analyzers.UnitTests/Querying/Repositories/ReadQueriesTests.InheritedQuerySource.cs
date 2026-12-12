using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "A referenced project's query body stays outside the current compilation")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InheritedExternalQuery(bool sourceReference)
    {
        const string external = """
            using PANiXiDA.Core.Application.Querying;
            namespace Sample.Shared;
            public sealed record HeroReadModel : IReadModel;
            public abstract class QueryBase
            {
                public HeroReadModel[] Read() => [new()];
            }
            """;
        var reference = sourceReference
            ? PersistenceWorkspace.Create("Sample.Shared", [("Queries.cs", external)]).ToMetadataReference()
            : (Microsoft.CodeAnalysis.MetadataReference)PersistenceWorkspace.CompileReference("Sample.Shared", external);

        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Repository.cs", """
            using System.Threading;
            using System.Threading.Tasks;
            using PANiXiDA.Core.Application.Persistence;
            using Sample.Shared;
            namespace Sample.Game.Infrastructure;
            internal sealed class Repository : QueryBase, IReadRepository<int>
            {
                public Task<bool> AnyAsync(CancellationToken token) => Task.FromResult(false);
                public Task<bool> ExistsByIdAsync(int id, CancellationToken token) => Task.FromResult(false);
            }
            """)], references: reference);

        Assert.Empty(diagnostics);
    }

    [Theory(DisplayName = "Inherited diagnostics use the authored identifier of a partial repository")]
    [InlineData("Repository.cs", true)]
    [InlineData("Generated/Repository.cs", false)]
    public async Task InheritedQuerySourceLocation(string repositoryPath, bool reported)
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([
            ("QueryBase.cs", """
                using PANiXiDA.Core.Application.Querying;
                namespace Sample.Game.Infrastructure;
                internal sealed record Model : IReadModel;
                internal class QueryBase { public Model[] Read() => [new()]; }
                """),
            ("Generated/Repository.Partial.cs", """
                namespace Sample.Game.Infrastructure;
                internal sealed partial class Repository;
                """),
            (repositoryPath, """
                using System.Threading;
                using System.Threading.Tasks;
                using PANiXiDA.Core.Application.Persistence;
                namespace Sample.Game.Infrastructure;
                internal sealed partial class Repository : QueryBase, IReadRepository<int>
                {
                    public Task<bool> AnyAsync(CancellationToken token) => Task.FromResult(false);
                    public Task<bool> ExistsByIdAsync(int id, CancellationToken token) => Task.FromResult(false);
                }
                """)]);

        if (reported)
        {
            var diagnostic = Assert.Single(diagnostics);
            Assert.Equal("PEF021", diagnostic.Id);
            var location = diagnostic.Location;
            Assert.Equal(PersistenceWorkspace.Root + repositoryPath, location.SourceTree!.FilePath);
            Assert.Equal("Repository", location.SourceTree.GetText(TestContext.Current.CancellationToken).ToString(location.SourceSpan));
        }
        else
        {
            Assert.Empty(diagnostics);
        }
    }

    [Theory(DisplayName = "Inherited queries from other projects stay in their own compilation")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReferencedInheritedQuery(bool sourceReference)
    {
        const string external = """
            using PANiXiDA.Core.Application.Querying;
            namespace Sample.Shared;
            public sealed record Model : IReadModel;
            public abstract class QuerySource
            {
                public Model[] Read() => [new()];
            }
            """;
        var reference = sourceReference
            ? PersistenceWorkspace.Create("Sample.Shared", [("QuerySource.cs", external)]).ToMetadataReference()
            : PersistenceWorkspace.CompileReference("Sample.Shared", external);

        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Repository.cs", """
            using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            using PANiXiDA.Core.Application.Persistence;
            using PANiXiDA.Core.Application.Querying.Sorting;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;
            using Sample.Shared;
            namespace Sample.Game.Infrastructure;
            internal sealed class Sorting : IReadModelSorting<Model>
            {
                public static SortingParameters DefaultSorting => SortingParameters.None;
                public static IQueryable<Model> ApplySorting(IQueryable<Model> input, SortingParameters sorting) => input;
            }
            internal sealed class Repository : QuerySource, IReadRepository<int>
            {
                public Task<bool> AnyAsync(CancellationToken token) => Task.FromResult(false);
                public Task<bool> ExistsByIdAsync(int id, CancellationToken token) => Task.FromResult(false);
            }
            """)], references: reference);

        Assert.Empty(QueryDiagnosticIds(diagnostics));
    }
}
