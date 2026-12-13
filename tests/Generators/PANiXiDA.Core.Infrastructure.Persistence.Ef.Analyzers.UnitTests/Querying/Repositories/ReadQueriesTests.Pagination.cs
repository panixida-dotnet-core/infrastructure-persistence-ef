using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "The inherited EF pagination helper preserves the source evidence")]
    [InlineData(Sorted, "")]
    [InlineData(Project, "PEF021")]
    public async Task PaginationHelper(string query, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(PaginationParameters pagination) => ApplyPagination(paginationParameters: pagination, query: {query}).ToArray();", expected);
    }

    [Theory(DisplayName = "Projected pagination sorts the query and checks its mapping")]
    [InlineData(Project, "")]
    [InlineData(Project + ".Concat(" + Project + ")", "")]
    [InlineData("Query.Select(item => new HeroReadModel())", "PEF022")]
    [InlineData(Project + ".Concat(Query.Select(item => new HeroReadModel()))", "PEF022")]
    public async Task ProjectedPagination(string query, string expected)
    {
        await AnalyzeAsync($$"""
            public Task<PaginationResult<HeroReadModel>> Read(PaginationParameters page) =>
                GetPagedResultAsync<HeroReadModel, HeroSorter>(
                    paginationParameters: page, query: {{query}}, sortingParameters: SortingParameters.None, cancellationToken: default);
            """, expected);
    }

    [Theory(DisplayName = "Projected pagination checks the mapper and result model for each branch regardless of method name")]
    [InlineData("HeroReadDbModel", "CombinedMapper.ProjectTo(Query, extra)", "")]
    [InlineData("HeroReadDbModel", "CombinedMapper.Combine(Query, extra)", "")]
    [InlineData("OtherReadDbModel", "CombinedMapper.Combine(Query, extra)", "PEF022")]
    [InlineData("HeroReadDbModel", "CombinedMapper.Details(Query)", "PEF022")]
    [InlineData("HeroReadDbModel", "CombinedMapper.Filter(Query).Select(item => new HeroReadModel())", "PEF022")]
    public async Task CustomMapperMethods(string primary, string projection, string expected)
    {
        await AnalyzeAsync($$"""
            public Task<PaginationResult<HeroReadModel>> Read(
                bool combined, IQueryable<OtherReadDbModel> extra, PaginationParameters page)
            {
                var query = combined ? {{projection}} : HeroMapper.ProjectTo(Query);
                return GetPagedResultAsync<HeroReadModel, HeroSorter>(query, page, SortingParameters.None, default);
            }
            """, expected, $$"""
            internal sealed class OtherReadDbModel : ReadDbModel<int>;
            internal sealed record DetailsReadModel : HeroReadModel;
            internal sealed class CombinedMapper : IReadModelMapper<int, {{primary}}, HeroReadModel>
            {
                public static IQueryable<HeroReadModel> ProjectTo(IQueryable<{{primary}}> query) =>
                    query.Select(item => new HeroReadModel());

                public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> query, IQueryable<OtherReadDbModel> extra) =>
                    Combine(query, extra);

                public static IQueryable<HeroReadModel> Combine(IQueryable<HeroReadDbModel> query, IQueryable<OtherReadDbModel> extra) =>
                    query.Select(item => new HeroReadModel()).Concat(extra.Select(item => new HeroReadModel()));

                public static IQueryable<DetailsReadModel> Details(IQueryable<HeroReadDbModel> query) => query.Select(item => new DetailsReadModel());
                public static IQueryable<HeroReadDbModel> Filter(IQueryable<HeroReadDbModel> query) => query.Where(item => item.Id > 0);
            }
            """, modelAsSealed: false);
    }

    [Theory(DisplayName = "An unrelated paging helper cannot establish sorting or projection")]
    [InlineData("HeroReadModel")]
    [InlineData("HeroReadModel, HeroSorter")]
    [InlineData("HeroReadDbModel, HeroSorter")]
    public async Task UnrelatedPagingHelper(string typeArguments)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice) => GetPagedResultAsync<{{typeArguments}}>(choice);
            private static HeroReadModel[] GetPagedResultAsync<T>(bool choice) => [new HeroReadModel()];
            private static HeroReadModel[] GetPagedResultAsync<T, TSorter>(bool choice) => [new HeroReadModel()];
            """, "PEF021,PEF022");
    }

    [Fact(DisplayName = "A hidden pagination method does not replace the base helper used by the query")]
    public async Task HiddenPaginationMethod()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(PaginationParameters page) => base.ApplyPagination({{Sorted}}, page).ToArray();
            protected new IQueryable<T> ApplyPagination<T>(IQueryable<T> query, PaginationParameters page) => query.Reverse();
            """, "");
    }

    [Theory(DisplayName = "Virtual pagination uses the effective override's return evidence")]
    [InlineData("query.Reverse()", true, "PEF021")]
    [InlineData("query.Select(item => default(T)!)", true, "PEF021,PEF022")]
    [InlineData("query.Skip(page.Skip).Take(page.Take)", true, "")]
    [InlineData("base.ApplyPagination(query, page)", true, "")]
    [InlineData("query.Reverse()", false, "PEF021")]
    [InlineData("query.Skip(page.Skip).Take(page.Take)", false, "")]
    public async Task OverriddenPagination(string body, bool paged, string expected)
    {
        var method = paged
            ? "public Task<PaginationResult<HeroReadModel>> Read(PaginationParameters page) => base.GetPagedResultAsync<HeroReadModel, HeroMapper, HeroSorter>(Query, page, SortingParameters.None, default);"
            : $"public HeroReadModel[] Read(PaginationParameters page) => ApplyPagination({Sorted}, page).ToArray();";
        await AnalyzeAsync($$"""
            {{method}}
            protected override IQueryable<T> ApplyPagination<T>(IQueryable<T> query, PaginationParameters page) => {{body}};
            """, expected);
    }

    [Theory(DisplayName = "A partial pagination override uses its implementation for sorting and mapping")]
    [InlineData("query.Take(page.Take)", "")]
    [InlineData("query.Reverse()", "PEF021")]
    [InlineData("query.Select(item => default(T)!)", "PEF021,PEF022")]
    public async Task PartialPaginationOverride(string body, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(PaginationParameters page) => ApplyPagination({{Sorted}}, page).ToArray();
            protected override partial IQueryable<T> ApplyPagination<T>(IQueryable<T> query, PaginationParameters page);
            protected override partial IQueryable<T> ApplyPagination<T>(IQueryable<T> query, PaginationParameters page) => {{body}};
            """, expected);
    }

    [Theory(DisplayName = "A pagination delegate keeps the distinction between base and virtual dispatch")]
    [InlineData("base.ApplyPagination<HeroReadModel>", "")]
    [InlineData("ApplyPagination<HeroReadModel>", "PEF021")]
    [InlineData("this.ApplyPagination<HeroReadModel>", "PEF021")]
    public async Task PaginationMethodGroupDispatch(string method, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(PaginationParameters page)
            {
                Func<IQueryable<HeroReadModel>, PaginationParameters, IQueryable<HeroReadModel>> paginate = {{method}};
                return paginate({{Sorted}}, page).ToArray();
            }

            protected override IQueryable<T> ApplyPagination<T>(IQueryable<T> query, PaginationParameters page) => query.Reverse();
            """, expected);
    }

    [Fact(DisplayName = "A pagination override without a source body does not prove the returned query")]
    public async Task OpaquePaginationOverride()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(PaginationParameters page) => ApplyPagination({{Sorted}}, page).ToArray();
            protected override extern IQueryable<T> ApplyPagination<T>(IQueryable<T> query, PaginationParameters page);
            """, "PEF021,PEF022");
    }

    [Theory(DisplayName = "Pagination overrides in referenced projects require proof in the current compilation")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReferencedPaginationOverride(bool sourceReference)
    {
        const string external = """
            using System.Linq;
            using Microsoft.EntityFrameworkCore;
            using PANiXiDA.Core.Application.Querying.Pagination;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.DbContexts;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
            namespace Sample.Shared;
            public sealed class Data : ReadDbModel<int>;
            public sealed class ReadContext(DbContextOptions<ReadContext> options) : ReadDbContext<ReadContext>(options);
            public abstract class PagedRepository(ReadContext context) : EfReadRepository<ReadContext, int, Data>(context)
            {
                protected override IQueryable<T> ApplyPagination<T>(IQueryable<T> query, PaginationParameters page) => query.Take(page.Take);
            }
            """;
        var reference = sourceReference
            ? PersistenceWorkspace.Create("Sample.Shared", [("External.cs", external)]).ToMetadataReference()
            : PersistenceWorkspace.CompileReference("Sample.Shared", external);

        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Repository.cs", """
            using System.Linq;
            using PANiXiDA.Core.Application.Querying;
            using PANiXiDA.Core.Application.Querying.Pagination;
            using PANiXiDA.Core.Application.Querying.Sorting;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;
            using Sample.Shared;
            namespace Sample.Game.Infrastructure;
            internal sealed record Model : IReadModel;
            internal sealed class Mapper : IReadModelMapper<int, Data, Model>
            {
                public static IQueryable<Model> ProjectTo(IQueryable<Data> input) => input.Select(item => new Model());
            }
            internal sealed class Sorting : IReadModelSorting<Model>
            {
                public static SortingParameters DefaultSorting => SortingParameters.None;
                public static IQueryable<Model> ApplySorting(IQueryable<Model> input, SortingParameters sorting) => input;
            }
            internal sealed class Repository(ReadContext context) : PagedRepository(context)
            {
                public Model[] Read(PaginationParameters page) =>
                    ApplyPagination(Sorting.ApplySorting(Mapper.ProjectTo(Query), SortingParameters.None), page).ToArray();
            }
            """)], references: reference);

        Assert.Equal(["PEF021", "PEF022"], QueryDiagnosticIds(diagnostics));
    }
}
