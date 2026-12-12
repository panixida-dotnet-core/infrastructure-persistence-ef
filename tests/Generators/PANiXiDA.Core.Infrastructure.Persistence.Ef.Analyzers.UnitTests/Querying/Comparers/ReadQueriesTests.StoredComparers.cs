namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Collection operations invoke the comparer stored at construction")]
    [InlineData("var set = new HashSet<int>(equality); set.Add(1);", "PEF021")]
    [InlineData("var set = new HashSet<int>(equality); var alias = set; alias.Add(1);", "PEF021")]
    [InlineData("var set = new HashSet<int>(equality); _ = set.Count;", "")]
    [InlineData("var set = new HashSet<int>(equality); var other = new HashSet<int>(); other.Add(1);", "")]
    [InlineData("var comparer = EqualityComparer<int>.Create((left, right) => { items[0].SortKey++; return left == right; }, _ => 0); var set = new HashSet<int>(comparer); set.Add(1);", "")]
    [InlineData("var map = new Dictionary<int, int>(equality); map.Add(1, 2);", "PEF021")]
    [InlineData("var set = new SortedSet<int>(order); set.Add(1);", "")]
    [InlineData("var set = new SortedSet<int>(order); set.Add(1); set.Add(2);", "PEF021")]
    public async Task StoredComparerCallbacks(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var equality = EqualityComparer<int>.Create((left, right) => left == right, _ => ++items[0].SortKey);
                var order = Comparer<int>.Create((_, _) => ++items[0].SortKey);
                {{statements}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Set relations invoke comparison on their stored comparer")]
    [InlineData("_ = set.Overlaps(new[] { 1 });", "PEF021")]
    [InlineData("_ = set.SetEquals(new[] { 1 });", "PEF021")]
    [InlineData("_ = set.IsSubsetOf(new[] { 1 });", "PEF021")]
    [InlineData("_ = set.IsProperSubsetOf(new[] { 1, 2 });", "PEF021")]
    [InlineData("_ = set.IsSupersetOf(new[] { 1 });", "PEF021")]
    [InlineData("_ = set.IsProperSupersetOf(new[] { 1 });", "PEF021", "1, 2")]
    [InlineData("ISet<int> view = set; _ = view.Overlaps(new[] { 1 });", "PEF021")]
    [InlineData("IReadOnlySet<int> view = set; _ = view.Overlaps(new[] { 1 });", "PEF021")]
    [InlineData("_ = set.Overlaps(Array.Empty<int>());", "")]
    [InlineData("_ = set.Overlaps(new[] { 1 });", "", "")]
    [InlineData("_ = set.Overlaps(new[] { 1 });", "", "1", "_ = items[0].SortKey;")]
    [InlineData("var ordered = new SortedSet<int>(new[] { 1 }, Comparer<int>.Create((left, right) => { items[0].SortKey++; return left.CompareTo(right); })); _ = ordered.Overlaps(new[] { 1 });", "PEF021")]
    public async Task SetRelationComparerCallbacks(string statement, string expected, string members = "1", string effect = "items[0].SortKey = int.MaxValue;")
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var comparer = EqualityComparer<int>.Create((left, right) => { {{effect}} return left == right; }, value => value);
                var set = new HashSet<int>(new int[] { {{members}} }, comparer);
                {{statement}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Enumerable.Contains uses the stored comparer of a collection fast path")]
    [InlineData("_ = Enumerable.Contains(set, 1);", "", "PEF021")]
    [InlineData("IEnumerable<int> source = set; _ = source.Contains(1);", "", "PEF021")]
    [InlineData("_ = Enumerable.Contains(value: 1, source: set);", "", "PEF021")]
    [InlineData("Func<IEnumerable<int>, int, bool> contains = Enumerable.Contains; _ = contains(set, 1);", "", "PEF021")]
    [InlineData("_ = Enumerable.Contains(choice ? set : new[] { 1 }.AsEnumerable(), 1);", "", "PEF021")]
    [InlineData("_ = Enumerable.Contains(set, 1, comparer: null);", "", "")]
    [InlineData("_ = Enumerable.Contains(set, 1, EqualityComparer<int>.Default);", "", "")]
    [InlineData("_ = Enumerable.Contains(new[] { 1 }, 1);", "", "")]
    [InlineData("_ = Enumerable.Contains(external, 1);", "", "")]
    [InlineData("try { _ = Enumerable.Contains(set, 1); } catch { }", "throw new Exception();", "PEF021")]
    public async Task EnumerableContainsStoredComparer(string statement, string afterWrite, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice, ISet<int> external)
            {
                var items = {{Sorted}}.ToArray();
                var comparer = EqualityComparer<int>.Create((left, right) =>
                {
                    if (choice) { items[0].SortKey = int.MaxValue; {{afterWrite}} }
                    return left == right;
                }, value => value);
                var set = new HashSet<int>(new[] { 1 }, comparer);
                {{statement}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Enumerable.Contains observes comparison on a set built by a collection expression")]
    [InlineData("items[0]", "PEF021")]
    [InlineData("new HeroReadModel()", "")]
    public async Task CollectionExpressionContains(string element, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                HashSet<HeroReadModel> set = [{{element}}];
                _ = Enumerable.Contains(set, new HeroReadModel());
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public bool Equals(HeroReadModel? other) { SortKey++; return false; }
                public override int GetHashCode() => 0;
            }
            """);
    }

    [Theory(DisplayName = "Set and dictionary operations follow their implicit default comparer")]
    [InlineData("var set = new HashSet<HeroReadModel>(); set.Add(items[0]);", "SortKey = int.MaxValue;", "", "", "PEF021")]
    [InlineData("var set = new HashSet<HeroReadModel>(comparer: null); set.Add(items[0]);", "SortKey++;", "", "", "PEF021")]
    [InlineData("ISet<HeroReadModel> set = new HashSet<HeroReadModel>(EqualityComparer<HeroReadModel>.Default); set.Add(items[0]);", "SortKey++;", "", "", "PEF021")]
    [InlineData("var set = new HashSet<HeroReadModel>(); set.Add(new HeroReadModel()); _ = set.Contains(items[0]);", "SortKey++;", "", "", "PEF021")]
    [InlineData("var set = new HashSet<HeroReadModel>(new[] { new HeroReadModel() }); _ = Enumerable.Contains(set, items[0]);", "SortKey++;", "", "", "PEF021")]
    [InlineData("var set = new HashSet<HeroReadModel>(new[] { items[0] }, ReferenceEqualityComparer.Instance); _ = Enumerable.Contains(set, new HeroReadModel());", "", "SortKey++;", "", "")]
    [InlineData("var set = new HashSet<HeroReadModel>(new[] { items[0] }, ReferenceEqualityComparer.Instance); _ = Enumerable.Contains(set, new HeroReadModel(), null);", "", "SortKey++;", "", "PEF021")]
    [InlineData("var set = new HashSet<HeroReadModel>(); set.Add(items[0]); _ = set.Contains(new HeroReadModel());", "", "SortKey++;", "", "PEF021")]
    [InlineData("var set = new HashSet<HeroReadModel>(); set.Add(items[0]); _ = set.Count;", "", "SortKey++;", "", "")]
    [InlineData("var set = new HashSet<HeroReadModel>(ReferenceEqualityComparer.Instance); set.Add(items[0]);", "SortKey++;", "", "", "")]
    [InlineData("var set = new HashSet<HeroReadModel>(); set.Add(new HeroReadModel());", "SortKey++;", "", "", "")]
    [InlineData("var map = new Dictionary<HeroReadModel, int>(); map.Add(items[0], 0);", "SortKey++;", "", "", "PEF021")]
    [InlineData("var map = new ConcurrentDictionary<HeroReadModel, int>(); _ = map.TryAdd(items[0], 0);", "SortKey++;", "", "", "PEF021")]
    [InlineData("var map = new ConcurrentDictionary<HeroReadModel, int>(); map[items[0]] = 0; _ = map.ContainsKey(new HeroReadModel());", "", "SortKey++;", "", "PEF021")]
    [InlineData("var map = new Dictionary<int, HeroReadModel>(); map.Add(0, items[0]);", "SortKey++;", "", "", "")]
    [InlineData("var set = new SortedSet<HeroReadModel>(); set.Add(items[0]);", "", "", "SortKey++;", "")]
    [InlineData("var set = new SortedSet<HeroReadModel>(); set.Add(new HeroReadModel()); set.Add(items[0]);", "", "", "SortKey++;", "PEF021")]
    [InlineData("var map = new SortedDictionary<HeroReadModel, int>(); map.Add(new HeroReadModel(), 0); _ = map.ContainsKey(items[0]);", "", "", "SortKey++;", "PEF021")]
    [InlineData("var set = new SortedSet<HeroReadModel>(); set.Add(new HeroReadModel()); set.Clear(); set.Add(items[0]);", "", "", "SortKey++;", "")]
    public async Task DefaultStoredComparerCallbacks(string operation, string hash, string equals, string compare, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : IComparable<HeroReadModel>
            {
                public int SortKey { get; set; }
                public override int GetHashCode() { {{hash}} return 0; }
                public bool Equals(HeroReadModel? other) { {{equals}} return ReferenceEquals(this, other); }
                int IComparable<HeroReadModel>.CompareTo(HeroReadModel? other) { {{compare}} return 0; }
            }
            """);
    }

    [Theory(DisplayName = "Default tuple comparers follow source callbacks on the actual components")]
    [InlineData("var set = new HashSet<(HeroReadModel, int)>(); set.Add((items[0], 0));", "SortKey = int.MaxValue;", "", "", "PEF021")]
    [InlineData("var key = (items[0], 0); var set = new HashSet<(HeroReadModel, int)>(); set.Add(key);", "SortKey++;", "", "", "PEF021")]
    [InlineData("var key = (items[0], 0); key.Item1 = new(); new HashSet<(HeroReadModel, int)>().Add(key);", "SortKey++;", "", "", "")]
    [InlineData("new HashSet<(int, (HeroReadModel, int))>().Add((0, (items[0], 0)));", "SortKey++;", "", "", "PEF021")]
    [InlineData("new Dictionary<(HeroReadModel, int), int>().Add((items[0], 0), 0);", "SortKey++;", "", "", "PEF021")]
    [InlineData("var keys = new (HeroReadModel, int)[,] { { (items[0], 0) } }; _ = EqualityComparer<(HeroReadModel, int)>.Default.GetHashCode(keys[0, 0]);", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = items.ToDictionary(item => (item, 0));", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = new HashSet<(HeroReadModel, int)>(new[] { (items[0], 0) });", "SortKey++;", "", "", "PEF021")]
    [InlineData("var set = new HashSet<(HeroReadModel, int)>(); set.Add((items[0], 0)); _ = set.Contains((new HeroReadModel(), 0));", "", "SortKey++;", "", "PEF021")]
    [InlineData("var map = new Dictionary<(HeroReadModel, int), int>(new[] { KeyValuePair.Create((items[0], 0), 1) }); map.Add((new HeroReadModel(), 0), 2);", "", "SortKey++;", "", "PEF021")]
    [InlineData("var entry = new KeyValuePair<(HeroReadModel, int), int>((items[0], 0), 1); KeyValuePair<(HeroReadModel, int), int>[] entries = [.. new[] { entry, entry }]; var map = new Dictionary<(HeroReadModel, int), int>(entries.Take(1)); map.Add((new HeroReadModel(), 0), 2);", "", "SortKey++;", "", "PEF021")]
    [InlineData("var map = new Dictionary<(HeroReadModel, int), int>(new[] { KeyValuePair.Create((new HeroReadModel(), 0), 1) }); map.Add((new HeroReadModel(), 0), 2);", "", "SortKey++;", "", "")]
    [InlineData("var map = new SortedDictionary<(HeroReadModel, int), int>(new Dictionary<(HeroReadModel, int), int> { [(items[0], 0)] = 1 }); map.Add((new HeroReadModel(), 0), 2);", "", "", "other!.SortKey++;", "PEF021")]
    [InlineData("var map = new Dictionary<(HeroReadModel?, int), int>(); map.Add(default, 0); map.Add((new HeroReadModel(), 0), 1);", "", "SortKey++;", "", "")]
    [InlineData("var set = new HashSet<(HeroReadModel, int)>(); set.Add((items[0], 0));", "", "SortKey++;", "", "")]
    [InlineData("var set = new SortedSet<(HeroReadModel, int)>(); set.Add((new HeroReadModel(), 0)); set.Add((items[0], 0));", "", "", "SortKey++;", "PEF021")]
    [InlineData("new HashSet<(HeroReadModel, int)>().Add((new HeroReadModel(), 0));", "SortKey++;", "", "", "")]
    [InlineData("var comparer = EqualityComparer<(HeroReadModel, int)>.Create((_, _) => false, _ => 0); new HashSet<(HeroReadModel, int)>(comparer).Add((items[0], 0));", "SortKey++;", "", "", "")]
    [InlineData("_ = new HashSet<HeroReadModel[]>().Add(items);", "SortKey++;", "", "", "")]
    [InlineData("var comparer = EqualityComparer<HeroReadModel[]>.Create((_, _) => false, value => ++value[0].SortKey); _ = new HashSet<HeroReadModel[]>(comparer).Add(items);",
        "", "", "", "PEF021")]
    public async Task DefaultTupleComparerCallbacks(string operation, string hash, string equals, string compare, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : IComparable<HeroReadModel>
            {
                public int SortKey { get; set; }
                public override int GetHashCode() { {{hash}} return 0; }
                public bool Equals(HeroReadModel? other) { {{equals}} return ReferenceEquals(this, other); }
                int IComparable<HeroReadModel>.CompareTo(HeroReadModel? other) { {{compare}} return 0; }
            }
            """);
    }

    [Theory(DisplayName = "Dictionary indexers use the comparer stored by the actual dictionary")]
    [InlineData("_ = map[1];", "items[0].SortKey++;", "PEF021")]
    [InlineData("_ = map[key: 1];", "items[0].SortKey++;", "PEF021")]
    [InlineData("IReadOnlyDictionary<int, int> alias = map; _ = alias[1];", "items[0].SortKey++;", "PEF021")]
    [InlineData("IDictionary<int, int> alias = map; _ = alias[1];", "items[0].SortKey++;", "PEF021")]
    [InlineData("var alias = map; _ = alias[1];", "items[0].SortKey++;", "PEF021")]
    [InlineData("map[1] = 2;", "items[0].SortKey++;", "PEF021")]
    [InlineData("var added = new Dictionary<int, int>(comparer); added[1] = 0; _ = added[1];", "items[0].SortKey++;", "PEF021")]
    [InlineData("try { _ = map[1]; } catch (InvalidOperationException) { }",
        "if (a == b) { items[0].SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    [InlineData("var other = new Dictionary<int, int> { [1] = 0 }; _ = other[1];", "items[0].SortKey++;", "")]
    [InlineData("_ = map[1];", "_ = items[0].SortKey;", "")]
    [InlineData("map.Clear(); try { _ = map[1]; } catch (KeyNotFoundException) { }", "items[0].SortKey++;", "")]
    public async Task DictionaryIndexerComparerEffects(string operation, string comparison, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var comparer = EqualityComparer<int>.Create((a, b) => { {{comparison}} return a == b; }, value => value);
                var map = new Dictionary<int, int>(new[] { new KeyValuePair<int, int>(1, 0) }, comparer);
                {{operation}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Dictionary value searches use the stored values and the searched value")]
    [InlineData("var map = new Dictionary<int, HeroReadModel> { [0] = items[0] }; _ = map.ContainsValue(items[1]);", "SortKey = int.MaxValue;", "PEF021")]
    [InlineData("var map = new SortedDictionary<int, HeroReadModel> { [0] = items[0] }; _ = map.ContainsValue(new HeroReadModel());", "SortKey++;", "PEF021")]
    [InlineData("var map = new Dictionary<int, HeroReadModel> { { 0, items[0] } }; var alias = map; _ = alias.ContainsValue(new());", "SortKey++;", "PEF021")]
    [InlineData("var map = new Dictionary<int, HeroReadModel>(); map.TryAdd(0, items[0]); _ = map.ContainsValue(new());", "SortKey++;", "PEF021")]
    [InlineData("var map = new Dictionary<int, HeroReadModel> { [0] = new() }; _ = map.ContainsValue(items[0]);", "other!.SortKey++;", "PEF021")]
    [InlineData("var map = new Dictionary<int, HeroReadModel> { [0] = new() }; _ = map.ContainsValue(items[0]);", "SortKey++;", "")]
    [InlineData("var map = new Dictionary<int, HeroReadModel>(); _ = map.ContainsValue(items[0]);", "other!.SortKey++;", "")]
    [InlineData("var map = new Dictionary<int, HeroReadModel?> { [0] = items[0] }; _ = map.ContainsValue(null);", "SortKey++;", "")]
    [InlineData("var map = new Dictionary<int, HeroReadModel> { [0] = items[0] }; map.Clear(); map.Add(1, new()); _ = map.ContainsValue(new());", "SortKey++;", "")]
    [InlineData("var map = new Dictionary<int, HeroReadModel> { [0] = items[0] }; _ = map.ContainsKey(0);", "SortKey++;", "")]
    [InlineData("var map = new Dictionary<int, HeroReadModel> { [0] = items[0] }; var copy = new Dictionary<int, HeroReadModel>(map); _ = copy.ContainsValue(new());", "SortKey++;", "PEF021")]
    [InlineData("var map = new Dictionary<int, HeroReadModel> { [0] = items[0] }; try { _ = map.ContainsValue(new()); } catch (InvalidOperationException) { }",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    public async Task DictionaryValueComparerEffects(string operation, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public bool Equals(HeroReadModel? other) { {{effect}} return ReferenceEquals(this, other); }
                public override int GetHashCode() => 0;
            }
            """);
    }
}
