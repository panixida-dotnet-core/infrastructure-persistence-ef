namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Task.Run observes delegate effects when it completes")]
    [InlineData("await Task.Run(() => { query = " + Project + "; });", "PEF021")]
    [InlineData("Func<Action, Task> schedule = Task.Run; await schedule(() => { query = " + Project + "; });", "PEF021")]
    [InlineData("Func<Func<Task>, Task> schedule = Task.Run; await schedule(async () => { await Task.Yield(); query = " + Project + "; });", "PEF021")]
    [InlineData("Func<Action, Task> schedule = Task.Run; query = " + Project + "; await schedule(() => { query = " + Sorted + "; });", "")]
    [InlineData("Func<Action, Task> schedule = Task.Run; _ = schedule(() => { query = " + Project + "; });", "PEF021")]
    [InlineData("var task = Task.Run(async () => { await Task.Yield(); query = " + Project + "; }); await task.ConfigureAwait(false);", "PEF021")]
    [InlineData("void Update() { query = " + Project + "; } Action action = Update; Task.Run(action).Wait();", "PEF021")]
    [InlineData("query = " + Project + "; await Task.Run(() => { query = " + Sorted + "; });", "")]
    [InlineData("query = " + Project + "; var task = Task.Run(async () => { await Task.Yield(); query = " + Sorted + "; }); await task;", "")]
    [InlineData("query = " + Project + "; _ = Task.Run(async () => { await Task.Yield(); query = " + Sorted + "; });", "PEF021")]
    [InlineData("var task = Task.Run(() => { query = " + Project + "; }); await task; query = " + Sorted + "; await task;", "")]
    public async Task ScheduledCallbacks(string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read(bool choice)
            {
                var query = {{Sorted}};
                {{consume}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Continuations observe captured assignments when their own task completes")]
    [InlineData("await Task.CompletedTask.ContinueWith(_ => { query = " + Project + "; });", "PEF021")]
    [InlineData("var next = Task.CompletedTask.ContinueWith(_ => { query = " + Project + "; }); await next.ConfigureAwait(false);", "PEF021")]
    [InlineData("Task.FromResult(0).ContinueWith(_ => { query = " + Project + "; }).Wait();", "PEF021")]
    [InlineData("query = " + Project + "; await Task.CompletedTask.ContinueWith(_ => { query = " + Sorted + "; });", "")]
    [InlineData("var parent = Task.Run(() => { query = " + Project + "; }); await parent.ContinueWith(_ => { });", "PEF021")]
    [InlineData("query = " + Project + "; _ = await Task.CompletedTask.ContinueWith(async _ => { await Task.Yield(); query = " + Sorted + "; });", "PEF021")]
    [InlineData("await Task.CompletedTask.ContinueWith(_ => { query = " + Project + "; }).ContinueWith(_ => { query = " + Sorted + "; });", "")]
    public async Task TaskContinuationEffects(string consume, string expected)
    {
        await AnalyzeAsync($"public async Task<HeroReadModel[]> Read() {{ var query = {Sorted}; {consume} return query.ToArray(); }}", expected);
    }
}
