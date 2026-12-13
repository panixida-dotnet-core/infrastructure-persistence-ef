namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Dictionary values retain references returned during materialization")]
    [InlineData("var copy = items.ToDictionary(item => item.SortKey); copy[1].SortKey++;", "PEF021")]
    [InlineData("IReadOnlyDictionary<int, HeroReadModel> copy = items.ToDictionary(item => item.SortKey); copy[1].SortKey++;", "PEF021")]
    [InlineData("var copy = items.ToDictionary(item => item.SortKey); if (copy.TryGetValue(value: out var item, key: 1)) item.SortKey++;", "PEF021")]
    [InlineData("var copy = items.ToDictionary(item => item.SortKey); copy.Values.First().SortKey++;", "PEF021")]
    [InlineData("var copy = items.ToDictionary(item => item.SortKey); copy.First().Value.SortKey++;", "PEF021")]
    [InlineData("var copy = items.ToDictionary(elementSelector: item => item, keySelector: item => item.SortKey); copy[1].SortKey++;", "PEF021")]
    [InlineData("var copy = items.ToDictionary(item => item.SortKey, item => choice ? item : new HeroReadModel()); copy[1].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 1 }.ToDictionary(key => key, key => items[0]); copy[1].SortKey++;", "PEF021")]
    [InlineData("var copy = items.ToDictionary(item => item.SortKey, item => new HeroReadModel()); copy[1].SortKey++;", "")]
    [InlineData("var copy = items.ToDictionary(item => item.SortKey); copy[1] = new();", "")]
    public async Task DictionaryValueOrigins(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Fact(DisplayName = "A dictionary lookup preserves mapping evidence from the materialized values")]
    public async Task DictionaryLookupMapping()
    {
        await AnalyzeAsync($"public HeroReadModel Read() => {Project}.AsEnumerable().ToDictionary(item => item.GetHashCode())[0];", "");
    }

    [Theory(DisplayName = "Dictionary additions and copies retain the references of inserted values")]
    [InlineData("var copy = new Dictionary<int, HeroReadModel>(); copy.Add(0, items[0]); copy[0].SortKey++;", "PEF021")]
    [InlineData("IDictionary<int, HeroReadModel> copy = new Dictionary<int, HeroReadModel>(); copy.Add(value: items[0], key: 0); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new SortedDictionary<int, HeroReadModel>(); copy.Add(0, items[0]); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new Dictionary<int, HeroReadModel>(); Action<int, HeroReadModel> add = copy.Add; add(0, items[0]); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new Dictionary<int, HeroReadModel> { { 0, items[0] } }; copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new Dictionary<int, HeroReadModel>(); _ = copy.TryAdd(0, items[0]); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new Dictionary<int, HeroReadModel>(items.ToDictionary(item => item.SortKey)); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new Dictionary<int, HeroReadModel>(); copy.Add(0, items[0]); copy[0] = new();", "")]
    [InlineData("var copy = new Dictionary<int, HeroReadModel>(); copy.Add(0, new()); copy[0].SortKey++;", "")]
    public async Task DictionaryAdditionOrigins(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Fact(DisplayName = "A dictionary copy retains mapping evidence for its values")]
    public async Task DictionaryCopyMapping()
    {
        await AnalyzeAsync($"public HeroReadModel Read() => new Dictionary<int, HeroReadModel>({Project}.AsEnumerable().ToDictionary(item => item.GetHashCode()))[0];", "");
    }

    [Theory(DisplayName = "Asynchronous dictionary lookups keep the value selector's mapping evidence")]
    [InlineData("var values = await " + Project + ".AsAsyncEnumerable().ToDictionaryAsync(item => item.GetHashCode()); return values[0];", "")]
    [InlineData("var values = await " + Project + ".ToDictionaryAsync(item => item.GetHashCode()); return values[0];", "")]
    [InlineData("var values = await " + Project + ".AsAsyncEnumerable().ToDictionaryAsync(item => item.GetHashCode(), item => item).ConfigureAwait(false); return values[0];", "")]
    [InlineData("var values = await " + Project + ".ToDictionaryAsync(item => item.GetHashCode(), item => item); return values[0];", "")]
    [InlineData("var values = await " + Project + ".AsAsyncEnumerable().ToDictionaryAsync((item, token) => ValueTask.FromResult(0), (item, token) => ValueTask.FromResult(item)); return values[0];", "")]
    [InlineData("var pending = " + Project + ".AsAsyncEnumerable().ToDictionaryAsync(item => item.GetHashCode()); var values = await pending; return values[0];", "")]
    [InlineData("var values = await " + Project + ".AsAsyncEnumerable().ToDictionaryAsync(item => item.GetHashCode(), item => new HeroReadModel()); return values[0];", "PEF022")]
    [InlineData("var values = await new[] { new HeroReadModel() }.ToAsyncEnumerable().ToDictionaryAsync(item => item.GetHashCode()); return values[0];", "PEF022")]
    public async Task AsyncDictionaryLookupMapping(string statements, string expected)
    {
        await AnalyzeAsync($"public async Task<HeroReadModel> Read() {{ {statements} }}", expected);
    }

    [Theory(DisplayName = "Completed dictionary materialization can share the source collection's reference values")]
    [InlineData("var copy = await items.ToAsyncEnumerable().ToDictionaryAsync(item => item.SortKey); copy[1].SortKey++;", "PEF021")]
    [InlineData("var copy = await items.ToAsyncEnumerable().ToDictionaryAsync(item => item.SortKey, item => item); copy[1].SortKey++;", "PEF021")]
    [InlineData("var copy = await items.ToAsyncEnumerable().ToDictionaryAsync(item => item.SortKey, item => new HeroReadModel()); copy[1].SortKey++;", "")]
    public async Task AsyncDictionaryValueOrigins(string statements, string expected)
    {
        await AnalyzeAsync($"public async Task<HeroReadModel[]> Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Retrieving and removing dictionary values preserve the origins of shared references")]
    [InlineData("var values = items.ToDictionary(item => item.SortKey); if (values.Remove(1, out var removed)) removed.SortKey++;", "PEF021")]
    [InlineData("var values = items.ToDictionary(item => item.SortKey); if (values.Remove(value: out var removed, key: 1)) removed.SortKey++;", "PEF021")]
    [InlineData("IDictionary<int, HeroReadModel> values = items.ToDictionary(item => item.SortKey); if (values.Remove(1, out var removed)) removed.SortKey++;", "PEF021")]
    [InlineData("IReadOnlyDictionary<int, HeroReadModel> values = items.ToDictionary(item => item.SortKey); if (values.GetValueOrDefault(1) is { } value) value.SortKey++;", "PEF021")]
    [InlineData("var values = items.ToDictionary(item => item.SortKey); var value = values.GetValueOrDefault(1); if (value is not null) value.SortKey++;", "PEF021")]
    [InlineData("var values = new Dictionary<int, HeroReadModel>(); values.GetValueOrDefault(1, items[0]).SortKey++;", "PEF021")]
    [InlineData("var values = items.ToDictionary(item => item.SortKey); values.Remove(1, out _);", "")]
    [InlineData("var values = items.ToDictionary(item => item.SortKey, item => new HeroReadModel()); if (values.Remove(1, out var removed)) removed.SortKey++;", "")]
    public async Task DictionaryReturnedValuesOrigins(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Dictionary removal and default-value lookups preserve the correct projection evidence")]
    [InlineData("if (values.Remove(0, out var removed)) return removed; return " + Project + ".FirstOrDefault();", "")]
    [InlineData("IDictionary<int, HeroReadModel> collection = values; return collection.Remove(0, out var removed) ? removed : " + Project + ".FirstOrDefault();", "")]
    [InlineData("return values.GetValueOrDefault(0);", "")]
    [InlineData("return values.GetValueOrDefault(0, " + Project + ".First());", "")]
    [InlineData("return values.GetValueOrDefault(0) switch { HeroReadModel matched => matched, _ => " + Project + ".FirstOrDefault() };", "")]
    [InlineData("if (values.GetValueOrDefault(0) is HeroReadModel matched) return matched; return " + Project + ".FirstOrDefault();", "")]
    [InlineData("return values.GetValueOrDefault(0, new HeroReadModel());", "PEF022")]
    [InlineData("values[0] = new HeroReadModel(); return values.Remove(0, out var removed) ? removed : " + Project + ".FirstOrDefault();", "PEF022")]
    [InlineData("return values.GetValueOrDefault(0);", "PEF022", true)]
    [InlineData("return values.GetValueOrDefault(0, " + Project + ".First());", "", true)]
    public async Task DictionaryReturnedValuesMapping(string statements, string expected, bool valueModel = false)
    {
        await AnalyzeAsync($"public HeroReadModel? Read() {{ var values = {Project}.ToDictionary(item => 0); {statements} }}", expected,
            modelAsStruct: valueModel);
    }

    [Theory(DisplayName = "Keyed collections keep references to keys separate from their values")]
    [InlineData("var map = items.ToDictionary(item => item, _ => 0); map.Keys.First().SortKey++;", "PEF021")]
    [InlineData("var map = items.ToDictionary(item => item, _ => 0); map.First().Key.SortKey++;", "PEF021")]
    [InlineData("var map = items.ToDictionary(item => item, _ => 0); foreach (var pair in map) pair.Key.SortKey++;", "PEF021")]
    [InlineData("var map = items.ToDictionary(item => item, _ => 0); var keys = map.Keys.ToArray(); keys[0].SortKey++;", "PEF021")]
    [InlineData("var map = new Dictionary<HeroReadModel, int>(items.ToDictionary(item => item, _ => 0)); map.Keys.First().SortKey++;", "PEF021")]
    [InlineData("var map = new Dictionary<HeroReadModel, int>(); var keys = map.Keys; map.Add(items[0], 0); keys.First().SortKey++;", "PEF021")]
    [InlineData("var map = new Dictionary<HeroReadModel, int>(); map[items[0]] = 0; map.Keys.First().SortKey++;", "PEF021")]
    [InlineData("var map = items.ToDictionary(item => item, _ => new HeroReadModel()); map.Values.First().SortKey++;", "")]
    [InlineData("var map = items.ToDictionary(item => new HeroReadModel(), item => item); map.Keys.First().SortKey++;", "")]
    [InlineData("var map = items.ToDictionary(item => item, _ => 0); var keys = map.Keys; map = new(); keys.First().SortKey++;", "PEF021")]
    [InlineData("var lookup = items.ToLookup(item => item, _ => 0); lookup.First().Key.SortKey++;", "PEF021")]
    [InlineData("var map = await items.ToAsyncEnumerable().ToDictionaryAsync(item => item, _ => 0); map.Keys.First().SortKey++;", "PEF021")]
    public async Task KeyedCollectionKeysOrigins(string statements, string expected)
    {
        var signature = statements.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        await AnalyzeAsync($"public {signature} Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Dictionary and lookup key retrieval use the key selector's mapping evidence")]
    [InlineData(Project + ".ToDictionary(item => item, _ => 0).Keys.First()", "")]
    [InlineData(Project + ".ToDictionary(item => item, _ => 0).First().Key", "")]
    [InlineData(Project + ".ToLookup(item => item, _ => 0).First().Key", "")]
    [InlineData("(choice ? " + Project + ".ToDictionary(item => item, _ => 0) : " + Project + ".ToDictionary(item => item, _ => 1)).Keys.First()", "")]
    [InlineData(Project + ".ToDictionary(item => new HeroReadModel(), item => item).Keys.First()", "PEF022")]
    public async Task KeyedCollectionKeysMapping(string expression, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel Read(bool choice) => {expression};", expected);
    }

    [Theory(DisplayName = "Dictionary construction reads collection capacity before enumerating its entries")]
    [InlineData("_model.SortKey = int.MaxValue;", "", "", "PEF021")]
    [InlineData("", "_model.SortKey++;", "", "PEF021")]
    [InlineData("", "", "_model.SortKey++;", "")]
    [InlineData("if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }", "", "", "PEF021", true)]
    [InlineData("_model.SortKey = int.MaxValue;", "", "", "PEF021", false, true)]
    [InlineData("", "_model.SortKey++;", "", "PEF021", false, true)]
    [InlineData("", "", "_model.SortKey++;", "", false, true)]
    public async Task DictionaryConstructorCollectionEffects(string count, string enumerate, string copy, string expected, bool handlesFailure = false,
        bool useLinq = false)
    {
        var creation = useLinq ? "_ = new TouchCollection(items[0]).ToDictionary();" : "_ = new Dictionary<int, int>(new TouchCollection(items[0]));";
        var operation = handlesFailure ? $"try {{ {creation} }} catch (InvalidOperationException) {{ }}" : creation;
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed class TouchCollection : ICollection<KeyValuePair<int, int>>
            {
                private readonly HeroReadModel _model;
                public TouchCollection(HeroReadModel model) => _model = model;
                public int Count { get { {{count}} return 1; } }
                public bool IsReadOnly => true;
                public void Add(KeyValuePair<int, int> item) { }
                public void Clear() { }
                public bool Contains(KeyValuePair<int, int> item) => false;
                public void CopyTo(KeyValuePair<int, int>[] array, int index) { {{copy}} }
                public bool Remove(KeyValuePair<int, int> item) => false;
                public IEnumerator<KeyValuePair<int, int>> GetEnumerator() { {{enumerate}} yield return new(0, 0); }
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Dictionary copy constructors use the element type of the actual source contract")]
    [InlineData("IDictionary<int, string>")]
    [InlineData("IEnumerable<KeyValuePair<int, string>>")]
    public async Task DictionaryCopyConstructorContract(string sourceType)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{sourceType}} source = new Dictionary<int, string> { [1] = "one" };
                _ = new Dictionary<int, string>(source);
                return items;
            }
            """, "");
    }
}
