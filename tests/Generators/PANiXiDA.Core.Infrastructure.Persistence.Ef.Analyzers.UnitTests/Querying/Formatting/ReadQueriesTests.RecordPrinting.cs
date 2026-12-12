using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Synthesized record formatting follows the values it prints")]
    [InlineData("var box = new Box(items[0]); _ = $\"{box}\";", "public HeroReadModel Model { get; }", "SortKey++;", "PEF021")]
    [InlineData("var box = new Box(items[0]); _ = $\"{box}\";", "public readonly HeroReadModel Model;", "SortKey++;", "PEF021")]
    [InlineData("var box = new Box(items[0]); _ = $\"{box}\";", "private readonly HeroReadModel _model; public HeroReadModel Model => _model;", "SortKey++;", "PEF021")]
    [InlineData("var box = new Box(items[0]); _ = $\"{new Outer(box)}\";", "public HeroReadModel Model { get; }", "SortKey++;", "PEF021")]
    [InlineData("var box = new Box(new HeroReadModel()); _ = $\"{box}\";", "public HeroReadModel Model { get; }", "SortKey++;", "")]
    [InlineData("var box = new Box(items[0]); _ = $\"{box}\";", "public HeroReadModel Model { get; }", "_ = SortKey;", "")]
    [InlineData("var box = new Box(items[0]); _ = $\"{box}\";", "private readonly HeroReadModel _model;", "SortKey++;", "")]
    [InlineData("var box = new Box(items[0]); try { _ = $\"{box}\"; } catch (InvalidOperationException) { }", "public HeroReadModel Model { get; }",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    public async Task PrintedRecordValueEffects(string operation, string members, string formatter, string expected)
    {
        var assigned = members.Contains("_model", StringComparison.Ordinal) ? "_model" : "Model";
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
                public override string ToString() { {{formatter}} return "hero"; }
            }
            internal sealed record Box
            {
                public Box(HeroReadModel model) => {{assigned}} = model;
                {{members}}
            }
            internal sealed record Outer
            {
                public Outer(Box value) => Value = value;
                public Box Value { get; }
            }
            """);
    }

    [Theory(DisplayName = "Synthesized record formatting evaluates readable instance members")]
    [InlineData("_ = $\"{items[0]}\";", "public int Shown => ++SortKey;", "PEF021")]
    [InlineData("_ = string.Concat(\"item\", items[0]);", "public int Shown => ++SortKey;", "PEF021")]
    [InlineData("_ = string.Format(\"{0}\", items[0]);", "public int Shown => ++SortKey;", "PEF021")]
    [InlineData("""_ = string.Join<HeroReadModel>(",", items);""", "public int Shown => SortKey == 1 ? SortKey = int.MaxValue : SortKey;", "PEF021")]
    [InlineData("""_ = string.Join<HeroReadModel>(',', new[] { items[0] });""", "public int Shown => ++SortKey;", "PEF021")]
    [InlineData("_ = string.Concat<HeroReadModel>(items);", "public int Shown => ++SortKey;", "PEF021")]
    [InlineData("_ = string.Concat<HeroReadModel>(Array.Empty<HeroReadModel>());", "public int Shown => ++SortKey;", "")]
    [InlineData("_ = string.Concat<HeroReadModel>(new[] { new HeroReadModel() });", "public int Shown => ++SortKey;", "")]
    [InlineData("_ = string.Concat<HeroReadModel>(items);", "public int Shown => SortKey;", "")]
    [InlineData("_ = string.Concat<HeroReadModel>(items);", "private int Hidden => ++SortKey;", "")]
    [InlineData("""try { _ = string.Join<HeroReadModel>(",", items); } catch (InvalidOperationException) { }""",
        "public int Shown { get { SortKey++; throw new InvalidOperationException(); } }", "PEF021")]
    [InlineData("_ = $\"{new HeroReadModel()}\";", "public int Shown => ++SortKey;", "")]
    [InlineData("_ = $\"{items[0]}\";", "public int Shown => SortKey;", "")]
    [InlineData("_ = $\"{items[0]}\";", "private int Hidden => ++SortKey;", "")]
    [InlineData("_ = $\"{items[0]}\";", "public int Shown { private get => ++SortKey; set { } }", "PEF021")]
    [InlineData("_ = $\"{items[0]}\";", "public int this[int key] => ++SortKey;", "")]
    [InlineData("_ = $\"{items[0]}\";", "public int WriteOnly { set { SortKey++; } }", "")]
    [InlineData("HeroReadModel.GlobalModel = items[0]; _ = $\"{items[0]}\";",
        "public static HeroReadModel GlobalModel { get; set; } = null!; public static int Global => ++GlobalModel.SortKey;", "")]
    [InlineData("_ = $\"{items[0]}\";", "public int Shown => ++SortKey; public override string ToString() => \"hero\";", "")]
    [InlineData("_ = $\"{items[0]}\";", "private bool PrintMembers(System.Text.StringBuilder builder) { SortKey++; return false; }", "PEF021")]
    [InlineData("try { _ = $\"{items[0]}\"; } catch (InvalidOperationException) { }",
        "public int Shown { get { SortKey++; throw new InvalidOperationException(); } }", "PEF021")]
    public async Task SynthesizedRecordPrintingEffects(string operation, string definition, string expected)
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
                {{definition}}
            }
            """);
    }

    [Fact(DisplayName = "Synthesized record formatting dispatches the printed base property to its override")]
    public async Task SynthesizedRecordPrintingVirtualGetter()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = $"{items[0]}";
                return items;
            }
            """, "PEF021", """
            internal record BaseReadModel { public virtual int Shown { get; } }
            internal sealed partial record HeroReadModel : BaseReadModel
            {
                public int SortKey { get; set; }
                public override int Shown => ++SortKey;
            }
            """);
    }

    [Theory(DisplayName = "A derived record prints members stored on its base instance")]
    [InlineData("items[0]", "PEF021")]
    [InlineData("new HeroReadModel()", "")]
    public async Task SynthesizedRecordPrintingFromBaseStorage(string model, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var derived = new Display({{model}});
                _ = $"{derived}";
                return items;
            }
            """, expected, """
            internal record BaseDisplay(HeroReadModel Entry);
            internal sealed record Display(HeroReadModel Value) : BaseDisplay(Value);
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override string ToString() { SortKey++; return "hero"; }
            }
            """);
    }

    [Theory(DisplayName = "Generic string joining prints the actual stored members of record elements")]
    [InlineData("items[0]", "PEF021")]
    [InlineData("new HeroReadModel()", "")]
    public async Task JoinedRecordMemberEffects(string model, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var wrappers = new[] { new Box({{model}}) };
                _ = string.Join<Box>(",", wrappers);
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override string ToString() { SortKey++; return "hero"; }
            }
            internal sealed record Box
            {
                public Box(HeroReadModel model) => Model = model;
                public HeroReadModel Model { get; }
            }
            """);
    }

    [Theory(DisplayName = "Formatting a record graph terminates and follows its exposed source members")]
    [InlineData("first.Next = first;", "_ = SortKey;", "")]
    [InlineData("first.Next = second;", "SortKey++;", "PEF021")]
    [InlineData("first.Next = second; second.Next = first;", "_ = SortKey;", "")]
    public async Task FormattedRecordReferences(string relationship, string format, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var first = new Link { Model = items[0] };
                var second = new Link { Model = items[1] };
                {{relationship}}
                _ = string.Concat((object)first);
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override string ToString() { {{format}} return "hero"; }
            }
            internal sealed record Link
            {
                public Link? Next;
                public HeroReadModel? Model;
            }
            """);
    }

    [Theory(DisplayName = "Ordinary methods with formatting names do not execute an element's formatter")]
    [InlineData("_ = ExternalText.Format(items[0]);")]
    [InlineData("_ = ExternalText.AppendFormat(items[0]);")]
    [InlineData("_ = ExternalText.AppendJoin(items[0]);")]
    [InlineData("_ = ExternalText.Append(items[0]);")]
    [InlineData("_ = ExternalText.AppendFormatted(items[0]);")]
    [InlineData("ExternalText.Write(items[0]);")]
    [InlineData("_ = ExternalText.Combine(items[0]);")]
    [InlineData("_ = ExternalText.ToString();")]
    [InlineData("_ = ExternalText.ToString(items[0]);")]
    [InlineData("Console.WriteLine();")]
    [InlineData("Console.WriteLine(0);")]
    [InlineData("_ = new System.Text.StringBuilder().Append(char.MaxValue, 1);")]
    public async Task FormattingLookalikes(string statement)
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            public static class ExternalText
            {
                public static string Format(object value) => "";
                public static string AppendFormat(object value) => "";
                public static string AppendJoin(object value) => "";
                public static string Append(object value) => "";
                public static string AppendFormatted(object value) => "";
                public static int Combine<T>(T value) => 0;
                public static void Write(object value) { }
                public static new string ToString() => "";
                public static string ToString(object value) => "";
            }
            """);
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{statement}}
                return items;
            }
            """, "", """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override string ToString() { SortKey++; return "hero"; }
                public override int GetHashCode() => ++SortKey;
            }
            """, references: reference);
    }

    [Fact(DisplayName = "A record printer from metadata keeps independent query evidence intact")]
    public async Task ReferencedRecordPrinter()
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            public record ExternalRecord
            {
                protected virtual bool PrintMembers(System.Text.StringBuilder builder) => false;
            }
            """);
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = string.Concat((object)new LocalRecord(42));
                return items;
            }
            """, "", "internal sealed record LocalRecord(int Value) : ExternalRecord;", references: reference);
    }

    [Fact(DisplayName = "An incomplete record printer preserves independent repository ordering")]
    public async Task IncompleteRecordPrinter()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = string.Concat((object)new LocalRecord());
                return items;
            }
            """, "", """
            internal sealed record LocalRecord
            {
                private void PrintMembers(System.Text.StringBuilder builder) { }
            }
            """, compile: false);
    }
}
