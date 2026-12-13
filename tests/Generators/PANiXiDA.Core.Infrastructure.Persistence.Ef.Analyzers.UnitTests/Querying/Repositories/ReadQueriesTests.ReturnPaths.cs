namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Task of List requires a read model payload for sorting and mapping diagnostics")]
    [InlineData("Guid", "")]
    [InlineData("IReadModel", "PEF021,PEF022")]
    [InlineData("HeroReadModel", "PEF021,PEF022")]
    public async Task ReadModelPayloads(string payload, string expected)
    {
        await AnalyzeAsync($"public Task<List<{payload}>> Read(List<{payload}> items) => Task.FromResult(items);", expected);
    }

    [Theory(DisplayName = "An empty collection is still a returned result on every reachable path")]
    [InlineData("return [];", "PEF021,PEF022")]
    [InlineData("return new();", "PEF021,PEF022")]
    [InlineData("return new List<HeroReadModel>(capacity: 1);", "PEF021,PEF022")]
    [InlineData("if (choice) return []; return " + Sorted + ".ToList();", "PEF021,PEF022")]
    [InlineData("var result = " + Sorted + ".ToList(); if (choice) result = []; return result;", "PEF021,PEF022")]
    [InlineData("List<HeroReadModel> result = []; if (choice) result = " + Sorted + ".ToList(); return result;", "PEF021,PEF022")]
    [InlineData("List<HeroReadModel> result = []; result = " + Sorted + ".ToList(); return result;", "")]
    [InlineData("return choice ? " + Sorted + ".ToList() : [];", "PEF021,PEF022")]
    [InlineData("return " + Sorted + ".Take(0).ToList();", "")]
    [InlineData("return HeroSorter.ApplySorting(Enumerable.Empty<HeroReadModel>().AsQueryable(), SortingParameters.None).ToList();", "PEF022")]
    public async Task EmptyCollectionPaths(string body, string expected)
    {
        await AnalyzeAsync($"public List<HeroReadModel> Read(bool choice) {{ {body} }}", expected);
    }

    [Theory(DisplayName = "Await and result wrappers carry only the evidence of the returned collection")]
    [InlineData("return Task.FromResult<List<HeroReadModel>>([]);", "PEF021,PEF022")]
    [InlineData("var items = " + Sorted + ".ToListAsync(); if (choice) return Task.FromResult<List<HeroReadModel>>([]); return items;", "PEF021,PEF022")]
    [InlineData("var items = " + Project + ".ToListAsync(); _ = " + Sorted + "; return items;", "PEF021")]
    [InlineData("var items = " + Sorted + ".ToListAsync(); return items;", "")]
    public async Task ReturnedTasks(string body, string expected)
    {
        await AnalyzeAsync($"public Task<List<HeroReadModel>> Read(bool choice) {{ {body} }}", expected);
    }

    [Theory(DisplayName = "Nullable single results require mapping on both branches without requiring sorting")]
    [InlineData("return null;", "PEF022")]
    [InlineData("return default;", "PEF022")]
    [InlineData("return await GetByIdAsync<HeroReadModel, HeroMapper>(0, default);", "")]
    [InlineData("var item = await " + Project + ".SingleOrDefaultAsync(); return item;", "")]
    [InlineData("var item = await " + Project + ".FirstOrDefaultAsync(); if (Environment.TickCount == 0) item = null; return item;", "PEF022")]
    [InlineData("_ = await GetByIdAsync<HeroReadModel, HeroMapper>(0, default); return new();", "PEF022")]
    public async Task NullableBranches(string other, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel?> Read(bool choice)
            {
                if (choice) return await {{Project}}.FirstOrDefaultAsync();
                {{other}}
            }
            """, expected);
    }

    [Theory(DisplayName = "Casts and wrappers cannot give an empty response sorting or mapping evidence")]
    [InlineData("IReadModel[]", "Array.Empty<HeroReadModel>()", "PEF021,PEF022")]
    [InlineData("IEnumerable<IReadModel>", "new List<HeroReadModel>()", "PEF021,PEF022")]
    [InlineData("Task<HeroReadModel?>", "Task.FromResult<HeroReadModel?>(null)", "PEF022")]
    [InlineData("ValueTask<Result<List<HeroReadModel>>>", "new(Result.Success<List<HeroReadModel>>([]))", "PEF021,PEF022")]
    [InlineData("Result<List<HeroReadModel>>", "Result.Success(" + Sorted + ".ToList())", "")]
    [InlineData("Task<HeroReadModel[]>", "Task.FromResult(new HeroReadModel[] { })", "PEF021,PEF022")]
    public async Task WrappedEmptyResults(string result, string expression, string expected)
    {
        await AnalyzeAsync($"public {result} Read() => {expression};", expected);
    }

    [Theory(DisplayName = "Explicit implementations follow the result through awaits and local reassignments")]
    [InlineData("items = await " + Sorted + ".ToListAsync();", "")]
    [InlineData("items = await " + Project + ".ToListAsync();", "PEF021")]
    [InlineData("items = [];", "PEF021,PEF022")]
    public async Task ExplicitResultPaths(string assignment, string expected)
    {
        await AnalyzeAsync($$"""
            async Task<List<HeroReadModel>> IPage.Read(bool choice)
            {
                var items = await {{Sorted}}.ToListAsync();
                if (choice) {{assignment}}
                return items;
            }
            """, expected, """
            internal interface IPage { Task<List<HeroReadModel>> Read(bool choice); }
            internal sealed partial class Adapter : IPage;
            """);
    }
}
