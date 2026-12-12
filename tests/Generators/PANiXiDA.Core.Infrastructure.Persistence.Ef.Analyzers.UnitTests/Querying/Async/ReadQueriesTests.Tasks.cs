namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Awaited and asynchronous materializers use the returned source")]
    [InlineData("await " + Sorted + ".ToArrayAsync().ConfigureAwait(false)", "")]
    [InlineData("await " + Project + ".ToArrayAsync().ConfigureAwait(false)", "PEF021")]
    [InlineData("await " + Sorted + ".AsAsyncEnumerable().Take(1).ToArrayAsync()", "")]
    [InlineData("await new ValueTask<HeroReadModel[]>(" + Sorted + ".ToArray()).AsTask()", "")]
    [InlineData("await new ValueTask<HeroReadModel[]>(" + Sorted + ".ToArray()).ConfigureAwait(false)", "")]
    public async Task AwaitedResults(string expression, string expected)
    {
        await AnalyzeAsync($"public async Task<HeroReadModel[]> Read(bool choice) => {expression};", expected);
    }

    [Theory(DisplayName = "TaskFactory callbacks affect returned queries when the scheduled task completes")]
    [InlineData("await Task.Factory.StartNew(() => { query = " + Project + "; });", "PEF021")]
    [InlineData("var task = Task.Factory.StartNew(() => { query = " + Project + "; }); await task.ConfigureAwait(false);", "PEF021")]
    [InlineData("query = " + Project + "; await Task.Factory.StartNew(() => { query = " + Sorted + "; });", "")]
    [InlineData("query = " + Project + "; _ = await Task.Factory.StartNew(async () => { await Task.Yield(); query = " + Sorted + "; });", "PEF021")]
    [InlineData("var items = query.ToList(); await Task.Factory.StartNew(state => ((List<HeroReadModel>)state!)[0].SortKey++, items); query = items.AsQueryable();", "PEF021")]
    public async Task TaskFactoryCallbackEffects(string statements, string expected)
    {
        await AnalyzeAsync($"public async Task<HeroReadModel[]> Read() {{ var query = {Sorted}; {statements} return query.ToArray(); }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Fact(DisplayName = "A generic TaskFactory preserves the scheduled projection result")]
    public async Task GenericTaskFactoryProjection()
    {
        await AnalyzeAsync($"public async Task<HeroReadModel> Read() => await new TaskFactory<HeroReadModel>().StartNew(() => {Project}.First());", "");
    }

    [Theory(DisplayName = "An asynchronous local call must complete before its assignments can establish evidence")]
    [InlineData("Task", "await Reset();", "")]
    [InlineData("Task", "_ = Reset();", "PEF021")]
    [InlineData("Task", "await Reset().ConfigureAwait(false);", "")]
    [InlineData("Task", "_ = Reset().ConfigureAwait(false);", "PEF021")]
    [InlineData("ValueTask", "await Reset().ConfigureAwait(false);", "")]
    [InlineData("ValueTask", "await Reset().AsTask().ConfigureAwait(false);", "")]
    [InlineData("Task", "var pending = Reset(); await pending;", "")]
    [InlineData("Task", "var pending = Reset(); var alias = pending; await alias.ConfigureAwait(false);", "")]
    [InlineData("ValueTask", "var pending = Reset().AsTask(); await pending.ConfigureAwait(false);", "")]
    [InlineData("Task", "var pending = Reset(); query = " + Project + "; await pending;", "PEF021")]
    [InlineData("Task", "var pending = Reset(); await pending; query = " + Project + "; await pending;", "PEF021")]
    [InlineData("Task", "var pending = Reset(); await (choice ? pending : Task.CompletedTask);", "PEF021")]
    public async Task AsyncFunctionEffects(string returnType, string call, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read(bool choice)
            {
                var query = {{Project}};
                async {{returnType}} Reset()
                {
                    await Task.Yield();
                    query = {{Sorted}};
                }

                {{call}}
                return await query.ToArrayAsync();
            }
            """, expected);
    }

    [Theory(DisplayName = "WaitAsync retains task result evidence on successful completion")]
    [InlineData(Project + ".First()", "")]
    [InlineData("new HeroReadModel()", "PEF022")]
    public async Task WaitAsyncResult(string expression, string expected)
    {
        await AnalyzeAsync($"public async Task<HeroReadModel> Read(System.Threading.CancellationToken token) => await Task.FromResult({expression}).WaitAsync(token);", expected);
    }

    [Theory(DisplayName = "Async void writes matter when they can change the query used for the return value")]
    [InlineData("Reset(); return query.ToArray();", "PEF021")]
    [InlineData("var result = query.ToArray(); Reset(); return result;", "")]
    public async Task AsyncVoidQueryEffects(string body, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var query = {{Sorted}};
                async void Reset()
                {
                    await Task.Yield();
                    query = {{Project}};
                }

                {{body}}
            }
            """, expected);
    }

    [Theory(DisplayName = "Task continuations preserve mapped values from the delegate and antecedent")]
    [InlineData("await Task.CompletedTask.ContinueWith(_ => " + Project + ".First())", "")]
    [InlineData("await Task.FromResult(" + Project + ".First()).ContinueWith(task => task.Result)", "")]
    [InlineData("await Task.CompletedTask.ContinueWith(static (_, state) => (HeroReadModel)state!, " + Project + ".First())", "")]
    [InlineData("await Task.Factory.StartNew(static state => (HeroReadModel)state!, " + Project + ".First())", "")]
    [InlineData("await Task.Factory.StartNew(static state => (HeroReadModel)state!, new HeroReadModel())", "PEF022")]
    [InlineData("await Task.CompletedTask.ContinueWith(_ => new HeroReadModel())", "PEF022")]
    public async Task TaskContinuationResults(string expression, string expected)
    {
        await AnalyzeAsync($"public async Task<HeroReadModel> Read() => {expression};", expected);
    }

    [Theory(DisplayName = "The result of Task.Run keeps the callback's projection and ordering evidence")]
    [InlineData("public async Task<HeroReadModel> Read(bool choice) => await Task.Run(() => " + Project + ".First());", "")]
    [InlineData("public Task<HeroReadModel> Read(bool choice) => Task.Run(() => " + Project + ".First());", "")]
    [InlineData("public async Task<HeroReadModel> Read(bool choice) => await Task.Run(async () => { await Task.Yield(); return " + Project + ".First(); }).ConfigureAwait(false);", "")]
    [InlineData("public Task<HeroReadModel[]> Read(bool choice) => Task.Run(() => " + Sorted + ".ToArray());", "")]
    [InlineData("public async Task<HeroReadModel> Read(bool choice) => await Task.Run(() => choice ? new HeroReadModel() : " + Project + ".First());", "PEF022")]
    public async Task TaskRunResults(string method, string expected)
    {
        await AnalyzeAsync(method, expected);
    }

    [Theory(DisplayName = "Synchronous task consumption applies completed effects")]
    [InlineData("Task", "_ = Sort().Result;", "")]
    [InlineData("Task", "var pending = Sort(); var alias = pending; _ = alias.Result;", "")]
    [InlineData("ValueTask", "_ = Sort().Result;", "")]
    [InlineData("Task", "_ = Sort().GetAwaiter().GetResult();", "")]
    [InlineData("ValueTask", "_ = Sort().ConfigureAwait(false).GetAwaiter().GetResult();", "")]
    [InlineData("Task", "Sort().Wait();", "")]
    [InlineData("Task", "Sort().Wait(default(System.Threading.CancellationToken));", "")]
    [InlineData("Task", "Task.WaitAll(Sort());", "")]
    [InlineData("Task", "var tasks = new Task[] { Sort() }; Task.WaitAll(tasks, default(System.Threading.CancellationToken));", "")]
    [InlineData("Task", "Task.WaitAll(tasks: [Sort()]);", "")]
    [InlineData("Task", "_ = Task.WaitAll(new Task[] { Sort() }, 0);", "PEF021")]
    [InlineData("Task", "_ = Sort().Wait(0);", "PEF021")]
    [InlineData("Task", "_ = Sort(); _ = Task.FromResult(true).Result;", "PEF021")]
    public async Task SynchronousTaskCompletion(string taskType, string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Project}};
                async {{taskType}}<bool> Sort()
                {
                    await Task.Yield();
                    query = {{Sorted}};
                    return true;
                }

                {{consume}}
                return query.ToArray();
            }
            """, expected);
    }
}
