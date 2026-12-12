namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "An incomplete statement does not supply evidence for the returned query")]
    [InlineData("_ = Missing();", Sorted, "")]
    [InlineData("_ = Missing();", Project, "PEF021")]
    [InlineData("_ = nameof(Missing);", Sorted, "")]
    [InlineData("decimal number = 1; number &= 2;", Sorted, "")]
    [InlineData("decimal number = 1; _ = number | number;", Project, "PEF021")]
    [InlineData("_ = new int[Missing];", Sorted, "")]
    [InlineData("_ = ((int Value, int Other) pair) => pair.Missing;", Sorted, "")]
    [InlineData("int[] local = [.. Missing];", Sorted, "")]
    [InlineData("IncompleteCollection local = [.. Missing];", Sorted, "")]
    [InlineData("IncompleteCollection local = [Missing];", Project, "PEF021")]
    [InlineData("_ = System.Array.BinarySearch(Missing, 0);", Sorted, "")]
    [InlineData("_ = Task.WhenAll(Missing);", Project, "PEF021")]
    [InlineData("var tuple = (First: 1, Second: 2); _ = tuple.Missing;", Sorted, "")]
    [InlineData("_ = System.Linq.Enumerable.Select(Missing, (int item) => item);", Sorted, "")]
    [InlineData("object? value = default; _ = value is not MissingType;", Sorted, "")]
    [InlineData("_ = System.Threading.Tasks.Parallel.Invoke(Missing);", Project, "PEF021")]
    [InlineData("int ReadLength() => Missing; _ = ReadLength();", Sorted, "")]
    [InlineData("try { decimal number = 1; number &= 2; } catch { return [new()]; }", Sorted, "")]
    [InlineData("try { if (Missing) { _ = result; } } catch { }", Sorted, "")]
    [InlineData("_ = new HeroReadModel(unbound: Missing);", Project, "PEF021")]
    [InlineData("System.Collections.Generic.Dictionary<int, int> map = new(); _ = map.TryGetValue(wrong: 0, out _);", Sorted, "")]
    [InlineData("dynamic value = new object(); value.Missing += (Action)(() => { });", Sorted, "")]
    [InlineData("IncompleteCollection local = [1]; local.Missing += new Action(() => { });", Project, "PEF021")]
    [InlineData("new EventSource().Changed += Missing;", Sorted, "")]
    [InlineData("new EventSource().Changed += ;", Project, "PEF021")]
    [InlineData("var tuple = (First: 1, Second:); _ = tuple.Second;", Sorted, "")]
    [InlineData("var (first, second) = Missing; _ = first;", Project, "PEF021")]
    [InlineData("(int, int) pair = (1, 2, 3);", Sorted, "")]
    [InlineData("_ = (1, 2, );", Project, "PEF021")]
    [InlineData("var typeless = (null, null);", Sorted, "")]
    [InlineData("var (first, second) = (null, null);", Project, "PEF021")]
    [InlineData("foreach (var (first, second) in Missing) _ = first;", Sorted, "")]
    [InlineData("int first = 0, second = 0; foreach ((first, second) in new[] { (1, 2) }) _ = first;", Sorted, "")]
    [InlineData("Action.Invoke();", Sorted, "")]
    [InlineData("try { _ = (decimal)Missing; } catch { }", Sorted, "")]
    [InlineData("try { _ = new int[2] is [0, .. var rest]; _ = Missing; } catch { }", Sorted, "")]
    public async Task IncompleteSourceStatements(string statement, string result, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var result = {{result}};
                {{statement}}
                return result.ToArray();
            }
            """, expected, """
            internal sealed class IncompleteCollection : IEnumerable<int>
            {
                public void Add(int value) { }
                public IEnumerator<int> GetEnumerator() => Enumerable.Empty<int>().GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal sealed class EventSource { public event Action? Changed; }
            """, compile: false);
    }

    [Fact(DisplayName = "Varargs without formal parameters preserve an independent returned query")]
    public async Task UnboundVarargValues()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var query = {{Sorted}};
                Ignore(0, __arglist(query, new HeroReadModel()));
                return query.ToArray();
            }
            private static void Ignore(int value, __arglist) { }
            """, "");
    }

    [Theory(DisplayName = "Only a partial method with an implementation evaluates its arguments")]
    [InlineData("Observe(Reset());", "", "")]
    [InlineData("Observe(Reset());", "partial void Observe(IQueryable<HeroReadModel> input) { }", "PEF021")]
    [InlineData("try { Observe(Fail()); } catch (InvalidOperationException) { return [new HeroReadModel()]; }", "", "")]
    public async Task OptionalPartialCalls(string statement, string implementation, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var query = {{Sorted}};
                IQueryable<HeroReadModel> Reset() => query = {{Project}};
                static IQueryable<HeroReadModel> Fail() => throw new InvalidOperationException();
                {{statement}}
                return query.ToArray();
            }
            partial void Observe(IQueryable<HeroReadModel> input);
            {{implementation}}
            """, expected);
    }

    [Fact(DisplayName = "An incomplete direct assignment to a custom event leaves the independent query intact")]
    public async Task IncompleteCustomEventAssignment()
    {
        await AnalyzeAsync($$"""
            private static event Action Observed { add => value(); remove { } }

            public HeroReadModel[] Read()
            {
                var sorted = {{Sorted}};
                var query = sorted;
                Observed = () => query = {{Project}};
                return query.ToArray();
            }
            """, "", compile: false);
    }

    [Theory(DisplayName = "An incomplete pattern does not erase query evidence in exception analysis")]
    [InlineData("[1]")]
    [InlineData("{ Missing: var value }")]
    public async Task IncompletePatternExceptionalPaths(string pattern)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(object? source)
            {
                var sorted = {{Sorted}};
                var unsorted = {{Project}};
                var query = sorted;
                void Update()
                {
                    query = unsorted;
                    _ = source is {{pattern}};
                    query = sorted;
                }
                try { Update(); } catch { }
                return query.ToArray();
            }
            """, "", compile: false);
    }

    [Theory(DisplayName = "An incomplete awaiter preserves evidence of an independent returned sequence")]
    [InlineData("", "public void GetResult() { }", Sorted, "")]
    [InlineData("public int IsCompleted => 1;", "public void GetResult() { }", Project, "PEF021")]
    [InlineData("public bool IsCompleted => true;", "", Sorted, "")]
    public async Task IncompleteAwaiterMembers(string completion, string result, string query, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read()
            {
                var items = {{query}}.ToArray();
                await new IncompleteAwaitable();
                return items;
            }
            """, expected, $$"""
            internal sealed class IncompleteAwaitable
            {
                public IncompleteAwaiter GetAwaiter() => new();
            }
            internal sealed class IncompleteAwaiter : System.Runtime.CompilerServices.INotifyCompletion
            {
                {{completion}}
                {{result}}
                public void OnCompleted(Action continuation) { }
            }
            """, compile: false);
    }

    [Theory(DisplayName = "An incomplete tuple member access does not fail query analysis")]
    [InlineData("_ = ValueTuple<int, int, int, int, int, int, int, ValueTuple<HeroReadModel>>.Rest.Item1;")]
    [InlineData("ValueTuple<int, int, int, int, int, int, int, ValueTuple<HeroReadModel>>.Rest.Item1 = new();")]
    [InlineData("ValueTuple<int, int, int, int, int, int, int, ValueTuple<HeroReadModel>>.Rest = new();")]
    public async Task IncompleteTupleMember(string access)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                {{access}}
                return {{Sorted}}.ToArray();
            }
            """, "", compile: false);
    }
}
