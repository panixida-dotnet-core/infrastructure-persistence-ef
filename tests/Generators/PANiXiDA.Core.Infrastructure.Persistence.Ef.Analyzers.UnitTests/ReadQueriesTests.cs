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
    [InlineData("HeroReadModel[]", "new HeroReadModel[0]", "")]
    [InlineData("HeroReadModel[]", "new HeroReadModel[1]", "PANEF143,PANEF145")]
    [InlineData("HeroReadModel[]", "[]", "")]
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

    [Theory(DisplayName = "Awaited and asynchronous materializers use the returned source")]
    [InlineData("await " + Sorted + ".ToArrayAsync().ConfigureAwait(false)", "")]
    [InlineData("await " + Project + ".ToArrayAsync().ConfigureAwait(false)", "PANEF143")]
    [InlineData("await " + Sorted + ".AsAsyncEnumerable().Take(1).ToArrayAsync()", "")]
    [InlineData("await new ValueTask<HeroReadModel[]>(" + Sorted + ".ToArray()).AsTask()", "")]
    [InlineData("await new ValueTask<HeroReadModel[]>(" + Sorted + ".ToArray()).ConfigureAwait(false)", "")]
    public async Task AwaitedResults(string expression, string expected)
    {
        await AnalyzeAsync($"public async Task<HeroReadModel[]> Read(bool choice) => {expression};", expected);
    }

    [Theory(DisplayName = "An empty result path does not excuse a nonempty unprojected path")]
    [InlineData("if (choice) return Array.Empty<HeroReadModel>(); return " + Sorted + ".ToArray();", "")]
    [InlineData("if (choice) throw new Exception(); return " + Sorted + ".ToArray();", "")]
    [InlineData("if (choice) return Array.Empty<HeroReadModel>(); return " + Project + ".ToArray();", "PANEF143")]
    [InlineData("if (choice) return Array.Empty<HeroReadModel>(); return [new HeroReadModel()];", "PANEF143,PANEF145")]
    [InlineData("var query = " + Sorted + "; while (choice) { query = " + Project + "; choice = false; } return query.ToArray();", "PANEF143")]
    [InlineData("var query = " + Sorted + "; while (choice) { query = " + Sorted + "; choice = false; } return query.ToArray();", "")]
    [InlineData("var query = " + Sorted + "; Change(out query); return query.ToArray();", "PANEF143,PANEF145")]
    public async Task ReachableResults(string body, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice) { {{body}} }
            private void Change(out IQueryable<HeroReadModel> query) { query = {{Project}}; }
            """, expected);
    }

    [Fact(DisplayName = "An overload on a sorter for another read model cannot establish sorting")]
    public async Task RequiresMatchingSorter()
    {
        await AnalyzeAsync("""
            public HeroReadModel[] Read(bool choice) => WrongSorter.ApplySorting(HeroMapper.ProjectTo(Query), SortingParameters.None).ToArray();
            """, "PANEF143,PANEF145", """
            internal sealed record OtherReadModel : IReadModel;
            internal sealed class WrongSorter : IReadModelSorting<OtherReadModel>
            {
                public static SortingParameters DefaultSorting => SortingParameters.None;
                public static IQueryable<OtherReadModel> ApplySorting(IQueryable<OtherReadModel> query, SortingParameters sorting) => query;
                public static IQueryable<HeroReadModel> ApplySorting(IQueryable<HeroReadModel> query, SortingParameters sorting) => query;
            }
            """);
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
    [InlineData("return new List<HeroReadModel>();", "")]
    [InlineData("return new List<HeroReadModel>(4);", "")]
    [InlineData("return new List<HeroReadModel> { new HeroReadModel() };", "PANEF143,PANEF145")]
    [InlineData("return new List<HeroReadModel>(" + Sorted + ") { new HeroReadModel() };", "PANEF143,PANEF145")]
    [InlineData("var list = " + Sorted + ".ToList(); list.Add(new HeroReadModel()); return list;", "PANEF143,PANEF145")]
    [InlineData("var list = " + Sorted + ".ToList(); list[0] = new HeroReadModel(); return list;", "PANEF143,PANEF145")]
    [InlineData("var list = " + Sorted + ".ToList(); ICollection<HeroReadModel> alias = list; alias.Add(new HeroReadModel()); return list;", "PANEF143,PANEF145")]
    [InlineData("var list = " + Sorted + ".ToList(); var alias = choice ? list : new List<HeroReadModel>(); alias.Add(new HeroReadModel()); return list;", "PANEF143,PANEF145")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Reverse(array); return array;", "PANEF143")]
    [InlineData("var list = " + Sorted + ".ToList(); list.Reverse(); return list;", "PANEF143")]
    [InlineData("var array = " + Sorted + ".ToArray(); array[0] = new HeroReadModel(); return array;", "PANEF143,PANEF145")]
    [InlineData("var list = " + Sorted + ".ToList(); try { GC.KeepAlive(choice); } finally { list.Insert(0, new HeroReadModel()); } return list;", "PANEF143,PANEF145")]
    [InlineData("var list = " + Sorted + ".ToList(); try { return list; } finally { list.Add(new HeroReadModel()); }", "PANEF143,PANEF145")]
    [InlineData("var list = " + Sorted + ".ToList(); try { return list; } finally { list = new List<HeroReadModel>(); }", "")]
    [InlineData("var list = " + Sorted + ".ToList(); var unused = new List<HeroReadModel>(); unused.Add(new HeroReadModel()); return list;", "")]
    [InlineData("return [.." + Sorted + "];", "")]
    public async Task Mutations(string statements, string expected)
    {
        await AnalyzeAsync($"public IReadOnlyList<HeroReadModel> Read(bool choice) {{ {statements} }}", expected);
    }

    [Theory(DisplayName = "Catch handlers preserve input evidence across possible exceptional paths")]
    [InlineData("try { GC.KeepAlive(choice); } catch { return query.ToArray(); }", "")]
    [InlineData("try { query = " + Project + "; GC.KeepAlive(choice); } catch { return query.ToArray(); }", "PANEF143")]
    [InlineData("try { GC.KeepAlive(choice); } catch (Exception) when (choice) { return query.ToArray(); } catch { return query.ToArray(); }", "")]
    [InlineData("try { try { GC.KeepAlive(choice); } finally { query = " + Project + "; } } catch { return query.ToArray(); }", "PANEF143")]
    public async Task CatchPaths(string statement, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var query = {Sorted}; {statement} return query.ToArray(); }}", expected);
    }

    [Theory(DisplayName = "Explicit LINQ fallback values require their own mapper evidence")]
    [InlineData("FirstOrDefault", "new HeroReadModel()", "PANEF145")]
    [InlineData("SingleOrDefault", "new HeroReadModel()", "PANEF145")]
    [InlineData("SingleOrDefault", "HeroMapper.ProjectTo(Query).First()", "")]
    public async Task ExplicitFallback(string method, string fallback, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel? Read(bool choice) => {Project}.AsEnumerable().{method}({fallback});", expected);
    }

    [Theory(DisplayName = "Nullable value-type read models still require mapping")]
    [InlineData("HeroReadModel?", "new HeroReadModel()", "PANEF145")]
    [InlineData("Task<HeroReadModel?>", "Task.FromResult<HeroReadModel?>(new HeroReadModel())", "PANEF145")]
    [InlineData("HeroReadModel?", Project + ".First()", "")]
    public async Task NullableValueModel(string result, string expression, string expected)
    {
        await AnalyzeAsync($"public {result} Read(bool choice) => {expression};", expected, modelAsStruct: true);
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

    private static async Task AnalyzeAsync(string method, string expected, string extra = "", bool modelAsStruct = false)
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
            internal {{(modelAsStruct ? "readonly record struct" : "sealed record")}} HeroReadModel : IReadModel;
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
