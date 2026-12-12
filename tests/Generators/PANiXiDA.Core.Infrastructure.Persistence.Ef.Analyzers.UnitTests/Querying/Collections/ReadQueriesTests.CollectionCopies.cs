namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Reciprocal collection copies preserve the element aliases of the returned query")]
    [InlineData("items[0]", "items[1]", 1, "PEF021")]
    [InlineData("items[0]", "new HeroReadModel()", 1, "PEF021")]
    [InlineData("items[0]", "new HeroReadModel()", 0, "")]
    [InlineData("new HeroReadModel()", "new HeroReadModel()", 1, "")]
    public async Task ReciprocalCollectionCopies(string left, string right, int length, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var first = new[] { {{left}} };
                var second = new[] { {{right}} };
                Array.Copy(first, second, {{length}});
                Array.Copy(second, first, {{length}});
                second[0].SortKey++;
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Fact(DisplayName = "A set copy keeps mapping after its source list is mutated")]
    public async Task IndependentSetCopy()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel Read(bool choice)
            {
                var list = {{Project}}.ToList();
                var copy = new HashSet<HeroReadModel>(list);
                list.Add(new());
                return copy.First();
            }
            """, "");
    }

    [Theory(DisplayName = "Immutable-array materialization preserves mapping and order")]
    [InlineData("ToImmutableArray", Sorted + ".AsEnumerable()", "")]
    [InlineData("CreateRange", Sorted + ".AsEnumerable()", "")]
    [InlineData("ToImmutableArray", Project + ".AsEnumerable()", "PEF021")]
    [InlineData("ToImmutableArray", "new[] { new HeroReadModel() }.AsEnumerable()", "PEF021,PEF022")]
    public async Task ImmutableArrayQueryResults(string materializer, string source, string expected)
    {
        await AnalyzeAsync($"public System.Collections.Immutable.ImmutableArray<HeroReadModel> Read() => System.Collections.Immutable.ImmutableArray.{materializer}({source});",
            expected);
    }

    [Fact(DisplayName = "Immutable-array copies preserve the references of their elements")]
    public async Task ImmutableArraySharedElements()
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read()
            {
                var items = {{Sorted}}.ToList();
                var copy = System.Collections.Immutable.ImmutableArray.ToImmutableArray(items);
                copy[0].SortKey++;
                return items;
            }
            """, "PEF021", "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Shallow copies share projected elements and keep independent storage")]
    [InlineData("var copy = items.ToArray(); copy[0].SortKey = int.MaxValue;", "PEF021")]
    [InlineData("var copy = items.ToArray(); items[0].SortKey = int.MaxValue; items = copy;", "PEF021")]
    [InlineData("var copy = new List<HeroReadModel>(items); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = (HeroReadModel[])items.Clone(); var second = copy.ToList(); second[0].SortKey++;", "PEF021")]
    [InlineData("var copy = items[1..]; copy[0].SortKey++;", "PEF021")]
    [InlineData("HeroReadModel[] copy = [.. items]; copy[0].SortKey++;", "PEF021")]
    [InlineData("HeroReadModel[] copy = [items[0]]; copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { items[0] }; copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[,] { { items[0] } }; copy[0, 0].SortKey++;", "PEF021")]
    [InlineData("var model = items.First(); IReadOnlyList<HeroReadModel> copy = [model]; copy[0].SortKey++;", "PEF021")]
    [InlineData("HeroReadModel[] copy = [.. new[] { new HeroReadModel() }, items[0]]; copy[1].SortKey++;", "PEF021")]
    [InlineData("var copy = new List<HeroReadModel> { items[0] }; copy[0].SortKey++;", "PEF021")]
    [InlineData("HeroReadModel[] copy = [items[0]]; copy[0] = new();", "")]
    [InlineData("var copy = new[] { new HeroReadModel() }; copy[0].SortKey++;", "")]
    [InlineData("var other = " + Sorted + ".ToArray(); var copy = new List<HeroReadModel>(other) { items[0] }; copy[^1].SortKey++;", "PEF021")]
    [InlineData("var filtered = Array.FindAll(items, item => true); filtered[0].SortKey++;", "PEF021")]
    [InlineData("var list = items.ToList(); var filtered = list.FindAll(item => true); filtered[0].SortKey++;", "PEF021")]
    [InlineData("var filtered = Array.FindAll(items, item => true); filtered[0] = new();", "")]
    [InlineData("var copy = items.ToArray(); copy[0] = new();", "")]
    [InlineData("var copy = items.ToArray(); items[0] = new(); items = copy;", "")]
    [InlineData("var other = " + Sorted + ".ToArray(); var copy = other.ToArray(); copy[0].SortKey++;", "")]
    public async Task ShallowCollectionCopies(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Converters share returned references and keep collection storage independent")]
    [InlineData("var copy = items.ConvertAll(item => item); copy[0].SortKey++; return items;", "PEF021")]
    [InlineData("var copy = items.ConvertAll(item => item); items[0].SortKey++; return copy;", "PEF021")]
    [InlineData("var copy = items.ConvertAll(item => item); copy[0] = new(); return items;", "")]
    [InlineData("var copy = items.ConvertAll(item => item); items[0] = new(); return copy;", "")]
    [InlineData("var copy = items.ConvertAll(item => item with { SortKey = 0 }); copy[0].SortKey++; return items;", "")]
    [InlineData("var copy = Array.ConvertAll(items.ToArray(), item => item); copy[0].SortKey++; return items;", "PEF021")]
    [InlineData("return Array.ConvertAll(items.ToArray(), item => item);", "")]
    [InlineData("HeroReadModel Identity(HeroReadModel item) => item; return items.ConvertAll(Identity);", "")]
    [InlineData("Func<Converter<HeroReadModel, HeroReadModel>, List<HeroReadModel>> convert = items.ConvertAll; var copy = convert(item => item); copy[0].SortKey++; return items;", "PEF021")]
    [InlineData("Converter<HeroReadModel, HeroReadModel> converter = choice ? item => item : item => new(); var copy = items.ConvertAll(converter); copy[0].SortKey++; return items;", "PEF021")]
    [InlineData("var copy = items.ConvertAll(item => choice ? item : new HeroReadModel()); copy[0].SortKey++; return items;", "PEF021")]
    [InlineData("var copy = Array.ConvertAll(items.ToArray(), item => choice ? new HeroReadModel() : item); copy[0].SortKey++; return items;", "PEF021")]
    [InlineData("HeroReadModel Select(HeroReadModel item) => choice ? item : new HeroReadModel(); var copy = items.ConvertAll(Select); copy[0].SortKey++; return items;", "PEF021")]
    [InlineData("var other = new List<HeroReadModel> { new() }; var copy = other.ConvertAll(item => items[0]); copy[0].SortKey++; return items;", "PEF021")]
    [InlineData("var copy = items.ConvertAll(item => choice ? item : new HeroReadModel()); copy[0] = new(); return items;", "")]
    [InlineData("var copy = items.ConvertAll(item => choice ? new HeroReadModel() : item with { }); copy[0].SortKey++; return items;", "")]
    [InlineData("return items.ConvertAll(item => choice ? item : " + Project + ".First());", "PEF021")]
    [InlineData("return new List<HeroReadModel>().ConvertAll(item => new HeroReadModel());", "")]
    [InlineData("return items.ConvertAll(item => new HeroReadModel());", "PEF021,PEF022")]
    public async Task CollectionConversionAliases(string statements, string expected)
    {
        await AnalyzeAsync($"public IReadOnlyList<HeroReadModel> Read(bool choice) {{ var items = {Sorted}.ToList(); {statements} }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Copied ranges preserve order and mapping independently of the source collection")]
    [InlineData("var list = " + Sorted + ".ToList(); return list.GetRange(index: 0, count: 1);", "")]
    [InlineData("var list = " + Sorted + ".ToList(); var copy = list.GetRange(0, 1); list.Add(new()); return copy;", "")]
    [InlineData("var list = " + Sorted + ".ToList(); var copy = list.GetRange(0, 1); copy.Add(new()); return list;", "")]
    [InlineData("var list = " + Project + ".ToList(); return list.GetRange(0, 1);", "PEF021")]
    [InlineData("var list = new List<HeroReadModel> { new() }; return list.GetRange(0, 1);", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); return list.Slice(0, 1);", "")]
    [InlineData("var list = " + Sorted + ".ToList(); var copy = list[1..]; list.Add(new()); return copy;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); var copy = array[1..]; array.SetValue(new HeroReadModel(), 0); return copy;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); return System.Runtime.CompilerServices.RuntimeHelpers.GetSubArray(array, 1..);", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); var copy = (HeroReadModel[])array.Clone(); array.SetValue(new HeroReadModel(), 0); return copy;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); return array.AsSpan().ToArray();", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); ReadOnlySpan<HeroReadModel> span = array; var copy = span.ToArray(); array[0] = new(); return copy;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); var copy = array.AsMemory().ToArray(); copy[0] = new(); return array;", "")]
    [InlineData("var array = " + Project + ".ToArray(); ReadOnlyMemory<HeroReadModel> view = array; return view.ToArray();", "PEF021")]
    [InlineData("ReadOnlyMemory<HeroReadModel> view = " + Sorted + ".ToArray(); return MemoryMarshal.AsMemory(view).ToArray();", "")]
    [InlineData("var list = " + Sorted + ".ToList(); list[^1] = new(); return list;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); var slice = array.AsSpan()[1..]; slice[0] = new(); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); ref var last = ref array.AsSpan()[^1]; last = new(); return array;", "PEF021,PEF022")]
    public async Task CollectionCopiesAndSlices(string body, string expected)
    {
        await AnalyzeAsync($"public IReadOnlyList<HeroReadModel> Read(bool choice) {{ {body} }}", expected);
    }

    [Theory(DisplayName = "Read-only collection construction preserves source evidence and tracks the backing list")]
    [InlineData("return new ReadOnlyCollection<HeroReadModel>(" + Sorted + ".ToList());", "")]
    [InlineData("return new ReadOnlyCollection<HeroReadModel>(list: " + Project + ".ToList());", "PEF021")]
    [InlineData("return new ReadOnlyCollection<HeroReadModel>(new List<HeroReadModel> { new() });", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); var view = new ReadOnlyCollection<HeroReadModel>(list); list.Add(new()); return view;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); var view = new ReadOnlyCollection<HeroReadModel>(list); list.Reverse(); return view;", "PEF021")]
    [InlineData("var list = " + Sorted + ".ToList(); var view = new ReadOnlyCollection<HeroReadModel>(list); list = [new()]; return view;", "")]
    public async Task ReadOnlyCollectionConstruction(string body, string expected)
    {
        await AnalyzeAsync($"public IReadOnlyList<HeroReadModel> Read(bool choice) {{ {body} }}", expected);
    }

    [Theory(DisplayName = "Read-only collection wrappers preserve evidence from their source")]
    [InlineData("Array.AsReadOnly(" + Sorted + ".ToArray())")]
    [InlineData(Sorted + ".ToList().AsReadOnly()")]
    public async Task ReadOnlyCollectionWrapper(string expression)
    {
        await AnalyzeAsync($"public IReadOnlyList<HeroReadModel> Read(bool choice) => {expression};", "");
    }
}
