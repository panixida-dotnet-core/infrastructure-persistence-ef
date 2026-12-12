namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Read-only collection searches follow the backing collection's equality callbacks")]
    [InlineData("_ = Array.AsReadOnly(items).Contains(items[1]);", "PEF021")]
    [InlineData("_ = Array.AsReadOnly(items).IndexOf(items[1]);", "PEF021")]
    [InlineData("_ = items.ToList().AsReadOnly().IndexOf(items[1]);", "PEF021")]
    [InlineData("_ = new ReadOnlyCollection<HeroReadModel>(new List<HeroReadModel>(items)).IndexOf(items[1]);", "PEF021")]
    [InlineData("_ = Enumerable.Contains(new List<HeroReadModel>(items), items[1]);", "PEF021")]
    [InlineData("_ = new ReadOnlyCollection<HeroReadModel>(items).Contains(items[1]);", "PEF021")]
    [InlineData("Func<HeroReadModel, int> search = Array.AsReadOnly(items).IndexOf; _ = search(items[1]);", "PEF021")]
    [InlineData("_ = Array.AsReadOnly(Array.Empty<HeroReadModel>()).IndexOf(items[1]);", "")]
    [InlineData("_ = Array.AsReadOnly(items).Contains(null!);", "")]
    [InlineData("_ = new ReadOnlyCollection<HeroReadModel>(external).Contains(new HeroReadModel());", "")]
    [InlineData("_ = new ReadOnlyCollection<HeroReadModel>(new SearchList(items[0])).Contains(new HeroReadModel());", "PEF021")]
    [InlineData("_ = new ReadOnlyCollection<HeroReadModel>(new SearchList(items[0])).IndexOf(new HeroReadModel());", "PEF021")]
    [InlineData("try { _ = Array.AsReadOnly(items).IndexOf(new HeroReadModel { SortKey = int.MinValue }); }"
        + " catch (InvalidOperationException) { return items; } items = " + Sorted + ".ToArray();", "PEF021")]
    public async Task ReadOnlyCollectionSearchEquality(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(IList<HeroReadModel> external)
            {
                var items = {{Sorted}}.ToArray();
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

            internal sealed class SearchList(HeroReadModel row) : List<HeroReadModel>, IList<HeroReadModel>
            {
                bool ICollection<HeroReadModel>.Contains(HeroReadModel item) { row.SortKey = int.MaxValue; return false; }
                int IList<HeroReadModel>.IndexOf(HeroReadModel item) { row.SortKey = int.MaxValue; return -1; }
            }
            """);
    }

    [Theory(DisplayName = "Binary searches invoke the bound comparer for nonempty ranges")]
    [InlineData("new List<int> { 1, 2 }.BinarySearch(1, comparer)", "PEF021")]
    [InlineData("new List<int> { 1 }.BinarySearch(1, comparer)", "PEF021")]
    [InlineData("new List<int>().BinarySearch(1, comparer)", "")]
    [InlineData("new List<int> { 1 }.BinarySearch(0, 0, 1, comparer)", "")]
    [InlineData("Array.BinarySearch(new[] { 1 }, 1, comparer)", "PEF021")]
    [InlineData("Array.BinarySearch(new[] { 1 }, 0, 0, 1, comparer)", "")]
    [InlineData("Array.BinarySearch(Array.Empty<int>(), 1, comparer)", "")]
    [InlineData("new[] { 1 }.AsSpan().BinarySearch(1, comparer)", "PEF021")]
    [InlineData("Array.Empty<int>().AsSpan().BinarySearch(1, comparer)", "")]
    public async Task BinarySearchComparerEffects(string search, string expected)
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
                _ = {{search}};
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Span binary search binds the supplied comparable and the midpoint element")]
    [InlineData("_ = new[] { 1 }.AsSpan().BinarySearch(new Touch(items[0]));", "model.SortKey++;", "PEF021")]
    [InlineData("IComparable<int> comparable = new Touch(items[0]); _ = MemoryExtensions.BinarySearch<int>(comparable: comparable, span: (ReadOnlySpan<int>)new[] { 1 });", "model.SortKey++;", "PEF021")]
    [InlineData("_ = MemoryExtensions.BinarySearch<int, ValueTouch>(new[] { 1 }.AsSpan(), new ValueTouch(items[0]));", "model.SortKey++;", "PEF021")]
    [InlineData("var search = new[] { 1 }.AsSpan(); _ = search.BinarySearch(new Touch(new HeroReadModel()));", "model.SortKey++;", "")]
    [InlineData("var search = Array.Empty<int>().AsSpan(); _ = search.BinarySearch(new Touch(items[0]));", "model.SortKey++;", "")]
    [InlineData("_ = input.BinarySearch(new Touch(items[0]));", "model.SortKey++;", "PEF021")]
    [InlineData("_ = input.BinarySearch(new Touch(new HeroReadModel()));", "model.SortKey++;", "")]
    [InlineData("_ = items.AsSpan().BinarySearch(new ElementTouch());", "", "PEF021")]
    [InlineData("_ = new[] { new HeroReadModel() }.AsSpan().BinarySearch(new ElementTouch());", "", "")]
    [InlineData("try { _ = new[] { 1 }.AsSpan().BinarySearch(new Touch(items[0])); } catch (InvalidOperationException) { }",
        "if (value != 0) { model.SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    public async Task SpanBinarySearchComparableEffects(string search, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(ReadOnlySpan<int> input)
            {
                var items = {{Sorted}}.ToArray();
                {{search}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed class Touch(HeroReadModel model) : IComparable<int>
            {
                int IComparable<int>.CompareTo(int value) { {{effect}} return 0; }
            }
            internal readonly ref struct ValueTouch(HeroReadModel model) : IComparable<int>
            {
                public int CompareTo(int value) { {{effect}} return 0; }
            }
            internal sealed class ElementTouch : IComparable<HeroReadModel>
            {
                public int CompareTo(HeroReadModel? item) { item!.SortKey++; return 0; }
            }
            """);
    }

    [Theory(DisplayName = "Binary searches preserve the searched value and element operand ordering")]
    [InlineData("new List<HeroReadModel> { new() }.BinarySearch(items[0], comparer)", "right", "PEF021")]
    [InlineData("Array.BinarySearch(new[] { new HeroReadModel() }, items[0], comparer)", "right", "PEF021")]
    [InlineData("new List<HeroReadModel> { new() }.BinarySearch(items[0], comparer)", "left", "")]
    [InlineData("new[] { new HeroReadModel() }.AsSpan().BinarySearch(items[0], comparer)", "left", "PEF021")]
    [InlineData("new[] { new HeroReadModel() }.AsSpan().BinarySearch(items[0], comparer)", "right", "")]
    public async Task BinarySearchComparerOperands(string search, string operand, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var comparer = Comparer<HeroReadModel>.Create((left, right) =>
                {
                    {{operand}}!.SortKey = int.MaxValue;
                    return 0;
                });
                _ = {{search}};
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "List and array searches observe default equality on the actual elements and value")]
    [InlineData("_ = items.Contains(new HeroReadModel());", "SortKey = int.MaxValue;", "PEF021")]
    [InlineData("_ = items.Contains(new HeroReadModel());", "other!.SortKey++;", "")]
    [InlineData("_ = new List<HeroReadModel> { new() }.Contains(items[0]);", "other!.SortKey++;", "PEF021")]
    [InlineData("_ = new List<HeroReadModel>().Contains(items[0]);", "other!.SortKey++;", "")]
    [InlineData("_ = items.Contains(null!);", "SortKey++;", "")]
    [InlineData("_ = items.IndexOf(new HeroReadModel());", "SortKey++;", "PEF021")]
    [InlineData("_ = items.IndexOf(new HeroReadModel(), 0, 0);", "SortKey++;", "")]
    [InlineData("_ = items.LastIndexOf(new HeroReadModel());", "SortKey++;", "PEF021")]
    [InlineData("_ = items.Remove(new HeroReadModel());", "SortKey++;", "PEF021")]
    [InlineData("_ = Array.IndexOf(items.ToArray(), new HeroReadModel());", "SortKey++;", "PEF021")]
    [InlineData("Func<HeroReadModel, bool> contains = items.Contains; _ = contains(new HeroReadModel());", "SortKey++;", "PEF021")]
    [InlineData("try { _ = items.Contains(new HeroReadModel()); } catch { }", "if (Environment.TickCount != 0) { SortKey++; throw new Exception(); }", "PEF021")]
    public async Task CollectionEqualitySearches(string operation, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read()
            {
                var items = {{Sorted}}.ToList();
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

    [Theory(DisplayName = "Span searches compare the actual value and span elements")]
    [InlineData("_ = items.AsSpan().IndexOf(items[0]);", "SortKey++;", "PEF021")]
    [InlineData("_ = items.AsSpan().LastIndexOf(items[0]);", "SortKey++;", "PEF021")]
    [InlineData("_ = items.AsSpan().IndexOf(new HeroReadModel());", "SortKey++;", "")]
    [InlineData("_ = items.AsSpan().LastIndexOf(new HeroReadModel());", "other!.SortKey++;", "PEF021")]
    [InlineData("_ = new[] { new HeroReadModel() }.AsSpan().IndexOf(items[0]);", "SortKey++;", "PEF021")]
    [InlineData("_ = new HeroReadModel[0].AsSpan().IndexOf(items[0]);", "SortKey++;", "")]
    [InlineData("_ = items.AsSpan().IndexOf((HeroReadModel)null!);", "other!.SortKey++;", "")]
    [InlineData("_ = items.AsSpan().LastIndexOf(new[] { items[0] }.AsSpan());", "SortKey++;", "PEF021")]
    [InlineData("_ = items.AsSpan().IndexOf(new HeroReadModel[0].AsSpan());", "SortKey++;", "")]
    [InlineData("_ = new[] { new HeroReadModel() }.AsSpan().IndexOf(items.AsSpan(0, 2));", "SortKey++;", "")]
    [InlineData("_ = MemoryExtensions.LastIndexOf<HeroReadModel>(value: new HeroReadModel(), span: items, comparer: EqualityComparer<HeroReadModel>.Default);", "SortKey++;", "PEF021")]
    [InlineData("var comparer = EqualityComparer<HeroReadModel>.Create((left, right) => ++left!.SortKey == 0); _ = ((ReadOnlySpan<HeroReadModel>)items).IndexOf(new HeroReadModel(), comparer);", "", "PEF021")]
    [InlineData("try { _ = items.AsSpan().IndexOf(items[0]); } catch (InvalidOperationException) { }",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    [InlineData("_ = MemoryExtensions.Count<HeroReadModel>(items.AsSpan(), items[1], comparer: null);", "SortKey++;", "PEF021")]
    [InlineData("_ = MemoryExtensions.Count<HeroReadModel>(items.AsSpan(), new HeroReadModel(), comparer: null);", "SortKey++;", "PEF021")]
    [InlineData("_ = items.AsSpan().Count(new HeroReadModel());", "SortKey++;", "")]
    [InlineData("_ = new[] { new HeroReadModel() }.AsSpan().Count(items[0]);", "SortKey++;", "PEF021")]
    [InlineData("_ = items.AsSpan().Count(new[] { new HeroReadModel() });", "other!.SortKey++;", "PEF021")]
    [InlineData("_ = items.AsSpan().Count(ReadOnlySpan<HeroReadModel>.Empty);", "SortKey++;", "")]
    [InlineData("_ = new[] { new HeroReadModel() }.AsSpan().Count(new[] { items[0], items[1] });", "SortKey++;", "")]
    [InlineData("try { _ = items.AsSpan().Count(items[0]); } catch (InvalidOperationException) { }",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    public async Task SpanIndexComparerEffects(string operation, string equals, string expected)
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
                public bool Equals(HeroReadModel? other) { {{equals}} return ReferenceEquals(this, other); }
                public override int GetHashCode() => 0;
            }
            """);
    }

    [Theory(DisplayName = "Span boundary and sequence comparisons bind their actual operands")]
    [InlineData("_ = MemoryExtensions.StartsWith<HeroReadModel>(items.AsSpan(), new HeroReadModel[] { items[1] });", "SortKey++;", "PEF021")]
    [InlineData("_ = items.AsSpan().EndsWith(new[] { new HeroReadModel() });", "SortKey++;", "PEF021")]
    [InlineData("_ = new[] { new HeroReadModel() }.AsSpan().StartsWith(new[] { items[0] });", "SortKey++;", "")]
    [InlineData("_ = new[] { new HeroReadModel() }.AsSpan().EndsWith(new[] { items[0] });", "other!.SortKey++;", "PEF021")]
    [InlineData("_ = ((ReadOnlySpan<HeroReadModel>)items).StartsWith(new HeroReadModel());", "SortKey++;", "PEF021")]
    [InlineData("_ = ((ReadOnlySpan<HeroReadModel>)items).EndsWith((HeroReadModel)null!);", "SortKey++;", "PEF021")]
    [InlineData("_ = new HeroReadModel[0].AsSpan().StartsWith(new[] { items[0] });", "other!.SortKey++;", "")]
    [InlineData("_ = items.AsSpan().EndsWith(ReadOnlySpan<HeroReadModel>.Empty);", "SortKey++;", "")]
    [InlineData("_ = new[] { new HeroReadModel() }.AsSpan().StartsWith(new[] { items[0], items[1] });", "other!.SortKey++;", "")]
    [InlineData("var span = (ReadOnlySpan<HeroReadModel>)items; _ = span.StartsWith(span);", "SortKey++;", "")]
    [InlineData("_ = items.AsSpan().EndsWith(items.AsSpan());", "SortKey++;", "")]
    [InlineData("var comparer = EqualityComparer<HeroReadModel>.Create((left, right) => ++right!.SortKey == 0); _ = ((ReadOnlySpan<HeroReadModel>)new[] { new HeroReadModel() }).StartsWith(new[] { items[0] }, comparer);", "", "PEF021")]
    [InlineData("try { _ = items.AsSpan().StartsWith(new[] { new HeroReadModel() }); } catch (InvalidOperationException) { }",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    [InlineData("_ = items.AsSpan().SequenceCompareTo(new[] { new HeroReadModel() });", "SortKey++;", "PEF021")]
    [InlineData("_ = new[] { new HeroReadModel() }.AsSpan().SequenceCompareTo(new[] { items[0] });", "other!.SortKey++;", "PEF021")]
    [InlineData("_ = items.AsSpan().SequenceCompareTo(ReadOnlySpan<HeroReadModel>.Empty);", "SortKey++;", "")]
    [InlineData("var comparer = Comparer<HeroReadModel>.Create((left, right) => ++right!.SortKey); _ = ((ReadOnlySpan<HeroReadModel>)new[] { new HeroReadModel() }).SequenceCompareTo(new[] { items[0] }, comparer);", "", "PEF021")]
    [InlineData("_ = new[] { new HeroReadModel() }.AsSpan().SequenceEqual(new[] { items[0], items[1] });", "other!.SortKey++;", "")]
    public async Task SpanBoundaryComparerEffects(string operation, string effect, string expected)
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
                public bool Equals(HeroReadModel? other) { {{effect}} return ReferenceEquals(this, other); }
                public int CompareTo(HeroReadModel? other) { {{effect}} return 0; }
                public override int GetHashCode() => 0;
            }
            """);
    }

    [Theory(DisplayName = "Array and list searches preserve source evidence and account for their implicit defaults")]
    [InlineData("HeroReadModel?", "return " + Project + ".ToList().Find(item => true);", false, "")]
    [InlineData("HeroReadModel?", "return " + Project + ".ToList().FindLast(item => true);", false, "")]
    [InlineData("HeroReadModel?", "return Array.Find(" + Project + ".ToArray(), item => true);", false, "")]
    [InlineData("HeroReadModel?", "return Array.FindLast(" + Project + ".ToArray(), item => true);", false, "")]
    [InlineData("HeroReadModel", "return " + Project + ".ToList().Find(item => true);", true, "PEF022")]
    [InlineData("HeroReadModel", "return Array.FindLast(" + Project + ".ToArray(), item => true);", true, "PEF022")]
    [InlineData("HeroReadModel?", "var items = " + Project + ".ToList(); return items.Find(item => { items.Add(new()); return true; });", false, "PEF022")]
    [InlineData("HeroReadModel?", "return new List<HeroReadModel> { new() }.Find(item => true);", false, "PEF022")]
    [InlineData("List<HeroReadModel>", "return " + Sorted + ".ToList().FindAll(item => true);", false, "")]
    [InlineData("HeroReadModel[]", "return Array.FindAll(" + Sorted + ".ToArray(), item => true);", false, "")]
    [InlineData("List<HeroReadModel>", "var items = " + Sorted + ".ToList(); var filtered = items.FindAll(item => true); items.Add(new()); return filtered;", false, "")]
    public async Task CollectionSearchResults(string type, string body, bool modelAsStruct, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) {{ {body} }}", expected, modelAsStruct: modelAsStruct);
    }
}
