using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "A comparer can mutate its captured model after a selector loses its source binding")]
    [InlineData("items[0]", "PEF021")]
    [InlineData("new HeroReadModel()", "")]
    public async Task ComparerWithReplacedSelector(string model, string expected)
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            using System;
            namespace Sample.External;
            public static class Selectors
            {
                public static void Replace<T>(ref Func<T, T> selector) => selector = static item => item;
            }
            """);
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var target = {{model}};
                Func<HeroReadModel, HeroReadModel> selector = static item => item;
                Sample.External.Selectors.Replace(ref selector);
                var comparer = EqualityComparer<HeroReadModel>.Create(static (_, _) => false, _ => ++target.SortKey);
                var source = new[] { new HeroReadModel(), new HeroReadModel() };
                _ = source.Join(source, selector, static item => item, static (outer, _) => outer, comparer).ToArray();
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }", references: reference);
    }

    [Theory(DisplayName = "Join comparers can mutate the selected input model when keys preserve identity")]
    [InlineData("item", "PEF021")]
    [InlineData("new HeroReadModel()", "")]
    public async Task JoinSelectorComparerEffects(string key, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var comparer = EqualityComparer<HeroReadModel>.Create(static (_, _) => false, static item => ++item.SortKey);
                _ = items.Join(items, static item => {{key}}, static item => {{key}}, static (outer, _) => outer, comparer).ToArray();
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "In-memory queryable callbacks affect shared elements when the query is executed")]
    [InlineData("_ = items.AsQueryable().Where(item => Change(item)).ToArray();", "PEF021")]
    [InlineData("var query = items.AsQueryable().Where(item => Change(item)); _ = query.Any();", "PEF021")]
    [InlineData("var source = items.AsQueryable(); var query = choice ? source.Select(item => item) : source.Select(item => item); _ = query.Where(item => Change(item)).ToArray();", "PEF021")]
    [InlineData("var source = items.AsQueryable(); var query = choice ? source.Select(item => item) : source.Select(item => item); _ = query.Where(item => item.SortKey > 0).Any();", "")]
    [InlineData("_ = items.AsQueryable().Any(item => Change(item));", "PEF021")]
    [InlineData("_ = Queryable.Where(items.AsQueryable(), item => Change(item)).ToArray();", "PEF021")]
    [InlineData("var query = items.AsQueryable().Where(item => true).Where(item => Change(item)); _ = query.First();", "PEF021")]
    [InlineData("var query = items.AsQueryable(); _ = query.OrderBy(item => Change(item)).ToArray();", "PEF021")]
    [InlineData("_ = items.AsQueryable().Where(item => Change(item));", "")]
    [InlineData("_ = items.AsQueryable().Where(item => item.SortKey > 0).ToArray();", "")]
    [InlineData("var first = items[0]; _ = Query.AsQueryable().Where(item => Change(first)).ToArray();", "")]
    [InlineData("var first = items[0]; _ = " + Project + ".Where(item => Change(first)).ToArray();", "")]
    [InlineData("_ = items.Chunk(2).AsQueryable().Select(chunk => Change(chunk[0])).ToArray();", "PEF021")]
    [InlineData("_ = items.AsQueryable().Select(item => item).Where(item => Change(item)).Where(item => true).ToArray();", "PEF021")]
    [InlineData("var q = items.AsQueryable(); _ = q.Concat(q).Where(item => Change(item)).ToArray();", "PEF021")]
    public async Task InMemoryQueryableCallbacks(string statements, string expected)
    {
        const string helper = "private static bool Change(HeroReadModel item) { item.SortKey = -item.SortKey; return true; }";
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var items = {Sorted}.ToArray(); {statements} return items; }} {helper}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "SelectMany enumerates the deferred sequence returned by its collection selector")]
    [InlineData("_ = values.SelectMany(_ => values.Where(item => { query = " + Project + "; return true; })).ToArray();", "PEF021")]
    [InlineData("_ = values.SelectMany(_ => sequence).ToArray();", "PEF021")]
    [InlineData("_ = values.SelectMany((item, index) => sequence, (outer, inner) => inner).ToArray();", "PEF021")]
    [InlineData("IEnumerable<int> Items(int item) => sequence; _ = values.SelectMany(Items).ToArray();", "PEF021")]
    [InlineData("IEnumerable<int> Items(int item) { foreach (var element in sequence) yield return element; } _ = values.SelectMany(Items).ToArray();", "PEF021")]
    [InlineData("_ = await values.ToAsyncEnumerable().SelectMany(_ => sequence.ToAsyncEnumerable()).ToArrayAsync();", "PEF021")]
    [InlineData("_ = values.SelectMany(_ => sequence);", "")]
    [InlineData("_ = values.SelectMany(_ => values, (outer, inner) => sequence).ToArray();", "")]
    public async Task FlattenedCallbackSequences(string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read(bool choice)
            {
                await Task.Yield();
                var query = {{Sorted}};
                var values = new[] { 0 };
                var sequence = values.Where(item => { query = {{Project}}; return true; });
                {{consume}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Aggregate returns the initial accumulator or a callback result")]
    [InlineData("public HeroReadModel Read(bool choice) => " + Project + ".AsEnumerable().Aggregate((accumulator, item) => accumulator);", "")]
    [InlineData("public HeroReadModel Read(bool choice) => " + Project + ".AsEnumerable().Aggregate((accumulator, item) => choice ? accumulator : item);", "")]
    [InlineData("public HeroReadModel Read(bool choice) => " + Project + ".AsEnumerable().Aggregate((accumulator, item) => new HeroReadModel());", "PEF022")]
    [InlineData("public HeroReadModel Read(bool choice) => new[] { " + Project + ".First() }.Aggregate((accumulator, item) => new HeroReadModel());", "")]
    [InlineData("public HeroReadModel Read(Func<HeroReadModel, HeroReadModel, HeroReadModel> combine) => new[] { " + Project + ".First(), " + Project + ".First() }.Aggregate(combine);", "PEF022")]
    [InlineData("public HeroReadModel Read(Func<HeroReadModel, HeroReadModel, HeroReadModel> combine) => Array.Empty<HeroReadModel>().Aggregate(" + Project + ".First(), combine);", "")]
    [InlineData("public HeroReadModel Read(bool choice) => " + Project + ".AsEnumerable().Aggregate(new HeroReadModel(), (accumulator, item) => item);", "PEF022")]
    [InlineData("public async Task<HeroReadModel> Read(bool choice) => await " + Project + ".AsAsyncEnumerable().AggregateAsync((accumulator, item) => accumulator);", "")]
    public async Task AggregateResults(string method, string expected)
    {
        await AnalyzeAsync(method, expected);
    }

    [Theory(DisplayName = "Aggregate returns the result selector output after the accumulator callbacks")]
    [InlineData("public HeroReadModel Read() => new[] { 1 }.Aggregate(0, (sum, item) => sum + item, total => " + Project + ".First());", "")]
    [InlineData("public HeroReadModel Read() => new int[0].Aggregate(0, (sum, item) => sum + item, total => " + Project + ".First());", "")]
    [InlineData("public HeroReadModel Read() => new int[0].Aggregate(" + Project + ".First(), (model, item) => new HeroReadModel(), model => model);", "")]
    [InlineData("public HeroReadModel Read() => new[] { 1 }.Aggregate(new HeroReadModel(), (model, item) => " + Project + ".First(), model => model);", "")]
    [InlineData("public HeroReadModel Read() => new[] { 1 }.Aggregate(" + Project + ".First(), (model, item) => model, model => new HeroReadModel());", "PEF022")]
    [InlineData("public HeroReadModel Read(Func<HeroReadModel, HeroReadModel> project) => new[] { 1 }.Aggregate(" + Project + ".First(), (model, item) => model, project);", "PEF022")]
    [InlineData("public HeroReadModel Read(bool choice) { var model = new HeroReadModel(); return new[] { 1 }.Aggregate(0, (sum, item) => { model = " + Project + ".First(); return sum; }, total => model); }", "")]
    [InlineData("public HeroReadModel Read(bool choice) => new[] { 1 }.Aggregate(0, (sum, item) => sum + item, total => choice ? " + Project + ".First() : new HeroReadModel());", "PEF022")]
    [InlineData("public HeroReadModel[] Read() => new int[0].Aggregate(" + Sorted + ".ToArray(), (models, item) => new[] { new HeroReadModel() }, models => models);", "")]
    [InlineData("public async Task<HeroReadModel> Read() => await new[] { 1 }.ToAsyncEnumerable().AggregateAsync(0, (sum, item) => sum + item, total => " + Project + ".First());", "")]
    public async Task AggregateResultSelectors(string method, string expected)
    {
        await AnalyzeAsync(method, expected);
    }

    [Theory(DisplayName = "Aggregate skips callbacks only for a source known to be empty")]
    [InlineData("new ArraySegment<int>(new[] { 0 })", "PEF021")]
    [InlineData("new ArraySegment<int>(new[] { 0, 1 }, 1, 1)", "PEF021")]
    [InlineData("new PopulatedSequence()", "PEF021")]
    [InlineData("new List<int>(32)", "")]
    [InlineData("new List<int> { 0 }", "PEF021")]
    [InlineData("Array.Empty<int>()", "")]
    [InlineData("Enumerable.Empty<int>()", "")]
    public async Task ConstructorAggregateCounts(string source, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var query = {{Sorted}};
                _ = {{source}}.Aggregate(0, (sum, item) => { query = {{Project}}; return sum + item; });
                return query.ToArray();
            }
            """, expected, """
            internal sealed class PopulatedSequence : IEnumerable<int>
            {
                public IEnumerator<int> GetEnumerator() { yield return 0; }
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            """);
    }

    [Theory(DisplayName = "Identity Select projections preserve element and ordering evidence")]
    [InlineData("HeroReadModel", "return " + Project + ".Select(item => item).First();", "")]
    [InlineData("HeroReadModel", "return (from item in " + Project + " select item).First();", "")]
    [InlineData("HeroReadModel[]", "return (from item in " + Sorted + " where item != null select (HeroReadModel)item).ToArray();", "")]
    [InlineData("HeroReadModel[]", "var query = " + Sorted + "; return query.AsEnumerable().Select((item, index) => choice ? item : item).ToArray();", "")]
    [InlineData("HeroReadModel[]", "var query = " + Sorted + "; return query.AsEnumerable().Select(item => { var alias = item; if (choice) return alias; return item; }).ToArray();", "")]
    [InlineData("HeroReadModel[]", "var query = " + Sorted + "; return query.AsEnumerable().Select((item, index) => { var alias = item; if (!(index > 0)) alias = item; return alias; }).ToArray();", "")]
    [InlineData("HeroReadModel[]", "var query = " + Sorted + "; return query.AsEnumerable().Select((item, index) => { var alias = item; return index + 1 == 2 ? alias : item; }).ToArray();", "")]
    [InlineData("HeroReadModel[]", "var query = " + Sorted + "; return query.AsEnumerable().Select(item => { var alias = item; return (choice ? alias : item); }).ToArray();", "")]
    [InlineData("HeroReadModel[]", "var query = " + Sorted + "; return query.AsEnumerable().Select(item => { var alias = item; if (choice) alias = new HeroReadModel(); return alias; }).ToArray();", "PEF021,PEF022")]
    [InlineData("HeroReadModel[]", "var query = " + Sorted + "; return query.AsEnumerable().Select(item => { if (DateTime.UtcNow.Ticks > 0) return new HeroReadModel(); return item; }).ToArray();", "PEF021,PEF022")]
    [InlineData("HeroReadModel[]", "var query = " + Sorted + "; static HeroReadModel Keep(HeroReadModel value) => value; return query.AsEnumerable().Select(Keep).ToArray();", "")]
    [InlineData("HeroReadModel[]", "var query = " + Sorted + "; return query.AsEnumerable().Select(item => choice ? item : new HeroReadModel()).ToArray();", "PEF021,PEF022")]
    [InlineData("HeroReadModel[]", "var query = " + Sorted + "; return query.AsEnumerable().Select(item => { item = new HeroReadModel(); return item; }).ToArray();", "PEF021,PEF022")]
    [InlineData("HeroReadModel[]", "var query = " + Sorted + "; return query.Select(item => new HeroReadModel()).ToArray();", "PEF021,PEF022")]
    [InlineData("HeroReadModel[]", "return " + Project + ".Select(item => item).ToArray();", "PEF021")]
    public async Task IdentityProjection(string type, string body, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) {{ {body} }}", expected);
    }

    [Fact(DisplayName = "An unknown expression selector does not preserve returned query evidence")]
    public async Task UnknownExpressionSelector()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(System.Linq.Expressions.Expression<Func<HeroReadModel, HeroReadModel>> selector) =>
                {{Sorted}}.Select(selector).ToArray();
            """, "PEF021,PEF022");
    }

    [Theory(DisplayName = "A source method group preserves ordering when it returns the same selected element")]
    [InlineData("static HeroReadModel SelectItem(HeroReadModel item) => item;", "")]
    [InlineData("static T SelectItem<T>(T item) => item;", "")]
    [InlineData("HeroReadModel SelectItem(HeroReadModel item) => item;", "")]
    [InlineData("static HeroReadModel SelectItem(HeroReadModel item) => new();", "PEF021,PEF022")]
    [InlineData("static HeroReadModel SelectItem(HeroReadModel item) => Environment.TickCount > 0 ? item : new();", "PEF021,PEF022")]
    [InlineData("static HeroReadModel SelectItem(HeroReadModel item) { item.SortKey++; return item; }", "PEF021")]
    public async Task SourceMethodGroupIdentityProjection(string helper, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read() => {{Sorted}}.AsEnumerable().Select(SelectItem).ToArray();
            private {{helper}}
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Identity projection distinguishes an extension method's bound receiver from the selected element")]
    [InlineData("HeroExtensions.Keep", "")]
    [InlineData("new HeroReadModel().KeepReceiver", "PEF021,PEF022")]
    public async Task ExtensionMethodGroupIdentityProjection(string selector, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read() => {{Sorted}}.AsEnumerable().Select({{selector}}).ToArray();
            """, expected, """
            internal static class HeroExtensions
            {
                internal static HeroReadModel Keep(this HeroReadModel item) => item;
                internal static HeroReadModel KeepReceiver(this HeroReadModel receiver, HeroReadModel _) => receiver;
            }
            """);
    }
}
