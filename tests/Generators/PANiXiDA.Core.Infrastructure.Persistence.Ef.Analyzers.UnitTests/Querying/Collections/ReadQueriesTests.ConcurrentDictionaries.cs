using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Concurrent dictionary factories update captured values and return query evidence")]
    [InlineData(Sorted, "_ = new ConcurrentDictionary<int, int>().GetOrAdd(0, _ => { query = " + Project + "; return 0; });", "PEF021")]
    [InlineData(Project, "_ = new ConcurrentDictionary<int, int>().GetOrAdd(0, _ => { query = " + Sorted + "; return 0; });", "")]
    [InlineData(Sorted, "_ = new ConcurrentDictionary<IQueryable<HeroReadModel>, int>().GetOrAdd(" + Project
        + ", key => { query = key; return 0; });", "PEF021")]
    [InlineData(Sorted, "_ = new ConcurrentDictionary<int, int>().GetOrAdd(factoryArgument: " + Project
        + ", valueFactory: (_, input) => { query = input; return 0; }, key: 0);", "PEF021")]
    [InlineData(Sorted, "try { _ = new ConcurrentDictionary<int, int>().GetOrAdd(0, _ => { query = " + Project
        + "; throw new InvalidOperationException(); }); } catch (InvalidOperationException) { return query.ToArray(); } query = " + Sorted + ";", "PEF021")]
    [InlineData(Project, "query = new ConcurrentDictionary<int, IQueryable<HeroReadModel>>().GetOrAdd(0, _ => " + Sorted + ");", "")]
    [InlineData(Sorted, "var cache = new ConcurrentDictionary<int, int>(); _ = cache.GetOrAdd(0, _ => { query = " + Project + "; return 0; });", "PEF021")]
    [InlineData(Project, "_ = new ConcurrentDictionary<int, int> { [0] = 0 }.GetOrAdd(0, _ => { query = "
        + Sorted + "; return 0; });", "PEF021")]
    [InlineData(Project, "_ = new ConcurrentDictionary<int, int>(new[] { new KeyValuePair<int, int>(0, 0) }).GetOrAdd(0, _ => { query = "
        + Sorted + "; return 0; });", "PEF021")]
    [InlineData(Sorted, "var next = query; var cache = new ConcurrentDictionary<int, int>(); _ = cache.GetOrAdd(0, _ => { query = next; next = "
        + Project + "; return 0; });", "")]
    [InlineData(Sorted, "Func<int, int> value = _ => { query = " + Project
        + "; return 0; }; _ = new ConcurrentDictionary<int, Func<int, int>>().GetOrAdd(0, value);", "")]
    [InlineData(Sorted, "var cache = new ConcurrentDictionary<int, int>(); Func<int, Func<int, int>, int> read = cache.GetOrAdd; _ = read(0, _ => { query = "
        + Project + "; return 0; });", "PEF021")]
    [InlineData(Sorted, "_ = new UnrelatedCache().GetOrAdd(0, _ => { query = " + Project + "; return 0; });", "")]
    public async Task ConcurrentDictionaryFactories(string initial, string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var query = {{initial}};
                {{statements}}
                return query.ToArray();
            }
            """, expected, """
            internal sealed class UnrelatedCache
            {
                public int GetOrAdd(int key, Func<int, int> valueFactory) => key;
            }
            """);
    }

    [Theory(DisplayName = "Concurrent dictionary updates follow the applicable value factories")]
    [InlineData(Sorted, "_ = new ConcurrentDictionary<int, int>().AddOrUpdate(0, _ => { query = " + Project
        + "; return 0; }, (_, old) => old);", "PEF021")]
    [InlineData(Sorted, "_ = new ConcurrentDictionary<int, int>().AddOrUpdate(0, _ => 0, (_, old) => { query = " + Project
        + "; return old; });", "")]
    [InlineData(Sorted, "var cache = new ConcurrentDictionary<int, int> { [0] = 0 }; _ = cache.AddOrUpdate(0, 0, (_, old) => { query = "
        + Project + "; return old; });", "PEF021")]
    [InlineData(Sorted, "var cache = new ConcurrentDictionary<int, int>(); _ = cache.AddOrUpdate(key: 0, factoryArgument: " + Project
        + ", addValueFactory: (_, input) => { query = input; return 0; }, updateValueFactory: (_, old, input) => { query = input; return old; });", "PEF021")]
    [InlineData(Project, "query = new ConcurrentDictionary<int, IQueryable<HeroReadModel>>().AddOrUpdate(0, " + Sorted
        + ", (_, _) => " + Project + ");", "")]
    [InlineData(Project, "var cache = new ConcurrentDictionary<int, int>(); _ = cache.AddOrUpdate(0, _ => { query = " + Sorted
        + "; return 0; }, (_, old) => { query = " + Sorted + "; return old; });", "")]
    [InlineData(Sorted, "try { var cache = new ConcurrentDictionary<int, int> { [0] = 0 }; _ = cache.AddOrUpdate(0, 0, (_, old) => { query = "
        + Project + "; throw new InvalidOperationException(); }); } catch (InvalidOperationException) { return query.ToArray(); } query = " + Sorted
        + ";", "PEF021")]
    public async Task ConcurrentDictionaryUpdates(string initial, string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var query = {{initial}};
                {{statements}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Concurrent dictionary value factories preserve evidence from stored values")]
    [InlineData("var cache = new ConcurrentDictionary<int, IQueryable<HeroReadModel>>();",
        "cache.GetOrAdd(value: sorted, key: 0)", "")]
    [InlineData("var cache = new ConcurrentDictionary<int, IQueryable<HeroReadModel>> { [0] = " + Project + " };",
        "cache.GetOrAdd(0, sorted)", "PEF021")]
    [InlineData("var cache = new ConcurrentDictionary<int, IQueryable<HeroReadModel>> { [0] = sorted };",
        "cache.AddOrUpdate(0, sorted, (_, old) => old)", "")]
    [InlineData("var cache = new ConcurrentDictionary<int, IQueryable<HeroReadModel>>(); cache[0] = sorted;",
        "cache.AddOrUpdate(key: 0, factoryArgument: sorted, addValueFactory: (_, input) => input, updateValueFactory: (_, old, _) => old)", "")]
    [InlineData("var cache = new ConcurrentDictionary<int, IQueryable<HeroReadModel>>(); cache.TryAdd(0, sorted);",
        "cache.AddOrUpdate(0, sorted, (_, old) => old)", "")]
    [InlineData("var cache = new ConcurrentDictionary<int, IQueryable<HeroReadModel>>(); _ = cache.GetOrAdd(0, _ => sorted);",
        "cache.AddOrUpdate(0, sorted, (_, old) => old)", "")]
    [InlineData("var cache = new ConcurrentDictionary<int, IQueryable<HeroReadModel>> { [0] = sorted }; var changed = false;",
        "cache.AddOrUpdate(0, sorted, (_, old) => { if (!changed) { changed = true; cache[0] = " + Project + "; } return old; })",
        "PEF021")]
    [InlineData("var cache = new ConcurrentDictionary<int, IQueryable<HeroReadModel>> { [0] = " + Project + " };",
        "cache.AddOrUpdate(0, sorted, (_, old) => old)", "PEF021")]
    [InlineData("var cache = new ConcurrentDictionary<int, IQueryable<HeroReadModel>> { [0] = sorted }; cache.TryUpdate(0, " + Project + ", sorted);",
        "cache.AddOrUpdate(0, sorted, (_, old) => old)", "PEF021")]
    [InlineData("var cache = new ConcurrentDictionary<int, IQueryable<HeroReadModel>> { [0] = sorted }; Sample.External.Cache.Change(cache);",
        "cache.AddOrUpdate(0, sorted, (_, old) => old)", "PEF021,PEF022")]
    [InlineData("var cache = external; cache[0] = sorted;",
        "cache.AddOrUpdate(0, sorted, (_, old) => old)", "PEF021,PEF022")]
    public async Task ConcurrentDictionaryStoredValues(string statements, string result, string expected)
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            using System.Collections.Concurrent;
            namespace Sample.External;
            public static class Cache
            {
                public static void Change<T>(ConcurrentDictionary<int, T> values) { }
            }
            """);
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(ConcurrentDictionary<int, IQueryable<HeroReadModel>> external)
            {
                var sorted = {{Sorted}};
                {{statements}}
                return {{result}}.ToArray();
            }
            """, expected, references: reference);
    }

    [Theory(DisplayName = "GetOrAdd returns the supplied or stored model by reference")]
    [InlineData("new ConcurrentDictionary<int, HeroReadModel>().GetOrAdd(0, items[0]).SortKey = int.MaxValue;", "PEF021")]
    [InlineData("var model = cache.GetOrAdd(value: items[0], key: 0); model!.SortKey++;", "PEF021")]
    [InlineData("cache[0] = items[0]; cache.GetOrAdd(0, new HeroReadModel())!.SortKey++;", "PEF021")]
    [InlineData("cache.GetOrAdd(0, new HeroReadModel())!.SortKey++;", "")]
    public Task ConcurrentDictionaryValueResult(string statements, string expected) =>
        AnalyzeDictionaryValueEqualityAsync(statements, expected);

    [Theory(DisplayName = "Concurrent dictionary compares the stored value before an update")]
    [InlineData("cache[0] = items[0]; _ = cache.TryUpdate(0, items[1], new HeroReadModel());", "PEF021")]
    [InlineData("cache[0] = new HeroReadModel(); _ = cache.TryUpdate(0, items[1], items[1]);", "")]
    [InlineData("_ = cache.TryUpdate(0, items[1], items[1]);", "")]
    [InlineData("cache[0] = null; _ = cache.TryUpdate(0, items[1], items[1]);", "")]
    [InlineData("cache[0] = items[0]; _ = cache.TryUpdate(0, items[1], null);", "")]
    [InlineData("var arrays = new ConcurrentDictionary<int, HeroReadModel[]> { [0] = items };"
        + " _ = arrays.TryUpdate(0, items, items);", "")]
    [InlineData("cache[0] = items[0]; Func<int, HeroReadModel?, HeroReadModel?, bool> update = cache.TryUpdate;"
        + " _ = update(0, items[1], new HeroReadModel());", "PEF021")]
    [InlineData("cache[0] = items[0]; try { _ = cache.TryUpdate(0, items[1], new HeroReadModel { SortKey = int.MinValue }); }"
        + " catch (InvalidOperationException) { return items; } items = " + Sorted + ".ToArray();", "PEF021")]
    public Task ConcurrentDictionaryTryUpdateEquality(string statements, string expected) =>
        AnalyzeDictionaryValueEqualityAsync(statements, expected);

    [Theory(DisplayName = "Concurrent dictionary pair removal compares the supplied value with the stored value")]
    [InlineData("cache[0] = new HeroReadModel(); _ = cache.TryRemove(new KeyValuePair<int, HeroReadModel?>(0, items[0]));", "PEF021")]
    [InlineData("_ = external.TryRemove(KeyValuePair.Create<int, HeroReadModel?>(0, items[0]));", "PEF021")]
    [InlineData("_ = Sample.External.Cache.TryRemove(KeyValuePair.Create<int, HeroReadModel?>(0, items[0]));", "")]
    [InlineData("cache[0] = new HeroReadModel(); ICollection<KeyValuePair<int, HeroReadModel?>> entries = cache;"
        + " _ = entries.Remove(KeyValuePair.Create<int, HeroReadModel?>(0, items[0]));", "PEF021")]
    [InlineData("ICollection<KeyValuePair<int, HeroReadModel?>> entries = new List<KeyValuePair<int, HeroReadModel?>>();"
        + " _ = entries.Remove(KeyValuePair.Create<int, HeroReadModel?>(0, items[0]));", "")]
    [InlineData("_ = externalEntries.Remove(KeyValuePair.Create<int, HeroReadModel?>(0, items[0]));", "")]
    [InlineData("cache[0] = new HeroReadModel(); var pair = KeyValuePair.Create<int, HeroReadModel?>(value: items[0], key: 0); _ = cache.TryRemove(pair);", "PEF021")]
    [InlineData("cache[0] = items[0]; _ = cache.TryRemove(KeyValuePair.Create<int, HeroReadModel?>(0, new HeroReadModel()));", "")]
    [InlineData("cache[0] = items[0]; _ = cache.TryRemove(0, out _);", "")]
    [InlineData("cache[0] = items[0]; _ = cache.TryRemove(default(KeyValuePair<int, HeroReadModel?>));", "")]
    [InlineData("_ = cache.TryRemove(KeyValuePair.Create<int, HeroReadModel?>(0, items[0]));", "")]
    [InlineData("cache[0] = null; _ = cache.TryRemove(KeyValuePair.Create<int, HeroReadModel?>(0, items[0]));", "")]
    [InlineData("cache[0] = items[0]; _ = cache.TryRemove(KeyValuePair.Create<int, HeroReadModel?>(0, null));", "")]
    [InlineData("""var keyed = new ConcurrentDictionary<string, HeroReadModel?> { ["key"] = new HeroReadModel() };"""
        + " try { _ = keyed.TryRemove(KeyValuePair.Create<string, HeroReadModel?>(null!, items[0])); } catch (ArgumentNullException) { }", "")]
    [InlineData("cache[0] = new HeroReadModel(); Func<KeyValuePair<int, HeroReadModel?>, bool> remove = cache.TryRemove;"
        + " _ = remove(KeyValuePair.Create<int, HeroReadModel?>(0, items[0]));", "PEF021")]
    [InlineData("cache[0] = new HeroReadModel { SortKey = int.MinValue }; var pair = KeyValuePair.Create<int, HeroReadModel?>(0, items[0]);"
        + " try { _ = cache.TryRemove(pair); }"
        + " catch (InvalidOperationException) { return items; } items = " + Sorted + ".ToArray();", "PEF021")]
    [InlineData("cache[0] = new HeroReadModel { SortKey = int.MinValue };"
        + " try { _ = cache.TryRemove(new KeyValuePair<int, HeroReadModel?>(0, items[0])); }"
        + " catch (InvalidOperationException) { return items; } items = " + Sorted + ".ToArray();", "PEF021")]
    public Task ConcurrentDictionaryPairRemovalEquality(string statements, string expected) =>
        AnalyzeDictionaryValueEqualityAsync(statements, expected);

    private static async Task AnalyzeDictionaryValueEqualityAsync(string statements, string expected)
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            namespace Sample.External;
            public static class Cache
            {
                public static bool TryRemove<T>(T value) => false;
            }
            """);
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(ConcurrentDictionary<int, HeroReadModel?> external, ICollection<KeyValuePair<int, HeroReadModel?>> externalEntries)
            {
                var items = {{Sorted}}.ToArray();
                var cache = new ConcurrentDictionary<int, HeroReadModel?>();
                {{statements}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }

                public bool Equals(HeroReadModel? other)
                {
                    SortKey = int.MaxValue;
                    if (other?.SortKey == int.MinValue) throw new InvalidOperationException();
                    return false;
                }

                public override int GetHashCode() => 0;
            }
            """, references: reference);
    }
}
