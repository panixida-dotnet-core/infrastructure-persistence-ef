namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Await observes effects of the bound source GetAwaiter method")]
    [InlineData("await items[0];", "SortKey++;", "PEF021")]
    [InlineData("var alias = items[0]; await alias;", "SortKey++;", "PEF021")]
    [InlineData("await items[0];", "_ = SortKey;", "")]
    [InlineData("await new HeroReadModel();", "SortKey++;", "")]
    public async Task SourceAwaiterAcquisition(string statements, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read()
            {
                var items = {{Sorted}}.ToArray();
                {{statements}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public System.Runtime.CompilerServices.TaskAwaiter GetAwaiter()
                {
                    {{effect}}
                    return Task.CompletedTask.GetAwaiter();
                }
            }
            """);
    }

    [Fact(DisplayName = "Await follows extension GetAwaiter on the actual operand")]
    public async Task ExtensionAwaiterAcquisition()
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read()
            {
                var items = {{Sorted}}.ToArray();
                await items[0];
                return items;
            }
            """, "PEF021", """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal static class HeroAwaiterExtensions
            {
                public static System.Runtime.CompilerServices.TaskAwaiter GetAwaiter(this HeroReadModel model)
                {
                    model.SortKey++;
                    return Task.CompletedTask.GetAwaiter();
                }
            }
            """);
    }

    [Theory(DisplayName = "Custom await observes completion on the acquired awaiter")]
    [InlineData("return true;", "SortKey++;", "", "PEF021")]
    [InlineData("SortKey++; return true;", "", "", "PEF021")]
    [InlineData("return false;", "", "SortKey++;", "PEF021")]
    [InlineData("return true;", "", "SortKey++;", "")]
    [InlineData("return false;", "", "", "")]
    public async Task SourceAwaiterCompletion(string completed, string getResult, string onCompleted, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read()
            {
                var items = {{Sorted}}.ToArray();
                await items[0];
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : System.Runtime.CompilerServices.INotifyCompletion
            {
                public int SortKey { get; set; }
                public HeroReadModel GetAwaiter() => this;
                public bool IsCompleted { get { {{completed}} } }
                public void GetResult() { {{getResult}} }
                void System.Runtime.CompilerServices.INotifyCompletion.OnCompleted(Action continuation)
                {
                    {{onCompleted}}
                    continuation();
                }
            }
            """);
    }

    [Theory(DisplayName = "Caller handlers observe mutations before an exception from a custom awaiter")]
    [InlineData("Change(); return this;", "return true;", "", "", "PEF021")]
    [InlineData("return this;", "Change(); return true;", "", "", "PEF021")]
    [InlineData("return this;", "return true;", "Change();", "", "PEF021")]
    [InlineData("return this;", "return false;", "", "Change();", "PEF021")]
    [InlineData("return this;", "return true;", "", "Change();", "")]
    [InlineData("SortKey++; throw new Exception();", "return true;", "", "", "PEF021")]
    [InlineData("return this;", "SortKey++; throw new Exception();", "", "", "PEF021")]
    [InlineData("return this;", "return true;", "SortKey++; throw new Exception();", "", "PEF021")]
    [InlineData("return this;", "return false;", "", "if (continuation is not null) { SortKey++; throw new Exception(); }", "PEF021")]
    [InlineData("return this;", "return Choice;", "", "SortKey++;", "PEF021")]
    [InlineData("return this;", "return Choice;", "", "", "")]
    public async Task CustomAwaiterExceptionalPaths(string acquire, string complete, string result, string register, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read(bool choice)
            {
                var items = {{Sorted}}.ToArray();
                HeroReadModel.Choice = choice;
                try { await items[0]; } catch { }
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : System.Runtime.CompilerServices.INotifyCompletion
            {
                public int SortKey { get; set; }
                public static bool Choice { get; set; }
                public HeroReadModel GetAwaiter() { {{acquire}} }
                public bool IsCompleted { get { {{complete}} } }
                public void GetResult() { {{result}} }
                void System.Runtime.CompilerServices.INotifyCompletion.OnCompleted(Action continuation)
                {
                    {{register}}
                    continuation();
                }
                private void Change()
                {
                    if (Choice) { SortKey = int.MaxValue; throw new Exception(); }
                }
            }
            """);
    }

    [Fact(DisplayName = "A separate awaiter can mutate the model captured during acquisition")]
    public async Task CapturedAwaiterCompletion()
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read()
            {
                var items = {{Sorted}}.ToArray();
                await items[0];
                return items;
            }
            """, "PEF021", """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public Completion GetAwaiter() => new() { Model = this };
            }
            internal sealed class Completion : System.Runtime.CompilerServices.INotifyCompletion
            {
                public HeroReadModel Model = null!;
                public bool IsCompleted => true;
                public void GetResult() => Model.SortKey++;
                public void OnCompleted(Action continuation) => continuation();
            }
            """);
    }

    [Theory(DisplayName = "Critical awaiters register the continuation through UnsafeOnCompleted")]
    [InlineData("", "SortKey++;", "PEF021")]
    [InlineData("SortKey++;", "", "")]
    public async Task CriticalAwaiterCompletion(string safeRegistration, string unsafeRegistration, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read()
            {
                var items = {{Sorted}}.ToArray();
                await items[0];
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : System.Runtime.CompilerServices.ICriticalNotifyCompletion
            {
                public int SortKey { get; set; }
                public HeroReadModel GetAwaiter() => this;
                public bool IsCompleted => false;
                public void GetResult() { }
                public void OnCompleted(Action continuation) { {{safeRegistration}} continuation(); }
                public void UnsafeOnCompleted(Action continuation) { {{unsafeRegistration}} continuation(); }
            }
            """);
    }

    [Theory(DisplayName = "The result of a custom await comes from its bound GetResult")]
    [InlineData(Sorted + ".ToArray()", "")]
    [InlineData(Project + ".ToArray()", "PEF021")]
    [InlineData("new[] { new HeroReadModel() }", "PEF021,PEF022")]
    public async Task QueryAwaiterCompletion(string result, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read() =>
                await new Completion { Result = {{result}} };
            """, expected, """
            internal sealed class Completion : System.Runtime.CompilerServices.INotifyCompletion
            {
                public HeroReadModel[] Result = [];
                public Completion GetAwaiter() => this;
                public bool IsCompleted => true;
                public HeroReadModel[] GetResult() => Result;
                public void OnCompleted(Action continuation) => continuation();
            }
            """);
    }

    [Fact(DisplayName = "Custom acquisition can forward the ordered result of a framework awaiter")]
    public async Task FrameworkAwaiterCompletion()
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read() =>
                await new Completion { Result = {{Sorted}}.ToArray() };
            """, "", """
            internal sealed class Completion
            {
                public HeroReadModel[] Result = [];
                public System.Runtime.CompilerServices.TaskAwaiter<HeroReadModel[]> GetAwaiter() => Task.FromResult(Result).GetAwaiter();
            }
            """);
    }

    [Fact(DisplayName = "An awaiter constrained by an interface preserves independent query evidence")]
    public async Task GenericAwaiterConstraint()
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read<T>(T awaiter) where T : ICustomAwaiter
            {
                var result = {{Sorted}}.ToArray();
                await new CustomAwaitable<T>(awaiter);
                return result;
            }
            """, "", """
            internal interface ICustomAwaiter : System.Runtime.CompilerServices.INotifyCompletion
            {
                bool IsCompleted { get; }
                int GetResult();
            }
            internal sealed class CustomAwaitable<T>(T awaiter) where T : ICustomAwaiter
            {
                public T GetAwaiter() => awaiter;
            }
            """);
    }

    [Theory(DisplayName = "A closed generic awaitable uses the continuation of the bound awaiter")]
    [InlineData("items[0]", "PEF021")]
    [InlineData("new HeroReadModel()", "")]
    public async Task ClosedGenericAwaiter(string model, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read()
            {
                var items = {{Sorted}}.ToArray();
                await Observe(new MutationAwaiter({{model}}));
                return items;
            }
            private static async Task Observe<T>(T awaiter) where T : ICustomAwaiter => await new CustomAwaitable<T>(awaiter);
            """, expected, """
            internal interface ICustomAwaiter : System.Runtime.CompilerServices.INotifyCompletion
            {
                bool IsCompleted { get; }
                void GetResult();
            }
            internal sealed class CustomAwaitable<T>(T awaiter) where T : ICustomAwaiter
            {
                public T GetAwaiter() => awaiter;
            }
            internal sealed class MutationAwaiter(HeroReadModel model) : ICustomAwaiter
            {
                public bool IsCompleted => false;
                public void GetResult() { }
                public void OnCompleted(Action continuation)
                {
                    model.SortKey++;
                    continuation();
                }
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }
}
