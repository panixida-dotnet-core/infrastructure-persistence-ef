using PANiXiDA.Core.Infrastructure.Persistence.Ef.Tests;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed class ReadQueriesTests
{
    private const string Project = "HeroMapper.ProjectTo(Query)";
    private const string Sorted = "HeroSorter.ApplySorting(" + Project + ", SortingParameters.None)";

    [Theory(DisplayName = "Read queries check the actual value on every reachable branch")]
    [InlineData(Project + ".ToArray()", "PANEF143")]
    [InlineData(Sorted + ".ToArray()", "")]
    [InlineData("choice ? " + Sorted + ".ToArray() : " + Project + ".ToArray()", "PANEF143")]
    [InlineData("choice ? " + Sorted + ".ToArray() : " + Sorted + ".ToArray()", "")]
    [InlineData("choice switch { true => " + Sorted + ".ToArray(), false => " + Project + ".ToArray() }", "PANEF143")]
    [InlineData("new[]{new HeroReadModel()}", "PANEF143,PANEF145")]
    [InlineData("HeroMapper.ProjectTo(Query, false).ToArray()", "PANEF143,PANEF145")]
    public async Task Expressions(string expression, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) => {expression};", expected);
    }

    [Theory(DisplayName = "Materializing, slicing and filtering use evidence from their source")]
    [InlineData("Task<HeroReadModel?>", Project + ".SingleOrDefaultAsync()", "")]
    [InlineData("HeroReadModel", Project + ".Where(item => choice).Take(1).Single()", "")]
    [InlineData("HeroReadModel", Project + ".Skip(1).First()", "")]
    [InlineData("Task<HeroReadModel>", Project + ".FirstAsync()", "")]
    [InlineData("HeroReadModel[]", Sorted + ".AsEnumerable().ToList().ToArray()", "")]
    [InlineData("IQueryable<HeroReadModel>", Sorted + ".AsEnumerable().AsQueryable()", "")]
    [InlineData("IAsyncEnumerable<HeroReadModel>", Sorted + ".AsAsyncEnumerable()", "")]
    [InlineData("HeroReadModel[]", "Array.Empty<HeroReadModel>()", "")]
    [InlineData("IEnumerable<HeroReadModel>", "Enumerable.Empty<HeroReadModel>()", "")]
    [InlineData("HeroReadModel?", "null", "")]
    [InlineData("HeroReadModel?", "Result.Success(" + Project + ".First()).Value", "")]
    [InlineData("HeroReadModel[]", "Task.FromResult(" + Sorted + ".ToArray()).Result", "")]
    [InlineData("HeroReadModel[]", "new ValueTask<HeroReadModel[]>(" + Sorted + ".ToArray()).Result", "")]
    [InlineData("Task<HeroReadModel?>", "GetByIdAsync<HeroReadModel, HeroMapper>(0, default)", "")]
    [InlineData("ValueTask<HeroReadModel[]>", "new(" + Sorted + ".ToArray())", "")]
    [InlineData("IReadOnlyList<HeroReadModel>", "PaginationResult<HeroReadModel>.Create(" + Sorted + ".ToList(), 1, 1, 1).Items", "")]
    [InlineData("HeroReadModel[]", "new[] {" + Project + ".First()}", "PANEF143")]
    public async Task Materializers(string type, string expression, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {expression};", expected);
    }

    [Theory(DisplayName = "Branch assignments and unused calls are tracked separately")]
    [InlineData("if (choice) query = " + Project + ";", "PANEF143")]
    [InlineData("if (choice) query = " + Sorted + ";", "")]
    [InlineData("if (choice) query = " + Project + "; else query = " + Project + "; _ = " + Sorted + ";", "PANEF143")]
    public async Task Assignments(string branch, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                {{branch}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Async wrappers and pagination preserve sorting and mapping evidence")]
    [InlineData("Task<HeroReadModel[]>", "Task.FromResult(" + Sorted + ".ToArray())", "")]
    [InlineData("ValueTask<Result<HeroReadModel[]>>", "new(Result.Success(" + Sorted + ".ToArray()))", "")]
    [InlineData("Result<HeroReadModel[]>", "Result.Success(" + Project + ".ToArray())", "PANEF143")]
    [InlineData("Result<HeroReadModel[]>", "Result.Failure<HeroReadModel[]>(Array.Empty<Error>())", "")]
    [InlineData("Task<PaginationResult<HeroReadModel>>", "GetPagedResultAsync<HeroReadModel, HeroMapper, HeroSorter>(Query, default!, SortingParameters.None, default)", "")]
    [InlineData("CursorPaginationResult<HeroReadModel>", "CursorPaginationResult<HeroReadModel>.Empty(5)", "")]
    [InlineData("Task<int[]>", "Task.FromResult(Query.Select(item => item.Id).ToArray())", "")]
    public async Task Wrapped(string type, string expression, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {expression};", expected);
    }

    [Theory(DisplayName = "Explicit implementations and async iterator elements are verified")]
    [InlineData("await foreach (var item in " + Sorted + ".AsAsyncEnumerable()) yield return item;", "")]
    [InlineData("await foreach (var item in " + Project + ".AsAsyncEnumerable()) yield return item;", "PANEF143")]
    [InlineData("yield return new HeroReadModel();", "PANEF143,PANEF145")]
    public async Task AsyncSequence(string body, string expected)
    {
        await AnalyzeAsync($$"""
            async IAsyncEnumerable<HeroReadModel> IExample.Stream()
            {
                {{body}}
            }
            """, expected);
    }

    [Theory(DisplayName = "Cleanup propagates only the query changes it actually makes")]
    [InlineData("try { GC.KeepAlive(choice); } finally { GC.KeepAlive(choice); }", "")]
    [InlineData("using (var disposable = new System.IO.MemoryStream()) { GC.KeepAlive(choice); }", "")]
    [InlineData("try { GC.KeepAlive(choice); } finally { query = " + Project + "; }", "PANEF143")]
    [InlineData("try { GC.KeepAlive(choice); } finally { if (choice) query = " + Project + "; }", "PANEF143")]
    [InlineData("try { try { GC.KeepAlive(choice); } finally { query = " + Project + "; } } finally { query = " + Sorted + "; }", "")]
    public async Task Cleanup(string cleanup, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                {{cleanup}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Inserted items invalidate evidence from the original query")]
    [InlineData("return new List<HeroReadModel>(" + Sorted + ");", "")]
    [InlineData("return new List<HeroReadModel>(" + Sorted + ") { new HeroReadModel() };", "PANEF143,PANEF145")]
    [InlineData("var list = " + Sorted + ".ToList(); list.Add(new HeroReadModel()); return list;", "PANEF143,PANEF145")]
    [InlineData("var list = " + Sorted + ".ToList(); list[0] = new HeroReadModel(); return list;", "PANEF143,PANEF145")]
    [InlineData("var list = " + Sorted + ".ToList(); ICollection<HeroReadModel> alias = list; alias.Add(new HeroReadModel()); return list;", "PANEF143,PANEF145")]
    [InlineData("var list = " + Sorted + ".ToList(); var alias = choice ? list : new List<HeroReadModel>(); alias.Add(new HeroReadModel()); return list;", "PANEF143,PANEF145")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Reverse(array); return array;", "PANEF143")]
    [InlineData("var list = " + Sorted + ".ToList(); list.Reverse(); return list;", "PANEF143")]
    [InlineData("var array = " + Sorted + ".ToArray(); array[0] = new HeroReadModel(); return array;", "PANEF143,PANEF145")]
    [InlineData("var list = " + Sorted + ".ToList(); try { GC.KeepAlive(choice); } finally { list.Insert(0, new HeroReadModel()); } return list;", "PANEF143,PANEF145")]
    [InlineData("var list = " + Sorted + ".ToList(); var unused = new List<HeroReadModel>(); unused.Add(new HeroReadModel()); return list;", "")]
    [InlineData("return [.." + Sorted + "];", "")]
    public async Task Mutations(string statements, string expected)
    {
        await AnalyzeAsync($"public IReadOnlyList<HeroReadModel> Read(bool choice) {{ {statements} }}", expected);
    }

    [Theory(DisplayName = "A mapper with a different identifier, database model, or payload cannot satisfy projection")]
    [InlineData("long, LongDbModel, HeroReadModel", "LongDbModel", "HeroReadModel")]
    [InlineData("int, OtherDbModel, HeroReadModel", "OtherDbModel", "HeroReadModel")]
    [InlineData("int, HeroReadDbModel, OtherReadModel", "HeroReadDbModel", "OtherReadModel")]
    public async Task WrongMapper(string arguments, string input, string output)
    {
        await AnalyzeAsync("""
            public HeroReadModel? Read(bool choice) =>
                WrongMapper.ProjectTo(default!).OfType<HeroReadModel>().FirstOrDefault();
            """, "PANEF145", $$"""
            internal sealed class LongDbModel : ReadDbModel<long>;
            internal sealed class OtherDbModel : ReadDbModel<int>;
            internal sealed record OtherReadModel : IReadModel;
            internal sealed class WrongMapper : IReadModelMapper<{{arguments}}>
            {
                public static IQueryable<{{output}}> ProjectTo(IQueryable<{{input}}> input) => throw new Exception();
            }
            """);
    }

    private static async Task AnalyzeAsync(string method, string expected, string extra = "")
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Repository.cs", $$"""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading.Tasks;
            using Microsoft.EntityFrameworkCore;
            using PANiXiDA.Core.Application.Persistence;
            using PANiXiDA.Core.Application.Querying;
            using PANiXiDA.Core.Application.Querying.Pagination;
            using PANiXiDA.Core.Application.Querying.Cursor;
            using PANiXiDA.Core.Application.Querying.Sorting;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.DbContexts;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
            using PANiXiDA.Core.ResultPattern;
            namespace Sample.Game.Infrastructure;
            internal sealed class HeroReadDbModel : ReadDbModel<int>;
            internal sealed record HeroReadModel : IReadModel;
            internal sealed class GameReadDbContext(DbContextOptions<GameReadDbContext> options)
                : ReadDbContext<GameReadDbContext>(options);
            internal sealed class HeroMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>
            {
                public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> query) => query.Select(item => new HeroReadModel());
                public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> query, bool ignore) => throw new Exception();
            }
            internal sealed class HeroSorter : IReadModelSorting<HeroReadModel>
            {
                public static SortingParameters DefaultSorting => SortingParameters.None;
                public static IQueryable<HeroReadModel> ApplySorting(IQueryable<HeroReadModel> query, SortingParameters sorting) => query;
            }
            internal interface IExample : IReadRepository<int>
            {
                IAsyncEnumerable<HeroReadModel> Stream();
            }
            internal sealed class Adapter(GameReadDbContext context)
                : EfReadRepository<GameReadDbContext, int, HeroReadDbModel>(context){{(method.Contains("IExample.Stream", StringComparison.Ordinal) ? ", IExample" : "")}}
            {
                {{method}}
            }
            {{extra}}
            """)], ["query"]);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }
}
