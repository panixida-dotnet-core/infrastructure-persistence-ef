namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Dynamic invocations conservatively account for exposed query values")]
    [InlineData("((dynamic)items[0]).MoveToEnd();", "PEF021")]
    [InlineData("dynamic first = items[0]; first.MoveToEnd();", "PEF021")]
    [InlineData("dynamic collection = items; collection[0].MoveToEnd();", "PEF021")]
    [InlineData("dynamic collection = items; collection.SetValue(new HeroReadModel(), 0);", "PEF021,PEF022")]
    [InlineData("dynamic helper = new Helper(); helper.Edit(items[0]);", "PEF021")]
    [InlineData("dynamic helper = new Helper(); helper.Edit(new HeroReadModel());", "")]
    [InlineData("dynamic helper = new Helper(); helper.Overwrite(items);", "PEF021,PEF022")]
    [InlineData("dynamic helper = new Helper(); helper.Replace(ref items);", "PEF021,PEF022")]
    [InlineData("dynamic callback = (Action<HeroReadModel>)(model => model.MoveToEnd()); callback(items[0]);", "PEF021")]
    [InlineData("((dynamic)new HeroReadModel()).MoveToEnd();", "")]
    public async Task DynamicInvocationEffects(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{statements}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public void MoveToEnd() => SortKey = int.MaxValue;
            }
            internal sealed class Helper
            {
                public void Edit(HeroReadModel model) => model.MoveToEnd();
                public void Overwrite(HeroReadModel[] values) => values[0] = new();
                public void Replace(ref HeroReadModel[] values) => values = [new()];
            }
            """);
    }

    [Theory(DisplayName = "Dynamic writes invalidate ordering on the actual receiver and contents on an indexed collection")]
    [InlineData("((dynamic)items[0]).SortKey = int.MaxValue;", "PEF021")]
    [InlineData("dynamic model = items[0]; model.SortKey += int.MaxValue;", "PEF021")]
    [InlineData("dynamic model = items[0]; model.SortKey++;", "PEF021")]
    [InlineData("dynamic collection = items; collection[0].SortKey = int.MaxValue;", "PEF021")]
    [InlineData("dynamic collection = items; collection[0] = new HeroReadModel();", "PEF021,PEF022")]
    [InlineData("dynamic model = items[0]; model[0] = int.MaxValue;", "PEF021")]
    [InlineData("dynamic model = items[0]; model.SortKey = Replace(); int Replace() { model = new HeroReadModel(); return int.MaxValue; }", "PEF021")]
    [InlineData("dynamic model = new HeroReadModel(); model.SortKey = int.MaxValue;", "")]
    [InlineData("dynamic collection = new HeroReadModel[1]; collection[0] = new HeroReadModel();", "")]
    [InlineData("dynamic model = items[0]; _ = model.SortKey;", "")]
    public async Task DynamicAssignmentEffects(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{statements}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public int this[int index] { set => SortKey = value; }
            }
            """);
    }

    [Theory(DisplayName = "Dynamically dispatched operators invalidate evidence exposed by their evaluated operands")]
    [InlineData("_ = ((dynamic)items[0]) + 1;", "PEF021")]
    [InlineData("_ = 1 + ((dynamic)items[0]);", "PEF021")]
    [InlineData("_ = -((dynamic)items[0]);", "PEF021")]
    [InlineData("dynamic model = items[0]; model += 1;", "PEF021")]
    [InlineData("dynamic model = items[0]; model++;", "PEF021")]
    [InlineData("dynamic model = items[0]; _ = model + Replace(); int Replace() { model = new HeroReadModel(); return 1; }", "PEF021")]
    [InlineData("_ = (int)((dynamic)items[0]);", "PEF021")]
    [InlineData("_ = (HeroReadModel)((dynamic)items[0]);", "")]
    [InlineData("_ = (object)((dynamic)items[0]);", "")]
    [InlineData("_ = ((dynamic)new HeroReadModel()) + 1;", "")]
    public async Task DynamicOperatorEffects(string statement, string expected)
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
                public static explicit operator int(HeroReadModel model) => model.SortKey = int.MaxValue;
                public static HeroReadModel operator +(HeroReadModel model, int value) { model.SortKey = value; return model; }
                public static HeroReadModel operator +(int value, HeroReadModel model) => model + value;
                public static int operator -(HeroReadModel model) => model.SortKey = int.MinValue;
                public static HeroReadModel operator ++(HeroReadModel model) { model.SortKey++; return model; }
            }
            """);
    }

    [Theory(DisplayName = "Dynamic reads observe an actual source getter and retain plain field and property behavior")]
    [InlineData("_ = ((dynamic)items[0]).Touch;", "SortKey = int.MaxValue;", "PEF021")]
    [InlineData("dynamic model = items[0]; _ = model.Touch;", "SortKey++;", "PEF021")]
    [InlineData("dynamic holder = new Holder { Model = items[0] }; _ = holder.Model.Touch;", "SortKey++;", "PEF021")]
    [InlineData("_ = ((dynamic)items[0]).Touch;", "_ = SortKey;", "")]
    [InlineData("_ = ((dynamic)items[0]).SortKey;", "SortKey++;", "")]
    [InlineData("_ = ((dynamic)items[0]).Label;", "SortKey++;", "")]
    [InlineData("dynamic text = new System.Text.StringBuilder(16); _ = text.Length;", "SortKey++;", "")]
    [InlineData("_ = ((dynamic)new HeroReadModel()).Touch;", "SortKey++;", "")]
    [InlineData("try { _ = ((dynamic)items[0]).Touch; } catch { }", "if (Environment.TickCount != 0) { SortKey++; throw new Exception(); }", "PEF021")]
    public async Task DynamicGetterEffects(string statement, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{statement}}
                return items;
            }
            """, expected, $$"""
            internal sealed class Holder { public required HeroReadModel Model { get; init; } }
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public readonly string Label = "hero";
                public int Touch { get { {{effect}} return SortKey; } }
            }
            """);
    }
}
