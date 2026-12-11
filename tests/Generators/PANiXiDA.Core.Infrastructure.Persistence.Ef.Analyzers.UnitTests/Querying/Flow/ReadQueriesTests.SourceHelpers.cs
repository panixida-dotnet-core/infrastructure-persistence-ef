using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Ordinary source helpers preserve the effects of their actual collection arguments")]
    [InlineData("ReverseItems(items); return items;", "PEF021")]
    [InlineData("ForwardReverse(items); return items;", "PEF021")]
    [InlineData("ReplaceItem(items); return items;", "PEF021,PEF022")]
    [InlineData("ObserveItems(items); return items;", "")]
    [InlineData("TouchDetails(items[0].Details); return items;", "PEF021")]
    [InlineData("Action<List<HeroReadModel>> reverse = ReverseItems; reverse(items); return items;", "PEF021")]
    [InlineData("ReverseItems(new List<HeroReadModel>()); return items;", "")]
    [InlineData("return Forward(items);", "")]
    [InlineData("items.ForEach(VisitItem); return items;", "")]
    public async Task OrdinarySourceHelpers(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read() { var items = {{Sorted}}.ToList(); {{statements}} }
            private static void ReverseItems(List<HeroReadModel> values) => values.Reverse();
            private static void ForwardReverse(List<HeroReadModel> values) => ReverseItems(values);
            private static void ReplaceItem(List<HeroReadModel> values) => values[0] = new();
            private static void ObserveItems(IReadOnlyList<HeroReadModel> values) => _ = values.Count;
            private static void TouchDetails(HeroDetails details) => details.SortKey++;
            private static List<T> Forward<T>(List<T> values) => values;
            private static void VisitItem(HeroReadModel model) => _ = model.Details.SortKey;
            """, expected, """
            internal sealed class HeroDetails { public int SortKey { get; set; } }
            internal sealed partial record HeroReadModel { public HeroDetails Details { get; } = new(); }
            """);
    }

    [Fact(DisplayName = "Constrained mapper and sorter type parameters use the matching static contracts")]
    public async Task StaticAbstractCalls()
    {
        await AnalyzeAsync("""
            public HeroReadModel[] Read<TMapper, TSorter>(bool choice)
                where TMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>
                where TSorter : IReadModelSorting<HeroReadModel>
            {
                var projected = TMapper.ProjectTo(Query);
                return TSorter.ApplySorting(projected, SortingParameters.None).ToArray();
            }
            """, "");
    }

    [Fact(DisplayName = "EF repository helpers preserve evidence from constrained mapper and sorter arguments")]
    public async Task ConstrainedRepositoryHelpers()
    {
        await AnalyzeAsync("""
            public Task<PaginationResult<HeroReadModel>> Page<TMapper, TSorter>(PaginationParameters page)
                where TMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>
                where TSorter : IReadModelSorting<HeroReadModel> =>
                    GetPagedResultAsync<HeroReadModel, TMapper, TSorter>(Query, page, SortingParameters.None, default);

            public Task<HeroReadModel?> One<TMapper>(int id)
                where TMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel> =>
                    GetByIdAsync<HeroReadModel, TMapper>(id, default);

            public Task<HeroReadModel?> ThroughConstraint<TMapper, TContract>(int id)
                where TMapper : TContract
                where TContract : IHeroMapper =>
                    GetByIdAsync<HeroReadModel, TMapper>(id, default);
            """, "", "internal interface IHeroMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>;");
    }

    [Fact(DisplayName = "EF helper metadata with weaker constraints still requires matching mapper and sorter types")]
    public async Task UnconstrainedHelperArguments()
    {
        var library = PersistenceWorkspace.CompileReference("Alternative.Ef.Persistence", """
            using System.Threading.Tasks;
            using PANiXiDA.Core.Application.Querying;
            using PANiXiDA.Core.Application.Querying.Pagination;

            namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Read
            {
                public abstract class EfReadRepository<TContext, TId, TDbModel>
                {
                    protected Task<TModel?> GetByIdAsync<TModel, TMapper>(TId id) where TModel : class => throw new System.NotImplementedException();
                    protected Task<PaginationResult<TModel>> GetPagedResultAsync<TModel, TMapper, TSorter>() => throw new System.NotImplementedException();
                }
            }
            namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping
            {
                public interface IReadModelMapper<TId, TDbModel, TModel> where TModel : IReadModel;
            }
            namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting
            {
                public interface IReadModelSorting<TModel>;
            }
            """);
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Repository.cs", """
            using System.Threading;
            using System.Threading.Tasks;
            using PANiXiDA.Core.Application.Persistence;
            using PANiXiDA.Core.Application.Querying;
            using PANiXiDA.Core.Application.Querying.Pagination;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;

            namespace Sample.Game.Infrastructure;
            internal sealed record HeroReadModel : IReadModel;
            internal sealed record OtherReadModel : IReadModel;
            internal sealed class HeroDbModel;
            internal sealed class OtherDbModel;
            internal sealed class HeroMapper : IReadModelMapper<int, HeroDbModel, HeroReadModel>;
            internal sealed class WrongId : IReadModelMapper<long, HeroDbModel, HeroReadModel>;
            internal sealed class WrongDb : IReadModelMapper<int, OtherDbModel, HeroReadModel>;
            internal sealed class WrongResult : IReadModelMapper<int, HeroDbModel, OtherReadModel>;
            internal sealed class OtherSorter : IReadModelSorting<OtherReadModel>;
            internal sealed class Repository : EfReadRepository<object, int, HeroDbModel>, IReadRepository<int>
            {
                public Task<bool> AnyAsync(CancellationToken token) => Task.FromResult(false);
                public Task<bool> ExistsByIdAsync(int id, CancellationToken token) => Task.FromResult(false);
                public Task<HeroReadModel?> ById() => GetByIdAsync<HeroReadModel, WrongId>(0);
                public Task<HeroReadModel?> ByDatabaseModel() => GetByIdAsync<HeroReadModel, WrongDb>(0);
                public Task<HeroReadModel?> ByResult() => GetByIdAsync<HeroReadModel, WrongResult>(0);
                public Task<PaginationResult<HeroReadModel>> Page() => GetPagedResultAsync<HeroReadModel, HeroMapper, OtherSorter>();
                public Task<HeroReadModel?> ByRepeatedConstraint<TMapper, TFirst, TSecond, TContract>()
                    where TMapper : TFirst, TSecond
                    where TFirst : TContract
                    where TSecond : TContract
                    where TContract : IReadModelMapper<long, HeroDbModel, HeroReadModel> =>
                        GetByIdAsync<HeroReadModel, TMapper>(0);
            }
            """)]);
        var runtime = Assert.Single(compilation.References, reference =>
            Path.GetFileNameWithoutExtension(reference.Display) == "PANiXiDA.Core.Infrastructure.Persistence.Ef");
        var diagnostics = await PersistenceWorkspace.AnalyzeCompilationAsync(compilation.RemoveReferences(runtime).AddReferences(library),
            new PersistenceWorkspace.Configuration(["query"]), compile: true);

        Assert.Equal(["PEF021", "PEF022", "PEF022", "PEF022", "PEF022"], diagnostics.Select(diagnostic => diagnostic.Id));
    }

    [Fact(DisplayName = "An unrelated same-named repository helper cannot establish projection")]
    public async Task UnrelatedRepositoryHelper()
    {
        await AnalyzeAsync("""
            public HeroReadModel? Read(bool choice) => GetByIdAsync<HeroReadModel>(choice);
            private static HeroReadModel GetByIdAsync<T>(bool choice) where T : class => new();
            """, "PEF022");
    }

    [Theory(DisplayName = "Constructed source helpers retain matching mapper and sorter contracts")]
    [InlineData("Project<HeroReadModel, HeroMapper>().First()", "HeroReadModel")]
    [InlineData("Forward<HeroReadModel, HeroMapper>().First()", "HeroReadModel")]
    [InlineData("Sort<HeroReadModel, HeroSorter>(Project<HeroReadModel, HeroMapper>()).ToArray()", "HeroReadModel[]")]
    [InlineData("TypedProjection<HeroReadModel, HeroMapper>.Apply(Query).First()", "HeroReadModel")]
    public async Task ConstructedSourceHelpers(string expression, string result)
    {
        await AnalyzeAsync($$"""
            public {{result}} Read() => {{expression}};
            private IQueryable<TModel> Project<TModel, TMapper>()
                where TModel : IReadModel
                where TMapper : IReadModelMapper<int, HeroReadDbModel, TModel> => TMapper.ProjectTo(Query);
            private IQueryable<TModel> Forward<TModel, TMapper>()
                where TModel : IReadModel
                where TMapper : IReadModelMapper<int, HeroReadDbModel, TModel> => Project<TModel, TMapper>();
            private static IQueryable<TModel> Sort<TModel, TSorter>(IQueryable<TModel> source)
                where TModel : IReadModel
                where TSorter : IReadModelSorting<TModel> => TSorter.ApplySorting(source, SortingParameters.None);
            private static class TypedProjection<TModel, TMapper>
                where TModel : IReadModel
                where TMapper : IReadModelMapper<int, HeroReadDbModel, TModel>
            {
                public static IQueryable<TModel> Apply(IQueryable<HeroReadDbModel> source) => TMapper.ProjectTo(source);
            }
            """, "");
    }

    [Fact(DisplayName = "Apparent flow across a user-defined conversion cannot establish projection")]
    public async Task UserDefinedConversion()
    {
        await AnalyzeAsync("""
            public HeroReadModel Read(bool choice) => new Wrapper();
            """, "PEF022", """
            internal readonly record struct Wrapper
            {
                public static implicit operator HeroReadModel(Wrapper wrapper) => new();
            }
            """);
    }

    [Theory(DisplayName = "The returned values of local functions and delegates retain their query evidence")]
    [InlineData("HeroReadModel", "HeroReadModel Get() => " + Project + ".First(); return Get();", "")]
    [InlineData("HeroReadModel", "HeroReadModel Get() => new(); return Get();", "PEF022")]
    [InlineData("HeroReadModel[]", "IQueryable<HeroReadModel> Get() => " + Sorted + "; return Get().ToArray();", "")]
    [InlineData("HeroReadModel[]", "IQueryable<HeroReadModel> Get() => choice ? " + Sorted + " : " + Project + "; return Get().ToArray();", "PEF021")]
    [InlineData("Task<HeroReadModel>", "HeroReadModel Get() => " + Project + ".First(); return Task.FromResult(Get());", "")]
    [InlineData("ValueTask<HeroReadModel[]>", "async ValueTask<HeroReadModel[]> Get() => await " + Sorted + ".ToArrayAsync(); return Get();", "")]
    [InlineData("HeroReadModel[]", "Func<HeroReadModel[]> get = () => " + Sorted + ".ToArray(); return get();", "")]
    [InlineData("HeroReadModel[]", "IQueryable<HeroReadModel> Get() => " + Sorted + "; _ = Get(); return " + Project + ".ToArray();", "PEF021")]
    [InlineData("HeroReadModel[]", "var items = " + Sorted + ".ToArray(); HeroReadModel[] Get() => items; var copy = Get(); items[0] = new(); return copy;", "PEF021,PEF022")]
    [InlineData("ValueTask<HeroReadModel[]>", "var items = " + Sorted + ".ToArray(); var result = ValueTask.FromResult(items); items[0] = new(); return result;", "PEF021,PEF022")]
    public async Task LocalReturnValues(string type, string statements, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) {{ {statements} }}", expected);
    }

    [Theory(DisplayName = "Source-defined instance helpers follow their actual receiver")]
    [InlineData("items[0].MoveToEnd();", "PEF021")]
    [InlineData("items[0].MoveThroughLocal();", "PEF021")]
    [InlineData("Action move = items[0].MoveToEnd; move();", "PEF021")]
    [InlineData("var row = items[0]; Action move = row.MoveToEnd; row = new(); move();", "PEF021")]
    [InlineData("items[0].Self().SortKey++;", "PEF021")]
    [InlineData("new HeroReadModel().MoveToEnd();", "")]
    [InlineData("items[0].Observe();", "")]
    public async Task InstanceHelperReceivers(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public void MoveToEnd() => SortKey = int.MaxValue;
                public void MoveThroughLocal() { void Move() => this.SortKey = int.MaxValue; Move(); }
                public HeroReadModel Self() => this;
                public void Observe() { _ = SortKey; }
            }
            """);
    }
}
