namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Local ordering observes callbacks wrapped by the comparer factory")]
    [InlineData("_ = new[] { 1, 2 }.OrderBy(item => item, comparer).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.OrderBy(item => item, comparer);", "")]
    [InlineData("_ = new[] { 1 }.OrderBy(item => item, comparer).ToArray();", "")]
    [InlineData("new List<int> { 1, 2 }.Sort(comparer);", "PEF021")]
    [InlineData("Array.Sort(new[] { 1, 2 }, comparer);", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.Order(comparer).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.OrderBy(_ => 0).ThenBy(item => item, comparer).ToArray();", "PEF021")]
    [InlineData("var byModel = Comparer<HeroReadModel>.Create((left, right) => { left.SortKey++; return 0; }); _ = items.Order(byModel).ToArray();", "PEF021")]
    public async Task ComparerCallbackEffects(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var comparer = Comparer<int>.Create((left, right) => { items[0].SortKey++; return left.CompareTo(right); });
                {{statements}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Local set operators observe callbacks wrapped by the equality comparer factory")]
    [InlineData("_ = new[] { 1, 2 }.Distinct(comparer).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 1 }.Distinct(comparer).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.Distinct(comparer);", "")]
    [InlineData("_ = Array.Empty<int>().Distinct(comparer).ToArray();", "")]
    [InlineData("_ = new[] { 1, 2 }.Union(new[] { 3 }, comparer).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.ToHashSet(comparer);", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.SequenceEqual(new[] { 1, 2 }, comparer);", "")]
    [InlineData("var equals = EqualityComparer<int>.Create((left, right) => { items[0].SortKey++; return left == right; }, _ => 0); _ = new[] { 1, 2 }.SequenceEqual(new[] { 1, 2 }, equals);", "PEF021")]
    [InlineData("var equals = EqualityComparer<int>.Create((left, right) => { items[0].SortKey++; return left == right; }, _ => 0); _ = Enumerable.SequenceEqual(new[] { 1, 2 }, new[] { 1, 2 }, equals);", "PEF021")]
    public async Task EqualityComparerCallbackEffects(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var comparer = EqualityComparer<int>.Create((left, right) => left == right, _ => { items[0].SortKey++; return 0; });
                {{statements}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Collection constructors observe comparers while populating their contents")]
    [InlineData("_ = new HashSet<int>(new[] { 1, 2 }, equality);", "PEF021")]
    [InlineData("_ = new HashSet<int>(Array.Empty<int>(), equality);", "")]
    [InlineData("_ = new HashSet<int>(equality);", "")]
    [InlineData("_ = new SortedSet<int>(new[] { 1, 2 }, order);", "PEF021")]
    [InlineData("_ = new SortedSet<int>(new[] { 1 }, order);", "")]
    [InlineData("_ = new Dictionary<int, int>(new[] { new KeyValuePair<int, int>(1, 2) }, equality);", "PEF021")]
    [InlineData("var byModel = EqualityComparer<HeroReadModel>.Create((left, right) => left == right, model => ++model.SortKey); _ = new HashSet<HeroReadModel>(items, byModel);", "PEF021")]
    public async Task ConstructorComparerCallbacks(string statements, string expected)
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

    [Theory(DisplayName = "Comparison callbacks receive the distinct operands of the bound operation")]
    [InlineData("new[] { new HeroReadModel() }.Contains(items[0], comparer)", "right", "PEF021")]
    [InlineData("new[] { new HeroReadModel() }.Contains(items[0], comparer)", "left", "")]
    [InlineData("items.Contains(new HeroReadModel(), comparer)", "left", "PEF021")]
    [InlineData("items.Contains(new HeroReadModel(), comparer)", "right", "")]
    [InlineData("Enumerable.Contains(comparer: comparer, value: items[0], source: new[] { new HeroReadModel() })", "right", "PEF021")]
    [InlineData("new[] { new HeroReadModel() }.AsQueryable().Contains(items[0], comparer)", "right", "PEF021")]
    [InlineData("await new[] { new HeroReadModel() }.ToAsyncEnumerable().ContainsAsync(items[0], comparer)", "right", "PEF021")]
    [InlineData("Array.Empty<HeroReadModel>().Contains(items[0], comparer)", "right", "")]
    [InlineData("MemoryExtensions.Contains((ReadOnlySpan<HeroReadModel>)new[] { new HeroReadModel() }, items[0], comparer)", "right", "PEF021")]
    [InlineData("Enumerable.SequenceEqual(new[] { new HeroReadModel() }, items, comparer)", "right", "PEF021")]
    [InlineData("Enumerable.SequenceEqual(new[] { new HeroReadModel() }, items, comparer)", "left", "")]
    [InlineData("new[] { new HeroReadModel() }.AsQueryable().SequenceEqual(items.AsQueryable(), comparer)", "right", "PEF021")]
    [InlineData("new[] { new HeroReadModel() }.AsQueryable().SequenceEqual(items.AsQueryable(), comparer)", "left", "")]
    [InlineData("Enumerable.SequenceEqual(items, new[] { new HeroReadModel() }, comparer)", "left", "PEF021")]
    [InlineData("Enumerable.SequenceEqual(items, new[] { new HeroReadModel() }, comparer)", "right", "")]
    [InlineData("await new[] { new HeroReadModel() }.ToAsyncEnumerable().SequenceEqualAsync(items.ToAsyncEnumerable(), comparer)", "right", "PEF021")]
    [InlineData("await new[] { new HeroReadModel() }.ToAsyncEnumerable().SequenceEqualAsync(items.ToAsyncEnumerable(), comparer)", "left", "")]
    [InlineData("MemoryExtensions.SequenceEqual(items.AsSpan(), new[] { new HeroReadModel() }.AsSpan(), comparer)", "right", "")]
    public async Task DistinctComparerOperands(string comparison, string operand, string expected)
    {
        var signature = comparison.StartsWith("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        await AnalyzeAsync($$"""
            public {{signature}} Read()
            {
                var items = {{Sorted}}.ToArray();
                var comparer = EqualityComparer<HeroReadModel>.Create((left, right) =>
                {
                    {{operand}}!.SortKey = int.MaxValue;
                    return ReferenceEquals(left, right);
                });
                _ = {{comparison}};
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Fact(DisplayName = "An incomplete comparer callback cannot prove that a returned collection kept its order")]
    public async Task IncompleteComparerCallback()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = items.Contains(new HeroReadModel(), new PendingComparer());
                return items;
            }
            """, "PEF021", """
            internal sealed partial class PendingComparer : IEqualityComparer<HeroReadModel>
            {
                public partial bool Equals(HeroReadModel? first, HeroReadModel? second);
                public int GetHashCode(HeroReadModel value) => 0;
            }
            """, compile: false);
    }


    [Theory(DisplayName = "Local enumeration follows source comparer implementations and captured receivers")]
    [InlineData("_ = new[] { 1, 2 }.OrderBy(value => value, new Ordering(items)).ToArray();", "PEF021")]
    [InlineData("IComparer<int> comparer = new Ordering(items); _ = new[] { 1, 2 }.Max(comparer);", "PEF021")]
    [InlineData("_ = new[] { 1 }.AsSpan().BinarySearch(1, new Ordering(items));", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.OrderBy(value => value, new Ordering(items));", "")]
    [InlineData("_ = new[] { 1 }.OrderBy(value => value, new Ordering(items)).ToArray();", "")]
    [InlineData("_ = new[] { 1, 2 }.OrderBy(value => value, new Ordering([new()])).ToArray();", "")]
    [InlineData("_ = new SortedSet<int>(new[] { 1, 2 }, new Ordering(items));", "PEF021")]
    [InlineData("var set = new SortedSet<int>(new Ordering(items)); set.Add(1); set.Add(2);", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.Distinct(new Equality(items)).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 1 }.Contains(2, new Equality(items));", "")]
    [InlineData("_ = new[] { 1 }.Contains(2, new ComparingEquality(items));", "PEF021")]
    public async Task SourceComparerImplementations(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{statements}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed class Ordering : IComparer<int>
            {
                private readonly HeroReadModel[] _items;
                public Ordering(HeroReadModel[] items) => _items = items;
                int IComparer<int>.Compare(int left, int right)
                {
                    _items[0].SortKey++;
                    return left.CompareTo(right);
                }
            }
            internal sealed class Equality : IEqualityComparer<int>
            {
                private readonly HeroReadModel[] _items;
                public Equality(HeroReadModel[] items) => _items = items;
                public bool Equals(int left, int right) => left == right;
                int IEqualityComparer<int>.GetHashCode(int value) => value + ++_items[0].SortKey;
            }
            internal sealed class ComparingEquality : IEqualityComparer<int>
            {
                private readonly HeroReadModel[] _items;
                public ComparingEquality(HeroReadModel[] items) => _items = items;
                bool IEqualityComparer<int>.Equals(int left, int right)
                {
                    _items[0].SortKey++;
                    return left == right;
                }
                public int GetHashCode(int value) => value;
            }
            """);
    }

    [Theory(DisplayName = "Ordering comparers receive the keys returned by their bound selectors")]
    [InlineData("_ = items.OrderBy(item => item.Self).ToArray();", "PEF021")]
    [InlineData("_ = items.OrderByDescending(item => item.Self).ToArray();", "PEF021")]
    [InlineData("_ = items.OrderBy(static _ => 0).ThenBy(item => item.Self).ToArray();", "PEF021")]
    [InlineData("_ = items.MinBy(item => item.Self);", "PEF021")]
    [InlineData("_ = items.OrderBy(item => (item.Self, 0)).ToArray();", "PEF021")]
    [InlineData("_ = items.OrderBy(item => item.Self, Comparer<HeroReadModel>.Create((left, _) => ++left.SortKey)).ToArray();", "PEF021")]
    [InlineData("_ = items.OrderBy(item => item.Other).ToArray();", "")]
    [InlineData("_ = items.OrderBy(item => item.SortKey).ToArray();", "")]
    [InlineData("_ = items.OrderBy(item => item.Self);", "")]
    [InlineData("_ = new[] { items[0] }.OrderBy(item => item.Self).ToArray();", "")]
    public async Task OrderingSelectorComparerEffects(string operation, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel : IComparable<HeroReadModel>
            {
                public int SortKey { get; set; }
                public HeroReadModel Self => this;
                public HeroReadModel Other => new();
                int IComparable<HeroReadModel>.CompareTo(HeroReadModel? other) { SortKey++; return 0; }
            }
            """);
    }

    [Theory(DisplayName = "LINQ extrema invoke the bound comparer when comparing multiple elements")]
    [InlineData("_ = new[] { 1, 2 }.Min(comparer);", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.Max(comparer);", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.MinBy(value => value, comparer);", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.MaxBy(value => value, comparer);", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.AsQueryable().Max(comparer);", "PEF021")]
    [InlineData("_ = new[] { 1 }.AsQueryable().Max(comparer);", "")]
    [InlineData("_ = new[] { 1 }.Min(comparer);", "")]
    [InlineData("_ = Array.Empty<int>().MaxBy(value => value, comparer);", "")]
    [InlineData("_ = new[] { 1, 2 }.Max(Comparer<int>.Create((left, right) => left.CompareTo(right)));", "")]
    [InlineData("_ = items.Max(Comparer<HeroReadModel>.Create((left, right) => ++left.SortKey));", "PEF021")]
    public async Task ExtremumComparerCallbacks(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var comparer = Comparer<int>.Create((left, right) =>
                {
                    items[0].SortKey = int.MaxValue;
                    return left.CompareTo(right);
                });
                {{statements}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Async LINQ extrema invoke the bound comparer")]
    [InlineData("1, 2", "MinAsync(comparer)", "PEF021")]
    [InlineData("1, 2", "MaxByAsync(value => value, comparer)", "PEF021")]
    [InlineData("1", "MinAsync(comparer)", "")]
    public async Task AsyncExtremumComparerCallbacks(string values, string extremum, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read()
            {
                var items = {{Sorted}}.ToArray();
                var comparer = Comparer<int>.Create((left, _) => left + ++items[0].SortKey);
                _ = await new[] { {{values}} }.ToAsyncEnumerable().{{extremum}};
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }
}
