namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Collection expressions apply the available partial Add implementation")]
    [InlineData("", "")]
    [InlineData("partial void Add(HeroReadModel model) => model.SortKey++;", "PEF021")]
    public async Task CollectionExpressionPartialAdd(string implementation, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                Inbox.Store(items[0]);
                return items;
            }
            """, expected, $$"""
            internal sealed partial class Inbox : IEnumerable<HeroReadModel>
            {
                internal static void Store(HeroReadModel model) { Inbox inbox = [model]; }
                partial void Add(HeroReadModel model);
                {{implementation}}
                public IEnumerator<HeroReadModel> GetEnumerator() => Enumerable.Empty<HeroReadModel>().GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "A collection expression targeting a set retains mapping without inheriting ordering")]
    [InlineData("SortedSet", Sorted, "PEF021")]
    [InlineData("HashSet", Sorted, "PEF021")]
    [InlineData("SortedSet", "new[] { new HeroReadModel() }", "PEF021,PEF022")]
    [InlineData("List", Sorted, "")]
    public async Task CollectionExpressionTargetOrdering(string type, string source, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ {type}<HeroReadModel> items = [.. {source}]; return items.ToArray(); }}", expected);
    }

    [Theory(DisplayName = "Collection expressions apply default comparer effects when inserting elements")]
    [InlineData("HashSet<HeroReadModel> set = [items[0]];", "SortKey = int.MaxValue;", "", "", "PEF021")]
    [InlineData("HashSet<HeroReadModel> set = [.. items];", "SortKey++;", "", "", "PEF021")]
    [InlineData("HashSet<HeroReadModel> set = [.. new[] { items[0] }];", "SortKey++;", "", "", "PEF021")]
    [InlineData("HashSet<HeroReadModel> set = [];", "SortKey++;", "", "", "")]
    [InlineData("HashSet<HeroReadModel> set = [.. Array.Empty<HeroReadModel>()];", "SortKey++;", "", "", "")]
    [InlineData("HashSet<HeroReadModel> set = [new HeroReadModel()];", "SortKey++;", "", "", "")]
    [InlineData("List<HeroReadModel> list = [items[0]];", "SortKey++;", "", "", "")]
    [InlineData("HashSet<HeroReadModel> set = [items[0]];", "", "SortKey++;", "", "")]
    [InlineData("HashSet<HeroReadModel> set = [items[0], new HeroReadModel()];", "", "SortKey++;", "", "PEF021")]
    [InlineData("SortedSet<HeroReadModel> set = [items[0]];", "", "", "SortKey++;", "")]
    [InlineData("SortedSet<HeroReadModel> set = [items[0], new HeroReadModel()];", "", "", "SortKey++;", "")]
    [InlineData("SortedSet<HeroReadModel> set = [new HeroReadModel(), items[0]];", "", "", "SortKey++;", "PEF021")]
    [InlineData("SortedSet<HeroReadModel> set = [items[0], new HeroReadModel()];", "", "", "other!.SortKey++;", "PEF021")]
    [InlineData("SortedSet<HeroReadModel> set = [.. new[] { items[0] }];", "", "", "SortKey++;", "")]
    [InlineData("SortedSet<HeroReadModel> set = [.. items];", "", "", "SortKey++;", "PEF021")]
    [InlineData("HashSet<HeroReadModel> set = []; set.Add(items[0]);", "SortKey++;", "", "", "PEF021")]
    [InlineData("HashSet<HeroReadModel> set = [items[0]]; _ = Enumerable.Contains(set, new HeroReadModel());", "", "SortKey++;", "", "PEF021")]
    [InlineData("try { HashSet<HeroReadModel> set = [items[0]]; } catch (InvalidOperationException) { }",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "", "", "PEF021")]
    public async Task CollectionExpressionComparerEffects(string operation, string hash, string equals, string compare, string expected)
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

    [Theory(DisplayName = "Collection expressions analyze a bound source collection builder")]
    [InlineData("TouchSequence value = [1];", "Holder.Model.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("TouchSequence value = [];", "Holder.Model.SortKey++;", "PEF021")]
    [InlineData("TouchSequence value = [.. new[] { 1 }];", "Holder.Model.SortKey++;", "PEF021")]
    [InlineData("TouchSequence value = [1];", "_ = Holder.Model.SortKey;", "")]
    [InlineData("Holder.Model = new HeroReadModel(); TouchSequence value = [1];", "Holder.Model.SortKey++;", "")]
    [InlineData("try { TouchSequence value = [1]; } catch (InvalidOperationException) { }",
        "if (Holder.Model.SortKey >= 0) { Holder.Model.SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    [InlineData("TouchSequence value = [1];", "", "PEF021", "static TouchBuilder() { Holder.Model.SortKey++; }")]
    public async Task CollectionBuilderEffects(string statement, string effect, string expected, string initializer = "")
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                Holder.Model = items[0];
                {{statement}}
                return items;
            }
            """, expected, $$"""
            [System.Runtime.CompilerServices.CollectionBuilder(typeof(TouchBuilder), nameof(TouchBuilder.Create))]
            internal sealed class TouchSequence : IEnumerable<int>
            {
                public IEnumerator<int> GetEnumerator() => Enumerable.Empty<int>().GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal static class TouchBuilder
            {
                {{initializer}}
                public static TouchSequence Create(ReadOnlySpan<int> items) { {{effect}} return new TouchSequence(); }
            }
            internal static class Holder { internal static HeroReadModel Model = null!; }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Source collection builders receive the captured element origins")]
    [InlineData("items[0]", "PEF021")]
    [InlineData(".. items", "PEF021")]
    [InlineData("new HeroReadModel()", "")]
    public async Task CollectionBuilderElementEffects(string elements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                TouchSequence value = [{{elements}}];
                return items;
            }
            """, expected, """
            [System.Runtime.CompilerServices.CollectionBuilder(typeof(TouchBuilder), nameof(TouchBuilder.Create))]
            internal sealed class TouchSequence : IEnumerable<HeroReadModel>
            {
                public IEnumerator<HeroReadModel> GetEnumerator() => Enumerable.Empty<HeroReadModel>().GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal static class TouchBuilder
            {
                public static TouchSequence Create(ReadOnlySpan<HeroReadModel> items)
                {
                    items[0].SortKey++;
                    return new TouchSequence();
                }
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Collection expressions execute source constructors before evaluating elements")]
    [InlineData("TouchCollection values = [1];", "public TouchCollection() { Holder.Model.SortKey++; }", "", "PEF021")]
    [InlineData("TouchCollection values = [];", "public TouchCollection() { Holder.Model.SortKey++; }", "", "PEF021")]
    [InlineData("TouchCollection values = [.. new[] { 1 }];", "", "private readonly int _state = Holder.Mutate();", "PEF021")]
    [InlineData("TouchCollection values = [Switch()];", "public TouchCollection() { Holder.Model.SortKey++; }", "", "PEF021")]
    [InlineData("Holder.Model = new HeroReadModel(); TouchCollection values = [1];", "public TouchCollection() { Holder.Model.SortKey++; }", "", "")]
    [InlineData("try { TouchCollection values = [1]; } catch (InvalidOperationException) { }",
        "public TouchCollection() { if (Holder.Model.SortKey >= 0) { Holder.Model.SortKey++; throw new InvalidOperationException(); } }", "", "PEF021")]
    public async Task CollectionExpressionSourceConstructorEffects(string operation, string constructor, string initializer, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                Holder.Model = items[0];
                int Switch() { Holder.Model = new HeroReadModel(); return 1; }
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed class TouchCollection : IEnumerable<int>
            {
                {{constructor}}
                {{initializer}}
                public void Add(int value) { }
                public IEnumerator<int> GetEnumerator() => Enumerable.Empty<int>().GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal static class Holder
            {
                internal static HeroReadModel Model = null!;
                internal static int Mutate() => ++Model.SortKey;
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Collection expression insertions follow the bound Add overload")]
    [InlineData("TouchCollection values = [1];", "Holder.Model.SortKey = int.MaxValue;", "", "PEF021")]
    [InlineData("TouchCollection values = [.. new[] { 1 }];", "Holder.Model.SortKey++;", "", "PEF021")]
    [InlineData("TouchCollection values = [];", "Holder.Model.SortKey++;", "", "")]
    [InlineData("TouchCollection values = [.. Array.Empty<int>()];", "Holder.Model.SortKey++;", "", "")]
    [InlineData("TouchCollection values = [1.0];", "Holder.Model.SortKey++;", "", "", "double")]
    [InlineData("TouchCollection values = [1.0];", "", "Holder.Model.SortKey++;", "PEF021", "double")]
    [InlineData("TouchCollection values = [1];", "Holder.Model.SortKey++;", "", "PEF021", "double")]
    [InlineData("TouchCollection values = [.. new[] { 1.0 }];", "", "Holder.Model.SortKey++;", "PEF021", "double")]
    [InlineData("InheritedCollection values = [1];", "Holder.Model.SortKey++;", "", "")]
    [InlineData("InheritedCollection values = [.. items.Select(item => { item.SortKey++; return 1; })];", "", "", "PEF021")]
    [InlineData("TouchCollection values = [1, Switch()];", "Holder.Model.SortKey++;", "", "PEF021")]
    [InlineData("Holder.Model = new HeroReadModel(); TouchCollection values = [1];", "Holder.Model.SortKey++;", "", "")]
    [InlineData("try { TouchCollection values = [1]; } catch (InvalidOperationException) { }", "if (Holder.Model.SortKey >= 0) { Holder.Model.SortKey++; throw new InvalidOperationException(); }", "", "PEF021")]
    public async Task CollectionExpressionInsertionEffects(string operation, string integral, string real, string expected, string element = "int")
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                Holder.Model = items[0];
                int Switch() { Holder.Model = new HeroReadModel(); return 1; }
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed class TouchCollection : IEnumerable<{{element}}>
            {
                public void Add(int value) { {{integral}} }
                public void Add(double value) { {{real}} }
                public IEnumerator<{{element}}> GetEnumerator() => Enumerable.Empty<{{element}}>().GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal sealed class InheritedCollection : List<int>;
            internal static class Holder { internal static HeroReadModel Model = null!; }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Collection expression insertions bind generic extension Add arguments")]
    [InlineData("T", "T", "items[0]", "PEF021")]
    [InlineData("T, TValue", "TValue", "items[0]", "PEF021")]
    [InlineData("T, TValue", "TValue", ".. items", "PEF021")]
    [InlineData("T, TValue", "TValue", "new HeroReadModel()", "")]
    public async Task CollectionExpressionExtensionInsertion(string parameters, string valueType, string elements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                TouchCollection<HeroReadModel> values = [{{elements}}];
                return items;
            }
            """, expected, $$"""
            internal sealed class TouchCollection<T> : IEnumerable<T>
            {
                public IEnumerator<T> GetEnumerator() => Enumerable.Empty<T>().GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal static class InsertionExtensions
            {
                public static void Add<{{parameters}}>(this TouchCollection<T> collection, {{valueType}} value)
                {
                    if (value is HeroReadModel model) model.SortKey++;
                }
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Collection insertion binds null elements to the applicable overload")]
    [InlineData("null", "PEF021")]
    [InlineData("(string?)null", "PEF021")]
    [InlineData("(object?)null", "")]
    [InlineData(".. new string?[] { null }", "PEF021")]
    public async Task CollectionExpressionNullInsertion(string elements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                TouchCollection.Model = items[0];
                TouchCollection values = [{{elements}}];
                return items;
            }
            """, expected, """
            internal sealed class TouchCollection : IEnumerable<object?>
            {
                internal static HeroReadModel Model = null!;
                public void Add(string? value) => Model.SortKey++;
                public void Add(object? value) { }
                public IEnumerator<object?> GetEnumerator() => Enumerable.Empty<object?>().GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }
}
