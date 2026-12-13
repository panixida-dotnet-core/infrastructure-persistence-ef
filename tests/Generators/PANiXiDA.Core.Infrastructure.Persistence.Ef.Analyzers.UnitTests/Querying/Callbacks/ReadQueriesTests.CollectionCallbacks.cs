namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Unresolved callbacks can change the order of shared reference elements")]
    [InlineData("items.ForEach(update);", "PEF021")]
    [InlineData("Array.ForEach(items.ToArray(), update);", "PEF021")]
    [InlineData("_ = items.Any(match);", "PEF021")]
    [InlineData("var copy = new List<HeroReadModel>(items); copy.ForEach(update);", "PEF021")]
    [InlineData("Action<HeroReadModel> callback = choice ? update : item => { }; items.ForEach(callback);", "PEF021")]
    [InlineData("Action<HeroReadModel> callback = item => { }; callback += update; items.ForEach(callback);", "PEF021")]
    [InlineData("Action<Action<HeroReadModel>> each = items.ForEach; each(update);", "PEF021")]
    [InlineData("items.ForEach(UpdateKey);", "PEF021")]
    [InlineData("new List<HeroReadModel>().ForEach(update);", "")]
    [InlineData("var other = " + Sorted + ".ToList(); other.ForEach(update);", "")]
    [InlineData("items.ForEach(item => _ = item.SortKey);", "")]
    public async Task UnresolvedElementCallbacks(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read(bool choice, Action<HeroReadModel> update, Func<HeroReadModel, bool> match) { var items = {{Sorted}}.ToList(); {{statements}} return items; }
            private static void UpdateKey(HeroReadModel item) => item.SortKey++;
            """, expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Fact(DisplayName = "A callback taking a value model by value keeps collection ordering")]
    public async Task UnresolvedValueElementCallback()
    {
        await AnalyzeAsync($"public List<HeroReadModel> Read(Action<HeroReadModel> update) {{ var items = {Sorted}.ToList(); items.ForEach(update); return items; }}", "", modelAsStruct: true);
    }

    [Theory(DisplayName = "Synchronous collection callbacks propagate possible captured writes")]
    [InlineData("new List<int> { 0 }.ForEach(_ => query = " + Project + ");", "PEF021")]
    [InlineData("new List<int>().ForEach(_ => query = " + Project + ");", "")]
    [InlineData("System.Array.ForEach(new[] { 0 }, _ => query = " + Project + ");", "PEF021")]
    [InlineData("_ = new[] { 0 }.Any(_ => { query = " + Project + "; return true; });", "PEF021")]
    [InlineData("_ = new[] { 0 }.Where(_ => { query = " + Project + "; return true; });", "")]
    [InlineData("void Reset(int item) => query = " + Project + "; new List<int> { 0 }.ForEach(Reset);", "PEF021")]
    [InlineData("Action<int> act = choice ? _ => query = " + Project + " : Console.WriteLine; new List<int> { 0 }.ForEach(act);", "PEF021")]
    [InlineData("new List<int> { 0 }.ForEach(Console.WriteLine);", "")]
    [InlineData("var next = query; new List<int> { 0, 1 }.ForEach(_ => { query = next; next = " + Project + "; });", "PEF021")]
    public async Task SynchronousCallbacks(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var query = {Sorted}; {statements} return query.ToArray(); }}", expected);
    }

    [Theory(DisplayName = "Caller handlers see mutations before a synchronous callback throws")]
    [InlineData("new List<int> { 0 }.ForEach(_ => Change());", "", "PEF021")]
    [InlineData("new List<int> { 0 }.ForEach(_ => { if (choice) { query = " + Project + "; throw new Exception(); } });", "", "PEF021")]
    [InlineData("new List<int>().ForEach(_ => Change());", "", "")]
    [InlineData("Array.ForEach(new[] { 0 }, _ => Change());", "", "PEF021")]
    [InlineData("_ = new[] { 0 }.Any(_ => { Change(); return true; });", "", "PEF021")]
    [InlineData("_ = new[] { 0 }.Where(_ => { Change(); return true; });", "", "")]
    [InlineData("_ = new[] { 0 }.Where(_ => { Change(); return true; }).ToArray();", "", "PEF021")]
    [InlineData("_ = new List<int>(new[] { 0 }.Where(_ => { Change(); return true; }));", "", "PEF021")]
    [InlineData("int[] values = [.. new[] { 0 }.Where(_ => { Change(); return true; })];", "", "PEF021")]
    [InlineData("IEnumerable<int> Values() { Change(); yield return 0; } _ = Values().ToArray();", "", "PEF021")]
    [InlineData("IEnumerable<int> Values() { Change(); yield return 0; } _ = Values();", "", "")]
    [InlineData("IEnumerable<int> Values(int _) { Change(); yield return 0; } _ = new[] { 0 }.SelectMany(Values).ToArray();", "", "PEF021")]
    [InlineData("_ = string.Join(\",\", new[] { 0 }.Where(_ => { Change(); return true; }));", "", "PEF021")]
    [InlineData("Parallel.Invoke(Change);", "", "PEF021")]
    [InlineData("Action<Action<int>> forEach = new List<int> { 0 }.ForEach; forEach(_ => Change());", "", "PEF021")]
    [InlineData("new List<int> { 0, 1 }.Sort((left, right) => { Change(); return left.CompareTo(right); });", "", "PEF021")]
    [InlineData("var sorted = new SortedSet<int>(Comparer<int>.Create((left, right) => { Change(); return left.CompareTo(right); })); sorted.Add(0); sorted.Add(1);", "", "PEF021")]
    [InlineData("new List<int> { 0 }.ForEach(_ => Change());", "query = prior;", "")]
    public async Task SynchronousCallbackExceptionalPaths(string statement, string handler, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                var prior = query;
                void Change()
                {
                    if (choice) { query = {{Project}}; throw new Exception(); }
                }
                try { {{statement}} } catch { {{handler}} }
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "A fresh collection with one element runs its ForEach callback once")]
    [InlineData("new List<int> { 0 }.ForEach(_ => query = " + Sorted + ");")]
    [InlineData("Array.ForEach(new[] { 0 }, _ => query = " + Sorted + ");")]
    public async Task RequiredCallback(string statement)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var query = {Project}; {statement} return query.ToArray(); }}", "");
    }

    [Fact(DisplayName = "A method group passed to ForEach can mutate a returned collection")]
    public async Task CollectionCallbackMethodGroup()
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read(bool choice)
            {
                var list = {{Sorted}}.ToList();
                new List<HeroReadModel> { new() }.ForEach(list.Add);
                return list;
            }
            """, "PEF021,PEF022");
    }

    [Theory(DisplayName = "Collection callbacks receive mapping evidence for source elements")]
    [InlineData(Project + ".ToList().ForEach(item => result = item);", "")]
    [InlineData("Array.ForEach(" + Project + ".ToArray(), item => result = item);", "")]
    [InlineData("void Capture(HeroReadModel item) { result = item; } " + Project + ".ToList().ForEach(Capture);", "")]
    [InlineData("Action<Action<HeroReadModel>> visit = " + Project + ".ToList().ForEach; visit(item => result = item);", "")]
    [InlineData("new List<HeroReadModel> { new() }.ForEach(item => result = item);", "PEF022")]
    [InlineData(Project + ".ToList().ForEach(item => result = choice ? item : new HeroReadModel());", "PEF022")]
    [InlineData("new List<HeroReadModel>().ForEach(item => result = new HeroReadModel());", "")]
    public async Task CollectionCallbackElements(string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel? Read(bool choice)
            {
                HeroReadModel? result = {{Project}}.FirstOrDefault();
                {{consume}}
                return result;
            }
            """, expected);
    }

    [Theory(DisplayName = "LINQ callbacks receive mapping only from their bound sequence elements")]
    [InlineData("_ = " + Project + ".AsEnumerable().Any(item => { result = item; return true; });", "")]
    [InlineData("_ = " + Project + ".AsEnumerable().Where(item => { result = item; return true; }).ToArray();", "")]
    [InlineData("_ = await " + Project + ".AsEnumerable().ToAsyncEnumerable().AnyAsync(item => { result = item; return true; });", "")]
    [InlineData("Func<Func<HeroReadModel, bool>, System.Threading.CancellationToken, ValueTask<bool>> any = " + Project + ".AsEnumerable().ToAsyncEnumerable().AnyAsync; _ = await any(item => { result = item; return true; }, default);", "")]
    [InlineData("_ = new[] { new HeroReadModel() }.Any(item => { result = item; return true; });", "PEF022")]
    [InlineData("_ = new[] { new HeroReadModel() }.Join(" + Project + ", item => 0, item => 0, (outer, inner) => { result = inner; return inner; }).ToArray();", "")]
    [InlineData("_ = new[] { new HeroReadModel() }.Join(" + Project + ", item => 0, item => 0, (outer, inner) => { result = outer; return inner; }).ToArray();", "PEF022")]
    [InlineData("_ = " + Project + ".AsEnumerable().Aggregate(new HeroReadModel(), (accumulator, item) => { result = accumulator; return item; });", "PEF022")]
    [InlineData("_ = " + Project + ".AsEnumerable().Aggregate(new HeroReadModel(), (accumulator, item) => { result = item; return item; });", "")]
    [InlineData("_ = new[] { " + Project + ".First(), " + Project + ".First() }.Aggregate((accumulator, item) => { result = accumulator; return accumulator; });", "")]
    [InlineData("_ = " + Project + ".AsEnumerable().Aggregate((accumulator, item) => { result = accumulator; return new HeroReadModel(); });", "PEF022")]
    [InlineData("_ = new int[0].Aggregate(0, (accumulator, item) => accumulator, total => { result = new HeroReadModel(); return total; });", "PEF022")]
    public async Task LinqCallbackElements(string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel?> Read(bool choice)
            {
                await Task.Yield();
                HeroReadModel? result = {{Project}}.FirstOrDefault();
                {{consume}}
                return result;
            }
            """, expected);
    }

    [Theory(DisplayName = "Span comparisons can mutate a captured query during sorting")]
    [InlineData("new[] { 2, 1 }.AsSpan().Sort((left, right) => { query = " + Project + "; return left.CompareTo(right); });", "PEF021")]
    [InlineData("Comparison<int> compare = (left, right) => { query = " + Project + "; return left.CompareTo(right); }; MemoryExtensions.Sort(new[] { 2, 1 }.AsSpan(), comparison: compare);", "PEF021")]
    [InlineData("new[] { 2, 1 }.AsSpan().Sort((left, right) => left.CompareTo(right));", "")]
    public async Task SpanSortCallbacks(string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                {{consume}}
                return query.ToArray();
            }
            """, expected);
    }
}
