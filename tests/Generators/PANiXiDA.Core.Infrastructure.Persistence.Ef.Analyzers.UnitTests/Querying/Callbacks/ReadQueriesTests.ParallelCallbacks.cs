namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Synchronous parallel calls observe their callbacks before returning")]
    [InlineData("Parallel.Invoke(() => { query = " + Project + "; });", "PEF021")]
    [InlineData("Action[] actions = [() => { query = " + Project + "; }]; Parallel.Invoke(actions);", "PEF021")]
    [InlineData("var actions = new Action[1]; actions[0] = () => { query = " + Project + "; }; Parallel.Invoke(actions);", "PEF021")]
    [InlineData("var actions = new Action[1]; var alias = actions; alias[0] = () => { query = " + Project + "; }; Parallel.Invoke(actions);", "PEF021")]
    [InlineData("Action[] actions = [() => { query = " + Project + "; }]; actions[0] = () => { }; Parallel.Invoke(actions);", "")]
    [InlineData("var actions = new Action[1]; actions[0] = () => { query = " + Project + "; throw new InvalidOperationException(); }; try { Parallel.Invoke(actions); } catch (AggregateException) { }", "PEF021")]
    [InlineData("Action[] actions = [() => { }, () => { }]; actions[choice ? 0 : 1] = () => { query = " + Project + "; }; Parallel.Invoke(actions);", "PEF021")]
    [InlineData("Action[] first = [() => { }], second = [() => { query = " + Project + "; }]; var alias = choice ? first : second; alias[0] = () => { }; Parallel.Invoke(second);", "PEF021")]
    [InlineData("Action[] first = [], second = [() => { query = " + Project + "; }]; Parallel.Invoke([.. (choice ? first : second)]);", "PEF021")]
    [InlineData("Action[] actions = [() => { query = " + Project + "; }]; Action[] copy = [.. actions]; actions[0] = () => { }; Parallel.Invoke(copy);", "PEF021")]
    [InlineData("Action[] actions = [() => { query = " + Project + "; }]; Action[] copy = [.. actions]; copy[0] = () => { }; Parallel.Invoke(copy);", "")]
    [InlineData("List<Action> actions = [() => { query = " + Project + "; }]; IEnumerable<Action> view = actions; Parallel.Invoke([.. view]);", "PEF021")]
    [InlineData("Action[] actions = [() => { query = " + Project + "; }]; List<Action> copy = [.. actions]; Parallel.Invoke([.. copy]);", "PEF021")]
    [InlineData("Action[] actions = []; List<Action> copy = [.. actions]; Parallel.Invoke([.. copy]);", "")]
    [InlineData("Action[] actions = []; for (var index = 0; index < 2; index++) { actions = [() => { query = " + Project + "; }]; } Parallel.Invoke(actions);", "PEF021")]
    [InlineData("Action[] actions = [() => { query = " + Project + "; }]; Parallel.Invoke([.. actions]);", "PEF021")]
    [InlineData("Action[] actions = [() => { query = " + Project + "; }]; Action[] group = [.. actions, () => { }]; Parallel.Invoke([.. group]);", "PEF021")]
    [InlineData("Action[] actions = [() => { query = " + Project + "; }]; Action[] group = [.. actions]; Parallel.Invoke([.. group, .. group]);", "PEF021")]
    [InlineData("Action[] actions = [() => { }]; Action[] group = [.. actions]; Parallel.Invoke([.. group, () => { query = " + Project + "; }]);", "PEF021")]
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
            public HeroReadModel[] Read(bool choice)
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

    [Theory(DisplayName = "Invoking an array element executes its stored delegate")]
    [InlineData("Action[] actions = [() => { query = " + Project + "; }]; actions[0]();", "PEF021")]
    [InlineData("Action[] actions = [() => { query = " + Project + "; }, () => { }]; actions[1]();", "")]
    [InlineData("Action[] actions = [() => { query = " + Project + "; }, () => { }]; actions[choice ? 0 : 1]();", "PEF021")]
    [InlineData("Action[] actions = [() => { }, () => { }]; actions[choice ? 0 : 1] = () => { query = " + Project + "; }; actions[0]();", "PEF021")]
    [InlineData("var actions = new Action[1]; actions[0] = () => { query = " + Project + "; }; var action = actions[0]; action();", "PEF021")]
    [InlineData("try { Action[] actions = [() => { query = " + Project + "; throw new InvalidOperationException(); }]; actions[0](); } catch (InvalidOperationException) { }", "PEF021")]
    public async Task ArrayDelegateInvocation(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                {{statements}}
                return query.ToArray();
            }
            """, expected);
    }
}
