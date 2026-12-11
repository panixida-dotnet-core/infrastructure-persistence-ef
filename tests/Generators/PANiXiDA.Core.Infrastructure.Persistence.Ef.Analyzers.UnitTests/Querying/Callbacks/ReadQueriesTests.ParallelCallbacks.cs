namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Synchronous parallel calls observe their callbacks before returning")]
    [InlineData("Parallel.Invoke(() => { query = " + Project + "; });", "PEF021")]
    [InlineData("Action[] actions = [() => { query = " + Project + "; }]; Parallel.Invoke(actions);", "PEF021")]
    [InlineData("Action[] actions = [() => { query = " + Project + "; }]; Parallel.Invoke([.. actions]);", "PEF021")]
    [InlineData("Action[] actions = [() => { query = " + Project + "; }]; Action[] group = [.. actions, () => { }]; Parallel.Invoke([.. group]);", "PEF021")]
    [InlineData("Action[] actions = [() => { query = " + Project + "; }]; Action[] group = [.. actions]; Parallel.Invoke([.. group, .. group]);", "PEF021")]
    [InlineData("Action[] actions = [() => { query = " + Project + "; }]; Action Reset() { actions = []; return () => { }; } Parallel.Invoke([.. actions, Reset()]);", "PEF021")]
    [InlineData("Action[] actions = []; Action Reset() { actions = [() => { query = " + Project + "; }]; return () => { }; } Parallel.Invoke([.. actions, Reset()]);", "")]
    [InlineData("Action[] actions = [() => { query = " + Project + "; }]; Action[] unused = [.. actions];", "")]
    [InlineData("Action action = () => { query = " + Project + "; }; Action[] actions = [action]; action = () => { }; Parallel.Invoke(actions);", "PEF021")]
    [InlineData("Parallel.Invoke(() => { query = " + Project + "; }, () => { });", "PEF021")]
    [InlineData("Parallel.Invoke(() => { }, () => { });", "")]
    [InlineData("Parallel.For(0, 2, _ => { query = " + Project + "; });", "PEF021")]
    [InlineData("Parallel.For(0, 0, _ => { query = " + Project + "; });", "")]
    [InlineData("Parallel.ForEach(new[] { 0, 1 }, _ => { query = " + Project + "; });", "PEF021")]
    [InlineData("var items = query.ToList(); Parallel.ForEach(items, item => item.SortKey++); query = items.AsQueryable();", "PEF021")]
    public async Task SynchronousParallelCallbacks(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var query = {{Sorted}};
                {{statements}}
                return query.ToArray();
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Parallel actions supplied by a caller do not affect an independent locally returned collection")]
    [InlineData("callbacks")]
    [InlineData("[.. callbacks]")]
    public async Task ExternalParallelActions(string actions)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(Action[] callbacks)
            {
                var result = {{Sorted}}.ToArray();
                Parallel.Invoke({{actions}});
                return result;
            }
            """, "");
    }
}
