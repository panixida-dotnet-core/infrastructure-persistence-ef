using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Inherited public queries are analyzed in their concrete repository context")]
    [InlineData("public HeroReadModel[] Read() => [new()];", "", "PEF021")]
    [InlineData("public HeroReadModel[] Read() => [];", "", "PEF021")]
    [InlineData("protected HeroReadModel[] Read() => [new()];", "", "")]
    [InlineData("public static HeroReadModel[] Read() => [new()];", "", "")]
    [InlineData("public virtual HeroReadModel[] Read() => [new()];", "public override HeroReadModel[] Read() => [];", "PEF021")]
    [InlineData("public HeroReadModel[] Read() => [new()];", "public new HeroReadModel[] Read() => [];", "PEF021")]
    [InlineData("public HeroReadModel[] Read(int count) => [new()];", "public HeroReadModel[] Read() => [];", "PEF021,PEF021")]
    [InlineData("public HeroReadModel[] Read<TArgument>(TArgument argument) => [new()];", "public new HeroReadModel[] Read<TOther>(TOther argument) => [];", "PEF021")]
    [InlineData("public HeroReadModel[] Read<TArgument>(TArgument argument) => [new()];", "public HeroReadModel[] Read(int argument) => [];", "PEF021,PEF021")]
    [InlineData("public HeroReadModel[] Read(ref int count) => [new()];", "public HeroReadModel[] Read(int count) => [];", "PEF021,PEF021")]
    [InlineData("public HeroReadModel[] Read(int count) => [new()];", "public HeroReadModel[] Read(long count) => [];", "PEF021,PEF021")]
    [InlineData("public HeroReadModel[] Read() => [new()];", "public int Read => 0;", "")]
    [InlineData("public T[] Read() => [new()];", "", "PEF021")]
    [InlineData("public partial T[] Read(); public partial T[] Read() => [new()];", "", "PEF021")]
    [InlineData("public partial T[] Read(); public partial T[] Read() => [];", "", "PEF021")]
    [InlineData("public extern HeroReadModel[] Read();", "", "")]
    public async Task InheritedPlainQueries(string baseMethod, string repositoryMethod, string expected)
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("QueryBase.cs", $$"""
            using PANiXiDA.Core.Application.Querying;
            namespace Sample.Game.Infrastructure;
            internal sealed record HeroReadModel : IReadModel;
            internal abstract partial class QueryBase<T> where T : class, new()
            {
                {{baseMethod}}
            }
            """), ("Repository.cs", $$"""
            using System.Threading;
            using System.Threading.Tasks;
            using PANiXiDA.Core.Application.Persistence;
            namespace Sample.Game.Infrastructure;
            internal sealed class Repository : QueryBase<HeroReadModel>, IReadRepository<int>
            {
                public Task<bool> AnyAsync(CancellationToken token) => Task.FromResult(false);
                public Task<bool> ExistsByIdAsync(int id, CancellationToken token) => Task.FromResult(false);
                {{repositoryMethod}}
            }
            """)]);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Theory(DisplayName = "Inherited generic EF queries use the constructed model and repository receiver")]
    [InlineData(Sorted, "")]
    [InlineData(Project, "PEF021")]
    [InlineData("new[] { new HeroReadModel() }.AsQueryable()", "PEF021,PEF022")]
    public async Task InheritedEfQueries(string source, string expected)
    {
        await AnalyzeAsync("", expected, $$"""
            internal abstract class QueryBase<T>(GameReadDbContext context)
                : EfReadRepository<GameReadDbContext, int, HeroReadDbModel>(context) where T : class
            {
                protected abstract IQueryable<T> Source();
                public T[] Read() => Source().ToArray();
            }
            internal sealed class Repository(GameReadDbContext context) : QueryBase<HeroReadModel>(context)
            {
                protected override IQueryable<HeroReadModel> Source() => {{source}};
            }
            """);
    }

    [Theory(DisplayName = "An inherited query with the same repository contract and pagination is reported once")]
    [InlineData(Project, "PEF021")]
    [InlineData(Sorted, "")]
    public async Task InheritedQueryDoesNotDuplicateDeclaration(string query, string expected)
    {
        await AnalyzeAsync("", expected, $$"""
            internal class QueryBase(GameReadDbContext context)
                : EfReadRepository<GameReadDbContext, int, HeroReadDbModel>(context)
            {
                public HeroReadModel[] Read() => {{query}}.ToArray();
            }
            internal sealed class Repository(GameReadDbContext context) : QueryBase(context);
            """);
    }

    [Fact(DisplayName = "A source declaration for an external inherited query has no body to certify")]
    public async Task InheritedExternQuery()
    {
        await AnalyzeAsync("", "", """
            internal abstract class QueryBase
            {
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.InternalCall)]
                public extern HeroReadModel[] Read();
            }
            internal sealed class Repository : QueryBase, IReadRepository<int>
            {
                public Task<bool> AnyAsync(System.Threading.CancellationToken token) => Task.FromResult(false);
                public Task<bool> ExistsByIdAsync(int id, System.Threading.CancellationToken token) => Task.FromResult(false);
            }
            """);
    }

    [Theory(DisplayName = "Inherited overloads are exposed unless a declaration hides the same signature")]
    [InlineData("long", "", "PEF021,PEF021")]
    [InlineData("int", "ref ", "PEF021,PEF021")]
    [InlineData("int", "", "PEF021")]
    public async Task InheritedQueryOverload(string parameterType, string refKind, string expected)
    {
        await AnalyzeAsync("", expected, $$"""
            internal abstract class QueryBase
            {
                public HeroReadModel[] Read(int value) => [new()];
            }
            internal sealed class Repository : QueryBase, IReadRepository<int>
            {
                public {{(parameterType == "int" && refKind.Length == 0 ? "new " : "")}}HeroReadModel[] Read({{refKind}}{{parameterType}} value) => [];
                public Task<bool> AnyAsync(System.Threading.CancellationToken token) => Task.FromResult(false);
                public Task<bool> ExistsByIdAsync(int id, System.Threading.CancellationToken token) => Task.FromResult(false);
            }
            """);
    }

    [Theory(DisplayName = "A generic inherited overload is hidden only by matching parameter types")]
    [InlineData("TItem", "new ", "PEF021")]
    [InlineData("TItem[]", "", "PEF021,PEF021")]
    public async Task InheritedGenericQueryOverload(string parameterType, string modifier, string expected)
    {
        await AnalyzeAsync("", expected, $$"""
            internal abstract class QueryBase
            {
                public HeroReadModel[] Read<T>(T value) => [new()];
            }
            internal sealed class Repository : QueryBase, IReadRepository<int>
            {
                public {{modifier}}HeroReadModel[] Read<TItem>({{parameterType}} value) => [];
                public Task<bool> AnyAsync(System.Threading.CancellationToken token) => Task.FromResult(false);
                public Task<bool> ExistsByIdAsync(int id, System.Threading.CancellationToken token) => Task.FromResult(false);
            }
            """);
    }

    [Theory(DisplayName = "Inherited queries bind array identifiers and nested database model type arguments")]
    [InlineData("T", "")]
    [InlineData("long", "PEF022")]
    public async Task InheritedConstructedMapper(string itemType, string expected)
    {
        await AnalyzeAsync("", expected, $$"""
            internal readonly record struct Identifier<T>(T Value);
            internal static class Models<T>
            {
                internal sealed class DbModel : ReadDbModel<Identifier<T[]>>;
            }
            internal sealed class Mapper<T> : IReadModelMapper<Identifier<T[]>, Models<T>.DbModel, HeroReadModel>
            {
                public static IQueryable<HeroReadModel> ProjectTo(IQueryable<Models<T>.DbModel> input) =>
                    input.Select(_ => new HeroReadModel());
            }
            internal abstract class QueryBase<T, TResult>(GameReadDbContext context)
                : EfReadRepository<GameReadDbContext, Identifier<T[]>, Models<T>.DbModel>(context) where TResult : class
            {
                public TResult Read() => (TResult)(object)Mapper<{{itemType}}>.ProjectTo(default!).First();
            }
            internal sealed class Repository(GameReadDbContext context) : QueryBase<int, HeroReadModel>(context);
            """);
    }

    [Theory(DisplayName = "An interface can expose an inherited query")]
    [InlineData("public HeroReadModel[] Read() => [new()];", "public new HeroReadModel[] Read() => [];", "PEF021,PEF021")]
    [InlineData("public HeroReadModel[] Read() => [new()];", "public new int Read => 0;", "PEF021")]
    [InlineData("HeroReadModel[] IQueries.Read() => [new()];", "public HeroReadModel[] Read() => [];", "PEF021,PEF021")]
    public async Task InheritedInterfaceQueries(string baseMethod, string repositoryMethod, string expected)
    {
        await AnalyzeAsync("", expected, $$"""
            internal interface IQueries { HeroReadModel[] Read(); }
            internal class QueryBase : IQueries
            {
                {{baseMethod}}
            }
            internal sealed class Repository : QueryBase, IReadRepository<int>
            {
                {{repositoryMethod}}
                public Task<bool> AnyAsync(System.Threading.CancellationToken token) => Task.FromResult(false);
                public Task<bool> ExistsByIdAsync(int id, System.Threading.CancellationToken token) => Task.FromResult(false);
            }
            """);
    }

    [Theory(DisplayName = "Reimplementing an interface replaces the inherited explicit query")]
    [InlineData("public HeroReadModel[] Read() => [];", "PEF021")]
    [InlineData("HeroReadModel[] IQueries.Read() => [new()];", "PEF021")]
    public async Task ReimplementedInterfaceQueries(string implementation, string expected)
    {
        await AnalyzeAsync("", expected, $$"""
            internal interface IQueries { HeroReadModel[] Read(); }
            internal class QueryBase : IQueries { HeroReadModel[] IQueries.Read() => [new()]; }
            internal sealed class Repository : QueryBase, IQueries, IReadRepository<int>
            {
                {{implementation}}
                public Task<bool> AnyAsync(System.Threading.CancellationToken token) => Task.FromResult(false);
                public Task<bool> ExistsByIdAsync(int id, System.Threading.CancellationToken token) => Task.FromResult(false);
            }
            """);
    }
}
