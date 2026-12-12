namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "AggregateBy uses the seed and returned accumulator while enumerating each group")]
    [InlineData("_ = new[] { 0 }.AggregateBy(x => x, items[0], (acc, _) => { acc.SortKey++; return acc; }).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 0 }.AggregateBy(x => x, items[0], (acc, _) => { acc.SortKey++; return acc; });", "")]
    [InlineData("_ = new[] { 0, 0 }.AggregateBy(x => x, new HeroReadModel(), (acc, _) => { acc.SortKey++; return items[0]; }).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 0 }.AggregateBy(x => x, _ => items[0], (acc, _) => { acc.SortKey++; return acc; }).ToArray();", "PEF021")]
    [InlineData("_ = Array.Empty<int>().AggregateBy(x => x, items[0], (acc, _) => { acc.SortKey++; return acc; }).ToArray();", "")]
    public async Task AggregateByAccumulatorEffects(string operation, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Keyed materializers dispatch comparison using the keys returned by the selector")]
    [InlineData("_ = items.ToDictionary(item => item);", "if (SortKey == 1) SortKey = int.MaxValue;", "", "PEF021")]
    [InlineData("_ = items.ToDictionary(keySelector: item => item, elementSelector: _ => 0, comparer: null);", "SortKey++;", "", "PEF021")]
    [InlineData("_ = items.ToDictionary(item => item, EqualityComparer<HeroReadModel>.Default);", "SortKey++;", "", "PEF021")]
    [InlineData("try { _ = items.ToDictionary(static item => Fail(item)); } catch (InvalidOperationException) { }", "", "", "PEF021")]
    [InlineData("_ = items.ToDictionary(item => new HeroReadModel(), _ => 0);", "SortKey++;", "", "")]
    [InlineData("_ = items.ToDictionary(item => item.SortKey, item => item);", "SortKey++;", "", "")]
    [InlineData("_ = items.ToDictionary(item => item, ReferenceEqualityComparer.Instance);", "SortKey++;", "", "")]
    [InlineData("_ = new[] { 1 }.ToDictionary(_ => items[0]);", "SortKey++;", "", "PEF021")]
    [InlineData("_ = new[] { 1 }.ToDictionary(_ => items[0]);", "", "SortKey++;", "")]
    [InlineData("_ = items.ToLookup(item => item, _ => 0);", "", "SortKey++;", "PEF021")]
    [InlineData("_ = items.GroupBy(item => item).ToArray();", "SortKey++;", "", "PEF021")]
    [InlineData("_ = items.GroupBy(item => item);", "SortKey++;", "", "")]
    [InlineData("_ = items.CountBy(item => item).ToArray();", "SortKey++;", "", "PEF021")]
    [InlineData("_ = items.CountBy(item => item);", "SortKey++;", "", "")]
    [InlineData("_ = items.CountBy(item => new HeroReadModel()).ToArray();", "SortKey++;", "", "")]
    [InlineData("_ = items.CountBy(item => item, ReferenceEqualityComparer.Instance).ToArray();", "SortKey++;", "", "")]
    [InlineData("try { _ = items.CountBy(item => item).ToArray(); } catch (InvalidOperationException) { }",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "", "PEF021")]
    [InlineData("_ = items.AggregateBy(item => item, 0, (count, _) => count + 1).ToArray();", "SortKey++;", "", "PEF021")]
    [InlineData("_ = items.AggregateBy(item => item, 0, (count, _) => count + 1);", "SortKey++;", "", "")]
    [InlineData("_ = await items.ToAsyncEnumerable().ToDictionaryAsync(item => item);", "SortKey++;", "", "PEF021")]
    [InlineData("var comparer = EqualityComparer<HeroReadModel>.Create((left, right) => false, item => ++item.SortKey); _ = items.ToDictionary(item => item, comparer);", "", "", "PEF021")]
    [InlineData("var map = new Dictionary<HeroReadModel, int>(ReferenceEqualityComparer.Instance) { [items[0]] = 0 }; _ = map.ToDictionary();", "SortKey++;", "", "PEF021")]
    public async Task KeyedMaterializerComparers(string operation, string hash, string equals, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }

            private static int Fail(HeroReadModel item) { item.SortKey++; throw new InvalidOperationException(); }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override int GetHashCode() { {{hash}} return 0; }
                public bool Equals(HeroReadModel? other) { {{equals}} return ReferenceEquals(this, other); }
            }
            """);
    }

    [Theory(DisplayName = "An opaque key selector can affect elements only when the operator consumes it")]
    [InlineData("_ = items.ToDictionary(key);", "PEF021")]
    [InlineData("_ = items.ToLookup(key);", "PEF021")]
    [InlineData("_ = items.DistinctBy(key).ToArray();", "PEF021")]
    [InlineData("_ = items.DistinctBy(key);", "")]
    [InlineData("_ = new[] { new HeroReadModel() }.ToDictionary(key);", "")]
    public async Task OpaqueKeySelector(string operation, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(Func<HeroReadModel, int> key)
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected);
    }

    [Theory(DisplayName = "Deferred keyed set operators compare the actual selected keys")]
    [InlineData("_ = items.DistinctBy(item => item).ToArray();", "PEF021")]
    [InlineData("_ = items.DistinctBy(item => item.Self).ToArray();", "PEF021")]
    [InlineData("_ = items.DistinctBy(item => (item.Self, 0)).ToArray();", "PEF021")]
    [InlineData("_ = items.UnionBy(new[] { new HeroReadModel() }, item => item.Self).ToArray();", "PEF021")]
    [InlineData("_ = new[] { new HeroReadModel() }.UnionBy(items, item => item.Self).ToArray();", "PEF021")]
    [InlineData("_ = new[] { new HeroReadModel() }.IntersectBy(items, item => item.Self).ToArray();", "PEF021")]
    [InlineData("_ = new[] { new HeroReadModel() }.ExceptBy(items, item => item.Self).ToArray();", "PEF021")]
    [InlineData("_ = items.DistinctBy(item => item.Self, ReferenceEqualityComparer.Instance).ToArray();", "")]
    [InlineData("_ = items.DistinctBy(item => item.Other).ToArray();", "")]
    [InlineData("_ = items.DistinctBy(item => item.Self);", "")]
    [InlineData("_ = items.DistinctBy(item => item.SortKey).ToArray();", "")]
    [InlineData("try { _ = items.DistinctBy<HeroReadModel, HeroReadModel>(item => throw new InvalidOperationException()).ToArray(); } catch (InvalidOperationException) { }",
        "PEF021")]
    public async Task KeyedSetComparerEffects(string operation, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public HeroReadModel Self => this;
                public HeroReadModel Other => new();
                public override int GetHashCode() { SortKey++; return 0; }
            }
            """);
    }
}
