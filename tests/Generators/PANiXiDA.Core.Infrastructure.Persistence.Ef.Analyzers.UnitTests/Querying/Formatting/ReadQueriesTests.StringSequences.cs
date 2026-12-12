namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "String joining and concatenation observe source conversions of their actual values")]
    [InlineData("""_ = string.Join<HeroReadModel>(",", items);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Join<HeroReadModel>(',', items);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Join<HeroReadModel>(",", new[] { items[0] });""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Join<HeroReadModel>(",", Array.Empty<HeroReadModel>());""", "SortKey++;", "")]
    [InlineData("""_ = string.Join<HeroReadModel>(",", new[] { new HeroReadModel() });""", "SortKey++;", "")]
    [InlineData("""_ = string.Join<HeroReadModel>(",", items);""", "_ = SortKey;", "")]
    [InlineData("""_ = string.Join(",", new object?[] { items[0], new HeroReadModel() });""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Join(",", new object?[] { new HeroReadModel() });""", "SortKey++;", "")]
    [InlineData("""_ = string.Join(',', (ReadOnlySpan<object?>)new object?[] { items[0] });""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Join(',', (ReadOnlySpan<string?>)new[] { "hero" });""", "SortKey++;", "")]
    [InlineData("""_ = string.Concat<HeroReadModel>(items);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Concat((object)items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Concat(new object?[] { items[0] });""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Concat((ReadOnlySpan<object?>)new object?[] { items[0] });""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Concat((ReadOnlySpan<string?>)new[] { "hero" });""", "SortKey++;", "")]
    [InlineData("""_ = string.Join(",", items.Select(model => { model.SortKey++; return "hero"; }));""", "_ = SortKey;", "PEF021")]
    [InlineData("""_ = new System.Text.StringBuilder().Append(items[0]);""", "SortKey = int.MaxValue;", "PEF021")]
    [InlineData("""_ = new System.Text.StringBuilder().Append(value: items[0]);""", "_ = SortKey;", "")]
    [InlineData("""_ = new System.Text.StringBuilder().Append(new HeroReadModel());""", "SortKey++;", "")]
    [InlineData("""_ = new System.Text.StringBuilder().Append((object?)null);""", "SortKey++;", "")]
    [InlineData("""_ = new System.Text.StringBuilder().Insert(value: items[0], index: 0);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = new System.Text.StringBuilder().AppendFormat(arg0: items[0], format: "{0}");""", "SortKey++;", "PEF021")]
    [InlineData("""_ = new System.Text.StringBuilder().AppendFormat("{1}", items[0], "hero");""", "SortKey++;", "")]
    [InlineData("""_ = new System.Text.StringBuilder().AppendJoin(',', items.AsEnumerable());""", "SortKey++;", "PEF021")]
    [InlineData("""_ = new System.Text.StringBuilder().AppendJoin(',', new object?[] { items[0] });""", "SortKey++;", "PEF021")]
    [InlineData("""_ = new System.Text.StringBuilder().AppendJoin(',', new[] { "hero" });""", "SortKey++;", "")]
    [InlineData("""_ = new System.Text.StringBuilder().Append($"{items[0]}");""", "SortKey++;", "PEF021")]
    [InlineData("""_ = new System.Text.StringBuilder().AppendLine($"{items[0]}");""", "SortKey++;", "PEF021")]
    [InlineData("""Func<object, System.Text.StringBuilder> append = new System.Text.StringBuilder().Append; _ = append(items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""try { _ = new System.Text.StringBuilder().Append(items[0]); } catch { }""",
        "if (Environment.TickCount != 0) { SortKey++; throw new Exception(); }", "PEF021")]
    public async Task StringSequenceConversions(string operation, string effect, string expected)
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
                public override string ToString() { {{effect}} return "hero"; }
            }
            """);
    }

    [Theory(DisplayName = "Enumerated text observes record printers, ordinary virtual methods, and empty inputs")]
    [InlineData("sealed partial record", "public int Display { get { SortKey++; return SortKey; } }", "items.AsEnumerable()", "PEF021")]
    [InlineData("sealed partial record", "public int Display => SortKey;", "items.AsEnumerable()", "")]
    [InlineData("sealed partial class", "", "items.AsEnumerable()", "")]
    [InlineData("sealed partial class", "public override extern string ToString();", "items.AsEnumerable()", "PEF021")]
    [InlineData("partial class", "public override string ToString() { SortKey++; return string.Empty; }", "items.AsEnumerable()", "PEF021")]
    [InlineData("sealed partial record", "public int Display { get { SortKey++; return SortKey; } }", "Array.Empty<HeroReadModel>().AsEnumerable()", "")]
    [InlineData("sealed partial class", "", "items.Select(static item => DayOfWeek.Monday)", "")]
    [InlineData("sealed partial class", "", "new object[] { new object() }", "")]
    [InlineData("sealed partial class", "public override string ToString() { SortKey++; return string.Empty; }", "new[] { items }", "")]
    public async Task EnumeratedTextOrigins(string model, string conversion, string source, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = string.Join(',', {{source}});
                return items;
            }
            """, expected, $$"""
            internal {{model}} HeroReadModel
            {
                public int SortKey { get; set; }
                {{conversion}}
            }
            """, modelDeclaration: model);
    }

    [Fact(DisplayName = "Joining an open generic sequence preserves independent repository query evidence")]
    public async Task OpenGenericStringJoining()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read<T>(IEnumerable<T> source)
            {
                var items = {{Sorted}}.ToArray();
                _ = string.Join<T>(',', source);
                return items;
            }
            """, "");
    }
}
