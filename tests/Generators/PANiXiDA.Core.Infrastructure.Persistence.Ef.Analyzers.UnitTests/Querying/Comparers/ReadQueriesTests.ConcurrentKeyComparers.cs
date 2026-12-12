namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Concurrent dictionary operations invoke the stored key comparer")]
    [InlineData("_ = cache.GetOrAdd(0, 0);", "PEF021")]
    [InlineData("_ = cache.GetOrAdd(0, _ => 0);", "PEF021")]
    [InlineData("_ = cache.AddOrUpdate(0, 0, (_, value) => value);", "PEF021")]
    [InlineData("_ = cache.TryAdd(0, 0);", "PEF021")]
    [InlineData("_ = cache.ContainsKey(0);", "PEF021")]
    [InlineData("_ = cache.TryGetValue(0, out _);", "PEF021")]
    [InlineData("_ = cache.TryUpdate(0, 0, 0);", "PEF021")]
    [InlineData("_ = cache.TryRemove(0, out _);", "PEF021")]
    [InlineData("_ = cache.TryRemove(KeyValuePair.Create(0, 0));", "PEF021")]
    [InlineData("_ = cache.TryRemove(externalPair);", "PEF021")]
    [InlineData("cache[0] = 0;", "PEF021")]
    [InlineData("_ = cache[0];", "PEF021")]
    [InlineData("_ = cache.Count; _ = cache.ToArray(); cache.Clear();", "")]
    [InlineData("_ = new ConcurrentDictionary<int, int>(new[] { KeyValuePair.Create(0, 0) }, equality);", "PEF021")]
    [InlineData("try { _ = cache.GetOrAdd(1, 0); } catch (InvalidOperationException) { return items; }"
        + " items = " + Sorted + ".ToArray();", "PEF021")]
    public async Task ConcurrentDictionaryKeyComparers(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(KeyValuePair<int, int> externalPair)
            {
                var items = {{Sorted}}.ToArray();
                var equality = EqualityComparer<int>.Create((left, right) => left == right, key =>
                {
                    items[0].SortKey = int.MaxValue;
                    if (key == 1) throw new InvalidOperationException();
                    return 0;
                });
                var cache = new ConcurrentDictionary<int, int>(equality);
                {{statements}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Concurrent dictionary sends the actual stored and searched keys to equality")]
    [InlineData("left", "PEF021")]
    [InlineData("right", "")]
    public async Task ConcurrentDictionaryKeyEqualityOperands(string operand, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var equality = EqualityComparer<HeroReadModel>.Create((left, right) =>
                {
                    {{operand}}!.SortKey = int.MaxValue;
                    return false;
                }, _ => 0);
                var cache = new ConcurrentDictionary<HeroReadModel, int>(equality) { [items[0]] = 0 };
                _ = cache.ContainsKey(new HeroReadModel());
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Concurrent dictionary hashes only the requested key when that key is valid")]
    [InlineData("new HeroReadModel()")]
    [InlineData("null!")]
    public async Task ConcurrentDictionaryKeyHashOperand(string key)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var equality = EqualityComparer<HeroReadModel>.Create((left, right) => ReferenceEquals(left, right), requested =>
                {
                    requested.SortKey = int.MaxValue;
                    return 0;
                });
                var cache = new ConcurrentDictionary<HeroReadModel, int>(equality) { [items[0]] = 0 };
                items = HeroSorter.ApplySorting(items.AsQueryable(), SortingParameters.None).ToArray();
                try { _ = cache.ContainsKey({{key}}); } catch (ArgumentNullException) { }
                return items;
            }
            """, "", "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }
}
