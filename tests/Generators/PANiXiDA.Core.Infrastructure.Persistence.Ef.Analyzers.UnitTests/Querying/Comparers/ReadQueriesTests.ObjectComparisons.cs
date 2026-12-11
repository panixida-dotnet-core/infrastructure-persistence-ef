using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Static object equality dispatches to the first actual model when the identity and null checks fail")]
    [InlineData("_ = object.Equals(items[0], items[1]);", "SortKey = int.MaxValue;", "PEF021")]
    [InlineData("_ = object.Equals(objB: new HeroReadModel(), objA: items[0]);", "SortKey++;", "PEF021")]
    [InlineData("_ = object.Equals(new HeroReadModel(), items[0]);", "SortKey++;", "")]
    [InlineData("_ = object.Equals(new HeroReadModel(), items[0]);", "if (obj is HeroReadModel model) model.SortKey++;", "PEF021")]
    [InlineData("Func<object?, object?, bool> equals = object.Equals; _ = equals(items[0], items[1]);", "SortKey++;", "PEF021")]
    [InlineData("_ = object.Equals(items[0], null);", "SortKey++;", "")]
    [InlineData("_ = object.Equals(null, items[0]);", "SortKey++;", "")]
    [InlineData("object first = items[0]; object alias = first; _ = object.Equals(first, alias);", "SortKey++;", "")]
    [InlineData("object first = choice ? items[0] : items[1]; _ = object.Equals(first, first);", "SortKey++;", "")]
    [InlineData("object first = choice ? items[0] : items[1]; _ = object.Equals(first, items[0]);", "SortKey++;", "PEF021")]
    [InlineData("_ = object.Equals(unknown, unknown);", "SortKey++;", "")]
    [InlineData("_ = object.Equals(unknown, items[0]);", "SortKey++;", "PEF021")]
    [InlineData("_ = object.Equals(0, items[0]);", "SortKey++;", "")]
    [InlineData("_ = object.Equals(items[0], 0);", "SortKey++;", "PEF021")]
    [InlineData("var (left, _) = pair; _ = object.Equals(left, items[0]);", "SortKey++;", "PEF021")]
    [InlineData("_ = object.Equals(new object(), items[0]);", "SortKey++;", "")]
    [InlineData("_ = object.ReferenceEquals(items[0], items[1]);", "SortKey++;", "")]
    [InlineData("try { _ = object.Equals(items[0], items[1]); } catch { }",
        "if (Environment.TickCount != 0) { SortKey++; throw new Exception(); }", "PEF021")]
    [InlineData("try { _ = object.Equals(items[0], items[1]); } catch (InvalidOperationException) { }",
        "throw new InvalidOperationException();", "")]
    [InlineData("try { _ = object.Equals(items[0], items[1]); } catch (InvalidOperationException) { }",
        "SortKey++; throw new InvalidOperationException();", "PEF021")]
    public async Task StaticObjectEqualityEffects(string operation, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice, object? unknown, (object?, int) pair)
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial class HeroReadModel
            {
                public int SortKey { get; set; }
                public override bool Equals(object? obj) { {{effect}} return ReferenceEquals(this, obj); }
                public override int GetHashCode() => 0;
            }
            """, modelDeclaration: "sealed partial class");
    }

    [Theory(DisplayName = "Static object equality distinguishes separate boxes from repeated reads of one reference")]
    [InlineData("_ = object.Equals(value, value);", "PEF021")]
    [InlineData("object first = value; object second = value; _ = object.Equals(first, second);", "PEF021")]
    [InlineData("object first = value; _ = object.Equals(first, first);", "")]
    public async Task StaticObjectEqualityBoxing(string operation, string expected)
    {
        await AnalyzeAsync($$"""
            private static HeroReadModel _model = null!;

            private readonly struct Boxed
            {
                public override bool Equals(object? other) { _model.SortKey++; return other is Boxed; }
                public override int GetHashCode() => 0;
            }

            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _model = items[0];
                var value = new Boxed();
                {{operation}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Fact(DisplayName = "Static object equality follows the record bridge to a source equality implementation")]
    public async Task StaticObjectRecordEquality()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = object.Equals(items[0], items[1]);
                return items;
            }
            """, "PEF021", """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public bool Equals(HeroReadModel? other) { SortKey++; return ReferenceEquals(this, other); }
                public override int GetHashCode() => 0;
            }
            """);
    }

    [Theory(DisplayName = "An equality implementation outside the compilation can affect only exposed values")]
    [InlineData("items[0]", "PEF021")]
    [InlineData("new HeroReadModel()", "")]
    public async Task ReferencedObjectEquality(string argument, string expected)
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            namespace Sample.External;
            public sealed class ExternalComparer
            {
                public override bool Equals(object? other) => other is not null;
                public override int GetHashCode() => 0;
            }
            """);

        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = object.Equals(new Sample.External.ExternalComparer(), {{argument}});
                return items;
            }
            """, expected, references: reference);
    }

    [Theory(DisplayName = "Framework hash combination visits the actual argument values")]
    [InlineData("_ = HashCode.Combine(items[0]);", "SortKey++;", "PEF021")]
    [InlineData("_ = HashCode.Combine(0, items[0], 1);", "SortKey++;", "PEF021")]
    [InlineData("_ = HashCode.Combine(value2: items[0], value1: 0);", "SortKey++;", "PEF021")]
    [InlineData("Func<HeroReadModel, int> hash = HashCode.Combine; _ = hash(items[0]);", "SortKey++;", "PEF021")]
    [InlineData("_ = HashCode.Combine<object>(items[0]);", "SortKey++;", "PEF021")]
    [InlineData("_ = HashCode.Combine((items[0], 0));", "SortKey++;", "PEF021")]
    [InlineData("_ = HashCode.Combine((items[0], items));", "SortKey++;", "PEF021")]
    [InlineData("_ = HashCode.Combine((items, 0));", "SortKey++;", "")]
    [InlineData("_ = HashCode.Combine(items);", "SortKey++;", "")]
    [InlineData("var hash = new HashCode(); hash.Add(items[0]);", "SortKey++;", "PEF021")]
    [InlineData("var hash = new HashCode(); hash.Add(items[0], null);", "SortKey++;", "PEF021")]
    [InlineData("var hash = new HashCode(); hash.Add(items[0], EqualityComparer<HeroReadModel>.Create(ReferenceEquals, value => ++value.SortKey));", "", "PEF021")]
    [InlineData("var hash = new HashCode(); hash.Add(items[0], ReferenceEqualityComparer.Instance);", "SortKey++;", "")]
    [InlineData("var hash = new HashCode(); _ = hash.ToHashCode();", "SortKey++;", "")]
    [InlineData("_ = HashCode.Combine<HeroReadModel?>(null);", "SortKey++;", "")]
    [InlineData("_ = HashCode.Combine(new HeroReadModel());", "SortKey++;", "")]
    [InlineData("_ = HashCode.Combine(items[0]);", "_ = SortKey;", "")]
    [InlineData("try { _ = HashCode.Combine(items[0]); } catch (InvalidOperationException) { }",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    public async Task FrameworkHashCombinationEffects(string operation, string hash, string expected)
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
            }
            """);
    }
}
