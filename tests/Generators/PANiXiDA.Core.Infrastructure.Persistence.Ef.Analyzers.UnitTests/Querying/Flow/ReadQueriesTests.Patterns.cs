using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Recursive patterns preserve the getter receiver and captured member")]
    [InlineData("_ = items[0] is { Display: > 0 };", "PEF021")]
    [InlineData("_ = new HeroReadModel() is { Display: > 0 };", "")]
    [InlineData("_ = items[0] is { Details.Level: > 0 };", "PEF021")]
    [InlineData("_ = items[0] is { Details: { Level: > 0 } };", "PEF021")]
    [InlineData("if (items[0] is { Identity: var model }) model.SortKey++;", "PEF021")]
    [InlineData("if ((items[0], 0) is ({ Identity: var model }, 0)) model.SortKey++;", "PEF021")]
    [InlineData("_ = items[0] is { SortKey: > 0 };", "")]
    public async Task RecursivePropertyPatternEffects(string statement, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{statement}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public int Display => ++SortKey;
                public HeroReadModel Identity => this;
                public Details Details => new(this);
            }
            internal sealed class Details
            {
                private readonly HeroReadModel _model;
                public Details(HeroReadModel model) => _model = model;
                public int Level => ++_model.SortKey;
            }
            """);
    }

    [Theory(DisplayName = "List patterns preserve the origins of captured elements and slices")]
    [InlineData("if (items is [var first, ..]) first.SortKey++;", "PEF021")]
    [InlineData("if (items is [.., var last]) last.SortKey++;", "PEF021")]
    [InlineData("if (items is [_, .. var rest] && rest.Length > 0) rest[0].SortKey++;", "PEF021")]
    [InlineData("if (items is [_, .. var rest]) Array.Reverse(rest);", "")]
    [InlineData("var list = items.ToList(); if (list is [_, .. var rest] && rest.Count > 0) rest[0].SortKey++;", "PEF021")]
    [InlineData("var list = items.ToList(); if (list is [_, .. var rest] && rest.Count > 0) rest[0] = new();", "")]
    [InlineData("var other = " + Sorted + ".ToArray(); if (other is [var first, ..]) first.SortKey++;", "")]
    public async Task ListPatternElementOrigins(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Recursive patterns preserve property, field and positional aliases")]
    [InlineData("var holder = new { Model = items[0] }; if (holder is { Model: var model }) model.SortKey++;", "PEF021")]
    [InlineData("var holder = new { Inner = new { Model = items[0] } }; if (holder is { Inner.Model: var model }) model.SortKey++;", "PEF021")]
    [InlineData("var holder = new Holder { Model = items[0] }; if (holder is { Model: var model }) model.SortKey++;", "PEF021")]
    [InlineData("if (items is [{ Details: var details }, ..]) details.SortKey++;", "PEF021")]
    [InlineData("if (items[0] is (var model, _)) model.SortKey++;", "PEF021")]
    [InlineData("var holder = new { Model = new HeroReadModel() }; if (holder is { Model: var model }) model.SortKey++;", "")]
    public async Task RecursivePatternAliases(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected, """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public HeroDetails Details { get; } = new();
                public void Deconstruct(out HeroReadModel model, out int key) { model = this; key = SortKey; }
            }
            internal sealed class HeroDetails { public int SortKey { get; set; } }
            internal sealed class Holder { public HeroReadModel Model = new(); }
            """);
    }

    [Fact(DisplayName = "A mapped element returned from a property pattern keeps its projection evidence")]
    public async Task RecursivePatternMappedReturn()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel Read()
            {
                var holder = new { Model = {{Project}}.First() };
                return holder switch { { Model: var model } => model, _ => throw new InvalidOperationException() };
            }
            """, "");
    }

    [Theory(DisplayName = "List patterns evaluate source length, indexer and slice members")]
    [InlineData("_ = new TouchList(items[0]) is [var first];", "_model.SortKey++; return 1;", "", "", "PEF021")]
    [InlineData("_ = new TouchList(items[0]) is [1];", "return 1;", "_model.SortKey++;", "", "PEF021")]
    [InlineData("_ = new TouchList(items[0]) is not [1];", "return 1;", "_model.SortKey++;", "", "PEF021")]
    [InlineData("_ = new TouchList(items[0]) is [not 1];", "return 1;", "_model.SortKey++;", "", "PEF021")]
    [InlineData("_ = new TouchList(items[0]) is [1 or 2];", "return 1;", "_model.SortKey++;", "", "PEF021")]
    [InlineData("_ = new TouchList(items[0]) is [> 0 and < 3];", "return 1;", "_model.SortKey++;", "", "PEF021")]
    [InlineData("_ = new TouchList(items[0]) is [1, .. var rest];", "return 1;", "", "_model.SortKey++;", "PEF021")]
    [InlineData("_ = new TouchList(items[0]) is [1];", "return 0;", "_model.SortKey++;", "", "")]
    [InlineData("_ = new TouchList(items[0]) is [..];", "_model.SortKey++; return 1;", "", "", "")]
    [InlineData("_ = new TouchList(items[0]) is [_];", "return 1;", "_model.SortKey++;", "", "")]
    [InlineData("_ = new TouchList(items[0]) is [2, .. var rest];", "return 1;", "", "_model.SortKey++;", "")]
    [InlineData("_ = new TouchList(items[0]) is [2, .. var rest];", "return 1;", "if (Environment.TickCount != 0) return 2;", "_model.SortKey++;", "PEF021")]
    [InlineData("_ = new TouchList(items[0]) is [2, .. var rest];", "return 1;", "if (Environment.TickCount != 0) return 3;", "_model.SortKey++;", "")]
    [InlineData("_ = new TouchList(items[0]) is [2, .. var rest];", "return 1;", "if (Environment.TickCount >= 0) return Environment.TickCount;", "_model.SortKey++;", "PEF021")]
    [InlineData("_ = new TouchList(items[0]) is [1, ..];", "return 1;", "", "_model.SortKey++;", "")]
    [InlineData("_ = new TouchList(items[0]) is [1];", "return 1;", "", "", "")]
    [InlineData("_ = new TouchList(new HeroReadModel()) is [1];", "_model.SortKey++; return 1;", "_model.SortKey++;", "", "")]
    [InlineData("TouchList? list = null; _ = list is [1, .. var rest];", "_model.SortKey++; return 1;", "_model.SortKey++;", "_model.SortKey++;", "")]
    [InlineData("TouchList? list = DateTime.UtcNow.Ticks > 0 ? new TouchList(items[0]) : null; _ = list is [1];",
        "_model.SortKey++; return 1;", "", "", "PEF021")]
    [InlineData("try { _ = new TouchList(items[0]) is [1]; } catch (InvalidOperationException) { }",
        "_model.SortKey++; throw new InvalidOperationException();", "", "", "PEF021")]
    [InlineData("try { _ = new TouchList(items[0]) is [1]; } catch (InvalidOperationException) { }",
        "return 1;", "_model.SortKey++; throw new InvalidOperationException();", "", "PEF021")]
    [InlineData("try { _ = new TouchList(items[0]) is [1, .. var rest]; } catch (InvalidOperationException) { }",
        "return 1;", "", "_model.SortKey++; throw new InvalidOperationException();", "PEF021")]
    [InlineData("static bool Match(TouchList list) => list is [1]; try { _ = Match(new TouchList(items[0])); } catch (InvalidOperationException) { }",
        "_model.SortKey++; throw new InvalidOperationException();", "", "", "PEF021")]
    [InlineData("static bool Match(int[] values) => values is [1]; var values = new int[] { 1 }; try { _ = Match(values); } catch (InvalidOperationException) { }",
        "return 1;", "", "", "")]
    [InlineData("static bool Match(IReadOnlyList<int> values) => values is [1]; var values = new int[] { 1 }; try { _ = Match(values); } catch (InvalidOperationException) { }",
        "return 1;", "", "", "")]
    [InlineData("try { _ = ((IReadOnlyList<int>)(object)new TouchList(items[0])) is [1]; } catch (InvalidCastException) { }",
        "_model.SortKey++; return 1;", "", "", "")]
    public async Task ListPatternAccessorEffects(string operation, string count, string indexer, string slice, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed class TouchList
            {
                private readonly HeroReadModel _model;
                public TouchList(HeroReadModel model) => _model = model;
                public int Count { get { {{count}} } }
                public int this[int index] { get { {{indexer}} return 1; } }
                public TouchList Slice(int start, int length) { {{slice}} return this; }
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "A captured list slice aliases its elements and keeps an independent list separate")]
    [InlineData("items.ToList()", "PEF021")]
    [InlineData("new List<HeroReadModel> { new() }", "")]
    [InlineData("items.AsSpan()", "PEF021", "Length")]
    [InlineData("new[] { new HeroReadModel() }.AsSpan()", "", "Length")]
    public async Task BoundListSliceContents(string source, string expected, string size = "Count")
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var list = {{source}};
                if (list is [.. var contents] && contents.{{size}} > 0)
                {
                    contents[0].SortKey++;
                }

                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Fact(DisplayName = "A range indexer from metadata can supply a slice independently of the returned query")]
    public async Task MetadataRangeIndexerSlice()
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            using System;
            namespace Sample.External;
            public sealed class SliceView
            {
                public int Length => 1;
                public int this[int index] => 1;
                public SliceView this[Range range] => this;
            }
            """);
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(Sample.External.SliceView view)
            {
                var items = {{Sorted}}.ToArray();
                _ = view is [.. var slice] && slice.Length > 0;
                return items;
            }
            """, "", references: reference);
    }
}
