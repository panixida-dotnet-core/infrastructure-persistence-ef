namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Packed string formatting reads the current array elements")]
    [InlineData("object[] values = [new object()]; values[0] = new Touch(); _ = string.Concat(values);", "PEF021")]
    [InlineData("object[] values = { new object() }; var alias = values; alias[0] = new Touch(); _ = string.Concat(values);", "PEF021")]
    [InlineData("object[] values = { new Touch() }; values[0] = new object(); _ = string.Concat(values);", "")]
    [InlineData("object[] values = { new object(), new object() }; values[1] = new Touch(); _ = string.Format(\"{1}\", values);", "PEF021")]
    [InlineData("object[] values = { new object(), new object() }; values[1] = new Touch(); _ = string.Format(\"{0}\", values);", "")]
    [InlineData("var values = new object[2]; values[1] = new Touch(); _ = string.Format(\"{1}\", values);", "PEF021")]
    [InlineData("var values = new object[2]; values[choice ? 0 : 1] = new Touch(); _ = string.Format(\"{1}\", values);", "PEF021")]
    [InlineData("var values = new object[length]; values[0] = new Touch(); _ = string.Concat(values);", "PEF021")]
    [InlineData("var values = new object[1]; try { values[-1] = new Touch(); } catch (IndexOutOfRangeException) { } _ = string.Concat(values);", "")]
    [InlineData("var values = new object[1]; try { values[1] = new Touch(); } catch (IndexOutOfRangeException) { } _ = string.Concat(values);", "")]
    [InlineData("var values = (object[])new string[1]; _ = string.Format(\"{0}\", values);", "")]
    public async Task CurrentPackedFormattingValues(string operation, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice, int length)
            {
                var items = {{Sorted}}.ToArray();
                Holder.Model = items[0];
                {{operation}}
                return items;
            }
            """, expected, """
            internal static class Holder { internal static HeroReadModel Model = null!; }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed class Touch
            {
                public override string ToString() { Holder.Model.SortKey = int.MaxValue; return "touch"; }
            }
            """);
    }
}
