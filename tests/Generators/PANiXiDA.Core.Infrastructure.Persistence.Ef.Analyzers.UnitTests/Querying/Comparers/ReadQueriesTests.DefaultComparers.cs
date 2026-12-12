namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Default equality dispatch observes source hash and equality callbacks")]
    [InlineData("_ = items.Distinct().ToArray();", "SortKey++;", "", "PEF021")]
    [InlineData("_ = items.Distinct();", "SortKey++;", "", "")]
    [InlineData("_ = items.Distinct(null).ToArray();", "SortKey++;", "", "PEF021")]
    [InlineData("var comparer = EqualityComparer<HeroReadModel>.Default; _ = items.Distinct(comparer).ToArray();", "SortKey++;", "", "PEF021")]
    [InlineData("_ = items.Distinct(EqualityComparer<HeroReadModel>.Create((left, right) => ReferenceEquals(left, right), _ => 0)).ToArray();", "SortKey++;", "", "")]
    [InlineData("_ = items.ToHashSet();", "SortKey++;", "", "PEF021")]
    [InlineData("_ = items.Contains(new HeroReadModel());", "SortKey++;", "", "")]
    [InlineData("_ = items.Contains(new HeroReadModel());", "", "SortKey++;", "PEF021")]
    [InlineData("_ = Enumerable.SequenceEqual(items, new[] { new HeroReadModel() });", "", "SortKey++;", "PEF021")]
    [InlineData("_ = items.Distinct().ToArray();", "", "", "")]
    public async Task DefaultEqualityComparerEffects(string operation, string hash, string equals, string expected)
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
            """);
    }

    [Theory(DisplayName = "Direct default comparer calls dispatch to the actual evaluated operands")]
    [InlineData("_ = EqualityComparer<HeroReadModel>.Default.GetHashCode(items[0]);", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = EqualityComparer<HeroReadModel>.Default.GetHashCode(obj: items[0]);", "SortKey++;", "", "", "PEF021")]
    [InlineData("IEqualityComparer<HeroReadModel> comparer = EqualityComparer<HeroReadModel>.Default; _ = comparer.GetHashCode(items[0]);",
        "SortKey++;", "", "", "PEF021")]
    [InlineData("Func<HeroReadModel, int> hash = EqualityComparer<HeroReadModel>.Default.GetHashCode; _ = hash(items[0]);",
        "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = EqualityComparer<(HeroReadModel, int)>.Default.GetHashCode((items[0], 0));", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = EqualityComparer<HeroReadModel>.Default.Equals(items[0], items[1]);", "", "SortKey++;", "", "PEF021")]
    [InlineData("_ = EqualityComparer<HeroReadModel>.Default.Equals(y: items[0], x: new HeroReadModel());", "", "other!.SortKey++;", "", "PEF021")]
    [InlineData("_ = Comparer<HeroReadModel>.Default.Compare(items[0], items[1]);", "", "", "SortKey++;", "PEF021")]
    [InlineData("IComparer<HeroReadModel> comparer = Comparer<HeroReadModel>.Default; _ = comparer.Compare(items[0], items[1]);",
        "", "", "SortKey++;", "PEF021")]
    [InlineData("_ = EqualityComparer<HeroReadModel>.Default.Equals(items[0], null);", "", "SortKey++;", "", "")]
    [InlineData("_ = Comparer<HeroReadModel>.Default.Compare(items[0], null);", "", "", "SortKey++;", "")]
    [InlineData("_ = EqualityComparer<HeroReadModel>.Default.GetHashCode(new HeroReadModel());", "SortKey++;", "", "", "")]
    [InlineData("_ = EqualityComparer<HeroReadModel>.Default.GetHashCode(items[0]);", "_ = SortKey;", "", "", "")]
    [InlineData("_ = EqualityComparer<HeroReadModel>.Create(ReferenceEquals, _ => 0).GetHashCode(items[0]);", "SortKey++;", "", "", "")]
    [InlineData("try { _ = EqualityComparer<HeroReadModel>.Default.GetHashCode(items[0]); } catch (InvalidOperationException) { }",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "", "", "PEF021")]
    public async Task DirectDefaultComparerEffects(string operation, string hash, string equals, string compare, string expected)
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

    [Theory(DisplayName = "Set constructors observe source methods used by default comparers")]
    [InlineData("_ = new HashSet<HeroReadModel>(items);", "SortKey++;", "", "PEF021")]
    [InlineData("_ = new HashSet<HeroReadModel>(items, null);", "SortKey++;", "", "PEF021")]
    [InlineData("_ = new HashSet<HeroReadModel>(items, EqualityComparer<HeroReadModel>.Default);", "SortKey++;", "", "PEF021")]
    [InlineData("_ = new HashSet<HeroReadModel>(items, EqualityComparer<HeroReadModel>.Create((left, right) => ReferenceEquals(left, right), _ => 0));", "SortKey++;", "", "")]
    [InlineData("_ = new HashSet<HeroReadModel>(Array.Empty<HeroReadModel>());", "SortKey++;", "", "")]
    [InlineData("_ = new HashSet<HeroReadModel>(new[] { items[0] });", "SortKey++;", "", "PEF021")]
    [InlineData("_ = new SortedSet<HeroReadModel>(items);", "", "SortKey++;", "PEF021")]
    [InlineData("_ = new SortedSet<HeroReadModel>(new[] { items[0] });", "", "SortKey++;", "")]
    [InlineData("_ = new SortedSet<HeroReadModel>(items, Comparer<HeroReadModel>.Create((_, _) => 0));", "", "SortKey++;", "")]
    public async Task DefaultConstructorComparers(string operation, string hash, string compare, string expected)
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
                int IComparable<HeroReadModel>.CompareTo(HeroReadModel? other) { {{compare}} return 0; }
            }
            """);
    }

    [Theory(DisplayName = "Span replacement observes equality callbacks and their actual operands")]
    [InlineData("new[] { new Touch() }.AsSpan().Replace(new Touch(), new Touch());", "Holder.Model.SortKey++;", "PEF021")]
    [InlineData("new[] { new Touch() }.AsSpan().Replace(new Touch { Model = items[0] }, new Touch());",
        "if (Model is { } model) model.SortKey++;", "PEF021")]
    [InlineData("new[] { new Touch() }.AsSpan().Replace(new Touch(), new Touch { Model = items[0] });",
        "if (Model is { } model) model.SortKey++;", "")]
    [InlineData("new[] { new Touch() }.AsSpan().Replace(null!, new Touch());", "Holder.Model.SortKey++;", "")]
    [InlineData("Span<Touch>.Empty.Replace(new Touch(), new Touch());", "Holder.Model.SortKey++;", "")]
    [InlineData("new[] { new Touch { Model = items[0] } }.AsSpan().Replace(new Touch(), new Touch(), comparer: null);",
        "if (Model is { } model) model.SortKey++;", "PEF021")]
    [InlineData("new[] { new Touch() }.AsSpan().Replace(null!, new Touch(), EqualityComparer<Touch>.Create((_, _) => { items[0].SortKey++; return false; }));",
        "", "PEF021")]
    [InlineData("new[] { new Touch() }.AsSpan().Replace(new Touch(), new Touch(), EqualityComparer<Touch>.Create((_, _) => false));",
        "Holder.Model.SortKey++;", "")]
    [InlineData("new[] { new int[1] }.AsSpan().Replace(new int[1], new int[1], comparer: null);", "Holder.Model.SortKey++;", "")]
    [InlineData("((ReadOnlySpan<Touch>)new[] { new Touch() }).Replace(new Touch[1], new Touch { Model = items[0] }, new Touch());",
        "if (Model is { } model) model.SortKey++;", "PEF021")]
    [InlineData("try { ((ReadOnlySpan<Touch>)new[] { new Touch() }).Replace(Span<Touch>.Empty, new Touch(), new Touch()); } catch (ArgumentException) { }",
        "Holder.Model.SortKey++;", "")]
    [InlineData("try { new[] { new Touch() }.AsSpan().Replace(new Touch(), new Touch()); } catch (InvalidOperationException) { return items; } return "
        + Sorted + ".ToArray();", "if (Holder.Model.SortKey >= 0) { Holder.Model.SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    public async Task SpanReplacementEquality(string statements, string equality, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                Holder.Model = items[0];
                {{statements}}
                return items;
            }
            """, expected, $$"""
            internal static class Holder { internal static HeroReadModel Model = null!; }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed class Touch : IEquatable<Touch>
            {
                public HeroReadModel? Model { get; init; }
                public bool Equals(Touch? other) { {{equality}} return false; }
            }
            """);
    }
}
