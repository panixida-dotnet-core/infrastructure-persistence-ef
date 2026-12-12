namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Synthesized record comparison visits its stored fields and auto-properties")]
    [InlineData("_ = new HashSet<Box>().Add(new Box(items[0]));", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = EqualityComparer<Box>.Default.GetHashCode(new Box(items[0]));", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = new HashSet<Box>(new[] { new Box(items[0]) });", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = EqualityComparer<Outer>.Default.GetHashCode(new Outer(new Box(items[0])));", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = EqualityComparer<StructBox>.Default.GetHashCode(new StructBox(items[0]));", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = EqualityComparer<OuterStruct>.Default.GetHashCode(new OuterStruct(new StructBox(items[0])));", "SortKey++;", "", "", "PEF021")]
    [InlineData("var key = new StructBox(items[0]); var copy = key; key = new StructBox(new HeroReadModel()); _ = EqualityComparer<StructBox>.Default.GetHashCode(copy);", "SortKey++;", "", "", "PEF021")]
    [InlineData("var key = new StructBox(items[0]); var copy = key; key = new StructBox(new HeroReadModel()); _ = EqualityComparer<StructBox>.Default.GetHashCode(key);", "SortKey++;", "", "", "")]
    [InlineData("_ = EqualityComparer<Box>.Default.Equals(new Box(items[0]), new Box(items[1]));", "", "SortKey++;", "", "PEF021")]
    [InlineData("_ = EqualityComparer<PrivateBox>.Default.GetHashCode(new PrivateBox(items[0]));", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = new[] { new Box(items[0]) }.Distinct().ToArray();", "SortKey++;", "", "", "PEF021")]
    [InlineData("Box[] boxes = [.. new[] { new Box(items[0]) }]; _ = boxes.Distinct().ToArray();", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = new[] { new Box(items[0]) }.SequenceEqual(new[] { new Box(new HeroReadModel()) });", "", "SortKey++;", "", "PEF021")]
    [InlineData("var map = new Dictionary<Box, int>(new[] { KeyValuePair.Create(new Box(items[0]), 0) }); map.Add(new Box(new HeroReadModel()), 1);", "", "SortKey++;", "", "PEF021")]
    [InlineData("Box[] keys = [.. new[] { new Box(items[0]) }]; _ = EqualityComparer<Box>.Default.GetHashCode(keys[0]);", "SortKey++;", "", "", "PEF021")]
    [InlineData("var keys = new Box[,] { { new Box(items[0]) } }; _ = EqualityComparer<Box>.Default.GetHashCode(keys[0, 0]);", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = new HashSet<Box>().Add(new Box(new HeroReadModel()));", "SortKey++;", "", "", "")]
    [InlineData("_ = new HashSet<Box>().Add(new Box(items[0]));", "_ = SortKey;", "", "", "")]
    [InlineData("_ = new HashSet<Box>().Add(new Box(items[0]));", "SortKey++;", "", "public override int GetHashCode() => 0;", "")]
    [InlineData("Box.Static = items[0]; _ = new HashSet<Box>().Add(new Box(new HeroReadModel()));", "SortKey++;", "",
        "public static HeroReadModel Static = null!;", "")]
    [InlineData("try { _ = new HashSet<Box>().Add(new Box(items[0])); } catch (InvalidOperationException) { }",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "", "", "PEF021")]
    public async Task SynthesizedRecordComparerEffects(string operation, string hash, string equals, string boxMethods, string expected)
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
                public override int GetHashCode() { {{hash}} return 0; }
                public bool Equals(HeroReadModel? other) { {{equals}} return ReferenceEquals(this, other); }
            }
            internal sealed record Box
            {
                public Box(HeroReadModel model) => Model = model;
                public HeroReadModel Model { get; }
                {{boxMethods}}
            }
            internal sealed record Outer
            {
                public Outer(Box inner) => Inner = inner;
                public Box Inner { get; }
            }
            internal readonly record struct StructBox(HeroReadModel Model);
            internal readonly record struct OuterStruct(StructBox Inner);
            internal sealed record PrivateBox
            {
                private readonly HeroReadModel _model;
                public PrivateBox(HeroReadModel model) => _model = model;
            }
            """);
    }

    [Theory(DisplayName = "Synthesized comparison calls the applicable base record members")]
    [InlineData("_ = new HashSet<Derived>().Add(new Derived());", "Model.SortKey++;", "", "", "PEF021")]
    [InlineData("_ = EqualityComparer<Derived>.Default.GetHashCode(new Derived());", "Model.SortKey++;", "", "", "PEF021")]
    [InlineData("_ = EqualityComparer<Derived>.Default.Equals(new Derived(), new Derived());", "", "Model.SortKey++;", "", "PEF021")]
    [InlineData("_ = new HashSet<Derived>().Add(new Derived());", "Model.SortKey++;", "", "public override int GetHashCode() => 0;", "")]
    [InlineData("_ = EqualityComparer<Derived>.Default.Equals(new Derived(), new Derived());", "Model.SortKey++;", "", "", "")]
    public async Task InheritedRecordComparerEffects(string operation, string hash, string equals, string derivedMembers, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                BaseRecord.Model = items[0];
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal record BaseRecord
            {
                internal static HeroReadModel Model = null!;
                public override int GetHashCode() { {{hash}} return 0; }
                public virtual bool Equals(BaseRecord? other) { {{equals}} return ReferenceEquals(this, other); }
            }
            internal sealed record Derived : BaseRecord
            {
                {{derivedMembers}}
            }
            """);
    }

    [Theory(DisplayName = "Synthesized equality and hashing observe fields introduced by a base record")]
    [InlineData("_ = EqualityComparer<DerivedEntry>.Default.GetHashCode(value);", "items[0]", "PEF021")]
    [InlineData("_ = EqualityComparer<DerivedEntry>.Default.GetHashCode(value);", "new HeroReadModel()", "")]
    [InlineData("_ = EqualityComparer<DerivedEntry>.Default.Equals(value, new DerivedEntry(new HeroReadModel()));", "items[0]", "PEF021")]
    public async Task SynthesizedBaseRecordFieldComparer(string operation, string model, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var value = new DerivedEntry({{model}});
                {{operation}}
                return items;
            }
            """, expected, """
            internal record BaseEntry
            {
                private readonly HeroReadModel _entry;
                protected BaseEntry(HeroReadModel entry) => _entry = entry;
            }
            internal sealed record DerivedEntry : BaseEntry
            {
                public DerivedEntry(HeroReadModel entry) : base(entry) { }
            }
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override int GetHashCode() => ++SortKey;
                public bool Equals(HeroReadModel? other) => ++SortKey == other?.SortKey;
            }
            """);
    }
}
