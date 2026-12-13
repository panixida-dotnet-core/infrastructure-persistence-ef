namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Materializing, slicing and filtering use evidence from their source")]
    [InlineData("Task<HeroReadModel?>", Project + ".SingleOrDefaultAsync()", "")]
    [InlineData("HeroReadModel", Project + ".Where(item => choice).Take(1).Single()", "")]
    [InlineData("HeroReadModel", Project + ".Skip(1).First()", "")]
    [InlineData("HeroReadModel", Project + ".Last()", "")]
    [InlineData("HeroReadModel?", Project + ".LastOrDefault()", "")]
    [InlineData("Task<HeroReadModel>", Project + ".LastAsync()", "")]
    [InlineData("Task<HeroReadModel?>", Project + ".LastOrDefaultAsync()", "")]
    [InlineData("HeroReadModel", Project + ".ElementAt(0)", "")]
    [InlineData("HeroReadModel?", Project + ".ElementAtOrDefault(0)", "")]
    [InlineData("HeroReadModel?", Project + ".AsEnumerable().MaxBy(item => item.GetHashCode())", "")]
    [InlineData("HeroReadModel", Project + ".OfType<HeroReadModel>().First()", "")]
    [InlineData("HeroReadModel[]", Sorted + ".AsEnumerable().OfType<HeroReadModel>().Cast<HeroReadModel>().ToArray()", "")]
    [InlineData("Task<HeroReadModel>", Project + ".FirstAsync()", "")]
    [InlineData("HeroReadModel[]", Sorted + ".AsEnumerable().ToList().ToArray()", "")]
    [InlineData("IQueryable<HeroReadModel>", Sorted + ".AsEnumerable().AsQueryable()", "")]
    [InlineData("IAsyncEnumerable<HeroReadModel>", Sorted + ".AsAsyncEnumerable()", "")]
    [InlineData("HeroReadModel[]", "Array.Empty<HeroReadModel>()", "PEF021,PEF022")]
    [InlineData("HeroReadModel[]", "new HeroReadModel[0]", "PEF021,PEF022")]
    [InlineData("HeroReadModel[]", "new HeroReadModel[1]", "PEF021,PEF022")]
    [InlineData("HeroReadModel[]", "[]", "PEF021,PEF022")]
    [InlineData("IEnumerable<HeroReadModel>", "Enumerable.Empty<HeroReadModel>()", "PEF021,PEF022")]
    [InlineData("HeroReadModel?", "null", "PEF022")]
    [InlineData("HeroReadModel?", "Result.Success(" + Project + ".First()).Value", "")]
    [InlineData("HeroReadModel?", "Result.Success(" + Project + ".First()).ValueOrDefault", "")]
    [InlineData("HeroReadModel?", "Result.Success(new HeroReadModel()).ValueOrDefault", "PEF022")]
    [InlineData("HeroReadModel[]", "Task.FromResult(" + Sorted + ".ToArray()).Result", "")]
    [InlineData("HeroReadModel[]", "new ValueTask<HeroReadModel[]>(" + Sorted + ".ToArray()).Result", "")]
    [InlineData("Task<HeroReadModel?>", "GetByIdAsync<HeroReadModel, HeroMapper>(0, default)", "")]
    [InlineData("ValueTask<HeroReadModel[]>", "new(" + Sorted + ".ToArray())", "")]
    [InlineData("ValueTask<HeroReadModel[]>", "ValueTask.FromResult(" + Sorted + ".ToArray())", "")]
    [InlineData("ValueTask<HeroReadModel[]>", "ValueTask.FromResult(" + Project + ".ToArray())", "PEF021")]
    [InlineData("IReadOnlyList<HeroReadModel>", "PaginationResult<HeroReadModel>.Create(" + Sorted + ".ToList(), 1, 1, 1).Items", "")]
    [InlineData("HeroReadModel[]", "new[] {" + Project + ".First()}", "PEF021")]
    public async Task Materializers(string type, string expression, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {expression};", expected);
    }

    [Theory(DisplayName = "LINQ ordering preserves projection evidence without establishing model sorting")]
    [InlineData("HeroReadModel", Project + ".OrderBy(item => 0).First()", "")]
    [InlineData("HeroReadModel", Project + ".AsEnumerable().OrderByDescending(item => 0).ThenBy(item => 0).ThenByDescending(item => 0).First()", "")]
    [InlineData("HeroReadModel", Project + ".Reverse().First()", "")]
    [InlineData("HeroReadModel", "new[] { new HeroReadModel() }.OrderBy(item => 0).First()", "PEF022")]
    [InlineData("HeroReadModel[]", Sorted + ".OrderByDescending(item => 0).ToArray()", "PEF021")]
    [InlineData("HeroReadModel[]", "((IOrderedQueryable<HeroReadModel>)" + Sorted + ").ThenBy(item => 0).ToArray()", "")]
    [InlineData("HeroReadModel[]", "HeroSorter.ApplySorting(" + Project + ".OrderBy(item => 0), SortingParameters.None).ToArray()", "")]
    public async Task LinqOrdering(string type, string expression, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {expression};", expected);
    }

    [Theory(DisplayName = "Deduplication preserves mapper evidence and requires declared collection ordering afterward")]
    [InlineData("HeroReadModel", Project + ".Distinct().First()", "")]
    [InlineData("HeroReadModel", Project + ".AsEnumerable().DistinctBy(item => 0).First()", "")]
    [InlineData("HeroReadModel[]", Sorted + ".Distinct().ToArray()", "PEF021")]
    [InlineData("HeroReadModel[]", "HeroSorter.ApplySorting(" + Project + ".Distinct(), SortingParameters.None).ToArray()", "")]
    [InlineData("HeroReadModel", "new[] { new HeroReadModel() }.Distinct().First()", "PEF022")]
    public async Task LinqDeduplication(string type, string expression, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {expression};", expected);
    }

    [Theory(DisplayName = "Hash-set materialization preserves projection and discards ordering")]
    [InlineData("HeroReadModel", Project + ".ToHashSet().First()", "")]
    [InlineData("HashSet<HeroReadModel>", Sorted + ".ToHashSet()", "PEF021")]
    [InlineData("HeroReadModel", "new[] { new HeroReadModel() }.ToHashSet().First()", "PEF022")]
    [InlineData("HeroReadModel", "new HashSet<HeroReadModel>(" + Project + ").First()", "")]
    [InlineData("HeroReadModel", "new SortedSet<HeroReadModel>(" + Project + ", Comparer<HeroReadModel>.Create((left, right) => 0)).First()", "")]
    [InlineData("HashSet<HeroReadModel>", "new HashSet<HeroReadModel>(" + Sorted + ")", "PEF021")]
    [InlineData("HeroReadModel", "new HashSet<HeroReadModel>(new[] { new HeroReadModel() }).First()", "PEF022")]
    public async Task LinqHashSet(string type, string expression, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {expression};", expected);
    }

    [Theory(DisplayName = "Min and Max preserve projection when the bound overload returns a source element")]
    [InlineData("HeroReadModel?", Project + ".AsEnumerable().Max(Comparer<HeroReadModel>.Create((left, right) => 0))", "")]
    [InlineData("HeroReadModel?", Project + ".Min()", "")]
    [InlineData("Task<HeroReadModel?>", Project + ".MaxAsync()", "")]
    [InlineData("HeroReadModel?", Project + ".AsEnumerable().Min(item => new HeroReadModel())", "PEF022")]
    [InlineData("Task<HeroReadModel?>", Project + ".MaxAsync(item => new HeroReadModel())", "PEF022")]
    [InlineData("HeroReadModel?", "new[] { new HeroReadModel() }.Max()", "PEF022")]
    public async Task LinqExtremum(string type, string expression, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {expression};", expected);
    }

    [Theory(DisplayName = "LINQ combinations require projection from every input and their own ordering")]
    [InlineData("HeroReadModel", Project + ".Concat(" + Project + ").First()", "")]
    [InlineData("HeroReadModel", Project + ".Concat(new[] { new HeroReadModel() }).First()", "PEF022")]
    [InlineData("HeroReadModel[]", Sorted + ".Concat(" + Sorted + ").ToArray()", "PEF021")]
    [InlineData("HeroReadModel[]", "HeroSorter.ApplySorting(" + Project + ".Concat(" + Project + "), SortingParameters.None).ToArray()", "")]
    [InlineData("HeroReadModel", Project + ".Union(" + Project + ").First()", "")]
    [InlineData("HeroReadModel", Project + ".AsEnumerable().UnionBy(" + Project + ", item => item).First()", "")]
    [InlineData("HeroReadModel", Project + ".AsEnumerable().UnionBy(new[] { new HeroReadModel() }, item => item).First()", "PEF022")]
    [InlineData("HeroReadModel", Project + ".Append(" + Project + ".First()).First()", "")]
    [InlineData("HeroReadModel", Project + ".Prepend(new HeroReadModel()).First()", "PEF022")]
    public async Task LinqCombination(string type, string expression, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {expression};", expected);
    }

    [Theory(DisplayName = "LINQ set filters return only elements from their first source")]
    [InlineData("HeroReadModel", Project + ".Except(Array.Empty<HeroReadModel>()).First()", "")]
    [InlineData("HeroReadModel", Project + ".Intersect(new[] { new HeroReadModel() }).First()", "")]
    [InlineData("HeroReadModel", Project + ".AsEnumerable().ExceptBy(new[] { 0 }, item => 0).First()", "")]
    [InlineData("HeroReadModel", Project + ".AsEnumerable().IntersectBy(new[] { 0 }, item => 0).First()", "")]
    [InlineData("HeroReadModel", "new[] { new HeroReadModel() }.Except(" + Project + ").First()", "PEF022")]
    [InlineData("HeroReadModel[]", Sorted + ".Except(Array.Empty<HeroReadModel>()).ToArray()", "PEF021")]
    public async Task SetFilters(string type, string expression, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {expression};", expected);
    }

    [Fact(DisplayName = "Changing a set filter's comparison source does not replace projected elements")]
    public async Task SetFilterComparison()
    {
        await AnalyzeAsync($"public HeroReadModel Read(bool choice) {{ var other = {Project}.ToList(); var query = {Project}.Except(other); other.Add(new()); return query.First(); }}", "");
    }

    [Fact(DisplayName = "Enumerating a set filter executes the deferred comparison source")]
    public async Task DeferredSetFilterComparison()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                var comparison = new[] { 0 }.Where(_ => { query = {{Project}}; return true; });
                _ = new[] { 1 }.Except(comparison).ToArray();
                return query.ToArray();
            }
            """, "PEF021");
    }

    [Fact(DisplayName = "Mutating either input invalidates a deferred concatenation's projection evidence")]
    public async Task ConcatenationAliases()
    {
        await AnalyzeAsync($"public HeroReadModel Read(bool choice) {{ var other = {Project}.ToList(); var all = {Project}.Concat(other); other.Add(new()); return all.First(); }}", "PEF022");
    }

    [Theory(DisplayName = "Asynchronous hash-set materialization preserves mapping and discards ordering")]
    [InlineData("HeroReadModel", "var set = await " + Project + ".AsAsyncEnumerable().ToHashSetAsync(); return set.First();", "")]
    [InlineData("HeroReadModel", "var set = await " + Project + ".AsAsyncEnumerable().ToHashSetAsync().ConfigureAwait(false); return set.First();", "")]
    [InlineData("HeroReadModel", "var set = await new[] { new HeroReadModel() }.ToAsyncEnumerable().ToHashSetAsync(); return set.First();", "PEF022")]
    [InlineData("HeroReadModel[]", "var set = await " + Sorted + ".AsAsyncEnumerable().ToHashSetAsync(); return set.ToArray();", "PEF021")]
    public async Task AsyncHashSetResults(string result, string body, string expected)
    {
        await AnalyzeAsync($"public async Task<{result}> Read(bool choice) {{ {body} }}", expected);
    }

    [Theory(DisplayName = "LINQ operators execute deferred callbacks in each consumed input")]
    [InlineData("_ = sequence.SequenceEqual(new[] { 0 });", "PEF021")]
    [InlineData("_ = new[] { 0 }.SequenceEqual(sequence);", "PEF021")]
    [InlineData("_ = Enumerable.SequenceEqual(second: sequence, first: new[] { 0 });", "PEF021")]
    [InlineData("Func<IEnumerable<int>, IEnumerable<int>, bool> compare = Enumerable.SequenceEqual; _ = compare(new[] { 0 }, sequence);", "PEF021")]
    [InlineData("_ = new[] { 0 }.SequenceEqual(new[] { 0 });", "")]
    [InlineData("_ = new[] { 0 }.Zip(sequence).ToArray();", "PEF021")]
    [InlineData("_ = sequence.Zip(new[] { 0 }).ToArray();", "PEF021")]
    [InlineData("_ = Enumerable.Zip(third: sequence, first: new[] { 0 }, second: new[] { 0 }).ToArray();", "PEF021")]
    [InlineData("Func<IEnumerable<int>, IEnumerable<int>, IEnumerable<(int, int)>> zip = Enumerable.Zip; _ = zip(new[] { 0 }, sequence).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 0 }.Zip(sequence);", "")]
    [InlineData("_ = new[] { 0 }.Zip(new[] { 0 }, (left, right) => { query = " + Project + "; return left + right; }).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 0 }.Join(sequence, item => item, item => item, (left, right) => left + right).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 0 }.GroupJoin(sequence, item => item, item => item, (left, right) => left).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 0 }.UnionBy(sequence, item => item).ToArray();", "PEF021")]
    public async Task MultipleSequenceInputEffects(string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                var sequence = new[] { 0 }.Where(item => { query = {{Project}}; return true; });
                {{consume}}
                return query.ToArray();
            }
            """, expected);
    }

    [Fact(DisplayName = "Asynchronous Zip enumerates both sources")]
    public async Task AsyncZipEffects()
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read(bool choice)
            {
                var query = {{Sorted}};
                var sequence = new[] { 0 }.ToAsyncEnumerable().Where(item => { query = {{Project}}; return true; });
                _ = await new[] { 0 }.ToAsyncEnumerable().Zip(sequence).ToArrayAsync();
                return query.ToArray();
            }
            """, "PEF021");
    }

    [Theory(DisplayName = "Deferred LINQ transforms retain effects from their input")]
    [InlineData("_ = sequence.Chunk(1).ToArray();", "PEF021")]
    [InlineData("_ = await sequence.ToAsyncEnumerable().Chunk(1).ToArrayAsync();", "PEF021")]
    [InlineData("Func<IEnumerable<int>, int, IEnumerable<int[]>> chunk = Enumerable.Chunk; _ = chunk(sequence, 1).ToArray();", "PEF021")]
    [InlineData("_ = sequence.Chunk(1);", "")]
    [InlineData("_ = new[] { 0 }.CountBy(item => { query = " + Project + "; return item; }).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 0 }.AggregateBy(item => item, 0, (accumulator, item) => { query = " + Project + "; return item; }).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 0 }.CountBy(item => { query = " + Project + "; return item; });", "")]
    public async Task DeferredTransformEffects(string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read(bool choice)
            {
                await Task.Yield();
                var query = {{Sorted}};
                var sequence = new[] { 0 }.Where(item => { query = {{Project}}; return true; });
                {{consume}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Asynchronous LINQ terminal callbacks affect the returned query")]
    [InlineData("_ = await sequence.CountAsync(item => { query = candidate; return true; });", "PEF021")]
    [InlineData("var pending = sequence.AnyAsync(item => { query = candidate; return true; }); _ = await pending.ConfigureAwait(false);", "PEF021")]
    [InlineData("_ = await sequence.AllAsync(async (item, token) => { await Task.Yield(); query = candidate; return true; });", "PEF021")]
    [InlineData("Func<Func<int, bool>, System.Threading.CancellationToken, ValueTask<int>> count = sequence.CountAsync; _ = await count(item => { query = candidate; return true; }, default);", "PEF021")]
    [InlineData("var pending = sequence.CountAsync(item => { query = candidate; return true; }).AsTask(); _ = pending.Result;", "PEF021")]
    [InlineData("_ = await sequence.CountAsync(item => item == 0);", "")]
    [InlineData("candidate = query; var pending = sequence.CountAsync(item => { query = candidate; return true; }); candidate = " + Project + "; _ = await pending;", "PEF021")]
    [InlineData("var pending = sequence.CountAsync(item => { query = candidate; return true; }).AsTask(); _ = await pending; query = " + Sorted + "; _ = await pending;", "")]
    public async Task AsyncTerminalCallbacks(string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read(bool choice)
            {
                var query = {{Sorted}};
                var candidate = {{Project}};
                var sequence = new[] { 0 }.ToAsyncEnumerable();
                {{consume}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "EF ForEachAsync observes its action while allowing an empty input")]
    [InlineData("await Query.ForEachAsync(item => { query = " + Project + "; });", "PEF021")]
    [InlineData("var pending = Query.ForEachAsync(item => { query = " + Project + "; }); await pending.ConfigureAwait(false);", "PEF021")]
    [InlineData("query = " + Project + "; await Query.ForEachAsync(item => { query = " + Sorted + "; });", "PEF021")]
    [InlineData("await Query.ForEachAsync(item => GC.KeepAlive(item));", "")]
    public async Task EfAsyncActions(string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read(bool choice)
            {
                var query = {{Sorted}};
                {{consume}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Deferred LINQ callbacks change flow facts only when their sequence is consumed")]
    [InlineData("_ = items;", "")]
    [InlineData("_ = items.ToArray();", "PEF021")]
    [InlineData("foreach (var item in items) GC.KeepAlive(item);", "PEF021")]
    [InlineData("_ = new List<int>(items);", "PEF021")]
    [InlineData("int[] copy = [.. items];", "PEF021")]
    [InlineData("IEnumerable<int> Get() => items; _ = Get().ToArray();", "PEF021")]
    public async Task DeferredLinqCallbacks(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                var items = new[] { 0 }.Where(_ => { query = {{Project}}; return true; }).Take(1);
                {{statements}}
                return query.ToArray();
            }
            """, expected);
    }
}
