namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Default ordering comparers follow the source comparison and its operands")]
    [InlineData("_ = items.Order().ToArray();", "SortKey++;", "PEF021")]
    [InlineData("_ = items.OrderDescending().ToArray();", "other!.SortKey++;", "PEF021")]
    [InlineData("_ = items.Order();", "SortKey++;", "")]
    [InlineData("_ = items.Order(null).ToArray();", "SortKey++;", "PEF021")]
    [InlineData("var comparer = Comparer<HeroReadModel>.Default; _ = items.Order(comparer).ToArray();", "SortKey++;", "PEF021")]
    [InlineData("_ = items.OrderBy(model => model).ToArray();", "SortKey++;", "PEF021")]
    [InlineData("_ = items.OrderBy(model => model.SortKey).ToArray();", "SortKey++;", "")]
    [InlineData("_ = items.Order(Comparer<HeroReadModel>.Create((_, _) => 0)).ToArray();", "SortKey++;", "")]
    [InlineData("_ = items.Min();", "SortKey++;", "PEF021")]
    [InlineData("Array.Sort(items.ToArray());", "SortKey++;", "PEF021")]
    [InlineData("Array.Sort(items.ToArray(), 0, 0);", "SortKey++;", "")]
    [InlineData("_ = Array.BinarySearch(items, new HeroReadModel());", "SortKey++;", "PEF021")]
    [InlineData("_ = Array.BinarySearch(items, new HeroReadModel());", "other!.SortKey++;", "")]
    [InlineData("_ = new List<HeroReadModel>(items).BinarySearch(new HeroReadModel());", "SortKey++;", "PEF021")]
    [InlineData("_ = new List<HeroReadModel>(items).BinarySearch(new HeroReadModel());", "other!.SortKey++;", "")]
    [InlineData("_ = items.Order().ToArray();", "", "")]
    public async Task DefaultOrderingComparerEffects(string operation, string effect, string expected)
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
                int IComparable<HeroReadModel>.CompareTo(HeroReadModel? other)
                {
                    {{effect}}
                    return 0;
                }
            }
            """);
    }

    [Theory(DisplayName = "Default ordering recognizes the nongeneric comparison contract")]
    [InlineData("_ = items.Order().ToArray();", "PEF021")]
    [InlineData("Array.Sort((Array)items.ToArray());", "PEF021")]
    [InlineData("_ = Array.BinarySearch((Array)items, new HeroReadModel());", "PEF021")]
    [InlineData("_ = Array.BinarySearch((Array)new[] { items[0] }, new HeroReadModel());", "PEF021")]
    [InlineData("_ = Array.BinarySearch((Array)Array.Empty<HeroReadModel>(), items[0]);", "")]
    [InlineData("Array.Sort((Array)items.ToArray(), System.Collections.Comparer.Default);", "PEF021")]
    [InlineData("_ = Array.BinarySearch((Array)items, new HeroReadModel(), System.Collections.Comparer.DefaultInvariant);", "PEF021")]
    [InlineData("Array.Sort((Array)items.Cast<object>().ToArray());", "PEF021")]
    [InlineData("Array.Sort((Array)items.Cast<object>().ToArray().Clone());", "PEF021")]
    [InlineData("Array.Sort((Array)new object[] { items[0], items[1] });", "PEF021")]
    [InlineData("_ = Array.BinarySearch((Array)items.Cast<object>().ToArray(), new object());", "PEF021")]
    [InlineData("Array.Sort((Array)new object[] { new HeroReadModel(), new HeroReadModel() });", "")]
    [InlineData("Array.Sort((Array)new HeroReadModel[1]);", "")]
    public async Task DefaultNongenericOrderingComparer(string operation, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel : IComparable
            {
                public int SortKey { get; set; }
                int IComparable.CompareTo(object? other) => ++SortKey;
            }
            """);
    }

    [Theory(DisplayName = "Generic and nongeneric array sorting use the applicable comparison interfaces")]
    [InlineData("Array.Sort(items.ToArray());", "")]
    [InlineData("Array.Sort((Array)items.ToArray());", "PEF021")]
    [InlineData("Array.Sort((Array)items.ToArray(), (System.Collections.IComparer)Comparer<HeroReadModel>.Default);", "")]
    [InlineData("System.Collections.IComparer? comparer = choice ? Comparer<HeroReadModel>.Default : null; Array.Sort((Array)items.ToArray(), comparer);", "PEF021")]
    [InlineData("System.Collections.IComparer comparer = Comparer<HeroReadModel>.Create(static (_, _) => 0); Array.Sort((Array)items.ToArray(), comparer);", "")]
    [InlineData("Array.Sort((Array)items.ToArray(), (System.Collections.IComparer)Comparer<HeroReadModel>.Default);", "PEF021", true)]
    [InlineData("Array.Sort((Array)items.Cast<object>().ToArray(), (System.Collections.IComparer)Comparer<HeroReadModel>.Default);", "PEF021", true)]
    [InlineData("Array.Sort((Array)items.ToArray(), System.Collections.Comparer.Default);", "", true)]
    public async Task ArrayOrderingComparerContracts(string operation, string expected, bool genericMutation = false)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : IComparable, IComparable<HeroReadModel>
            {
                public int SortKey { get; set; }
                int IComparable.CompareTo(object? other) => {{(genericMutation ? "0" : "++SortKey")}};
                int IComparable<HeroReadModel>.CompareTo(HeroReadModel? other) => {{(genericMutation ? "++SortKey" : "0")}};
            }
            """);
    }

    [Theory(DisplayName = "Nongeneric array comparisons follow each possible runtime array type")]
    [InlineData("Array.Sort(array);", "PEF021")]
    [InlineData("_ = Array.BinarySearch(array, items[0]);", "PEF021")]
    [InlineData("Array.Sort(array, System.Collections.Comparer.DefaultInvariant);", "PEF021")]
    [InlineData("Array.Sort(array, (System.Collections.IComparer)Comparer<HeroReadModel>.Default);", "")]
    [InlineData("Array.Sort(array, (System.Collections.IComparer)Comparer<HeroReadModel>.Default);", "PEF021", true)]
    [InlineData("Array.Sort(array, 0, 1);", "")]
    [InlineData("Array.Sort(array);", "", false, "new[] { items[0] }")]
    [InlineData("_ = Array.BinarySearch(array, items[0]);", "PEF021", false, "new[] { items[0] }")]
    public async Task ArrayOrderingAlternativeTypes(string operation, string expected, bool genericMutation = false, string arrayOfModels = "items.ToArray()")
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var items = {{Sorted}}.ToArray();
                Array array = choice ? (Array){{arrayOfModels}} : new int[2];
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : IComparable, IComparable<HeroReadModel>
            {
                public int SortKey { get; set; }
                int IComparable.CompareTo(object? other) => {{(genericMutation ? "0" : "++SortKey")}};
                int IComparable<HeroReadModel>.CompareTo(HeroReadModel? other) => {{(genericMutation ? "++SortKey" : "0")}};
            }
            """);
    }
}
