namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "WhenAll completion applies the effects of every supplied task")]
    [InlineData("await Task.WhenAll(SortFirst()); return first.ToArray();", "")]
    [InlineData("await Task.WhenAll(new Task[] { SortFirst(), SortSecond() }); return choice ? first.ToArray() : second.ToArray();", "")]
    [InlineData("var tasks = new Task[1]; tasks[0] = SortFirst(); await Task.WhenAll(tasks); return first.ToArray();", "")]
    [InlineData("var tasks = new Task[2]; tasks[1] = SortFirst(); tasks[0] = SortSecond(); await Task.WhenAll(tasks);"
        + " return choice ? first.ToArray() : second.ToArray();", "")]
    [InlineData("var tasks = new Task[1]; var alias = tasks; alias[0] = SortFirst(); var grouped = Task.WhenAll(tasks);"
        + " tasks[0] = Task.CompletedTask; await grouped; return first.ToArray();", "")]
    [InlineData("var tasks = new Task[1]; tasks[0] = SortFirst(); tasks[0] = Task.CompletedTask; await Task.WhenAll(tasks); return first.ToArray();", "PEF021")]
    [InlineData("var tasks = new Task[] { SortFirst(), Task.CompletedTask }; tasks[1] = SortSecond(); await Task.WhenAll(tasks);"
        + " return choice ? first.ToArray() : second.ToArray();", "")]
    [InlineData("Task[] tasks = [Task.CompletedTask]; tasks[0] = SortFirst(); Task.WaitAll(tasks); return first.ToArray();", "")]
    [InlineData("var tasks = new Task[1]; tasks[0] = SortFirst(); await Task.WhenAll(tasks: [.. tasks]); return first.ToArray();", "")]
    [InlineData("var tasks = new Task[] { SortFirst(), Task.CompletedTask }; tasks[choice ? 0 : 1] = Task.CompletedTask;"
        + " await Task.WhenAll(tasks); return first.ToArray();", "PEF021")]
    [InlineData("var tasks = new Task[] { SortFirst() }; var alias = choice ? tasks : new Task[1]; alias[0] = Task.CompletedTask;"
        + " await Task.WhenAll(tasks); return first.ToArray();", "PEF021")]
    [InlineData("var tasks = new Task[1]; tasks[0] = SortFirst(); _ = Task.WhenAll(tasks); return first.ToArray();", "PEF021")]
    [InlineData("var tasks = new Task[1]; var child = SortFirst(); tasks[0] = child; await Task.WhenAll(tasks); return first.ToArray();", "")]
    [InlineData("var tasks = new Task[] { SortFirst() }; await Task.WhenAll(tasks); return first.ToArray();", "")]
    [InlineData("var tasks = new Task[] { SortFirst() }; tasks[0] = Task.CompletedTask; await Task.WhenAll(tasks); return first.ToArray();", "PEF021")]
    [InlineData("var tasks = new Task[] { SortFirst() }; var grouped = Task.WhenAll(tasks); tasks[0] = Task.CompletedTask; await grouped; return first.ToArray();", "")]
    [InlineData("var grouped = Task.WhenAll(SortFirst(), SortSecond()); await grouped.ConfigureAwait(false); return choice ? first.ToArray() : second.ToArray();", "")]
    [InlineData("var tasks = new[] { SortFirst() }; await Task.WhenAll(tasks: [.. tasks, SortSecond()]); return choice ? first.ToArray() : second.ToArray();", "")]
    [InlineData("await Task.WhenAll(tasks: [.. new[] { SortFirst() }, SortSecond()]); return choice ? first.ToArray() : second.ToArray();", "")]
    [InlineData("var tasks = new[] { SortFirst() }; Task Replace() { tasks = [Task.CompletedTask]; return SortSecond(); } await Task.WhenAll(tasks: [.. tasks, Replace()]); return choice ? first.ToArray() : second.ToArray();", "")]
    [InlineData("var tasks = new[] { SortFirst() }; tasks[0] = Task.CompletedTask; await Task.WhenAll(tasks: [.. tasks]); return first.ToArray();", "PEF021")]
    [InlineData("await Task.WhenAll(SortFirst(), SortFirst()); return first.ToArray();", "")]
    [InlineData("var grid = new Task[1, 1]; grid[0, 0] = SortFirst(); await Task.Yield(); return first.ToArray();", "PEF021")]
    [InlineData("await Task.WhenAll(new Task[0]); return first.ToArray();", "PEF021")]
    [InlineData("await Task.WhenAll((IEnumerable<Task>)new[] { SortFirst() }); return first.ToArray();", "")]
    [InlineData("await Task.WhenAll(new Task[] { new PendingTask(SortFirst()) }); return first.ToArray();", "")]
    [InlineData("await Task.WhenAll(new Task[] { new UnobservedTask(SortFirst()) }); return first.ToArray();", "PEF021")]
    [InlineData("await Task.WhenAll(SortFirst(), ResetFirst()); return first.ToArray();", "PEF021")]
    [InlineData("await Task.WhenAll(Task.WhenAll(SortFirst()), SortSecond()); return choice ? first.ToArray() : second.ToArray();", "")]
    [InlineData("Task.WhenAll(SortFirst()).Wait(); return first.ToArray();", "")]
    [InlineData("var child = SortFirst(); var grouped = Task.WhenAll(child); await grouped; first = " + Project + "; await child; return first.ToArray();", "PEF021")]
    [InlineData("await Task.WhenAll(choice ? SortFirst() : Task.CompletedTask); return first.ToArray();", "PEF021")]
    [InlineData("_ = Task.WhenAll(SortFirst(), SortSecond()); await Task.Yield(); return first.ToArray();", "PEF021")]
    public async Task TaskGroups(string body, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read(bool choice)
            {
                var first = {{Project}};
                var second = {{Project}};
                async Task SortFirst()
                {
                    await Task.Yield();
                    first = {{Sorted}};
                }

                async Task SortSecond()
                {
                    await Task.Yield();
                    second = {{Sorted}};
                }

                async Task ResetFirst()
                {
                    await Task.Yield();
                    first = {{Project}};
                }

                {{body}}
            }
            """, expected, """
            internal sealed record PendingTask(Task Completion)
            {
                public static implicit operator Task(PendingTask item) => item.Completion;
            }
            internal sealed record UnobservedTask(Task Completion)
            {
                public static implicit operator Task(UnobservedTask item) => Task.CompletedTask;
            }
            """);
    }

    [Theory(DisplayName = "Task aggregate APIs execute deferred callbacks while enumerating their tasks")]
    [InlineData("await Task.WhenAll(tasks);", "PEF021")]
    [InlineData("_ = Task.WhenAll(tasks);", "PEF021")]
    [InlineData("_ = await Task.WhenAny(tasks);", "PEF021")]
    [InlineData("Task.WaitAll(tasks, default(System.Threading.CancellationToken));", "PEF021")]
    [InlineData("Func<IEnumerable<Task>, Task> all = Task.WhenAll; await all(tasks);", "PEF021")]
    [InlineData("_ = tasks;", "")]
    public async Task EnumerableTaskGroups(string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read(bool choice)
            {
                await Task.Yield();
                var query = {{Sorted}};
                var tasks = new[] { 0 }.Select(item => { query = {{Project}}; return Task.CompletedTask; });
                {{consume}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Generic task aggregates preserve mapping for their result elements")]
    [InlineData("HeroReadModel", "var items = await Task.WhenAll(Task.FromResult(" + Project + ".First())); return items[0];", "")]
    [InlineData("HeroReadModel", "var tasks = new[] { Task.FromResult(" + Project + ".First()) }; var items = await Task.WhenAll(tasks).ConfigureAwait(false); return items[0];", "")]
    [InlineData("HeroReadModel", "var pending = new ValueTask<HeroReadModel>(" + Project + ".First()).AsTask(); var items = await Task.WhenAll(pending); return items[0];", "")]
    [InlineData("HeroReadModel", "var items = await Task.WhenAll(Task.FromResult(" + Project + ".First()), Task.FromResult(new HeroReadModel())); return items[1];", "PEF022")]
    [InlineData("HeroReadModel[]", "return await Task.WhenAll(Task.FromResult(" + Sorted + ".First()));", "PEF021")]
    public async Task TaskGroupResults(string result, string body, string expected)
    {
        await AnalyzeAsync($"public async Task<{result}> Read(bool choice) {{ {body} }}", expected);
    }

    [Theory(DisplayName = "Forwarding a task preserves its actual completion effects")]
    [InlineData("Task Forward() => Sort(); await Forward();", "")]
    [InlineData("Task Forward() => Sort(); await Forward().ConfigureAwait(false);", "")]
    [InlineData("Task Forward() => Sort(); var pending = Forward(); await Task.WhenAll(pending);", "")]
    [InlineData("Func<Task> forward = () => Sort(); await forward();", "")]
    [InlineData("await new ValueTask(Sort());", "")]
    [InlineData("ValueTask Forward() => new ValueTask(Sort()); await Forward();", "")]
    [InlineData("var pending = new ValueTask(Sort()); await pending.ConfigureAwait(false);", "")]
    [InlineData("await Sort().WaitAsync(default(System.Threading.CancellationToken));", "")]
    [InlineData("var pending = Sort().WaitAsync(TimeSpan.FromSeconds(1)); await pending.ConfigureAwait(false);", "")]
    [InlineData("_ = new ValueTask(Sort()); await Task.Yield();", "PEF021")]
    [InlineData("Task Forward() => choice ? Sort() : Task.CompletedTask; await Forward();", "PEF021")]
    [InlineData("Task Forward() => Sort(); _ = Forward(); await Task.Yield();", "PEF021")]
    public async Task ForwardedTasks(string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read(bool choice)
            {
                var query = {{Project}};
                async Task Sort()
                {
                    await Task.Yield();
                    query = {{Sorted}};
                }

                {{consume}}
                return query.ToArray();
            }
            """, expected);
    }

    [Fact(DisplayName = "An unused result combined from mapped collections cannot validate a different returned collection")]
    public async Task UnusedCombinedResult()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var combined = Result.Combine(Result.Success({{Sorted}}.ToArray()));
                return combined.IsSuccess ? [new HeroReadModel()] : [];
            }
            """, "PEF021,PEF022");
    }
}
