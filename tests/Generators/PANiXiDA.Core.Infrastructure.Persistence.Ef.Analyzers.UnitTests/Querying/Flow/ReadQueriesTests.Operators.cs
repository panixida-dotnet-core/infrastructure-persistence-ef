namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Source operators preserve effects and results from the actual operands")]
    [InlineData("_ = (int)items[0]; return items;", "PEF021")]
    [InlineData("_ = (long)items[0]; return items;", "")]
    [InlineData("_ = -items[0]; return items;", "PEF021")]
    [InlineData("_ = 1 + items[0]; return items;", "PEF021")]
    [InlineData("var item = items[0]; item += 1; return items;", "PEF021")]
    [InlineData("var item = items[0]; item++; return items;", "PEF021")]
    [InlineData("((HeroReadModel)items.ToArray()).SortKey++; return items;", "PEF021")]
    [InlineData("return (List<HeroReadModel>)(ReadResult)items;", "PEF021,PEF022")]
    public async Task SourceOperatorEffects(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read() { var items = {{Sorted}}.ToList(); {{statements}} }
            """, expected, """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public static explicit operator int(HeroReadModel model) => model.SortKey = int.MaxValue;
                public static explicit operator long(HeroReadModel model) => model.SortKey;
                public static explicit operator HeroReadModel(HeroReadModel[] models) => models[0];
                public static int operator -(HeroReadModel model) => model.SortKey = int.MinValue;
                public static int operator +(int key, HeroReadModel model) => model.SortKey = key;
                public static HeroReadModel operator +(HeroReadModel model, int key) { model.SortKey = key; return model; }
                public static HeroReadModel operator ++(HeroReadModel model) { model.SortKey++; return model; }
            }
            internal sealed class ReadResult
            {
                public static explicit operator ReadResult(List<HeroReadModel> models) => new();
                public static explicit operator List<HeroReadModel>(ReadResult result) => [];
            }
            """);
    }

    [Theory(DisplayName = "Instance operators can mutate the elements of the returned sequence")]
    [InlineData("var item = items[0]; item += 1;", "PEF021")]
    [InlineData("var item = items[0]; ++item;", "PEF021")]
    [InlineData("var item = items[0]; item++;", "PEF021")]
    [InlineData("var item = new HeroReadModel(); item += 1;", "")]
    [InlineData("var item = new HeroReadModel(); ++item;", "")]
    public async Task InstanceOperatorEffects(string statement, string expected)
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
                public void operator +=(int offset) => SortKey += offset;
                public void operator ++() => SortKey++;
            }
            """);
    }

    [Theory(DisplayName = "Mutable struct operators distinguish an array element from a copied value")]
    [InlineData("items[0] += 1;", "PEF021")]
    [InlineData("++items[0];", "PEF021")]
    [InlineData("ref var item = ref items[0]; item++;", "PEF021")]
    [InlineData("--items[0];", "")]
    [InlineData("var item = items[0]; item += 1;", "")]
    [InlineData("var item = new HeroReadModel(); ++item;", "")]
    public async Task StructInstanceOperatorEffects(string statement, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{statement}}
                return items;
            }
            """, expected, """
            internal partial record struct HeroReadModel
            {
                public int SortKey { get; set; }
                public void operator +=(int offset) => SortKey += offset;
                public void operator ++() => SortKey++;
                public void operator --() { }
            }
            """, modelDeclaration: "partial record struct");
    }

    [Theory(DisplayName = "Lifted read-model operations invoke the underlying method only for present operands")]
    [InlineData("_ = known + known;", "PEF021")]
    [InlineData("_ = known + missing;", "")]
    [InlineData("_ = missing + known;", "")]
    [InlineData("known += missing;", "")]
    [InlineData("known += known;", "PEF021")]
    [InlineData("_ = -known;", "PEF021")]
    [InlineData("_ = -missing;", "")]
    [InlineData("_ = known++;", "PEF021")]
    [InlineData("_ = ++known;", "PEF021")]
    [InlineData("_ = missing++;", "")]
    [InlineData("_ = (int?)known;", "PEF021")]
    [InlineData("_ = (int?)missing;", "")]
    [InlineData("_ = -new Operand(items[0]);", "PEF021")]
    [InlineData("var value = new Operand(items[0]); Operand? copy = value; value = new Operand(new HeroReadModel()); _ = -copy;", "PEF021")]
    public async Task LiftedModelEffects(string operation, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                Operand? known = new Operand(items[0]);
                Operand? missing = null;
                {{operation}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal readonly struct Operand
            {
                public readonly HeroReadModel Model;

                public Operand(HeroReadModel model) => Model = model;

                public static Operand operator +(Operand left, Operand right)
                {
                    left.Model.SortKey++;
                    return left;
                }

                public static Operand operator -(Operand value)
                {
                    value.Model.SortKey++;
                    return value;
                }

                public static Operand operator ++(Operand value)
                {
                    value.Model.SortKey++;
                    return value;
                }

                public static explicit operator int(Operand value) => ++value.Model.SortKey;
            }
            """);
    }

    [Theory(DisplayName = "Lifted operators read synthesized but respect explicitly initialized positional record properties")]
    [InlineData("", "PEF021")]
    [InlineData("public HeroReadModel Model { get; } = new();", "")]
    public async Task LiftedRecordProperties(string property, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                Operand? value = new Operand(items[0]);
                _ = -value;
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal readonly record struct Operand(HeroReadModel Model)
            {
                {{property}}

                public static Operand operator -(Operand value)
                {
                    value.Model.SortKey++;
                    return value;
                }
            }
            """);
    }
}
