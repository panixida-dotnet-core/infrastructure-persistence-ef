namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Repeat retains the reference origins of the repeated element")]
    [InlineData("var copy = Enumerable.Repeat(items[0], 1).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("Enumerable.Repeat(count: 2, element: items[0]).First().SortKey++;", "PEF021")]
    [InlineData("var copy = await AsyncEnumerable.Repeat(items[0], 1).ToArrayAsync(); copy[0].SortKey++;", "PEF021")]
    [InlineData("_ = Enumerable.Repeat(items[0], 1).AsQueryable().Where(item => Change(item)).ToArray();", "PEF021")]
    [InlineData("Enumerable.Repeat(new HeroReadModel(), 1).First().SortKey++;", "")]
    [InlineData("Enumerable.Repeat(items[0], 0).Concat(new[] { new HeroReadModel() }).First().SortKey++;", "")]
    [InlineData("Enumerable.Repeat(new HeroReadModel(), 1).DefaultIfEmpty(items[0]).First().SortKey++;", "")]
    public async Task RepeatedElementOrigins(string statements, string expected)
    {
        var signature = statements.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        const string helper = "private static bool Change(HeroReadModel item) { item.SortKey = -item.SortKey; return true; }";
        await AnalyzeAsync($"public {signature} Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }} {helper}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Repeat preserves mapping of the repeated values and accepts an empty result")]
    [InlineData("HeroReadModel", "Enumerable.Repeat(" + Project + ".First(), 1).First()", "")]
    [InlineData("HeroReadModel", "Enumerable.Repeat(new HeroReadModel(), 1).First()", "PEF022")]
    [InlineData("HeroReadModel[]", "Enumerable.Repeat(new HeroReadModel(), 0).ToArray()", "PEF021,PEF022")]
    [InlineData("HeroReadModel[]", "Enumerable.Repeat(" + Project + ".First(), 1).ToArray()", "PEF021")]
    public async Task RepeatedElementMapping(string type, string expression, string expected)
    {
        await AnalyzeAsync($"public {type} Read() => {expression};", expected);
    }

    [Theory(DisplayName = "Append and Prepend preserve the owner of an added reference element")]
    [InlineData("var copy = Array.Empty<HeroReadModel>().Append(items[0]).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = Array.Empty<HeroReadModel>().Prepend(element: items[0]).ToList(); copy[0].SortKey++;", "PEF021")]
    [InlineData("Array.Empty<HeroReadModel>().Append(items[0]).First().SortKey++;", "PEF021")]
    [InlineData("var copy = Array.Empty<HeroReadModel>().AsQueryable().Append(items[0]).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = await Array.Empty<HeroReadModel>().ToAsyncEnumerable().Prepend(items[0]).ToArrayAsync(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = Array.Empty<HeroReadModel>().Append(new HeroReadModel()).ToArray(); copy[0].SortKey++;", "")]
    public async Task AppendedElementOrigins(string statements, string expected)
    {
        var signature = statements.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        await AnalyzeAsync($"public {signature} Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "GroupBy output selectors obtain reference origins from group keys and elements")]
    [InlineData("var copy = items.GroupBy(item => 0, (key, group) => group.First()).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = items.GroupBy(item => item, _ => 0, (key, group) => key).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 0 }.GroupBy(item => item, (key, group) => items[0]).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = items.GroupBy(item => item, (key, group) => new HeroReadModel()).ToArray(); copy[0].SortKey++;", "")]
    [InlineData("var copy = items.GroupBy(item => item, _ => new HeroReadModel(), (key, group) => group.First()).ToArray(); copy[0].SortKey++;", "")]
    [InlineData("var copy = await items.ToAsyncEnumerable().GroupBy(item => 0, (key, group) => group.First()).ToArrayAsync(); copy[0].SortKey++;", "PEF021")]
    public async Task GroupResultOrigins(string statements, string expected)
    {
        var signature = statements.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        await AnalyzeAsync($"public {signature} Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "GroupBy output selectors determine the mapping evidence of the returned value")]
    [InlineData("new[] { 0 }.GroupBy(item => item, (key, group) => " + Project + ".First()).First()", "")]
    [InlineData("items.GroupBy(item => 0, (key, group) => group.First()).First()", "")]
    [InlineData("items.GroupBy(item => item, _ => 0, (key, group) => key).First()", "")]
    [InlineData("items.GroupBy(item => 0, _ => new HeroReadModel(), (key, group) => group.First()).First()", "PEF022")]
    public async Task GroupResultMapping(string expression, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel Read() {{ var items = {Project}.ToArray(); return {expression}; }}", expected);
    }

    [Theory(DisplayName = "Chunks preserve the evidence for their original elements")]
    [InlineData("HeroReadModel", Project + ".AsEnumerable().Chunk(2).First()[0]", "")]
    [InlineData("HeroReadModel[]", Sorted + ".AsEnumerable().Chunk(2).First()", "")]
    [InlineData("HeroReadModel[]", Project + ".AsEnumerable().Chunk(2).First()", "PEF021")]
    [InlineData("HeroReadModel", "new[] { new HeroReadModel() }.Chunk(2).First()[0]", "PEF022")]
    [InlineData("async Task<HeroReadModel>", "(await " + Project + ".AsAsyncEnumerable().Chunk(2).FirstAsync())[0]", "")]
    public async Task ChunkElementMapping(string type, string expression, string expected)
    {
        await AnalyzeAsync($"public {type} Read() => {expression};", expected);
    }

    [Theory(DisplayName = "Chunks share element references and keep their array slots independent")]
    [InlineData("items.Chunk(2).First()[0].SortKey++;", "PEF021")]
    [InlineData("var chunk = items.Chunk(2).First(); chunk[0].SortKey++;", "PEF021")]
    [InlineData("var chunk = items.Chunk(2).First(); chunk[0] = new();", "")]
    [InlineData("foreach (var chunk in items.Chunk(2)) chunk[0].SortKey++;", "PEF021")]
    [InlineData("(await items.ToAsyncEnumerable().Chunk(2).FirstAsync())[0].SortKey++;", "PEF021")]
    [InlineData("_ = items.Chunk(2).Select(chunk => ++chunk[0].SortKey).ToArray();", "PEF021")]
    [InlineData("_ = items.Chunk(2).Select(chunk => chunk[0]).ToArray();", "")]
    [InlineData("_ = items.Chunk(2).Select(chunk => { chunk[0] = new(); return chunk; }).ToArray();", "")]
    [InlineData("_ = items.Chunk(2).AsQueryable().Select(chunk => chunk[0].Change()).ToArray();", "PEF021")]
    public async Task ChunkElementOrigins(string statements, string expected)
    {
        var signature = statements.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        await AnalyzeAsync($"public {signature} Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } public int Change() => ++SortKey; }");
    }

    [Theory(DisplayName = "Zip and join result selectors determine the exposed references")]
    [InlineData("var copy = new[] { 0 }.Zip(new[] { 0 }, (left, right) => items[0]).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 0 }.Zip(items, (left, right) => right).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 0 }.Zip(new[] { 0 }.Select(_ => items[0]), (left, right) => right).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = items.Zip(new[] { 0 }, (left, right) => new HeroReadModel()).ToArray(); copy[0].SortKey++;", "")]
    [InlineData("var copy = items.Join(new[] { 0 }, left => 0, right => 0, (left, right) => left).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 0 }.GroupJoin(items, left => 0, right => 0, (left, right) => right.First()).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = items.Join(new[] { 0 }, left => left, right => new HeroReadModel(), (left, right) => new HeroReadModel()).ToArray(); copy[0].SortKey++;", "")]
    [InlineData("var copy = await new[] { 0 }.ToAsyncEnumerable().Zip(items.ToAsyncEnumerable(), (left, right) => right).ToArrayAsync(); copy[0].SortKey++;", "PEF021")]
    [InlineData("_ = new[] { 0 }.Zip(new[] { 0 }, (left, right) => items[0]);", "")]
    public async Task ZippedReturnedElementOrigins(string statements, string expected)
    {
        var signature = statements.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        await AnalyzeAsync($"public {signature} Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Zip and join results use the result selector's projection evidence")]
    [InlineData("new[] { 0 }.Zip(items, (left, right) => right).First()", "")]
    [InlineData("items.Zip(new[] { 0 }, (left, right) => new HeroReadModel()).First()", "PEF022")]
    [InlineData("items.Join(new[] { 0 }, left => 0, right => 0, (left, right) => left).First()", "")]
    [InlineData("new[] { 0 }.GroupJoin(items, left => 0, right => 0, (left, right) => right.First()).First()", "")]
    public async Task ZippedReturnedElementMapping(string expression, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel Read() {{ var items = {Project}.ToArray(); return {expression}; }}", expected);
    }

    [Theory(DisplayName = "SelectMany retains the actual references returned by its collection and result selectors")]
    [InlineData("var copy = new[] { 0 }.SelectMany(_ => items).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 0 }.SelectMany(_ => new[] { items[0] }).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 0 }.SelectMany(_ => items, (_, item) => item).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = items.SelectMany(_ => new[] { 0 }, (item, _) => item).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 0 }.SelectMany(_ => items, (_, _) => new HeroReadModel()).ToArray(); copy[0].SortKey++;", "")]
    [InlineData("var copy = items.SelectMany(_ => new[] { new HeroReadModel() }).ToArray(); copy[0].SortKey++;", "")]
    [InlineData("var copy = new[] { 0 }.AsQueryable().SelectMany(_ => items).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = await new[] { 0 }.ToAsyncEnumerable().SelectMany(_ => items.ToAsyncEnumerable()).ToArrayAsync(); copy[0].SortKey++;", "PEF021")]
    [InlineData("_ = new[] { 0 }.SelectMany(_ => items);", "")]
    public async Task FlattenedReturnedElementOrigins(string statements, string expected)
    {
        var signature = statements.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        await AnalyzeAsync($"public {signature} Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Flattening uses the mapping evidence of the actual elements")]
    [InlineData("HeroReadModel", "return new[] { 0 }.SelectMany(_ => items).First();", "")]
    [InlineData("HeroReadModel", "return new[] { 0 }.SelectMany(_ => items, (_, item) => item).First();", "")]
    [InlineData("HeroReadModel", "return new[] { 0 }.SelectMany(_ => items, (_, _) => new HeroReadModel()).First();", "PEF022")]
    [InlineData("IEnumerable<HeroReadModel>", "return new[] { 0 }.SelectMany(_ => items);", "PEF021")]
    [InlineData("IAsyncEnumerable<HeroReadModel>", "return new[] { 0 }.ToAsyncEnumerable().SelectMany(_ => items.ToAsyncEnumerable());", "PEF021")]
    public async Task FlattenedReturnedElementMapping(string type, string statements, string expected)
    {
        await AnalyzeAsync($"public {type} Read() {{ var items = {Project}.ToArray(); {statements} }}", expected);
    }

    [Theory(DisplayName = "Materialized Select results retain the reference origins returned by their selectors")]
    [InlineData("var copy = new[] { 0 }.Select(_ => items[0]).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 0 }.Select((_, index) => items[index]).ToList(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = items.Select(item => choice ? item : new HeroReadModel()).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = items.Select(item => new HeroReadModel()).ToArray(); copy[0].SortKey++;", "")]
    [InlineData("var select = new[] { 0 }.Select(_ => items[0]); select.First().SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 0 }.AsQueryable().Select(_ => items[0]).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 0 }.Order().AsQueryable().Select(_ => items[0]).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 0 }.Order().AsQueryable().Select(_ => new HeroReadModel()).ToArray(); copy[0].SortKey++;", "")]
    [InlineData("var query = items.AsQueryable().Select(item => item).Where(item => Change(item)); _ = query.ToArray();", "PEF021")]
    [InlineData("var copy = await new[] { 0 }.ToAsyncEnumerable().Select(_ => items[0]).ToArrayAsync(); copy[0].SortKey++;", "PEF021")]
    [InlineData("_ = new[] { 0 }.Select(_ => items[0]);", "")]
    public async Task SelectReturnedElementOrigins(string statements, string expected)
    {
        var signature = statements.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        const string helper = "private static bool Change(HeroReadModel item) { item.SortKey = -item.SortKey; return true; }";
        await AnalyzeAsync($"public {signature} Read(bool choice) {{ var items = {Sorted}.ToArray(); {statements} return items; }} {helper}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Actual selected values establish mapping independently of identity ordering")]
    [InlineData("HeroReadModel", "var items = " + Project + ".ToArray(); return new[] { 0 }.Select(_ => items[0]).First();", "")]
    [InlineData("HeroReadModel[]", "return " + Sorted + ".AsEnumerable().Select(item => item).ToArray();", "")]
    [InlineData("HeroReadModel[]", "var items = " + Project + ".ToArray(); return new[] { 0 }.Select(_ => items[0]).ToArray();", "PEF021")]
    [InlineData("IEnumerable<HeroReadModel>", "var items = " + Project + ".ToArray(); return new[] { 0 }.Select(_ => items[0]);", "PEF021")]
    [InlineData("IAsyncEnumerable<HeroReadModel>", "var items = " + Project + ".ToArray(); return new[] { 0 }.ToAsyncEnumerable().Select(_ => items[0]);", "PEF021")]
    [InlineData("HeroReadModel", "var items = " + Project + ".ToArray(); return new[] { 0 }.Select(_ => choice ? items[0] : new HeroReadModel()).First();", "PEF022")]
    public async Task SelectReturnedElementMapping(string type, string statements, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) {{ {statements} }}", expected);
    }

    [Theory(DisplayName = "Explicit fallback values keep their reference origins when read from a sequence")]
    [InlineData("Array.Empty<HeroReadModel>().DefaultIfEmpty(items[0]).First()", "PEF021")]
    [InlineData("Array.Empty<HeroReadModel>().AsQueryable().DefaultIfEmpty(defaultValue: items[0]).First()", "PEF021")]
    [InlineData("Array.Empty<HeroReadModel>().FirstOrDefault(defaultValue: items[0])", "PEF021")]
    [InlineData("Array.Empty<HeroReadModel>().LastOrDefault(items[0])", "PEF021")]
    [InlineData("Array.Empty<HeroReadModel>().SingleOrDefault(items[0])", "PEF021")]
    [InlineData("Array.Empty<HeroReadModel>().DefaultIfEmpty(items[0]).ToArray()[0]", "PEF021")]
    [InlineData("new[] { new HeroReadModel() }.FirstOrDefault(item => false, defaultValue: items[0])", "PEF021")]
    [InlineData("Array.Empty<HeroReadModel>().DefaultIfEmpty(new HeroReadModel()).First()", "")]
    [InlineData("new[] { new HeroReadModel() }.DefaultIfEmpty(items[0]).First()", "")]
    public async Task ExplicitFallbackOrigins(string expression, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var items = {Sorted}.ToArray(); var item = {expression}; item.SortKey++; return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Deferred grouping keeps shared keys and selected elements distinct")]
    [InlineData("var groups = items.GroupBy(_ => 0); groups.First().First().SortKey++;", "PEF021")]
    [InlineData("var groups = items.GroupBy(item => 0, item => item); groups.First().First().SortKey++;", "PEF021")]
    [InlineData("var groups = items.GroupBy(keySelector: item => 0, elementSelector: item => choice ? item : new HeroReadModel()); groups.First().First().SortKey++;", "PEF021")]
    [InlineData("var groups = new[] { 0 }.GroupBy(_ => 0, _ => items[0]); groups.First().First().SortKey++;", "PEF021")]
    [InlineData("var groups = items.GroupBy(item => item, _ => 0); groups.First().Key.SortKey++;", "PEF021")]
    [InlineData("var groups = items.GroupBy(item => 0, item => new HeroReadModel()); groups.First().First().SortKey++;", "")]
    [InlineData("var groups = items.GroupBy(item => item, _ => new HeroReadModel()); groups.First().First().SortKey++;", "")]
    [InlineData("var groups = items.GroupBy(item => new HeroReadModel(), item => item); groups.First().Key.SortKey++;", "")]
    [InlineData("var groups = items.GroupBy(item => item, item => item); groups.First();", "")]
    [InlineData("_ = items.GroupBy(item => { item.SortKey++; return 0; });", "")]
    [InlineData("var groups = items.GroupBy(item => { item.SortKey++; return 0; }); _ = groups.ToArray();", "PEF021")]
    [InlineData("var groups = items.ToAsyncEnumerable().GroupBy(item => 0, item => item); (await groups.FirstAsync()).First().SortKey++;", "PEF021")]
    [InlineData("var groups = items.ToAsyncEnumerable().GroupBy(item => item, item => 0); (await groups.FirstAsync()).Key.SortKey++;", "PEF021")]
    [InlineData("var groups = items.ToAsyncEnumerable().GroupBy(item => 0, item => new HeroReadModel()); (await groups.FirstAsync()).First().SortKey++;", "")]
    public async Task GroupByElementOrigins(string statements, string expected)
    {
        var signature = statements.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        await AnalyzeAsync($"public {signature} Read(bool choice) {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Retrieving grouped elements and keys preserves their separate mapping evidence")]
    [InlineData(Project + ".AsEnumerable().GroupBy(item => 0).First().First()", "")]
    [InlineData(Project + ".AsEnumerable().GroupBy(item => 0, item => item).First().First()", "")]
    [InlineData(Project + ".AsEnumerable().GroupBy(item => item, _ => 0).First().Key", "")]
    [InlineData(Project + ".AsEnumerable().GroupBy(item => 0, _ => new HeroReadModel()).First().First()", "PEF022")]
    public async Task GroupByElementMapping(string expression, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel Read() => {expression};", expected);
    }

    [Theory(DisplayName = "Lookup groups preserve the materialized references of their elements")]
    [InlineData("var lookup = items.ToLookup(item => 0); lookup[0].First().SortKey++;", "PEF021")]
    [InlineData("var lookup = items.ToLookup(item => 0); lookup.First().First().SortKey++;", "PEF021")]
    [InlineData("var lookup = items.ToLookup(keySelector: item => 0, elementSelector: item => item); lookup[0].First().SortKey++;", "PEF021")]
    [InlineData("var lookup = items.ToLookup(item => 0, item => choice ? item : new HeroReadModel()); lookup[0].First().SortKey++;", "PEF021")]
    [InlineData("var lookup = items.ToLookup(item => 0, item => new HeroReadModel()); lookup[0].First().SortKey++;", "")]
    [InlineData("var lookup = await items.ToAsyncEnumerable().ToLookupAsync(item => 0); lookup[0].First().SortKey++;", "PEF021")]
    [InlineData("var lookup = await items.ToAsyncEnumerable().ToLookupAsync(item => 0, item => item); lookup[0].First().SortKey++;", "PEF021")]
    public async Task LookupElementOrigins(string statements, string expected)
    {
        var signature = statements.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        await AnalyzeAsync($"public {signature} Read(bool choice) {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Retrieving a lookup element preserves its mapping evidence")]
    [InlineData(Project + ".ToLookup(item => 0)[0].First()")]
    [InlineData(Project + ".ToLookup(item => 0).First().First()")]
    [InlineData("(await " + Project + ".AsAsyncEnumerable().ToLookupAsync(item => 0))[0].First()")]
    public async Task LookupElementMapping(string expression)
    {
        var signature = expression.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel>" : "HeroReadModel";
        await AnalyzeAsync($"public {signature} Read() => {expression};", "");
    }

    [Theory(DisplayName = "Explicit LINQ fallback values require their own mapper evidence")]
    [InlineData("FirstOrDefault", "new HeroReadModel()", "PEF022")]
    [InlineData("SingleOrDefault", "new HeroReadModel()", "PEF022")]
    [InlineData("SingleOrDefault", "HeroMapper.ProjectTo(Query).First()", "")]
    [InlineData("LastOrDefault", "new HeroReadModel()", "PEF022")]
    [InlineData("LastOrDefault", "HeroMapper.ProjectTo(Query).First()", "")]
    public async Task ExplicitFallback(string method, string fallback, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel? Read(bool choice) => {Project}.AsEnumerable().{method}({fallback});", expected);
    }

    [Theory(DisplayName = "DefaultIfEmpty checks the source and any non-null default value")]
    [InlineData("HeroReadModel?", Project + ".DefaultIfEmpty().First()", false, "")]
    [InlineData("HeroReadModel", Project + ".DefaultIfEmpty().First()", true, "PEF022")]
    [InlineData("HeroReadModel?", Project + ".DefaultIfEmpty(new HeroReadModel()).First()", false, "PEF022")]
    [InlineData("HeroReadModel?", Project + ".DefaultIfEmpty(" + Project + ".First()).First()", false, "")]
    [InlineData("IEnumerable<HeroReadModel?>", Sorted + ".DefaultIfEmpty()", false, "")]
    public async Task DefaultIfEmpty(string type, string expression, bool modelAsStruct, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {expression};", expected, modelAsStruct: modelAsStruct);
    }

    [Theory(DisplayName = "Element selectors validate implicit value-type defaults")]
    [InlineData("HeroReadModel", "FirstOrDefault()", "PEF022")]
    [InlineData("HeroReadModel", "SingleOrDefault()", "PEF022")]
    [InlineData("HeroReadModel", "LastOrDefault()", "PEF022")]
    [InlineData("HeroReadModel", "ElementAtOrDefault(0)", "PEF022")]
    [InlineData("Task<HeroReadModel>", "FirstOrDefaultAsync()", "PEF022")]
    [InlineData("Task<HeroReadModel>", "LastOrDefaultAsync()", "PEF022")]
    [InlineData("HeroReadModel", "FirstOrDefault(" + Project + ".First())", "")]
    [InlineData("HeroReadModel", "First()", "")]
    public async Task StructFallback(string type, string selector, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {Project}.{selector};", expected, modelAsStruct: true);
    }
}
