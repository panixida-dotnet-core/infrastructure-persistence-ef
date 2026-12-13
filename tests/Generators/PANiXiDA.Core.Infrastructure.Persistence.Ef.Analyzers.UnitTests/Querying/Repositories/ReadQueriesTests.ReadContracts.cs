using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "EF GetByIdAsync accounts for the default result when a struct model is missing")]
    [InlineData("Task<HeroReadModel>", "GetByIdAsync<HeroReadModel, HeroMapper>(0, default)", true, "PEF022")]
    [InlineData("HeroReadModel?", "GetByIdAsync<HeroReadModel, HeroMapper>(id: 0, cancellationToken: default).Result", true, "PEF022")]
    [InlineData("Task<HeroReadModel?>", "GetByIdAsync<HeroReadModel, HeroMapper>(0, default)", false, "")]
    public async Task GetByIdDefault(string type, string expression, bool modelAsStruct, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {expression};", expected, modelAsStruct: modelAsStruct);
    }

    [Theory(DisplayName = "Mapper members preserve sorting and projection across calls and property getters")]
    [InlineData("HeroReadModel[]", "Combined.ApplySorting(Combined.ProjectTo(Query), SortingParameters.None).ToArray()", "")]
    [InlineData("HeroReadModel[]", "Combined.ApplySorting(Query.Select(item => new HeroReadModel()), SortingParameters.None).ToArray()", "PEF022")]
    [InlineData("HeroReadModel[]", "Combined.Sorted(Query).ToArray()", "")]
    [InlineData("HeroReadModel[]", "Combined.SortedDirectly(Query).ToArray()", "")]
    [InlineData("HeroReadModel[]", "Combined.Unsorted(Query).ToArray()", "PEF021")]
    [InlineData("HeroReadModel", "new Combined(Query).Projected.First()", "")]
    [InlineData("HeroReadModel", "new Combined(Query).Unmapped.First()", "PEF022")]
    public async Task MapperMembers(string result, string expression, string expected)
    {
        await AnalyzeAsync($"public {result} Read() => {expression};", expected, """
            internal sealed class Combined(IQueryable<HeroReadDbModel> source)
                : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>, IReadModelSorting<HeroReadModel>
            {
                public static SortingParameters DefaultSorting => SortingParameters.None;
                public IQueryable<HeroReadModel> Projected => ProjectTo(source);
                public IQueryable<HeroReadModel> Unmapped => source.Select(item => new HeroReadModel());

                public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> query) =>
                    query.Select(item => new HeroReadModel());

                public static IQueryable<HeroReadModel> Sorted(IQueryable<HeroReadDbModel> query) =>
                    HeroSorter.ApplySorting(ProjectTo(query), SortingParameters.None);

                public static IQueryable<HeroReadModel> SortedDirectly(IQueryable<HeroReadDbModel> query) =>
                    HeroSorter.ApplySorting(query.Select(item => new HeroReadModel()), SortingParameters.None);

                public static IQueryable<HeroReadModel> Unsorted(IQueryable<HeroReadDbModel> query) =>
                    query.Select(item => new HeroReadModel());

                public static IQueryable<HeroReadModel> ApplySorting(IQueryable<HeroReadModel> query, SortingParameters sorting) => query;
            }
            """);
    }

    [Fact(DisplayName = "An overload on a sorter for another read model cannot establish sorting")]
    public async Task RequiresMatchingSorter()
    {
        await AnalyzeAsync("""
            public HeroReadModel[] Read(bool choice) => WrongSorter.ApplySorting(HeroMapper.ProjectTo(Query), SortingParameters.None).ToArray();
            """, "PEF021", """
            internal sealed record OtherReadModel : IReadModel;
            internal sealed class WrongSorter : IReadModelSorting<OtherReadModel>
            {
                public static SortingParameters DefaultSorting => SortingParameters.None;
                public static IQueryable<OtherReadModel> ApplySorting(IQueryable<OtherReadModel> query, SortingParameters sorting) => query;
                public static IQueryable<HeroReadModel> ApplySorting(IQueryable<HeroReadModel> query, SortingParameters sorting) => query;
            }
            """);
    }

    [Theory(DisplayName = "Async wrappers and pagination preserve sorting and mapping evidence")]
    [InlineData("Task<HeroReadModel[]>", "Task.FromResult(" + Sorted + ".ToArray())", "")]
    [InlineData("ValueTask<Result<HeroReadModel[]>>", "new(Result.Success(" + Sorted + ".ToArray()))", "")]
    [InlineData("Result<HeroReadModel[]>", "Result.Success(" + Project + ".ToArray())", "PEF021")]
    [InlineData("Result<HeroReadModel[]>", "Result.Failure<HeroReadModel[]>(Array.Empty<Error>())", "")]
    [InlineData("Task<PaginationResult<HeroReadModel>>", "GetPagedResultAsync<HeroReadModel, HeroMapper, HeroSorter>(Query, default!, SortingParameters.None, default)", "")]
    [InlineData("CursorPaginationResult<HeroReadModel>", "CursorPaginationResult<HeroReadModel>.Empty(5)", "PEF021,PEF022")]
    [InlineData("Task<int[]>", "Task.FromResult(Query.Select(item => item.Id).ToArray())", "")]
    public async Task Wrapped(string type, string expression, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {expression};", expected);
    }

    [Theory(DisplayName = "Nullable value-type read models still require mapping")]
    [InlineData("HeroReadModel?", "new HeroReadModel()", "PEF022")]
    [InlineData("Task<HeroReadModel?>", "Task.FromResult<HeroReadModel?>(new HeroReadModel())", "PEF022")]
    [InlineData("HeroReadModel?", Project + ".First()", "")]
    public async Task NullableValueModel(string result, string expression, string expected)
    {
        await AnalyzeAsync($"public {result} Read(bool choice) => {expression};", expected, modelAsStruct: true);
    }

    [Fact(DisplayName = "Sorting applies to a plain read repository but projection applies only to EF")]
    public async Task SortingOfNonEfResults()
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Plain.cs", """
            using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            using PANiXiDA.Core.Application.Persistence;
            using PANiXiDA.Core.Application.Querying;
            using PANiXiDA.Core.Application.Querying.Sorting;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;
            namespace Sample.Game.Infrastructure;
            internal sealed class HeroReadDbModel : ReadDbModel<int>;
            internal sealed record HeroReadModel : IReadModel;
            internal sealed class HeroMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>
            {
                public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> query) => query.Select(item => new HeroReadModel());
            }
            internal sealed class HeroSorter : IReadModelSorting<HeroReadModel>
            {
                public static SortingParameters DefaultSorting => SortingParameters.None;
                public static IQueryable<HeroReadModel> ApplySorting(IQueryable<HeroReadModel> query, SortingParameters sorting) => query;
            }
            internal sealed class Plain : IReadRepository<int>
            {
                public Task<bool> AnyAsync(CancellationToken token) => Task.FromResult(false);
                public Task<bool> ExistsByIdAsync(int id, CancellationToken token) => Task.FromResult(false);
                public HeroReadModel One() => new();
                public HeroReadModel[] Multiple() => [new HeroReadModel()];
                public static HeroReadModel[] Static() => [new HeroReadModel()];
                public HeroReadModel[] Sorted(IQueryable<HeroReadDbModel> query) => HeroSorter.ApplySorting(HeroMapper.ProjectTo(query), SortingParameters.None).ToArray();
            }
            """)]);
        Assert.Equal(["PEF021"], QueryDiagnosticIds(diagnostics));
    }

    [Theory(DisplayName = "A nullable collection uses its actual nullable element type for sorting")]
    [InlineData(true, "")]
    [InlineData(false, "PEF021")]
    public async Task NullableSortingElement(bool sort, string expected)
    {
        var expression = sort ? "NullableSorter.ApplySorting(query, SortingParameters.None).ToArray()" : "query.ToArray()";
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Plain.cs", $$"""
            using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            using PANiXiDA.Core.Application.Persistence;
            using PANiXiDA.Core.Application.Querying;
            using PANiXiDA.Core.Application.Querying.Sorting;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;
            namespace Sample.Game.Infrastructure;
            internal readonly record struct HeroReadModel : IReadModel;
            internal sealed class NullableSorter : IReadModelSorting<HeroReadModel?>
            {
                public static SortingParameters DefaultSorting => SortingParameters.None;
                public static IQueryable<HeroReadModel?> ApplySorting(IQueryable<HeroReadModel?> query, SortingParameters sorting) => query;
            }
            internal sealed class Plain : IReadRepository<int>
            {
                public Task<bool> AnyAsync(CancellationToken token) => Task.FromResult(false);
                public Task<bool> ExistsByIdAsync(int id, CancellationToken token) => Task.FromResult(false);
                public HeroReadModel?[] Read(IQueryable<HeroReadModel?> query) => {{expression}};
            }
            """)]);
        Assert.Equal(expected, string.Join(",", QueryDiagnosticIds(diagnostics)));
    }

    [Theory(DisplayName = "A mapper with a different identifier, database model, or payload cannot satisfy projection")]
    [InlineData("long, LongDbModel, HeroReadModel", "LongDbModel", "HeroReadModel")]
    [InlineData("int, OtherDbModel, HeroReadModel", "OtherDbModel", "HeroReadModel")]
    [InlineData("int, HeroReadDbModel, OtherReadModel", "HeroReadDbModel", "OtherReadModel")]
    public async Task WrongMapper(string arguments, string input, string output)
    {
        var result = output == "HeroReadModel" ? "HeroReadModel" : "IReadModel";
        await AnalyzeAsync($$"""
            public {{result}}? Read(bool choice) => WrongMapper.ProjectTo(default!).FirstOrDefault();
            """, "PEF022", $$"""
            internal sealed class LongDbModel : ReadDbModel<long>;
            internal sealed class OtherDbModel : ReadDbModel<int>;
            internal sealed record OtherReadModel : IReadModel;
            internal sealed class WrongMapper : IReadModelMapper<{{arguments}}>
            {
                public static IQueryable<{{output}}> ProjectTo(IQueryable<{{input}}> input) => throw new Exception();
            }
            """);
    }
}
