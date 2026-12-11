using Microsoft.CodeAnalysis;


namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed class ReadQueriesTests
{
    private const string Project = "HeroMapper.ProjectTo(Query)";
    private const string Sorted = "HeroSorter.ApplySorting(" + Project + ", SortingParameters.None)";

    [Theory(DisplayName = "Read queries check the actual value on every reachable branch")]
    [InlineData(Project + ".ToArray()", "PEF021")]
    [InlineData(Sorted + ".ToArray()", "")]
    [InlineData("choice ? " + Sorted + ".ToArray() : " + Project + ".ToArray()", "PEF021")]
    [InlineData("choice ? " + Sorted + ".ToArray() : " + Sorted + ".ToArray()", "")]
    [InlineData("choice switch { true => " + Sorted + ".ToArray(), false => " + Project + ".ToArray() }", "PEF021")]
    [InlineData("new[]{new HeroReadModel()}", "PEF021,PEF022")]
    [InlineData("HeroMapper.ProjectTo(Query, false).ToArray()", "PEF021,PEF022")]
    public async Task Expressions(string expression, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) => {expression};", expected);
    }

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

    [Theory(DisplayName = "Materializing, slicing and filtering use evidence from their source")]
    [InlineData("Task<HeroReadModel?>", Project + ".SingleOrDefaultAsync()", "")]
    [InlineData("HeroReadModel", Project + ".Where(item => choice).Take(1).Single()", "")]
    [InlineData("HeroReadModel", Project + ".Skip(1).First()", "")]
    [InlineData("HeroReadModel", Project + ".Last()", "")]
    [InlineData("HeroReadModel?", Project + ".LastOrDefault()", "")]
    [InlineData("Task<HeroReadModel>", Project + ".LastAsync()", "")]
    [InlineData("Task<HeroReadModel?>", Project + ".LastOrDefaultAsync()", "")]
    [InlineData("HeroReadModel", Project + ".ElementAt(0)", "")]
    [InlineData("HeroReadModel?", Project + ".ElementAtOrDefault(0)", "")]
    [InlineData("HeroReadModel?", Project + ".AsEnumerable().MaxBy(item => item.GetHashCode())", "")]
    [InlineData("HeroReadModel", Project + ".OfType<HeroReadModel>().First()", "")]
    [InlineData("HeroReadModel[]", Sorted + ".AsEnumerable().OfType<HeroReadModel>().Cast<HeroReadModel>().ToArray()", "")]
    [InlineData("Task<HeroReadModel>", Project + ".FirstAsync()", "")]
    [InlineData("HeroReadModel[]", Sorted + ".AsEnumerable().ToList().ToArray()", "")]
    [InlineData("IQueryable<HeroReadModel>", Sorted + ".AsEnumerable().AsQueryable()", "")]
    [InlineData("IAsyncEnumerable<HeroReadModel>", Sorted + ".AsAsyncEnumerable()", "")]
    [InlineData("HeroReadModel[]", "Array.Empty<HeroReadModel>()", "")]
    [InlineData("HeroReadModel[]", "new HeroReadModel[0]", "")]
    [InlineData("HeroReadModel[]", "new HeroReadModel[1]", "PEF021,PEF022")]
    [InlineData("HeroReadModel[]", "[]", "")]
    [InlineData("IEnumerable<HeroReadModel>", "Enumerable.Empty<HeroReadModel>()", "")]
    [InlineData("HeroReadModel?", "null", "")]
    [InlineData("HeroReadModel?", "Result.Success(" + Project + ".First()).Value", "")]
    [InlineData("HeroReadModel?", "Result.Success(" + Project + ".First()).ValueOrDefault", "")]
    [InlineData("HeroReadModel?", "Result.Success(new HeroReadModel()).ValueOrDefault", "PEF022")]
    [InlineData("HeroReadModel[]", "Task.FromResult(" + Sorted + ".ToArray()).Result", "")]
    [InlineData("HeroReadModel[]", "new ValueTask<HeroReadModel[]>(" + Sorted + ".ToArray()).Result", "")]
    [InlineData("Task<HeroReadModel?>", "GetByIdAsync<HeroReadModel, HeroMapper>(0, default)", "")]
    [InlineData("ValueTask<HeroReadModel[]>", "new(" + Sorted + ".ToArray())", "")]
    [InlineData("ValueTask<HeroReadModel[]>", "ValueTask.FromResult(" + Sorted + ".ToArray())", "")]
    [InlineData("ValueTask<HeroReadModel[]>", "ValueTask.FromResult(" + Project + ".ToArray())", "PEF021")]
    [InlineData("IReadOnlyList<HeroReadModel>", "PaginationResult<HeroReadModel>.Create(" + Sorted + ".ToList(), 1, 1, 1).Items", "")]
    [InlineData("HeroReadModel[]", "new[] {" + Project + ".First()}", "PEF021")]
    public async Task Materializers(string type, string expression, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {expression};", expected);
    }

    [Theory(DisplayName = "User-defined range and index members do not establish repository query evidence")]
    [InlineData("HeroReadModel[]", "new Buffer()[..]", "PEF021,PEF022")]
    [InlineData("HeroReadModel[]", "new Buffer()[1..]", "PEF021,PEF022")]
    [InlineData("HeroReadModel", "new Buffer()[^1]", "PEF022")]
    [InlineData("HeroReadModel", "new Buffer()[Index.Start]", "PEF022")]
    public async Task UserDefinedIndexers(string resultType, string expression, string expected)
    {
        await AnalyzeAsync($"public {resultType} Read() => {expression};", expected, """
            internal sealed class Buffer
            {
                public int Length => 2;
                public HeroReadModel this[int index] => new();
                public HeroReadModel[] Slice(int start, int length) => [new()];
            }
            """);
    }

    [Theory(DisplayName = "Reciprocal collection copies preserve the element aliases of the returned query")]
    [InlineData("items[0]", "items[1]", 1, "PEF021")]
    [InlineData("items[0]", "new HeroReadModel()", 1, "PEF021")]
    [InlineData("items[0]", "new HeroReadModel()", 0, "")]
    [InlineData("new HeroReadModel()", "new HeroReadModel()", 1, "")]
    public async Task ReciprocalCollectionCopies(string left, string right, int length, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var first = new[] { {{left}} };
                var second = new[] { {{right}} };
                Array.Copy(first, second, {{length}});
                Array.Copy(second, first, {{length}});
                second[0].SortKey++;
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Tuple deconstruction in foreach follows the element exposed by the enumerated collection")]
    [InlineData("items[0]", "(model, _)", "PEF021")]
    [InlineData("new HeroReadModel()", "(model, _)", "")]
    [InlineData("items[0]", "(model, index)", "PEF021")]
    public async Task TupleForeachDeconstruction(string element, string target, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var pairs = new[] { ({{element}}, 1) };
                foreach (var {{target}} in pairs)
                {
                    model.SortKey++;
                }

                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Foreach deconstruction invokes the element's bound source method")]
    [InlineData("SortKey++;", "PEF021")]
    [InlineData("_ = SortKey;", "")]
    public async Task SourceForeachDeconstruction(string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                foreach (var (_, _) in items) { }
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public void Deconstruct(out int first, out int second)
                {
                    {{effect}}
                    first = second = 0;
                }
            }
            """);
    }

    [Theory(DisplayName = "LINQ ordering preserves projection evidence without establishing model sorting")]
    [InlineData("HeroReadModel", Project + ".OrderBy(item => 0).First()", "")]
    [InlineData("HeroReadModel", Project + ".AsEnumerable().OrderByDescending(item => 0).ThenBy(item => 0).ThenByDescending(item => 0).First()", "")]
    [InlineData("HeroReadModel", Project + ".Reverse().First()", "")]
    [InlineData("HeroReadModel", "new[] { new HeroReadModel() }.OrderBy(item => 0).First()", "PEF022")]
    [InlineData("HeroReadModel[]", Sorted + ".OrderByDescending(item => 0).ToArray()", "PEF021")]
    [InlineData("HeroReadModel[]", "((IOrderedQueryable<HeroReadModel>)" + Sorted + ").ThenBy(item => 0).ToArray()", "")]
    [InlineData("HeroReadModel[]", "HeroSorter.ApplySorting(" + Project + ".OrderBy(item => 0), SortingParameters.None).ToArray()", "")]
    public async Task LinqOrdering(string type, string expression, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {expression};", expected);
    }

    [Theory(DisplayName = "Deduplication preserves mapper evidence and requires declared collection ordering afterward")]
    [InlineData("HeroReadModel", Project + ".Distinct().First()", "")]
    [InlineData("HeroReadModel", Project + ".AsEnumerable().DistinctBy(item => 0).First()", "")]
    [InlineData("HeroReadModel[]", Sorted + ".Distinct().ToArray()", "PEF021")]
    [InlineData("HeroReadModel[]", "HeroSorter.ApplySorting(" + Project + ".Distinct(), SortingParameters.None).ToArray()", "")]
    [InlineData("HeroReadModel", "new[] { new HeroReadModel() }.Distinct().First()", "PEF022")]
    public async Task LinqDeduplication(string type, string expression, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {expression};", expected);
    }

    [Theory(DisplayName = "Hash-set materialization preserves projection and discards ordering")]
    [InlineData("HeroReadModel", Project + ".ToHashSet().First()", "")]
    [InlineData("HashSet<HeroReadModel>", Sorted + ".ToHashSet()", "PEF021")]
    [InlineData("HeroReadModel", "new[] { new HeroReadModel() }.ToHashSet().First()", "PEF022")]
    [InlineData("HeroReadModel", "new HashSet<HeroReadModel>(" + Project + ").First()", "")]
    [InlineData("HeroReadModel", "new SortedSet<HeroReadModel>(" + Project + ", Comparer<HeroReadModel>.Create((left, right) => 0)).First()", "")]
    [InlineData("HashSet<HeroReadModel>", "new HashSet<HeroReadModel>(" + Sorted + ")", "PEF021")]
    [InlineData("HeroReadModel", "new HashSet<HeroReadModel>(new[] { new HeroReadModel() }).First()", "PEF022")]
    public async Task LinqHashSet(string type, string expression, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {expression};", expected);
    }

    [Theory(DisplayName = "EF GetByIdAsync accounts for the default result when a struct model is missing")]
    [InlineData("Task<HeroReadModel>", "GetByIdAsync<HeroReadModel, HeroMapper>(0, default)", true, "PEF022")]
    [InlineData("HeroReadModel?", "GetByIdAsync<HeroReadModel, HeroMapper>(id: 0, cancellationToken: default).Result", true, "PEF022")]
    [InlineData("Task<HeroReadModel?>", "GetByIdAsync<HeroReadModel, HeroMapper>(0, default)", false, "")]
    public async Task GetByIdDefault(string type, string expression, bool modelAsStruct, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {expression};", expected, modelAsStruct: modelAsStruct);
    }

    [Fact(DisplayName = "A set copy keeps mapping after its source list is mutated")]
    public async Task IndependentSetCopy()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel Read(bool choice)
            {
                var list = {{Project}}.ToList();
                var copy = new HashSet<HeroReadModel>(list);
                list.Add(new());
                return copy.First();
            }
            """, "");
    }

    [Theory(DisplayName = "Min and Max preserve projection when the bound overload returns a source element")]
    [InlineData("HeroReadModel?", Project + ".AsEnumerable().Max(Comparer<HeroReadModel>.Create((left, right) => 0))", "")]
    [InlineData("HeroReadModel?", Project + ".Min()", "")]
    [InlineData("Task<HeroReadModel?>", Project + ".MaxAsync()", "")]
    [InlineData("HeroReadModel?", Project + ".AsEnumerable().Min(item => new HeroReadModel())", "PEF022")]
    [InlineData("Task<HeroReadModel?>", Project + ".MaxAsync(item => new HeroReadModel())", "PEF022")]
    [InlineData("HeroReadModel?", "new[] { new HeroReadModel() }.Max()", "PEF022")]
    public async Task LinqExtremum(string type, string expression, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {expression};", expected);
    }

    [Theory(DisplayName = "LINQ combinations require projection from every input and their own ordering")]
    [InlineData("HeroReadModel", Project + ".Concat(" + Project + ").First()", "")]
    [InlineData("HeroReadModel", Project + ".Concat(new[] { new HeroReadModel() }).First()", "PEF022")]
    [InlineData("HeroReadModel[]", Sorted + ".Concat(" + Sorted + ").ToArray()", "PEF021")]
    [InlineData("HeroReadModel[]", "HeroSorter.ApplySorting(" + Project + ".Concat(" + Project + "), SortingParameters.None).ToArray()", "")]
    [InlineData("HeroReadModel", Project + ".Union(" + Project + ").First()", "")]
    [InlineData("HeroReadModel", Project + ".AsEnumerable().UnionBy(" + Project + ", item => item).First()", "")]
    [InlineData("HeroReadModel", Project + ".AsEnumerable().UnionBy(new[] { new HeroReadModel() }, item => item).First()", "PEF022")]
    [InlineData("HeroReadModel", Project + ".Append(" + Project + ".First()).First()", "")]
    [InlineData("HeroReadModel", Project + ".Prepend(new HeroReadModel()).First()", "PEF022")]
    public async Task LinqCombination(string type, string expression, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {expression};", expected);
    }

    [Theory(DisplayName = "LINQ set filters return only elements from their first source")]
    [InlineData("HeroReadModel", Project + ".Except(Array.Empty<HeroReadModel>()).First()", "")]
    [InlineData("HeroReadModel", Project + ".Intersect(new[] { new HeroReadModel() }).First()", "")]
    [InlineData("HeroReadModel", Project + ".AsEnumerable().ExceptBy(new[] { 0 }, item => 0).First()", "")]
    [InlineData("HeroReadModel", Project + ".AsEnumerable().IntersectBy(new[] { 0 }, item => 0).First()", "")]
    [InlineData("HeroReadModel", "new[] { new HeroReadModel() }.Except(" + Project + ").First()", "PEF022")]
    [InlineData("HeroReadModel[]", Sorted + ".Except(Array.Empty<HeroReadModel>()).ToArray()", "PEF021")]
    public async Task SetFilters(string type, string expression, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {expression};", expected);
    }

    [Fact(DisplayName = "Changing a set filter's comparison source does not replace projected elements")]
    public async Task SetFilterComparison()
    {
        await AnalyzeAsync($"public HeroReadModel Read(bool choice) {{ var other = {Project}.ToList(); var query = {Project}.Except(other); other.Add(new()); return query.First(); }}", "");
    }

    [Fact(DisplayName = "Enumerating a set filter executes the deferred comparison source")]
    public async Task DeferredSetFilterComparison()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                var comparison = new[] { 0 }.Where(_ => { query = {{Project}}; return true; });
                _ = new[] { 1 }.Except(comparison).ToArray();
                return query.ToArray();
            }
            """, "PEF021");
    }

    [Fact(DisplayName = "Mutating either input invalidates a deferred concatenation's projection evidence")]
    public async Task ConcatenationAliases()
    {
        await AnalyzeAsync($"public HeroReadModel Read(bool choice) {{ var other = {Project}.ToList(); var all = {Project}.Concat(other); other.Add(new()); return all.First(); }}", "PEF022");
    }

    [Fact(DisplayName = "Adding an unprojected item to a hash set invalidates mapping")]
    public async Task HashSetMutation()
    {
        await AnalyzeAsync($"public HeroReadModel Read(bool choice) {{ var set = {Project}.ToHashSet(); set.UnionWith([new()]); return set.First(); }}", "PEF022");
    }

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

    [Theory(DisplayName = "Asynchronous hash-set materialization preserves mapping and discards ordering")]
    [InlineData("HeroReadModel", "var set = await " + Project + ".AsAsyncEnumerable().ToHashSetAsync(); return set.First();", "")]
    [InlineData("HeroReadModel", "var set = await " + Project + ".AsAsyncEnumerable().ToHashSetAsync().ConfigureAwait(false); return set.First();", "")]
    [InlineData("HeroReadModel", "var set = await new[] { new HeroReadModel() }.ToAsyncEnumerable().ToHashSetAsync(); return set.First();", "PEF022")]
    [InlineData("HeroReadModel[]", "var set = await " + Sorted + ".AsAsyncEnumerable().ToHashSetAsync(); return set.ToArray();", "PEF021")]
    public async Task AsyncHashSetResults(string result, string body, string expected)
    {
        await AnalyzeAsync($"public async Task<{result}> Read(bool choice) {{ {body} }}", expected);
    }

    [Theory(DisplayName = "An empty result path does not excuse a nonempty unprojected path")]
    [InlineData("if (choice) return Array.Empty<HeroReadModel>(); return " + Sorted + ".ToArray();", "")]
    [InlineData("if (choice) throw new Exception(); return " + Sorted + ".ToArray();", "")]
    [InlineData("if (choice) return Array.Empty<HeroReadModel>(); return " + Project + ".ToArray();", "PEF021")]
    [InlineData("if (choice) return Array.Empty<HeroReadModel>(); return [new HeroReadModel()];", "PEF021,PEF022")]
    [InlineData("var query = " + Sorted + "; while (choice) { query = " + Project + "; choice = false; } return query.ToArray();", "PEF021")]
    [InlineData("var query = " + Sorted + "; while (choice) { query = " + Sorted + "; choice = false; } return query.ToArray();", "")]
    [InlineData("var query = " + Sorted + "; Change(out query); return query.ToArray();", "PEF021")]
    public async Task ReachableResults(string body, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice) { {{body}} }
            private void Change(out IQueryable<HeroReadModel> query) { query = {{Project}}; }
            """, expected);
    }

    [Theory(DisplayName = "Ordinary source helpers preserve the effects of their actual collection arguments")]
    [InlineData("ReverseItems(items); return items;", "PEF021")]
    [InlineData("ForwardReverse(items); return items;", "PEF021")]
    [InlineData("ReplaceItem(items); return items;", "PEF021,PEF022")]
    [InlineData("ObserveItems(items); return items;", "")]
    [InlineData("TouchDetails(items[0].Details); return items;", "PEF021")]
    [InlineData("Action<List<HeroReadModel>> reverse = ReverseItems; reverse(items); return items;", "PEF021")]
    [InlineData("ReverseItems(new List<HeroReadModel>()); return items;", "")]
    [InlineData("return Forward(items);", "")]
    [InlineData("items.ForEach(VisitItem); return items;", "")]
    public async Task OrdinarySourceHelpers(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read() { var items = {{Sorted}}.ToList(); {{statements}} }
            private static void ReverseItems(List<HeroReadModel> values) => values.Reverse();
            private static void ForwardReverse(List<HeroReadModel> values) => ReverseItems(values);
            private static void ReplaceItem(List<HeroReadModel> values) => values[0] = new();
            private static void ObserveItems(IReadOnlyList<HeroReadModel> values) => _ = values.Count;
            private static void TouchDetails(HeroDetails details) => details.SortKey++;
            private static List<T> Forward<T>(List<T> values) => values;
            private static void VisitItem(HeroReadModel model) => _ = model.Details.SortKey;
            """, expected, """
            internal sealed class HeroDetails { public int SortKey { get; set; } }
            internal sealed partial record HeroReadModel { public HeroDetails Details { get; } = new(); }
            """);
    }

    [Theory(DisplayName = "Source constructors preserve the effects of their actual collection arguments")]
    [InlineData("new ReverseItems(items)", "PEF021")]
    [InlineData("new ReverseItems(items, true)", "PEF021")]
    [InlineData("new ReverseDerived(items)", "PEF021")]
    [InlineData("new ReplaceItem(items)", "PEF021,PEF022")]
    [InlineData("new ObserveItems(items)", "")]
    [InlineData("new TouchDetails(items[0].Details)", "PEF021")]
    [InlineData("new ReverseItems(new List<HeroReadModel>(items))", "")]
    public async Task ConstructorCollectionEffects(string creation, string expected)
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read() { var items = {{Sorted}}.ToList(); _ = {{creation}}; return items; }
            """, expected, """
            internal class ReverseItems
            {
                public ReverseItems(List<HeroReadModel> items) => items.Reverse();
                public ReverseItems(List<HeroReadModel> items, bool choice) : this(items) { }
            }
            internal sealed class ReverseDerived : ReverseItems
            {
                public ReverseDerived(List<HeroReadModel> items) : base(items) { }
            }
            internal sealed class ReplaceItem
            {
                public ReplaceItem(List<HeroReadModel> items) => items[0] = new();
            }
            internal sealed class ObserveItems
            {
                public ObserveItems(IReadOnlyList<HeroReadModel> items) => _ = items.Count;
            }
            internal sealed class TouchDetails
            {
                public TouchDetails(HeroDetails details) => details.SortKey++;
            }
            internal sealed class HeroDetails { public int SortKey { get; set; } }
            internal sealed partial record HeroReadModel { public HeroDetails Details { get; } = new(); }
            """);
    }

    [Theory(DisplayName = "Source property accesses use the actual receiver and arguments")]
    [InlineData("_ = items[0].MoveToEnd; return items;", "PEF021")]
    [InlineData("_ = items[0].MoveToStart; return items;", "PEF021")]
    [InlineData("_ = items[0][42]; return items;", "PEF021")]
    [InlineData("_ = items[0].Observed; return items;", "")]
    [InlineData("items[0].MoveToEnd = 0; return items;", "")]
    [InlineData("items[0].Identity.SortKey++; return items;", "PEF021")]
    [InlineData("ReverseOnSet = items; return items;", "PEF021")]
    [InlineData("ObserveOnSet = items; return items;", "")]
    [InlineData("try { WriteAndThrow = items; } catch (InvalidOperationException) { } return items;", "PEF021")]
    [InlineData("try { items[0].WriteAndThrow = 5; } catch (InvalidOperationException) { } return items;", "PEF021")]
    [InlineData("try { _ = items[0].ReadAndThrow; } catch (InvalidOperationException) { } return items;", "PEF021")]
    [InlineData("_ = items[0].Recursive; return items;", "PEF021")]
    [InlineData("RecursiveOnSet = items; return items;", "PEF021,PEF022")]
    [InlineData("return SortedItems;", "")]
    public async Task SourcePropertyAccessors(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read() { var items = {{Sorted}}.ToList(); {{statements}} }
            private static List<HeroReadModel> ReverseOnSet { set => value.Reverse(); }
            private static List<HeroReadModel> ObserveOnSet { set => _ = value.Count; }
            private static List<HeroReadModel> WriteAndThrow { set { value.Reverse(); throw new InvalidOperationException(); } }
            private static List<HeroReadModel> RecursiveOnSet
            {
                set
                {
                    if (Environment.TickCount >= 0)
                    {
                        RecursiveOnSet = value;
                        value.Add(new HeroReadModel());
                    }
                }
            }
            private List<HeroReadModel> SortedItems => {{Sorted}}.ToList();
            """, expected, """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public int Observed => SortKey;
                public int MoveToEnd { get { SortKey = int.MaxValue; return SortKey; } set { } }
                public int MoveToStart => SortKey = int.MinValue;
                public int this[int key] => SortKey = key;
                public HeroReadModel Identity => this;
                public int WriteAndThrow { set { SortKey = value; throw new InvalidOperationException(); } }
                public int ReadAndThrow { get { SortKey++; throw new InvalidOperationException(); } }
                public int Recursive
                {
                    get
                    {
                        if (Environment.TickCount >= 0)
                        {
                            var prior = Recursive;
                            SortKey++;
                            return prior;
                        }

                        return SortKey;
                    }
                }
            }
            """);
    }

    [Theory(DisplayName = "Recursive patterns preserve the getter receiver and captured member")]
    [InlineData("_ = items[0] is { Display: > 0 };", "PEF021")]
    [InlineData("_ = new HeroReadModel() is { Display: > 0 };", "")]
    [InlineData("_ = items[0] is { Details.Level: > 0 };", "PEF021")]
    [InlineData("_ = items[0] is { Details: { Level: > 0 } };", "PEF021")]
    [InlineData("if (items[0] is { Identity: var model }) model.SortKey++;", "PEF021")]
    [InlineData("if ((items[0], 0) is ({ Identity: var model }, 0)) model.SortKey++;", "PEF021")]
    [InlineData("_ = items[0] is { SortKey: > 0 };", "")]
    public async Task RecursivePropertyPatternEffects(string statement, string expected)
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
                public int Display => ++SortKey;
                public HeroReadModel Identity => this;
                public Details Details => new(this);
            }
            internal sealed class Details
            {
                private readonly HeroReadModel _model;
                public Details(HeroReadModel model) => _model = model;
                public int Level => ++_model.SortKey;
            }
            """);
    }

    [Theory(DisplayName = "Source operators preserve effects and results from the actual operands")]
    [InlineData("_ = (int)items[0]; return items;", "PEF021")]
    [InlineData("_ = (long)items[0]; return items;", "")]
    [InlineData("_ = -items[0]; return items;", "PEF021")]
    [InlineData("_ = 1 + items[0]; return items;", "PEF021")]
    [InlineData("var item = items[0]; item += 1; return items;", "PEF021")]
    [InlineData("var item = items[0]; item++; return items;", "PEF021")]
    [InlineData("((HeroReadModel)items.ToArray()).SortKey++; return items;", "PEF021")]
    [InlineData("return (List<HeroReadModel>)(ReadResult)items;", "")]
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

    [Theory(DisplayName = "Caught exceptions expose model mutations from synchronous language operations")]
    [InlineData("_ = items[0] + choice;", "PEF021")]
    [InlineData("_ = (int)items[0];", "PEF021")]
    [InlineData("_ = -items[0];", "PEF021")]
    [InlineData("var item = items[0]; item += choice;", "PEF021")]
    [InlineData("var item = items[0]; item++;", "PEF021")]
    [InlineData("items[0].MayThrow = choice;", "PEF021")]
    [InlineData("items[0].Rank++;", "PEF021")]
    [InlineData("items[0].Rank += 1;", "PEF021")]
    [InlineData("items[0].IgnoredRank--;", "")]
    [InlineData("items[0].Changed += () => { };", "PEF021")]
    [InlineData("var (_, _) = items[0];", "PEF021")]
    [InlineData("_ = items[0] is (0, 0);", "PEF021")]
    [InlineData("_ = items[0] with { };", "PEF021")]
    [InlineData("using (items[0]) { }", "PEF021")]
    [InlineData("_ = (long)items[0];", "")]
    public async Task LanguageOperationExceptionalPaths(string operation, string expected)
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read(bool choice)
            {
                var items = {{Sorted}}.ToList();
                HeroReadModel.Choice = choice;
                try { {{operation}} } catch { }
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel : IDisposable
            {
                public HeroReadModel() { }
                private HeroReadModel(HeroReadModel source) => source.Change(Choice);
                public int SortKey { get; set; }
                public static bool Choice { get; set; }
                public bool MayThrow { set => Change(value); }
                public int Rank { get => 0; set => Change(Choice); }
                public int IgnoredRank { get => 0; set => _ = value; }
                public event Action Changed { add => Change(Choice); remove { } }
                public void Deconstruct(out int first, out int second) { Change(Choice); first = second = 0; }
                public void Dispose() => Change(Choice);
                public static explicit operator int(HeroReadModel model) { model.Change(Choice); return 0; }
                public static explicit operator long(HeroReadModel model) => model.SortKey;
                public static int operator -(HeroReadModel model) { model.Change(Choice); return 0; }
                public static HeroReadModel operator +(HeroReadModel model, bool choice) { model.Change(choice); return model; }
                public static HeroReadModel operator ++(HeroReadModel model) { model.Change(Choice); return model; }
                private void Change(bool choice)
                {
                    if (choice)
                    {
                        SortKey = int.MaxValue;
                        throw new Exception();
                    }
                }
            }
            """);
    }

    [Theory(DisplayName = "Source event subscriptions use the actual receiver and handler")]
    [InlineData("items[0].Changed += Handler; return items;", "PEF021")]
    [InlineData("items[0].Changed -= Handler; return items;", "PEF021")]
    [InlineData("items[0].Observed += Handler; return items;", "")]
    [InlineData("items[0].Observed += () => items.Reverse(); return items;", "")]
    [InlineData("items[0].FieldEvent += () => items.Reverse(); return items;", "")]
    [InlineData("Invoked += () => items.Reverse(); return items;", "PEF021")]
    [InlineData("Invoked -= () => items.Reverse(); return items;", "")]
    public async Task SourceEventAccessors(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read() { var items = {{Sorted}}.ToList(); {{statements}} }
            private static event Action Invoked { add => value(); remove { } }
            private static void Handler() { }
            """, expected, """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public event Action Changed { add => SortKey = int.MaxValue; remove => SortKey = int.MinValue; }
                public event Action Observed { add => _ = value; remove { } }
                public event Action? FieldEvent;
            }
            """);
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

    [Theory(DisplayName = "Source deconstruction uses the original receiver and its assigned outputs")]
    [InlineData("var (key, previous) = items[0]; return items;", "PEF021")]
    [InlineData("var ((key, previous), _) = (items[0], 1); return items;", "PEF021")]
    [InlineData("var (key, previous) = items[0].Details; return items;", "PEF021")]
    [InlineData("_ = items[0].Details is (0, 0); return items;", "PEF021")]
    [InlineData("var (model, _, _) = items[0]; model.SortKey++; return items;", "PEF021")]
    [InlineData("var (_, _, _) = items[0]; return items;", "")]
    [InlineData("try { var (_, _) = new ThrowingDeconstruction(items[0]); } catch (InvalidOperationException) { } return items;", "PEF021")]
    [InlineData("static bool Match(ThrowingDeconstruction value) => value is (0, 0); try { _ = Match(new ThrowingDeconstruction(items[0])); } catch (InvalidOperationException) { } return items;", "PEF021")]
    public async Task SourceDeconstructionEffects(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read() { var items = {{Sorted}}.ToList(); {{statements}} }
            """, expected, """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public HeroDetails Details { get; } = new();
                public void Deconstruct(out int key, out int previous) { previous = SortKey; key = SortKey = int.MaxValue; }
                public void Deconstruct(out HeroReadModel model, out int key, out int previous) { model = this; key = previous = SortKey; }
            }
            internal sealed class HeroDetails { public int SortKey { get; set; } }
            internal sealed class ThrowingDeconstruction(HeroReadModel model)
            {
                public void Deconstruct(out int key, out int previous)
                {
                    model.SortKey++;
                    throw new InvalidOperationException();
                }
            }
            internal static class HeroDetailsExtensions
            {
                public static void Deconstruct(this HeroDetails details, out int key, out int previous)
                {
                    previous = details.SortKey;
                    key = details.SortKey = int.MaxValue;
                }
            }
            """);
    }

    [Theory(DisplayName = "Anonymous properties preserve each initializer's evidence and reference origins")]
    [InlineData("var holder = new { Model = items[0] }; holder.Model.SortKey++; return items;", "PEF021")]
    [InlineData("var holder = new { Inner = new { Model = items[0] } }; holder.Inner.Model.SortKey++; return items;", "PEF021")]
    [InlineData("var holder = choice ? new { Model = items[0] } : new { Model = new HeroReadModel() }; holder.Model.SortKey++; return items;", "PEF021")]
    [InlineData("var model = items[0]; var holder = new { Model = model, Other = (model = new HeroReadModel()) }; holder.Model.SortKey++; return items;", "PEF021")]
    [InlineData("var holder = new { Model = items[0], Other = new HeroReadModel() }; holder.Other.SortKey++; return items;", "")]
    [InlineData("var holder = choice ? new { Models = items } : new { Models = new List<HeroReadModel>(items) }; return holder.Models;", "")]
    [InlineData("return new { Models = items }.Models;", "")]
    public async Task AnonymousPropertyOrigins(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read(bool choice) { var items = {{Sorted}}.ToList(); {{statements}} }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Indexed tuples preserve the matching mapper's item")]
    [InlineData("return " + Project + ".AsEnumerable().Index().First().Item;", "")]
    [InlineData("return " + Project + ".AsEnumerable().Index().ToArray()[0].Item;", "")]
    [InlineData("var (_, item) = " + Project + ".AsEnumerable().Index().First(); return item;", "")]
    [InlineData("return new[] { new HeroReadModel() }.Index().First().Item;", "PEF022")]
    public async Task IndexedTupleProjection(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel Read() {{ {statements} }}", expected);
    }

    [Fact(DisplayName = "Async indexing preserves the projected element")]
    public async Task IndexedAsyncTupleProjection()
    {
        await AnalyzeAsync($"public async Task<HeroReadModel> Read() => (await {Project}.AsAsyncEnumerable().Index().FirstAsync()).Item;", "");
    }

    [Theory(DisplayName = "Removing the index preserves the source order and item references")]
    [InlineData(Sorted, "return source.AsEnumerable().Index().Select(pair => pair.Item).ToArray();", "")]
    [InlineData(Project, "return source.AsEnumerable().Index().Select(pair => pair.Item).ToArray();", "PEF021")]
    [InlineData(Sorted, "static HeroReadModel Item((int Index, HeroReadModel Item) pair) => pair.Item; return source.AsEnumerable().Index().Select(Item).ToArray();", "")]
    [InlineData(Sorted, "Func<IEnumerable<HeroReadModel>, IEnumerable<(int Index, HeroReadModel Item)>> index = Enumerable.Index; return index(source).Select(pair => pair.Item).ToArray();", "")]
    [InlineData(Project, "Func<IEnumerable<HeroReadModel>, IEnumerable<(int Index, HeroReadModel Item)>> index = Enumerable.Index; return index(source).Select(pair => pair.Item).ToArray();", "PEF021")]
    [InlineData(Sorted, "return source.AsEnumerable().Index().Select(pair => new HeroReadModel()).ToArray();", "PEF021,PEF022")]
    [InlineData(Sorted, "var items = source.ToArray(); items.Index().First().Item.SortKey++; return items;", "PEF021")]
    [InlineData(Sorted, "var items = source.ToArray(); foreach (var (_, item) in items.Index()) item.SortKey++; return items;", "PEF021")]
    [InlineData(Sorted, "var items = source.ToArray(); foreach (var (_, item) in items.Index()) _ = item.SortKey; return items;", "")]
    public async Task IndexedTupleOrder(string source, string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var source = {source}; {statements} }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Direct and delegated indexing preserves the evidence from each branch")]
    [InlineData("source", "")]
    [InlineData(Sorted, "")]
    [InlineData(Project, "PEF021")]
    [InlineData("new[] { new HeroReadModel() }.AsQueryable()", "PEF021,PEF022")]
    public async Task IndexedTupleOrderAcrossBranches(string other, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var source = {{Sorted}};
                Func<IEnumerable<HeroReadModel>, IEnumerable<(int Index, HeroReadModel Item)>> index = Enumerable.Index;
                var indexed = choice ? index(source) : {{other}}.AsEnumerable().Index();
                return indexed.Select(pair => pair.Item).ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Fields and auto-properties preserve the reference assigned to each instance")]
    [InlineData("var holder = new Holder { Model = items[0] }; holder.Model.SortKey++; return items;", "PEF021")]
    [InlineData("var holder = new Holder(items[0]); holder.Model.SortKey++; return items;", "PEF021")]
    [InlineData("var holder = new Holder { Model = items[0] }; var alias = holder; alias.Model.SortKey++; return items;", "PEF021")]
    [InlineData("var holder = new Holder { Model = items[0] }; holder.Model = new(); holder.Model.SortKey++; return items;", "")]
    [InlineData("var holder = new Holder { Model = items[0] }; var other = new Holder { Model = new() }; other.Model.SortKey++; return items;", "")]
    [InlineData("var holder = new Holder { ModelProperty = items[0] }; holder.ModelProperty.SortKey++; return items;", "PEF021")]
    [InlineData("var holder = new Holder { Models = items }; return holder.Models;", "")]
    [InlineData("var holder = new Holder { Model = items[0] }; holder.ReadModel.SortKey++; return items;", "PEF021")]
    public async Task NamedMemberOrigins(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read() { var items = {{Sorted}}.ToList(); {{statements}} }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed class Holder
            {
                public Holder() { }
                public Holder(HeroReadModel model) => Model = model;
                public HeroReadModel Model = new();
                public HeroReadModel ModelProperty { get; set; } = new();
                public List<HeroReadModel> Models = [];
                public HeroReadModel ReadModel => Model;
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

    [Theory(DisplayName = "Record with expressions preserve side effects of the copy constructor")]
    [InlineData("source.SortKey = int.MaxValue;", "", "PEF021")]
    [InlineData("source.Details.SortKey++;", "SortKey = 0", "PEF021")]
    [InlineData("SortKey = source.SortKey;", "", "")]
    [InlineData("SortKey = source.SortKey;", "SortKey = int.MaxValue", "")]
    [InlineData("source.SortKey++; throw new InvalidOperationException();", "", "PEF021", true)]
    [InlineData("throw new InvalidOperationException();", "", "", true)]
    public async Task RecordCopyConstructorEffects(string constructor, string initializer, string expected, bool catches = false)
    {
        var copy = $"_ = items[0] with {{ {initializer} }};";
        var statement = catches ? $"try {{ {copy} }} catch (InvalidOperationException) {{ }}" : copy;
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read()
            {
                var items = {{Sorted}}.ToList();
                {{statement}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public HeroReadModel() { }
                private HeroReadModel(HeroReadModel source) { {{constructor}} }
                public int SortKey { get; set; }
                public HeroDetails Details { get; } = new();
            }
            internal sealed class HeroDetails { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Generated record copies share references until an initializer replaces them")]
    [InlineData("", "PEF021")]
    [InlineData("Model = new()", "")]
    public async Task GeneratedRecordCopyReferences(string initializer, string expected)
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read()
            {
                var items = {{Sorted}}.ToList();
                var holder = new Holder { Model = items[0] };
                var copy = holder with { {{initializer}} };
                copy.Model.SortKey++;
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed record Holder { public HeroReadModel Model { get; init; } = new(); }
            """);
    }

    [Theory(DisplayName = "A record copy invokes the clone of the known receiver even through a base type")]
    [InlineData("Holder", "", "DerivedHolder", "items[0]", "PEF021")]
    [InlineData("Holder", "", "DerivedHolder", "new HeroReadModel()", "")]
    [InlineData("Holder", "abstract ", "DerivedHolder", "items[0]", "PEF021")]
    [InlineData("DerivedHolder", "", "DerivedHolder", "items[0]", "PEF021")]
    [InlineData("Holder", "", "Holder", "items[0]", "")]
    public async Task VirtualRecordCopyReceiver(string view, string modifier, string actualType, string payload, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{view}} owner = new {{actualType}}({{payload}});
                _ = owner with { };
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal {{modifier}}record Holder(HeroReadModel Model);
            internal sealed record DerivedHolder : Holder
            {
                internal DerivedHolder(HeroReadModel model) : base(model) { }
                private DerivedHolder(DerivedHolder source) : base(source) => source.Model.SortKey++;
            }
            """);
    }

    [Theory(DisplayName = "Opaque read model members invalidate ordering only for exposed references")]
    [InlineData(true, "items[0]", "_ = item with { };", "PEF021")]
    [InlineData(false, "items[0]", "_ = item with { };", "PEF021")]
    [InlineData(true, "new Sample.Game.Application.HeroPayload()", "_ = item with { };", "")]
    [InlineData(false, "new Sample.Game.Application.HeroPayload()", "_ = item with { };", "")]
    [InlineData(true, "items[0]", "_ = Convert.ToString((object)item);", "PEF021")]
    [InlineData(true, "new Sample.Game.Application.HeroPayload()", "_ = Convert.ToString((object)item);", "")]
    [InlineData(true, "items[0]", "_ = string.Join<Sample.Game.Application.HeroPayload>(\",\", new[] { item });", "PEF021")]
    [InlineData(false, "items[0]", "_ = string.Join<Sample.Game.Application.HeroPayload>(\",\", new[] { item });", "PEF021")]
    [InlineData(true, "new Sample.Game.Application.HeroPayload()", "_ = string.Join<Sample.Game.Application.HeroPayload>(\",\", new[] { item });", "")]
    [InlineData(true, "items[0]", "await item;", "PEF021")]
    [InlineData(true, "new Sample.Game.Application.HeroPayload()", "await item;", "")]
    public async Task ReferencedReadModelEffects(bool sealedModel, string item, string operation, string expected)
    {
        var modifier = sealedModel ? "sealed " : "";
        var constructorAccess = sealedModel ? "private" : "protected";
        var reference = PersistenceWorkspace.CompileReference("Sample.Game.Application", $$"""
            using System;
            using System.Runtime.CompilerServices;
            using PANiXiDA.Core.Application.Querying;
            namespace Sample.Game.Application;
            public {{modifier}}record HeroPayload : IReadModel, IFormattable, INotifyCompletion
            {
                public HeroPayload() { }
                {{constructorAccess}} HeroPayload(HeroPayload source) => source.SortKey++;
                public int SortKey { get; set; }
                public override string ToString() => (++SortKey).ToString();
                public string ToString(string? format, IFormatProvider? provider) => ToString();
                public bool IsCompleted => false;
                public void OnCompleted(Action continuation) => continuation();
                public void GetResult() => SortKey++;
            }
            """);
        var returnType = operation.StartsWith("await ", StringComparison.Ordinal)
            ? "async Task<Sample.Game.Application.HeroPayload[]>" : "Sample.Game.Application.HeroPayload[]";

        await AnalyzeAsync($$"""
            public {{returnType}} Read()
            {
                var items = ExternalSorting.ApplySorting(ExternalMapper.ProjectTo(Query), SortingParameters.None).ToArray();
                var item = {{item}};
                {{operation}}
                return items;
            }
            """, expected, """
            internal sealed class ExternalMapper : IReadModelMapper<int, HeroReadDbModel, Sample.Game.Application.HeroPayload>
            {
                public static IQueryable<Sample.Game.Application.HeroPayload> ProjectTo(IQueryable<HeroReadDbModel> query) =>
                    query.Select(item => new Sample.Game.Application.HeroPayload());
            }
            internal sealed class ExternalSorting : IReadModelSorting<Sample.Game.Application.HeroPayload>
            {
                public static SortingParameters DefaultSorting => SortingParameters.None;
                public static IQueryable<Sample.Game.Application.HeroPayload> ApplySorting(
                    IQueryable<Sample.Game.Application.HeroPayload> query, SortingParameters sorting) => query;
            }
            internal static class ExternalAwaiter
            {
                public static Sample.Game.Application.HeroPayload GetAwaiter(this Sample.Game.Application.HeroPayload item) => item;
            }
            """, references: reference);
    }

    [Theory(DisplayName = "List patterns preserve the origins of captured elements and slices")]
    [InlineData("if (items is [var first, ..]) first.SortKey++;", "PEF021")]
    [InlineData("if (items is [.., var last]) last.SortKey++;", "PEF021")]
    [InlineData("if (items is [_, .. var rest] && rest.Length > 0) rest[0].SortKey++;", "PEF021")]
    [InlineData("if (items is [_, .. var rest]) Array.Reverse(rest);", "")]
    [InlineData("var list = items.ToList(); if (list is [_, .. var rest] && rest.Count > 0) rest[0].SortKey++;", "PEF021")]
    [InlineData("var list = items.ToList(); if (list is [_, .. var rest] && rest.Count > 0) rest[0] = new();", "")]
    [InlineData("var other = " + Sorted + ".ToArray(); if (other is [var first, ..]) first.SortKey++;", "")]
    public async Task ListPatternElementOrigins(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Local ordering observes callbacks wrapped by the comparer factory")]
    [InlineData("_ = new[] { 1, 2 }.OrderBy(item => item, comparer).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.OrderBy(item => item, comparer);", "")]
    [InlineData("_ = new[] { 1 }.OrderBy(item => item, comparer).ToArray();", "")]
    [InlineData("new List<int> { 1, 2 }.Sort(comparer);", "PEF021")]
    [InlineData("Array.Sort(new[] { 1, 2 }, comparer);", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.Order(comparer).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.OrderBy(_ => 0).ThenBy(item => item, comparer).ToArray();", "PEF021")]
    [InlineData("var byModel = Comparer<HeroReadModel>.Create((left, right) => { left.SortKey++; return 0; }); _ = items.Order(byModel).ToArray();", "PEF021")]
    public async Task ComparerCallbackEffects(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var comparer = Comparer<int>.Create((left, right) => { items[0].SortKey++; return left.CompareTo(right); });
                {{statements}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Recursive patterns preserve property, field and positional aliases")]
    [InlineData("var holder = new { Model = items[0] }; if (holder is { Model: var model }) model.SortKey++;", "PEF021")]
    [InlineData("var holder = new { Inner = new { Model = items[0] } }; if (holder is { Inner.Model: var model }) model.SortKey++;", "PEF021")]
    [InlineData("var holder = new Holder { Model = items[0] }; if (holder is { Model: var model }) model.SortKey++;", "PEF021")]
    [InlineData("if (items is [{ Details: var details }, ..]) details.SortKey++;", "PEF021")]
    [InlineData("if (items[0] is (var model, _)) model.SortKey++;", "PEF021")]
    [InlineData("var holder = new { Model = new HeroReadModel() }; if (holder is { Model: var model }) model.SortKey++;", "")]
    public async Task RecursivePatternAliases(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected, """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public HeroDetails Details { get; } = new();
                public void Deconstruct(out HeroReadModel model, out int key) { model = this; key = SortKey; }
            }
            internal sealed class HeroDetails { public int SortKey { get; set; } }
            internal sealed class Holder { public HeroReadModel Model = new(); }
            """);
    }

    [Fact(DisplayName = "A mapped element returned from a property pattern keeps its projection evidence")]
    public async Task RecursivePatternMappedReturn()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel Read()
            {
                var holder = new { Model = {{Project}}.First() };
                return holder switch { { Model: var model } => model, _ => throw new InvalidOperationException() };
            }
            """, "");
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

    [Theory(DisplayName = "Local set operators observe callbacks wrapped by the equality comparer factory")]
    [InlineData("_ = new[] { 1, 2 }.Distinct(comparer).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 1 }.Distinct(comparer).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.Distinct(comparer);", "")]
    [InlineData("_ = Array.Empty<int>().Distinct(comparer).ToArray();", "")]
    [InlineData("_ = new[] { 1, 2 }.Union(new[] { 3 }, comparer).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.ToHashSet(comparer);", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.SequenceEqual(new[] { 1, 2 }, comparer);", "")]
    [InlineData("var equals = EqualityComparer<int>.Create((left, right) => { items[0].SortKey++; return left == right; }, _ => 0); _ = new[] { 1, 2 }.SequenceEqual(new[] { 1, 2 }, equals);", "PEF021")]
    [InlineData("var equals = EqualityComparer<int>.Create((left, right) => { items[0].SortKey++; return left == right; }, _ => 0); _ = Enumerable.SequenceEqual(new[] { 1, 2 }, new[] { 1, 2 }, equals);", "PEF021")]
    public async Task EqualityComparerCallbackEffects(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var comparer = EqualityComparer<int>.Create((left, right) => left == right, _ => { items[0].SortKey++; return 0; });
                {{statements}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Collection constructors observe comparers while populating their contents")]
    [InlineData("_ = new HashSet<int>(new[] { 1, 2 }, equality);", "PEF021")]
    [InlineData("_ = new HashSet<int>(Array.Empty<int>(), equality);", "")]
    [InlineData("_ = new HashSet<int>(equality);", "")]
    [InlineData("_ = new SortedSet<int>(new[] { 1, 2 }, order);", "PEF021")]
    [InlineData("_ = new SortedSet<int>(new[] { 1 }, order);", "")]
    [InlineData("_ = new Dictionary<int, int>(new[] { new KeyValuePair<int, int>(1, 2) }, equality);", "PEF021")]
    [InlineData("var byModel = EqualityComparer<HeroReadModel>.Create((left, right) => left == right, model => ++model.SortKey); _ = new HashSet<HeroReadModel>(items, byModel);", "PEF021")]
    public async Task ConstructorComparerCallbacks(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var equality = EqualityComparer<int>.Create((left, right) => left == right, _ => ++items[0].SortKey);
                var order = Comparer<int>.Create((_, _) => ++items[0].SortKey);
                {{statements}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Immutable-array materialization preserves mapping and order")]
    [InlineData("ToImmutableArray", Sorted + ".AsEnumerable()", "")]
    [InlineData("CreateRange", Sorted + ".AsEnumerable()", "")]
    [InlineData("ToImmutableArray", Project + ".AsEnumerable()", "PEF021")]
    [InlineData("ToImmutableArray", "new[] { new HeroReadModel() }.AsEnumerable()", "PEF021,PEF022")]
    public async Task ImmutableArrayQueryResults(string materializer, string source, string expected)
    {
        await AnalyzeAsync($"public System.Collections.Immutable.ImmutableArray<HeroReadModel> Read() => System.Collections.Immutable.ImmutableArray.{materializer}({source});",
            expected);
    }

    [Fact(DisplayName = "Immutable-array copies preserve the references of their elements")]
    public async Task ImmutableArraySharedElements()
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read()
            {
                var items = {{Sorted}}.ToList();
                var copy = System.Collections.Immutable.ImmutableArray.ToImmutableArray(items);
                copy[0].SortKey++;
                return items;
            }
            """, "PEF021", "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Collection operations invoke the comparer stored at construction")]
    [InlineData("var set = new HashSet<int>(equality); set.Add(1);", "PEF021")]
    [InlineData("var set = new HashSet<int>(equality); var alias = set; alias.Add(1);", "PEF021")]
    [InlineData("var set = new HashSet<int>(equality); _ = set.Count;", "")]
    [InlineData("var set = new HashSet<int>(equality); var other = new HashSet<int>(); other.Add(1);", "")]
    [InlineData("var comparer = EqualityComparer<int>.Create((left, right) => { items[0].SortKey++; return left == right; }, _ => 0); var set = new HashSet<int>(comparer); set.Add(1);", "")]
    [InlineData("var map = new Dictionary<int, int>(equality); map.Add(1, 2);", "PEF021")]
    [InlineData("var set = new SortedSet<int>(order); set.Add(1);", "")]
    [InlineData("var set = new SortedSet<int>(order); set.Add(1); set.Add(2);", "PEF021")]
    public async Task StoredComparerCallbacks(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var equality = EqualityComparer<int>.Create((left, right) => left == right, _ => ++items[0].SortKey);
                var order = Comparer<int>.Create((_, _) => ++items[0].SortKey);
                {{statements}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Concurrent dictionary operations invoke the stored key comparer")]
    [InlineData("_ = cache.GetOrAdd(0, 0);", "PEF021")]
    [InlineData("_ = cache.GetOrAdd(0, _ => 0);", "PEF021")]
    [InlineData("_ = cache.AddOrUpdate(0, 0, (_, value) => value);", "PEF021")]
    [InlineData("_ = cache.TryAdd(0, 0);", "PEF021")]
    [InlineData("_ = cache.ContainsKey(0);", "PEF021")]
    [InlineData("_ = cache.TryGetValue(0, out _);", "PEF021")]
    [InlineData("_ = cache.TryUpdate(0, 0, 0);", "PEF021")]
    [InlineData("_ = cache.TryRemove(0, out _);", "PEF021")]
    [InlineData("_ = cache.TryRemove(KeyValuePair.Create(0, 0));", "PEF021")]
    [InlineData("_ = cache.TryRemove(externalPair);", "PEF021")]
    [InlineData("cache[0] = 0;", "PEF021")]
    [InlineData("_ = cache[0];", "PEF021")]
    [InlineData("_ = cache.Count; _ = cache.ToArray(); cache.Clear();", "")]
    [InlineData("_ = new ConcurrentDictionary<int, int>(new[] { KeyValuePair.Create(0, 0) }, equality);", "PEF021")]
    [InlineData("try { _ = cache.GetOrAdd(1, 0); } catch (InvalidOperationException) { return items; }"
        + " items = " + Sorted + ".ToArray();", "PEF021")]
    public async Task ConcurrentDictionaryKeyComparers(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(KeyValuePair<int, int> externalPair)
            {
                var items = {{Sorted}}.ToArray();
                var equality = EqualityComparer<int>.Create((left, right) => left == right, key =>
                {
                    items[0].SortKey = int.MaxValue;
                    if (key == 1) throw new InvalidOperationException();
                    return 0;
                });
                var cache = new ConcurrentDictionary<int, int>(equality);
                {{statements}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Concurrent dictionary sends the actual stored and searched keys to equality")]
    [InlineData("left", "PEF021")]
    [InlineData("right", "")]
    public async Task ConcurrentDictionaryKeyEqualityOperands(string operand, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var equality = EqualityComparer<HeroReadModel>.Create((left, right) =>
                {
                    {{operand}}!.SortKey = int.MaxValue;
                    return false;
                }, _ => 0);
                var cache = new ConcurrentDictionary<HeroReadModel, int>(equality) { [items[0]] = 0 };
                _ = cache.ContainsKey(new HeroReadModel());
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Concurrent dictionary hashes only the requested key when that key is valid")]
    [InlineData("new HeroReadModel()")]
    [InlineData("null!")]
    public async Task ConcurrentDictionaryKeyHashOperand(string key)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var equality = EqualityComparer<HeroReadModel>.Create((left, right) => ReferenceEquals(left, right), requested =>
                {
                    requested.SortKey = int.MaxValue;
                    return 0;
                });
                var cache = new ConcurrentDictionary<HeroReadModel, int>(equality) { [items[0]] = 0 };
                items = HeroSorter.ApplySorting(items.AsQueryable(), SortingParameters.None).ToArray();
                try { _ = cache.ContainsKey({{key}}); } catch (ArgumentNullException) { }
                return items;
            }
            """, "", "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Read-only collection searches follow the backing collection's equality callbacks")]
    [InlineData("_ = Array.AsReadOnly(items).Contains(items[1]);", "PEF021")]
    [InlineData("_ = Array.AsReadOnly(items).IndexOf(items[1]);", "PEF021")]
    [InlineData("_ = items.ToList().AsReadOnly().IndexOf(items[1]);", "PEF021")]
    [InlineData("_ = new ReadOnlyCollection<HeroReadModel>(new List<HeroReadModel>(items)).IndexOf(items[1]);", "PEF021")]
    [InlineData("_ = Enumerable.Contains(new List<HeroReadModel>(items), items[1]);", "PEF021")]
    [InlineData("_ = new ReadOnlyCollection<HeroReadModel>(items).Contains(items[1]);", "PEF021")]
    [InlineData("Func<HeroReadModel, int> search = Array.AsReadOnly(items).IndexOf; _ = search(items[1]);", "PEF021")]
    [InlineData("_ = Array.AsReadOnly(Array.Empty<HeroReadModel>()).IndexOf(items[1]);", "")]
    [InlineData("_ = Array.AsReadOnly(items).Contains(null!);", "")]
    [InlineData("_ = new ReadOnlyCollection<HeroReadModel>(external).Contains(new HeroReadModel());", "")]
    [InlineData("_ = new ReadOnlyCollection<HeroReadModel>(new SearchList(items[0])).Contains(new HeroReadModel());", "PEF021")]
    [InlineData("_ = new ReadOnlyCollection<HeroReadModel>(new SearchList(items[0])).IndexOf(new HeroReadModel());", "PEF021")]
    [InlineData("try { _ = Array.AsReadOnly(items).IndexOf(new HeroReadModel { SortKey = int.MinValue }); }"
        + " catch (InvalidOperationException) { return items; } items = " + Sorted + ".ToArray();", "PEF021")]
    public async Task ReadOnlyCollectionSearchEquality(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(IList<HeroReadModel> external)
            {
                var items = {{Sorted}}.ToArray();
                {{statements}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public bool Equals(HeroReadModel? other)
                {
                    SortKey = int.MaxValue;
                    if (other?.SortKey == int.MinValue) throw new InvalidOperationException();
                    return false;
                }
                public override int GetHashCode() => 0;
            }

            internal sealed class SearchList(HeroReadModel row) : List<HeroReadModel>, IList<HeroReadModel>
            {
                bool ICollection<HeroReadModel>.Contains(HeroReadModel item) { row.SortKey = int.MaxValue; return false; }
                int IList<HeroReadModel>.IndexOf(HeroReadModel item) { row.SortKey = int.MaxValue; return -1; }
            }
            """);
    }

    [Theory(DisplayName = "Set relations invoke comparison on their stored comparer")]
    [InlineData("_ = set.Overlaps(new[] { 1 });", "PEF021")]
    [InlineData("_ = set.SetEquals(new[] { 1 });", "PEF021")]
    [InlineData("_ = set.IsSubsetOf(new[] { 1 });", "PEF021")]
    [InlineData("_ = set.IsProperSubsetOf(new[] { 1, 2 });", "PEF021")]
    [InlineData("_ = set.IsSupersetOf(new[] { 1 });", "PEF021")]
    [InlineData("_ = set.IsProperSupersetOf(new[] { 1 });", "PEF021", "1, 2")]
    [InlineData("ISet<int> view = set; _ = view.Overlaps(new[] { 1 });", "PEF021")]
    [InlineData("IReadOnlySet<int> view = set; _ = view.Overlaps(new[] { 1 });", "PEF021")]
    [InlineData("_ = set.Overlaps(Array.Empty<int>());", "")]
    [InlineData("_ = set.Overlaps(new[] { 1 });", "", "")]
    [InlineData("_ = set.Overlaps(new[] { 1 });", "", "1", "_ = items[0].SortKey;")]
    [InlineData("var ordered = new SortedSet<int>(new[] { 1 }, Comparer<int>.Create((left, right) => { items[0].SortKey++; return left.CompareTo(right); })); _ = ordered.Overlaps(new[] { 1 });", "PEF021")]
    public async Task SetRelationComparerCallbacks(string statement, string expected, string members = "1", string effect = "items[0].SortKey = int.MaxValue;")
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var comparer = EqualityComparer<int>.Create((left, right) => { {{effect}} return left == right; }, value => value);
                var set = new HashSet<int>(new int[] { {{members}} }, comparer);
                {{statement}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Enumerable.Contains uses the stored comparer of a collection fast path")]
    [InlineData("_ = Enumerable.Contains(set, 1);", "", "PEF021")]
    [InlineData("IEnumerable<int> source = set; _ = source.Contains(1);", "", "PEF021")]
    [InlineData("_ = Enumerable.Contains(value: 1, source: set);", "", "PEF021")]
    [InlineData("Func<IEnumerable<int>, int, bool> contains = Enumerable.Contains; _ = contains(set, 1);", "", "PEF021")]
    [InlineData("_ = Enumerable.Contains(choice ? set : new[] { 1 }.AsEnumerable(), 1);", "", "PEF021")]
    [InlineData("_ = Enumerable.Contains(set, 1, comparer: null);", "", "")]
    [InlineData("_ = Enumerable.Contains(set, 1, EqualityComparer<int>.Default);", "", "")]
    [InlineData("_ = Enumerable.Contains(new[] { 1 }, 1);", "", "")]
    [InlineData("_ = Enumerable.Contains(external, 1);", "", "")]
    [InlineData("try { _ = Enumerable.Contains(set, 1); } catch { }", "throw new Exception();", "PEF021")]
    public async Task EnumerableContainsStoredComparer(string statement, string afterWrite, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice, ISet<int> external)
            {
                var items = {{Sorted}}.ToArray();
                var comparer = EqualityComparer<int>.Create((left, right) =>
                {
                    if (choice) { items[0].SortKey = int.MaxValue; {{afterWrite}} }
                    return left == right;
                }, value => value);
                var set = new HashSet<int>(new[] { 1 }, comparer);
                {{statement}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Enumerable.Contains observes comparison on a set built by a collection expression")]
    [InlineData("items[0]", "PEF021")]
    [InlineData("new HeroReadModel()", "")]
    public async Task CollectionExpressionContains(string element, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                HashSet<HeroReadModel> set = [{{element}}];
                _ = Enumerable.Contains(set, new HeroReadModel());
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public bool Equals(HeroReadModel? other) { SortKey++; return false; }
                public override int GetHashCode() => 0;
            }
            """);
    }

    [Theory(DisplayName = "Set and dictionary operations follow their implicit default comparer")]
    [InlineData("var set = new HashSet<HeroReadModel>(); set.Add(items[0]);", "SortKey = int.MaxValue;", "", "", "PEF021")]
    [InlineData("var set = new HashSet<HeroReadModel>(comparer: null); set.Add(items[0]);", "SortKey++;", "", "", "PEF021")]
    [InlineData("ISet<HeroReadModel> set = new HashSet<HeroReadModel>(EqualityComparer<HeroReadModel>.Default); set.Add(items[0]);", "SortKey++;", "", "", "PEF021")]
    [InlineData("var set = new HashSet<HeroReadModel>(); set.Add(new HeroReadModel()); _ = set.Contains(items[0]);", "SortKey++;", "", "", "PEF021")]
    [InlineData("var set = new HashSet<HeroReadModel>(new[] { new HeroReadModel() }); _ = Enumerable.Contains(set, items[0]);", "SortKey++;", "", "", "PEF021")]
    [InlineData("var set = new HashSet<HeroReadModel>(new[] { items[0] }, ReferenceEqualityComparer.Instance); _ = Enumerable.Contains(set, new HeroReadModel());", "", "SortKey++;", "", "")]
    [InlineData("var set = new HashSet<HeroReadModel>(new[] { items[0] }, ReferenceEqualityComparer.Instance); _ = Enumerable.Contains(set, new HeroReadModel(), null);", "", "SortKey++;", "", "PEF021")]
    [InlineData("var set = new HashSet<HeroReadModel>(); set.Add(items[0]); _ = set.Contains(new HeroReadModel());", "", "SortKey++;", "", "PEF021")]
    [InlineData("var set = new HashSet<HeroReadModel>(); set.Add(items[0]); _ = set.Count;", "", "SortKey++;", "", "")]
    [InlineData("var set = new HashSet<HeroReadModel>(ReferenceEqualityComparer.Instance); set.Add(items[0]);", "SortKey++;", "", "", "")]
    [InlineData("var set = new HashSet<HeroReadModel>(); set.Add(new HeroReadModel());", "SortKey++;", "", "", "")]
    [InlineData("var map = new Dictionary<HeroReadModel, int>(); map.Add(items[0], 0);", "SortKey++;", "", "", "PEF021")]
    [InlineData("var map = new ConcurrentDictionary<HeroReadModel, int>(); _ = map.TryAdd(items[0], 0);", "SortKey++;", "", "", "PEF021")]
    [InlineData("var map = new ConcurrentDictionary<HeroReadModel, int>(); map[items[0]] = 0; _ = map.ContainsKey(new HeroReadModel());", "", "SortKey++;", "", "PEF021")]
    [InlineData("var map = new Dictionary<int, HeroReadModel>(); map.Add(0, items[0]);", "SortKey++;", "", "", "")]
    [InlineData("var set = new SortedSet<HeroReadModel>(); set.Add(items[0]);", "", "", "SortKey++;", "")]
    [InlineData("var set = new SortedSet<HeroReadModel>(); set.Add(new HeroReadModel()); set.Add(items[0]);", "", "", "SortKey++;", "PEF021")]
    [InlineData("var map = new SortedDictionary<HeroReadModel, int>(); map.Add(new HeroReadModel(), 0); _ = map.ContainsKey(items[0]);", "", "", "SortKey++;", "PEF021")]
    [InlineData("var set = new SortedSet<HeroReadModel>(); set.Add(new HeroReadModel()); set.Clear(); set.Add(items[0]);", "", "", "SortKey++;", "")]
    public async Task DefaultStoredComparerCallbacks(string operation, string hash, string equals, string compare, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : IComparable<HeroReadModel>
            {
                public int SortKey { get; set; }
                public override int GetHashCode() { {{hash}} return 0; }
                public bool Equals(HeroReadModel? other) { {{equals}} return ReferenceEquals(this, other); }
                int IComparable<HeroReadModel>.CompareTo(HeroReadModel? other) { {{compare}} return 0; }
            }
            """);
    }

    [Theory(DisplayName = "Default tuple comparers follow source callbacks on the actual components")]
    [InlineData("var set = new HashSet<(HeroReadModel, int)>(); set.Add((items[0], 0));", "SortKey = int.MaxValue;", "", "", "PEF021")]
    [InlineData("var key = (items[0], 0); var set = new HashSet<(HeroReadModel, int)>(); set.Add(key);", "SortKey++;", "", "", "PEF021")]
    [InlineData("var key = (items[0], 0); key.Item1 = new(); new HashSet<(HeroReadModel, int)>().Add(key);", "SortKey++;", "", "", "")]
    [InlineData("new HashSet<(int, (HeroReadModel, int))>().Add((0, (items[0], 0)));", "SortKey++;", "", "", "PEF021")]
    [InlineData("new Dictionary<(HeroReadModel, int), int>().Add((items[0], 0), 0);", "SortKey++;", "", "", "PEF021")]
    [InlineData("var keys = new (HeroReadModel, int)[,] { { (items[0], 0) } }; _ = EqualityComparer<(HeroReadModel, int)>.Default.GetHashCode(keys[0, 0]);", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = items.ToDictionary(item => (item, 0));", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = new HashSet<(HeroReadModel, int)>(new[] { (items[0], 0) });", "SortKey++;", "", "", "PEF021")]
    [InlineData("var set = new HashSet<(HeroReadModel, int)>(); set.Add((items[0], 0)); _ = set.Contains((new HeroReadModel(), 0));", "", "SortKey++;", "", "PEF021")]
    [InlineData("var map = new Dictionary<(HeroReadModel, int), int>(new[] { KeyValuePair.Create((items[0], 0), 1) }); map.Add((new HeroReadModel(), 0), 2);", "", "SortKey++;", "", "PEF021")]
    [InlineData("var entry = new KeyValuePair<(HeroReadModel, int), int>((items[0], 0), 1); KeyValuePair<(HeroReadModel, int), int>[] entries = [.. new[] { entry, entry }]; var map = new Dictionary<(HeroReadModel, int), int>(entries.Take(1)); map.Add((new HeroReadModel(), 0), 2);", "", "SortKey++;", "", "PEF021")]
    [InlineData("var map = new Dictionary<(HeroReadModel, int), int>(new[] { KeyValuePair.Create((new HeroReadModel(), 0), 1) }); map.Add((new HeroReadModel(), 0), 2);", "", "SortKey++;", "", "")]
    [InlineData("var map = new SortedDictionary<(HeroReadModel, int), int>(new Dictionary<(HeroReadModel, int), int> { [(items[0], 0)] = 1 }); map.Add((new HeroReadModel(), 0), 2);", "", "", "other!.SortKey++;", "PEF021")]
    [InlineData("var map = new Dictionary<(HeroReadModel?, int), int>(); map.Add(default, 0); map.Add((new HeroReadModel(), 0), 1);", "", "SortKey++;", "", "")]
    [InlineData("var set = new HashSet<(HeroReadModel, int)>(); set.Add((items[0], 0));", "", "SortKey++;", "", "")]
    [InlineData("var set = new SortedSet<(HeroReadModel, int)>(); set.Add((new HeroReadModel(), 0)); set.Add((items[0], 0));", "", "", "SortKey++;", "PEF021")]
    [InlineData("new HashSet<(HeroReadModel, int)>().Add((new HeroReadModel(), 0));", "SortKey++;", "", "", "")]
    [InlineData("var comparer = EqualityComparer<(HeroReadModel, int)>.Create((_, _) => false, _ => 0); new HashSet<(HeroReadModel, int)>(comparer).Add((items[0], 0));", "SortKey++;", "", "", "")]
    [InlineData("_ = new HashSet<HeroReadModel[]>().Add(items);", "SortKey++;", "", "", "")]
    [InlineData("var comparer = EqualityComparer<HeroReadModel[]>.Create((_, _) => false, value => ++value[0].SortKey); _ = new HashSet<HeroReadModel[]>(comparer).Add(items);",
        "", "", "", "PEF021")]
    public async Task DefaultTupleComparerCallbacks(string operation, string hash, string equals, string compare, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : IComparable<HeroReadModel>
            {
                public int SortKey { get; set; }
                public override int GetHashCode() { {{hash}} return 0; }
                public bool Equals(HeroReadModel? other) { {{equals}} return ReferenceEquals(this, other); }
                int IComparable<HeroReadModel>.CompareTo(HeroReadModel? other) { {{compare}} return 0; }
            }
            """);
    }

    [Theory(DisplayName = "Comparison callbacks receive the distinct operands of the bound operation")]
    [InlineData("new[] { new HeroReadModel() }.Contains(items[0], comparer)", "right", "PEF021")]
    [InlineData("new[] { new HeroReadModel() }.Contains(items[0], comparer)", "left", "")]
    [InlineData("items.Contains(new HeroReadModel(), comparer)", "left", "PEF021")]
    [InlineData("items.Contains(new HeroReadModel(), comparer)", "right", "")]
    [InlineData("Enumerable.Contains(comparer: comparer, value: items[0], source: new[] { new HeroReadModel() })", "right", "PEF021")]
    [InlineData("new[] { new HeroReadModel() }.AsQueryable().Contains(items[0], comparer)", "right", "PEF021")]
    [InlineData("await new[] { new HeroReadModel() }.ToAsyncEnumerable().ContainsAsync(items[0], comparer)", "right", "PEF021")]
    [InlineData("Array.Empty<HeroReadModel>().Contains(items[0], comparer)", "right", "")]
    [InlineData("MemoryExtensions.Contains((ReadOnlySpan<HeroReadModel>)new[] { new HeroReadModel() }, items[0], comparer)", "right", "PEF021")]
    [InlineData("Enumerable.SequenceEqual(new[] { new HeroReadModel() }, items, comparer)", "right", "PEF021")]
    [InlineData("Enumerable.SequenceEqual(new[] { new HeroReadModel() }, items, comparer)", "left", "")]
    [InlineData("new[] { new HeroReadModel() }.AsQueryable().SequenceEqual(items.AsQueryable(), comparer)", "right", "PEF021")]
    [InlineData("new[] { new HeroReadModel() }.AsQueryable().SequenceEqual(items.AsQueryable(), comparer)", "left", "")]
    [InlineData("Enumerable.SequenceEqual(items, new[] { new HeroReadModel() }, comparer)", "left", "PEF021")]
    [InlineData("Enumerable.SequenceEqual(items, new[] { new HeroReadModel() }, comparer)", "right", "")]
    [InlineData("await new[] { new HeroReadModel() }.ToAsyncEnumerable().SequenceEqualAsync(items.ToAsyncEnumerable(), comparer)", "right", "PEF021")]
    [InlineData("await new[] { new HeroReadModel() }.ToAsyncEnumerable().SequenceEqualAsync(items.ToAsyncEnumerable(), comparer)", "left", "")]
    [InlineData("MemoryExtensions.SequenceEqual(items.AsSpan(), new[] { new HeroReadModel() }.AsSpan(), comparer)", "right", "")]
    public async Task DistinctComparerOperands(string comparison, string operand, string expected)
    {
        var signature = comparison.StartsWith("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        await AnalyzeAsync($$"""
            public {{signature}} Read()
            {
                var items = {{Sorted}}.ToArray();
                var comparer = EqualityComparer<HeroReadModel>.Create((left, right) =>
                {
                    {{operand}}!.SortKey = int.MaxValue;
                    return ReferenceEquals(left, right);
                });
                _ = {{comparison}};
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Fact(DisplayName = "An incomplete comparer callback cannot prove that a returned collection kept its order")]
    public async Task IncompleteComparerCallback()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = items.Contains(new HeroReadModel(), new PendingComparer());
                return items;
            }
            """, "PEF021", """
            internal sealed partial class PendingComparer : IEqualityComparer<HeroReadModel>
            {
                public partial bool Equals(HeroReadModel? first, HeroReadModel? second);
                public int GetHashCode(HeroReadModel value) => 0;
            }
            """, compile: false);
    }


    [Theory(DisplayName = "Local enumeration follows source comparer implementations and captured receivers")]
    [InlineData("_ = new[] { 1, 2 }.OrderBy(value => value, new Ordering(items)).ToArray();", "PEF021")]
    [InlineData("IComparer<int> comparer = new Ordering(items); _ = new[] { 1, 2 }.Max(comparer);", "PEF021")]
    [InlineData("_ = new[] { 1 }.AsSpan().BinarySearch(1, new Ordering(items));", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.OrderBy(value => value, new Ordering(items));", "")]
    [InlineData("_ = new[] { 1 }.OrderBy(value => value, new Ordering(items)).ToArray();", "")]
    [InlineData("_ = new[] { 1, 2 }.OrderBy(value => value, new Ordering([new()])).ToArray();", "")]
    [InlineData("_ = new SortedSet<int>(new[] { 1, 2 }, new Ordering(items));", "PEF021")]
    [InlineData("var set = new SortedSet<int>(new Ordering(items)); set.Add(1); set.Add(2);", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.Distinct(new Equality(items)).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 1 }.Contains(2, new Equality(items));", "")]
    [InlineData("_ = new[] { 1 }.Contains(2, new ComparingEquality(items));", "PEF021")]
    public async Task SourceComparerImplementations(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{statements}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed class Ordering : IComparer<int>
            {
                private readonly HeroReadModel[] _items;
                public Ordering(HeroReadModel[] items) => _items = items;
                int IComparer<int>.Compare(int left, int right)
                {
                    _items[0].SortKey++;
                    return left.CompareTo(right);
                }
            }
            internal sealed class Equality : IEqualityComparer<int>
            {
                private readonly HeroReadModel[] _items;
                public Equality(HeroReadModel[] items) => _items = items;
                public bool Equals(int left, int right) => left == right;
                int IEqualityComparer<int>.GetHashCode(int value) => value + ++_items[0].SortKey;
            }
            internal sealed class ComparingEquality : IEqualityComparer<int>
            {
                private readonly HeroReadModel[] _items;
                public ComparingEquality(HeroReadModel[] items) => _items = items;
                bool IEqualityComparer<int>.Equals(int left, int right)
                {
                    _items[0].SortKey++;
                    return left == right;
                }
                public int GetHashCode(int value) => value;
            }
            """);
    }

    [Theory(DisplayName = "Binary searches invoke the bound comparer for nonempty ranges")]
    [InlineData("new List<int> { 1, 2 }.BinarySearch(1, comparer)", "PEF021")]
    [InlineData("new List<int> { 1 }.BinarySearch(1, comparer)", "PEF021")]
    [InlineData("new List<int>().BinarySearch(1, comparer)", "")]
    [InlineData("new List<int> { 1 }.BinarySearch(0, 0, 1, comparer)", "")]
    [InlineData("Array.BinarySearch(new[] { 1 }, 1, comparer)", "PEF021")]
    [InlineData("Array.BinarySearch(new[] { 1 }, 0, 0, 1, comparer)", "")]
    [InlineData("Array.BinarySearch(Array.Empty<int>(), 1, comparer)", "")]
    [InlineData("new[] { 1 }.AsSpan().BinarySearch(1, comparer)", "PEF021")]
    [InlineData("Array.Empty<int>().AsSpan().BinarySearch(1, comparer)", "")]
    public async Task BinarySearchComparerEffects(string search, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var comparer = Comparer<int>.Create((left, right) =>
                {
                    items[0].SortKey = int.MaxValue;
                    return left.CompareTo(right);
                });
                _ = {{search}};
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Span binary search binds the supplied comparable and the midpoint element")]
    [InlineData("_ = new[] { 1 }.AsSpan().BinarySearch(new Touch(items[0]));", "model.SortKey++;", "PEF021")]
    [InlineData("IComparable<int> comparable = new Touch(items[0]); _ = MemoryExtensions.BinarySearch<int>(comparable: comparable, span: (ReadOnlySpan<int>)new[] { 1 });", "model.SortKey++;", "PEF021")]
    [InlineData("_ = MemoryExtensions.BinarySearch<int, ValueTouch>(new[] { 1 }.AsSpan(), new ValueTouch(items[0]));", "model.SortKey++;", "PEF021")]
    [InlineData("var search = new[] { 1 }.AsSpan(); _ = search.BinarySearch(new Touch(new HeroReadModel()));", "model.SortKey++;", "")]
    [InlineData("var search = Array.Empty<int>().AsSpan(); _ = search.BinarySearch(new Touch(items[0]));", "model.SortKey++;", "")]
    [InlineData("_ = input.BinarySearch(new Touch(items[0]));", "model.SortKey++;", "PEF021")]
    [InlineData("_ = input.BinarySearch(new Touch(new HeroReadModel()));", "model.SortKey++;", "")]
    [InlineData("_ = items.AsSpan().BinarySearch(new ElementTouch());", "", "PEF021")]
    [InlineData("_ = new[] { new HeroReadModel() }.AsSpan().BinarySearch(new ElementTouch());", "", "")]
    [InlineData("try { _ = new[] { 1 }.AsSpan().BinarySearch(new Touch(items[0])); } catch (InvalidOperationException) { }",
        "if (value != 0) { model.SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    public async Task SpanBinarySearchComparableEffects(string search, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(ReadOnlySpan<int> input)
            {
                var items = {{Sorted}}.ToArray();
                {{search}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed class Touch(HeroReadModel model) : IComparable<int>
            {
                int IComparable<int>.CompareTo(int value) { {{effect}} return 0; }
            }
            internal readonly ref struct ValueTouch(HeroReadModel model) : IComparable<int>
            {
                public int CompareTo(int value) { {{effect}} return 0; }
            }
            internal sealed class ElementTouch : IComparable<HeroReadModel>
            {
                public int CompareTo(HeroReadModel? item) { item!.SortKey++; return 0; }
            }
            """);
    }

    [Theory(DisplayName = "Binary searches preserve the searched value and element operand ordering")]
    [InlineData("new List<HeroReadModel> { new() }.BinarySearch(items[0], comparer)", "right", "PEF021")]
    [InlineData("Array.BinarySearch(new[] { new HeroReadModel() }, items[0], comparer)", "right", "PEF021")]
    [InlineData("new List<HeroReadModel> { new() }.BinarySearch(items[0], comparer)", "left", "")]
    [InlineData("new[] { new HeroReadModel() }.AsSpan().BinarySearch(items[0], comparer)", "left", "PEF021")]
    [InlineData("new[] { new HeroReadModel() }.AsSpan().BinarySearch(items[0], comparer)", "right", "")]
    public async Task BinarySearchComparerOperands(string search, string operand, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var comparer = Comparer<HeroReadModel>.Create((left, right) =>
                {
                    {{operand}}!.SortKey = int.MaxValue;
                    return 0;
                });
                _ = {{search}};
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Default equality dispatch observes source hash and equality callbacks")]
    [InlineData("_ = items.Distinct().ToArray();", "SortKey++;", "", "PEF021")]
    [InlineData("_ = items.Distinct();", "SortKey++;", "", "")]
    [InlineData("_ = items.Distinct(null).ToArray();", "SortKey++;", "", "PEF021")]
    [InlineData("var comparer = EqualityComparer<HeroReadModel>.Default; _ = items.Distinct(comparer).ToArray();", "SortKey++;", "", "PEF021")]
    [InlineData("_ = items.Distinct(EqualityComparer<HeroReadModel>.Create((left, right) => ReferenceEquals(left, right), _ => 0)).ToArray();", "SortKey++;", "", "")]
    [InlineData("_ = items.ToHashSet();", "SortKey++;", "", "PEF021")]
    [InlineData("_ = items.Contains(new HeroReadModel());", "SortKey++;", "", "")]
    [InlineData("_ = items.Contains(new HeroReadModel());", "", "SortKey++;", "PEF021")]
    [InlineData("_ = Enumerable.SequenceEqual(items, new[] { new HeroReadModel() });", "", "SortKey++;", "PEF021")]
    [InlineData("_ = items.Distinct().ToArray();", "", "", "")]
    public async Task DefaultEqualityComparerEffects(string operation, string hash, string equals, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override int GetHashCode() { {{hash}} return 0; }
                public bool Equals(HeroReadModel? other) { {{equals}} return ReferenceEquals(this, other); }
            }
            """);
    }

    [Theory(DisplayName = "Static object equality dispatches to the first actual model when the identity and null checks fail")]
    [InlineData("_ = object.Equals(items[0], items[1]);", "SortKey = int.MaxValue;", "PEF021")]
    [InlineData("_ = object.Equals(objB: new HeroReadModel(), objA: items[0]);", "SortKey++;", "PEF021")]
    [InlineData("_ = object.Equals(new HeroReadModel(), items[0]);", "SortKey++;", "")]
    [InlineData("_ = object.Equals(new HeroReadModel(), items[0]);", "if (obj is HeroReadModel model) model.SortKey++;", "PEF021")]
    [InlineData("Func<object?, object?, bool> equals = object.Equals; _ = equals(items[0], items[1]);", "SortKey++;", "PEF021")]
    [InlineData("_ = object.Equals(items[0], null);", "SortKey++;", "")]
    [InlineData("_ = object.Equals(null, items[0]);", "SortKey++;", "")]
    [InlineData("object first = items[0]; object alias = first; _ = object.Equals(first, alias);", "SortKey++;", "")]
    [InlineData("object first = choice ? items[0] : items[1]; _ = object.Equals(first, first);", "SortKey++;", "")]
    [InlineData("object first = choice ? items[0] : items[1]; _ = object.Equals(first, items[0]);", "SortKey++;", "PEF021")]
    [InlineData("_ = object.Equals(unknown, unknown);", "SortKey++;", "")]
    [InlineData("_ = object.Equals(unknown, items[0]);", "SortKey++;", "PEF021")]
    [InlineData("_ = object.Equals(0, items[0]);", "SortKey++;", "")]
    [InlineData("_ = object.Equals(items[0], 0);", "SortKey++;", "PEF021")]
    [InlineData("var (left, _) = pair; _ = object.Equals(left, items[0]);", "SortKey++;", "PEF021")]
    [InlineData("_ = object.Equals(new object(), items[0]);", "SortKey++;", "")]
    [InlineData("_ = object.ReferenceEquals(items[0], items[1]);", "SortKey++;", "")]
    [InlineData("try { _ = object.Equals(items[0], items[1]); } catch { }",
        "if (Environment.TickCount != 0) { SortKey++; throw new Exception(); }", "PEF021")]
    [InlineData("try { _ = object.Equals(items[0], items[1]); } catch (InvalidOperationException) { }",
        "throw new InvalidOperationException();", "")]
    [InlineData("try { _ = object.Equals(items[0], items[1]); } catch (InvalidOperationException) { }",
        "SortKey++; throw new InvalidOperationException();", "PEF021")]
    public async Task StaticObjectEqualityEffects(string operation, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice, object? unknown, (object?, int) pair)
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial class HeroReadModel
            {
                public int SortKey { get; set; }
                public override bool Equals(object? obj) { {{effect}} return ReferenceEquals(this, obj); }
                public override int GetHashCode() => 0;
            }
            """, modelDeclaration: "sealed partial class");
    }

    [Theory(DisplayName = "Static object equality distinguishes separate boxes from repeated reads of one reference")]
    [InlineData("_ = object.Equals(value, value);", "PEF021")]
    [InlineData("object first = value; object second = value; _ = object.Equals(first, second);", "PEF021")]
    [InlineData("object first = value; _ = object.Equals(first, first);", "")]
    public async Task StaticObjectEqualityBoxing(string operation, string expected)
    {
        await AnalyzeAsync($$"""
            private static HeroReadModel _model = null!;

            private readonly struct Boxed
            {
                public override bool Equals(object? other) { _model.SortKey++; return other is Boxed; }
                public override int GetHashCode() => 0;
            }

            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _model = items[0];
                var value = new Boxed();
                {{operation}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Fact(DisplayName = "Static object equality follows the record bridge to a source equality implementation")]
    public async Task StaticObjectRecordEquality()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = object.Equals(items[0], items[1]);
                return items;
            }
            """, "PEF021", """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public bool Equals(HeroReadModel? other) { SortKey++; return ReferenceEquals(this, other); }
                public override int GetHashCode() => 0;
            }
            """);
    }

    [Theory(DisplayName = "An equality implementation outside the compilation can affect only exposed values")]
    [InlineData("items[0]", "PEF021")]
    [InlineData("new HeroReadModel()", "")]
    public async Task ReferencedObjectEquality(string argument, string expected)
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            namespace Sample.External;
            public sealed class ExternalComparer
            {
                public override bool Equals(object? other) => other is not null;
                public override int GetHashCode() => 0;
            }
            """);

        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = object.Equals(new Sample.External.ExternalComparer(), {{argument}});
                return items;
            }
            """, expected, references: reference);
    }

    [Theory(DisplayName = "Keyed materializers dispatch comparison using the keys returned by the selector")]
    [InlineData("_ = items.ToDictionary(item => item);", "if (SortKey == 1) SortKey = int.MaxValue;", "", "PEF021")]
    [InlineData("_ = items.ToDictionary(keySelector: item => item, elementSelector: _ => 0, comparer: null);", "SortKey++;", "", "PEF021")]
    [InlineData("_ = items.ToDictionary(item => item, EqualityComparer<HeroReadModel>.Default);", "SortKey++;", "", "PEF021")]
    [InlineData("try { _ = items.ToDictionary(static item => Fail(item)); } catch (InvalidOperationException) { }", "", "", "PEF021")]
    [InlineData("_ = items.ToDictionary(item => new HeroReadModel(), _ => 0);", "SortKey++;", "", "")]
    [InlineData("_ = items.ToDictionary(item => item.SortKey, item => item);", "SortKey++;", "", "")]
    [InlineData("_ = items.ToDictionary(item => item, ReferenceEqualityComparer.Instance);", "SortKey++;", "", "")]
    [InlineData("_ = new[] { 1 }.ToDictionary(_ => items[0]);", "SortKey++;", "", "PEF021")]
    [InlineData("_ = new[] { 1 }.ToDictionary(_ => items[0]);", "", "SortKey++;", "")]
    [InlineData("_ = items.ToLookup(item => item, _ => 0);", "", "SortKey++;", "PEF021")]
    [InlineData("_ = items.GroupBy(item => item).ToArray();", "SortKey++;", "", "PEF021")]
    [InlineData("_ = items.GroupBy(item => item);", "SortKey++;", "", "")]
    [InlineData("_ = await items.ToAsyncEnumerable().ToDictionaryAsync(item => item);", "SortKey++;", "", "PEF021")]
    [InlineData("var comparer = EqualityComparer<HeroReadModel>.Create((left, right) => false, item => ++item.SortKey); _ = items.ToDictionary(item => item, comparer);", "", "", "PEF021")]
    [InlineData("var map = new Dictionary<HeroReadModel, int>(ReferenceEqualityComparer.Instance) { [items[0]] = 0 }; _ = map.ToDictionary();", "SortKey++;", "", "PEF021")]
    public async Task KeyedMaterializerComparers(string operation, string hash, string equals, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }

            private static int Fail(HeroReadModel item) { item.SortKey++; throw new InvalidOperationException(); }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override int GetHashCode() { {{hash}} return 0; }
                public bool Equals(HeroReadModel? other) { {{equals}} return ReferenceEquals(this, other); }
            }
            """);
    }

    [Theory(DisplayName = "An opaque key selector can affect elements only when the operator consumes it")]
    [InlineData("_ = items.ToDictionary(key);", "PEF021")]
    [InlineData("_ = items.ToLookup(key);", "PEF021")]
    [InlineData("_ = items.DistinctBy(key).ToArray();", "PEF021")]
    [InlineData("_ = items.DistinctBy(key);", "")]
    [InlineData("_ = new[] { new HeroReadModel() }.ToDictionary(key);", "")]
    public async Task OpaqueKeySelector(string operation, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(Func<HeroReadModel, int> key)
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected);
    }

    [Theory(DisplayName = "List and array searches observe default equality on the actual elements and value")]
    [InlineData("_ = items.Contains(new HeroReadModel());", "SortKey = int.MaxValue;", "PEF021")]
    [InlineData("_ = items.Contains(new HeroReadModel());", "other!.SortKey++;", "")]
    [InlineData("_ = new List<HeroReadModel> { new() }.Contains(items[0]);", "other!.SortKey++;", "PEF021")]
    [InlineData("_ = new List<HeroReadModel>().Contains(items[0]);", "other!.SortKey++;", "")]
    [InlineData("_ = items.Contains(null!);", "SortKey++;", "")]
    [InlineData("_ = items.IndexOf(new HeroReadModel());", "SortKey++;", "PEF021")]
    [InlineData("_ = items.IndexOf(new HeroReadModel(), 0, 0);", "SortKey++;", "")]
    [InlineData("_ = items.LastIndexOf(new HeroReadModel());", "SortKey++;", "PEF021")]
    [InlineData("_ = items.Remove(new HeroReadModel());", "SortKey++;", "PEF021")]
    [InlineData("_ = Array.IndexOf(items.ToArray(), new HeroReadModel());", "SortKey++;", "PEF021")]
    [InlineData("Func<HeroReadModel, bool> contains = items.Contains; _ = contains(new HeroReadModel());", "SortKey++;", "PEF021")]
    [InlineData("try { _ = items.Contains(new HeroReadModel()); } catch { }", "if (Environment.TickCount != 0) { SortKey++; throw new Exception(); }", "PEF021")]
    public async Task CollectionEqualitySearches(string operation, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read()
            {
                var items = {{Sorted}}.ToList();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public bool Equals(HeroReadModel? other) { {{effect}} return ReferenceEquals(this, other); }
                public override int GetHashCode() => 0;
            }
            """);
    }

    [Theory(DisplayName = "Default ordering comparers follow the source comparison and its operands")]
    [InlineData("_ = items.Order().ToArray();", "SortKey++;", "PEF021")]
    [InlineData("_ = items.OrderDescending().ToArray();", "other!.SortKey++;", "PEF021")]
    [InlineData("_ = items.Order();", "SortKey++;", "")]
    [InlineData("_ = items.Order(null).ToArray();", "SortKey++;", "PEF021")]
    [InlineData("var comparer = Comparer<HeroReadModel>.Default; _ = items.Order(comparer).ToArray();", "SortKey++;", "PEF021")]
    [InlineData("_ = items.OrderBy(model => model).ToArray();", "SortKey++;", "PEF021")]
    [InlineData("_ = items.OrderBy(model => model.SortKey).ToArray();", "SortKey++;", "")]
    [InlineData("_ = items.Order(Comparer<HeroReadModel>.Create((_, _) => 0)).ToArray();", "SortKey++;", "")]
    [InlineData("_ = items.Min();", "SortKey++;", "PEF021")]
    [InlineData("Array.Sort(items.ToArray());", "SortKey++;", "PEF021")]
    [InlineData("Array.Sort(items.ToArray(), 0, 0);", "SortKey++;", "")]
    [InlineData("_ = Array.BinarySearch(items, new HeroReadModel());", "SortKey++;", "PEF021")]
    [InlineData("_ = Array.BinarySearch(items, new HeroReadModel());", "other!.SortKey++;", "")]
    [InlineData("_ = new List<HeroReadModel>(items).BinarySearch(new HeroReadModel());", "SortKey++;", "PEF021")]
    [InlineData("_ = new List<HeroReadModel>(items).BinarySearch(new HeroReadModel());", "other!.SortKey++;", "")]
    [InlineData("_ = items.Order().ToArray();", "", "")]
    public async Task DefaultOrderingComparerEffects(string operation, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : IComparable<HeroReadModel>
            {
                public int SortKey { get; set; }
                int IComparable<HeroReadModel>.CompareTo(HeroReadModel? other)
                {
                    {{effect}}
                    return 0;
                }
            }
            """);
    }

    [Theory(DisplayName = "Default ordering recognizes the nongeneric comparison contract")]
    [InlineData("_ = items.Order().ToArray();", "PEF021")]
    [InlineData("Array.Sort((Array)items.ToArray());", "PEF021")]
    [InlineData("_ = Array.BinarySearch((Array)items, new HeroReadModel());", "PEF021")]
    [InlineData("_ = Array.BinarySearch((Array)new[] { items[0] }, new HeroReadModel());", "PEF021")]
    [InlineData("_ = Array.BinarySearch((Array)Array.Empty<HeroReadModel>(), items[0]);", "")]
    [InlineData("Array.Sort((Array)items.ToArray(), System.Collections.Comparer.Default);", "PEF021")]
    [InlineData("_ = Array.BinarySearch((Array)items, new HeroReadModel(), System.Collections.Comparer.DefaultInvariant);", "PEF021")]
    [InlineData("Array.Sort((Array)items.Cast<object>().ToArray());", "PEF021")]
    [InlineData("Array.Sort((Array)items.Cast<object>().ToArray().Clone());", "PEF021")]
    [InlineData("Array.Sort((Array)new object[] { items[0], items[1] });", "PEF021")]
    [InlineData("_ = Array.BinarySearch((Array)items.Cast<object>().ToArray(), new object());", "PEF021")]
    [InlineData("Array.Sort((Array)new object[] { new HeroReadModel(), new HeroReadModel() });", "")]
    [InlineData("Array.Sort((Array)new HeroReadModel[1]);", "")]
    public async Task DefaultNongenericOrderingComparer(string operation, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel : IComparable
            {
                public int SortKey { get; set; }
                int IComparable.CompareTo(object? other) => ++SortKey;
            }
            """);
    }

    [Theory(DisplayName = "Generic and nongeneric array sorting use the applicable comparison interfaces")]
    [InlineData("Array.Sort(items.ToArray());", "")]
    [InlineData("Array.Sort((Array)items.ToArray());", "PEF021")]
    [InlineData("Array.Sort((Array)items.ToArray(), (System.Collections.IComparer)Comparer<HeroReadModel>.Default);", "")]
    [InlineData("System.Collections.IComparer? comparer = choice ? Comparer<HeroReadModel>.Default : null; Array.Sort((Array)items.ToArray(), comparer);", "PEF021")]
    [InlineData("System.Collections.IComparer comparer = Comparer<HeroReadModel>.Create(static (_, _) => 0); Array.Sort((Array)items.ToArray(), comparer);", "")]
    [InlineData("Array.Sort((Array)items.ToArray(), (System.Collections.IComparer)Comparer<HeroReadModel>.Default);", "PEF021", true)]
    [InlineData("Array.Sort((Array)items.Cast<object>().ToArray(), (System.Collections.IComparer)Comparer<HeroReadModel>.Default);", "PEF021", true)]
    [InlineData("Array.Sort((Array)items.ToArray(), System.Collections.Comparer.Default);", "", true)]
    public async Task ArrayOrderingComparerContracts(string operation, string expected, bool genericMutation = false)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : IComparable, IComparable<HeroReadModel>
            {
                public int SortKey { get; set; }
                int IComparable.CompareTo(object? other) => {{(genericMutation ? "0" : "++SortKey")}};
                int IComparable<HeroReadModel>.CompareTo(HeroReadModel? other) => {{(genericMutation ? "++SortKey" : "0")}};
            }
            """);
    }

    [Theory(DisplayName = "Nongeneric array comparisons follow each possible runtime array type")]
    [InlineData("Array.Sort(array);", "PEF021")]
    [InlineData("_ = Array.BinarySearch(array, items[0]);", "PEF021")]
    [InlineData("Array.Sort(array, System.Collections.Comparer.DefaultInvariant);", "PEF021")]
    [InlineData("Array.Sort(array, (System.Collections.IComparer)Comparer<HeroReadModel>.Default);", "")]
    [InlineData("Array.Sort(array, (System.Collections.IComparer)Comparer<HeroReadModel>.Default);", "PEF021", true)]
    [InlineData("Array.Sort(array, 0, 1);", "")]
    [InlineData("Array.Sort(array);", "", false, "new[] { items[0] }")]
    [InlineData("_ = Array.BinarySearch(array, items[0]);", "PEF021", false, "new[] { items[0] }")]
    public async Task ArrayOrderingAlternativeTypes(string operation, string expected, bool genericMutation = false, string arrayOfModels = "items.ToArray()")
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var items = {{Sorted}}.ToArray();
                Array array = choice ? (Array){{arrayOfModels}} : new int[2];
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : IComparable, IComparable<HeroReadModel>
            {
                public int SortKey { get; set; }
                int IComparable.CompareTo(object? other) => {{(genericMutation ? "0" : "++SortKey")}};
                int IComparable<HeroReadModel>.CompareTo(HeroReadModel? other) => {{(genericMutation ? "++SortKey" : "0")}};
            }
            """);
    }

    [Theory(DisplayName = "Virtual calls account for the exposed receiver and exact dispatch")]
    [InlineData("items[0].MoveToEnd();", "public virtual void MoveToEnd() => SortKey++;", "PEF021")]
    [InlineData("new HeroReadModel().MoveToEnd();", "public virtual void MoveToEnd() => SortKey++;", "")]
    [InlineData("items[0].Observe();", "public void Observe() => _ = SortKey;", "")]
    [InlineData("items[0].Observe();", "public virtual void Observe() => _ = SortKey;", "PEF021")]
    [InlineData("items[0].Observe();", "public void Observe() => SortKey++;", "PEF021")]
    public async Task VirtualModelReceiverEffects(string operation, string implementation, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $"internal partial record HeroReadModel {{ public int SortKey {{ get; set; }} {implementation} }}", modelAsSealed: false);
    }

    [Theory(DisplayName = "Interface calls on a known model follow its explicit implementation")]
    [InlineData("SortKey++;", "PEF021")]
    [InlineData("_ = SortKey;", "")]
    public async Task ExactVirtualModelDispatch(string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                IModelAction action = items[0];
                action.Apply();
                return items;
            }
            """, expected, $$"""
            internal interface IModelAction { void Apply(); }
            internal sealed partial record HeroReadModel : IModelAction
            {
                public int SortKey { get; set; }
                void IModelAction.Apply() { {{effect}} }
            }
            """);
    }

    [Theory(DisplayName = "Virtual helper calls use the known receiver and its captured model")]
    [InlineData("IAction action = new Helper(items[0]); action.Apply();", "_model.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("IAction action = new Helper(new HeroReadModel()); action.Apply();", "_model.SortKey = int.MaxValue;", "")]
    [InlineData("IAction action = new Helper(items[0]); action.Apply();", "_ = _model.SortKey;", "")]
    [InlineData("Base action = new Helper(items[0]); action.Mutate();", "_model.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("IAction action = choice ? new Helper(items[0]) : new Helper(new HeroReadModel()); action.Apply();", "_model.SortKey++;", "PEF021")]
    [InlineData("IAction action = new Helper(items[0]); try { action.Apply(); } catch (InvalidOperationException) { }",
        "_model.SortKey++; throw new InvalidOperationException();", "PEF021")]
    public async Task ExactVirtualSourceHelperDispatch(string operation, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal interface IAction { void Apply(); }
            internal abstract class Base { public abstract void Mutate(); }
            internal sealed class Helper(HeroReadModel model) : Base, IAction
            {
                private readonly HeroReadModel _model = model;
                void IAction.Apply() { {{effect}} }
                public override void Mutate() { {{effect}} }
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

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

    [Theory(DisplayName = "String concatenation observes the implicit source ToString on its operands")]
    [InlineData("""_ = "model: " + items[0];""", "SortKey++;", "PEF021")]
    [InlineData("""_ = items[0] + " model";""", "SortKey++;", "PEF021")]
    [InlineData("""object value = items[0]; _ = "model: " + value;""", "SortKey++;", "PEF021")]
    [InlineData("""object value = items[0]; _ = value + (value = new object()).ToString();""", "SortKey++;", "PEF021")]
    [InlineData("""var text = "model: "; text += items[0];""", "SortKey++;", "PEF021")]
    [InlineData("""_ = "model: " + items[0];""", "_ = SortKey;", "")]
    [InlineData("""_ = "model: " + new HeroReadModel();""", "SortKey++;", "")]
    [InlineData("""_ = "model: " + items[0].SortKey;""", "SortKey++;", "")]
    public async Task StringConcatenationEffects(string operation, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override string ToString() { {{effect}} return "hero"; }
            }
            """);
    }

    [Theory(DisplayName = "Virtual getters account for the receiver and known interface dispatch")]
    [InlineData("_ = items[0].Touch;", "public virtual int Touch { get { SortKey++; return 0; } }", "PEF021")]
    [InlineData("_ = items[0].Touch;", "public virtual int Touch => SortKey;", "PEF021")]
    [InlineData("_ = items[0].Touch;", "public int Touch => SortKey;", "")]
    [InlineData("_ = new HeroReadModel().Touch;", "public virtual int Touch { get { SortKey++; return 0; } }", "")]
    public async Task VirtualGetterEffects(string operation, string getter, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $"internal partial record HeroReadModel {{ public int SortKey {{ get; set; }} {getter} }}", modelAsSealed: false);
    }

    [Theory(DisplayName = "An interface property uses the exact model accessor when the receiver is known")]
    [InlineData("SortKey++;", "PEF021")]
    [InlineData("_ = SortKey;", "")]
    public async Task ExactVirtualGetterDispatch(string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                IModelProperty model = items[0];
                _ = model.Touch;
                return items;
            }
            """, expected, $$"""
            internal interface IModelProperty { int Touch { get; } }
            internal sealed partial record HeroReadModel : IModelProperty
            {
                public int SortKey { get; set; }
                int IModelProperty.Touch { get { {{effect}} return 0; } }
            }
            """);
    }

    [Theory(DisplayName = "Eager interpolated strings follow the source formatting receiver")]
    [InlineData("""string text = $"model: {items[0]}";""", "SortKey++;", "PEF021")]
    [InlineData("""object text = $"model: {items[0]}";""", "SortKey++;", "PEF021")]
    [InlineData("""_ = $"{(object)items[0],8:X}";""", "SortKey++;", "PEF021")]
    [InlineData("""_ = $"{items[0]}";""", "_ = SortKey;", "")]
    [InlineData("""_ = $"{new HeroReadModel()}";""", "SortKey++;", "")]
    [InlineData("""_ = $"{items[0].SortKey}";""", "SortKey++;", "")]
    [InlineData("""FormattableString text = $"model: {items[0]}";""", "SortKey++;", "")]
    [InlineData("""IFormattable text = $"model: {items[0]}";""", "SortKey++;", "")]
    public async Task StringInterpolationEffects(string operation, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override string ToString() { {{effect}} return "hero"; }
            }
            """);
    }

    [Theory(DisplayName = "Interpolated formatting uses the bound formatting interface")]
    [InlineData("IFormattable", """string IFormattable.ToString(string? format, IFormatProvider? provider) { SortKey++; return "hero"; }""")]
    [InlineData("ISpanFormattable", """string IFormattable.ToString(string? format, IFormatProvider? provider) => "hero"; bool ISpanFormattable.TryFormat(Span<char> destination, out int written, ReadOnlySpan<char> format, IFormatProvider? provider) { SortKey++; written = 0; return true; }""")]
    public async Task InterpolationFormattingInterfaces(string contract, string implementation)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = $"{items[0]:X}";
                return items;
            }
            """, "PEF021", $$"""
            internal sealed partial record HeroReadModel : {{contract}}
            {
                public int SortKey { get; set; }
                {{implementation}}
            }
            """);
    }

    [Theory(DisplayName = "Deferred keyed set operators compare the actual selected keys")]
    [InlineData("_ = items.DistinctBy(item => item).ToArray();", "PEF021")]
    [InlineData("_ = items.DistinctBy(item => item.Self).ToArray();", "PEF021")]
    [InlineData("_ = items.DistinctBy(item => (item.Self, 0)).ToArray();", "PEF021")]
    [InlineData("_ = items.UnionBy(new[] { new HeroReadModel() }, item => item.Self).ToArray();", "PEF021")]
    [InlineData("_ = new[] { new HeroReadModel() }.UnionBy(items, item => item.Self).ToArray();", "PEF021")]
    [InlineData("_ = new[] { new HeroReadModel() }.IntersectBy(items, item => item.Self).ToArray();", "PEF021")]
    [InlineData("_ = new[] { new HeroReadModel() }.ExceptBy(items, item => item.Self).ToArray();", "PEF021")]
    [InlineData("_ = items.DistinctBy(item => item.Self, ReferenceEqualityComparer.Instance).ToArray();", "")]
    [InlineData("_ = items.DistinctBy(item => item.Other).ToArray();", "")]
    [InlineData("_ = items.DistinctBy(item => item.Self);", "")]
    [InlineData("_ = items.DistinctBy(item => item.SortKey).ToArray();", "")]
    [InlineData("try { _ = items.DistinctBy<HeroReadModel, HeroReadModel>(item => throw new InvalidOperationException()).ToArray(); } catch (InvalidOperationException) { }",
        "PEF021")]
    public async Task KeyedSetComparerEffects(string operation, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public HeroReadModel Self => this;
                public HeroReadModel Other => new();
                public override int GetHashCode() { SortKey++; return 0; }
            }
            """);
    }

    [Theory(DisplayName = "A comparer can mutate its captured model after a selector loses its source binding")]
    [InlineData("items[0]", "PEF021")]
    [InlineData("new HeroReadModel()", "")]
    public async Task ComparerWithReplacedSelector(string model, string expected)
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            using System;
            namespace Sample.External;
            public static class Selectors
            {
                public static void Replace<T>(ref Func<T, T> selector) => selector = static item => item;
            }
            """);
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var target = {{model}};
                Func<HeroReadModel, HeroReadModel> selector = static item => item;
                Sample.External.Selectors.Replace(ref selector);
                var comparer = EqualityComparer<HeroReadModel>.Create(static (_, _) => false, _ => ++target.SortKey);
                var source = new[] { new HeroReadModel(), new HeroReadModel() };
                _ = source.Join(source, selector, static item => item, static (outer, _) => outer, comparer).ToArray();
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }", references: reference);
    }

    [Theory(DisplayName = "Formatting value tuples follows the actual component values")]
    [InlineData("_ = $\"{(items[0], 0)}\";", "SortKey++;", "PEF021")]
    [InlineData("_ = $\"{((items[0], 0), 1)}\";", "SortKey++;", "PEF021")]
    [InlineData("var value = (items[0], 0); _ = $\"{value}\";", "SortKey++;", "PEF021")]
    [InlineData("_ = $\"{opaque}\";", "SortKey++;", "")]
    [InlineData("object value = (items[0], 0); _ = $\"{value}\";", "SortKey++;", "PEF021")]
    [InlineData("(IEnumerable<HeroReadModel>, int) value = (items, 0); _ = $\"{value}\";", "SortKey++;", "")]
    [InlineData("_ = $\"{(Array: (Array)items, Number: 0)}\";", "SortKey++;", "")]
    [InlineData("(HeroReadModel, int)? value = (items[0], 0); _ = $\"{value}\";", "SortKey++;", "PEF021")]
    [InlineData("(HeroReadModel, int)? value = (new HeroReadModel(), 0); _ = $\"{value}\";", "SortKey++;", "")]
    [InlineData("(HeroReadModel, int)? value = null; _ = $\"{value}\";", "SortKey++;", "")]
    [InlineData("_ = string.Concat(\"tuple\", (items[0], 0));", "SortKey++;", "PEF021")]
    [InlineData("_ = string.Format(\"{0}\", (items[0], 0));", "SortKey++;", "PEF021")]
    [InlineData("""_ = "hero: " + (items[0], 0);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = "hero: " + (new HeroReadModel(), 0);""", "SortKey++;", "")]
    [InlineData("""_ = string.Join<(HeroReadModel, int)>(",", new[] { (items[0], 0) });""", "SortKey = int.MaxValue;", "PEF021")]
    [InlineData("_ = string.Concat(new[] { (items[0], 0) });", "SortKey++;", "PEF021")]
    [InlineData("""var values = new[] { ((items[0], 0), 1) }; _ = string.Join(',', values);""", "SortKey++;", "PEF021")]
    [InlineData("""var values = items.Zip(new[] { 0 }); _ = string.Join(',', values);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Join(',', new[] { (new HeroReadModel(), 0) });""", "SortKey++;", "")]
    [InlineData("""_ = string.Join(',', Array.Empty<(HeroReadModel, int)>());""", "SortKey++;", "")]
    [InlineData("""_ = string.Join(',', new[] { (items[0], 0) });""", "_ = SortKey;", "")]
    [InlineData("""try { _ = string.Join(',', new[] { (items[0], 0) }); } catch (InvalidOperationException) { }""",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    [InlineData("_ = $\"{(new HeroReadModel(), 0)}\";", "SortKey++;", "")]
    [InlineData("_ = $\"{(items[0], 0)}\";", "_ = SortKey;", "")]
    [InlineData("try { _ = $\"{(items[0], 0)}\"; } catch (InvalidOperationException) { }", "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    public async Task ValueTupleFormattingEffects(string operation, string formatter, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read((HeroReadModel, int) opaque)
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override string ToString() { {{formatter}} return "hero"; }
            }
            """);
    }

    [Theory(DisplayName = "Ordering comparers receive the keys returned by their bound selectors")]
    [InlineData("_ = items.OrderBy(item => item.Self).ToArray();", "PEF021")]
    [InlineData("_ = items.OrderByDescending(item => item.Self).ToArray();", "PEF021")]
    [InlineData("_ = items.OrderBy(static _ => 0).ThenBy(item => item.Self).ToArray();", "PEF021")]
    [InlineData("_ = items.MinBy(item => item.Self);", "PEF021")]
    [InlineData("_ = items.OrderBy(item => (item.Self, 0)).ToArray();", "PEF021")]
    [InlineData("_ = items.OrderBy(item => item.Self, Comparer<HeroReadModel>.Create((left, _) => ++left.SortKey)).ToArray();", "PEF021")]
    [InlineData("_ = items.OrderBy(item => item.Other).ToArray();", "")]
    [InlineData("_ = items.OrderBy(item => item.SortKey).ToArray();", "")]
    [InlineData("_ = items.OrderBy(item => item.Self);", "")]
    [InlineData("_ = new[] { items[0] }.OrderBy(item => item.Self).ToArray();", "")]
    public async Task OrderingSelectorComparerEffects(string operation, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel : IComparable<HeroReadModel>
            {
                public int SortKey { get; set; }
                public HeroReadModel Self => this;
                public HeroReadModel Other => new();
                int IComparable<HeroReadModel>.CompareTo(HeroReadModel? other) { SortKey++; return 0; }
            }
            """);
    }

    [Theory(DisplayName = "Synthesized record formatting follows the values it prints")]
    [InlineData("var box = new Box(items[0]); _ = $\"{box}\";", "public HeroReadModel Model { get; }", "SortKey++;", "PEF021")]
    [InlineData("var box = new Box(items[0]); _ = $\"{box}\";", "public readonly HeroReadModel Model;", "SortKey++;", "PEF021")]
    [InlineData("var box = new Box(items[0]); _ = $\"{box}\";", "private readonly HeroReadModel _model; public HeroReadModel Model => _model;", "SortKey++;", "PEF021")]
    [InlineData("var box = new Box(items[0]); _ = $\"{new Outer(box)}\";", "public HeroReadModel Model { get; }", "SortKey++;", "PEF021")]
    [InlineData("var box = new Box(new HeroReadModel()); _ = $\"{box}\";", "public HeroReadModel Model { get; }", "SortKey++;", "")]
    [InlineData("var box = new Box(items[0]); _ = $\"{box}\";", "public HeroReadModel Model { get; }", "_ = SortKey;", "")]
    [InlineData("var box = new Box(items[0]); _ = $\"{box}\";", "private readonly HeroReadModel _model;", "SortKey++;", "")]
    [InlineData("var box = new Box(items[0]); try { _ = $\"{box}\"; } catch (InvalidOperationException) { }", "public HeroReadModel Model { get; }",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    public async Task PrintedRecordValueEffects(string operation, string members, string formatter, string expected)
    {
        var assigned = members.Contains("_model", StringComparison.Ordinal) ? "_model" : "Model";
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override string ToString() { {{formatter}} return "hero"; }
            }
            internal sealed record Box
            {
                public Box(HeroReadModel model) => {{assigned}} = model;
                {{members}}
            }
            internal sealed record Outer
            {
                public Outer(Box value) => Value = value;
                public Box Value { get; }
            }
            """);
    }

    [Theory(DisplayName = "Synthesized record formatting evaluates readable instance members")]
    [InlineData("_ = $\"{items[0]}\";", "public int Shown => ++SortKey;", "PEF021")]
    [InlineData("_ = string.Concat(\"item\", items[0]);", "public int Shown => ++SortKey;", "PEF021")]
    [InlineData("_ = string.Format(\"{0}\", items[0]);", "public int Shown => ++SortKey;", "PEF021")]
    [InlineData("""_ = string.Join<HeroReadModel>(",", items);""", "public int Shown => SortKey == 1 ? SortKey = int.MaxValue : SortKey;", "PEF021")]
    [InlineData("""_ = string.Join<HeroReadModel>(',', new[] { items[0] });""", "public int Shown => ++SortKey;", "PEF021")]
    [InlineData("_ = string.Concat<HeroReadModel>(items);", "public int Shown => ++SortKey;", "PEF021")]
    [InlineData("_ = string.Concat<HeroReadModel>(Array.Empty<HeroReadModel>());", "public int Shown => ++SortKey;", "")]
    [InlineData("_ = string.Concat<HeroReadModel>(new[] { new HeroReadModel() });", "public int Shown => ++SortKey;", "")]
    [InlineData("_ = string.Concat<HeroReadModel>(items);", "public int Shown => SortKey;", "")]
    [InlineData("_ = string.Concat<HeroReadModel>(items);", "private int Hidden => ++SortKey;", "")]
    [InlineData("""try { _ = string.Join<HeroReadModel>(",", items); } catch (InvalidOperationException) { }""",
        "public int Shown { get { SortKey++; throw new InvalidOperationException(); } }", "PEF021")]
    [InlineData("_ = $\"{new HeroReadModel()}\";", "public int Shown => ++SortKey;", "")]
    [InlineData("_ = $\"{items[0]}\";", "public int Shown => SortKey;", "")]
    [InlineData("_ = $\"{items[0]}\";", "private int Hidden => ++SortKey;", "")]
    [InlineData("_ = $\"{items[0]}\";", "public int Shown { private get => ++SortKey; set { } }", "PEF021")]
    [InlineData("_ = $\"{items[0]}\";", "public int this[int key] => ++SortKey;", "")]
    [InlineData("_ = $\"{items[0]}\";", "public int WriteOnly { set { SortKey++; } }", "")]
    [InlineData("HeroReadModel.GlobalModel = items[0]; _ = $\"{items[0]}\";",
        "public static HeroReadModel GlobalModel { get; set; } = null!; public static int Global => ++GlobalModel.SortKey;", "")]
    [InlineData("_ = $\"{items[0]}\";", "public int Shown => ++SortKey; public override string ToString() => \"hero\";", "")]
    [InlineData("_ = $\"{items[0]}\";", "private bool PrintMembers(System.Text.StringBuilder builder) { SortKey++; return false; }", "PEF021")]
    [InlineData("try { _ = $\"{items[0]}\"; } catch (InvalidOperationException) { }",
        "public int Shown { get { SortKey++; throw new InvalidOperationException(); } }", "PEF021")]
    public async Task SynthesizedRecordPrintingEffects(string operation, string definition, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                {{definition}}
            }
            """);
    }

    [Fact(DisplayName = "Synthesized record formatting dispatches the printed base property to its override")]
    public async Task SynthesizedRecordPrintingVirtualGetter()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = $"{items[0]}";
                return items;
            }
            """, "PEF021", """
            internal record BaseReadModel { public virtual int Shown { get; } }
            internal sealed partial record HeroReadModel : BaseReadModel
            {
                public int SortKey { get; set; }
                public override int Shown => ++SortKey;
            }
            """);
    }

    [Theory(DisplayName = "A derived record prints members stored on its base instance")]
    [InlineData("items[0]", "PEF021")]
    [InlineData("new HeroReadModel()", "")]
    public async Task SynthesizedRecordPrintingFromBaseStorage(string model, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var derived = new Display({{model}});
                _ = $"{derived}";
                return items;
            }
            """, expected, """
            internal record BaseDisplay(HeroReadModel Entry);
            internal sealed record Display(HeroReadModel Value) : BaseDisplay(Value);
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override string ToString() { SortKey++; return "hero"; }
            }
            """);
    }

    [Theory(DisplayName = "Generic string joining prints the actual stored members of record elements")]
    [InlineData("items[0]", "PEF021")]
    [InlineData("new HeroReadModel()", "")]
    public async Task JoinedRecordMemberEffects(string model, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var wrappers = new[] { new Box({{model}}) };
                _ = string.Join<Box>(",", wrappers);
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override string ToString() { SortKey++; return "hero"; }
            }
            internal sealed record Box
            {
                public Box(HeroReadModel model) => Model = model;
                public HeroReadModel Model { get; }
            }
            """);
    }

    [Theory(DisplayName = "Formatting a record graph terminates and follows its exposed source members")]
    [InlineData("first.Next = first;", "_ = SortKey;", "")]
    [InlineData("first.Next = second;", "SortKey++;", "PEF021")]
    [InlineData("first.Next = second; second.Next = first;", "_ = SortKey;", "")]
    public async Task FormattedRecordReferences(string relationship, string format, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var first = new Link { Model = items[0] };
                var second = new Link { Model = items[1] };
                {{relationship}}
                _ = string.Concat((object)first);
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override string ToString() { {{format}} return "hero"; }
            }
            internal sealed record Link
            {
                public Link? Next;
                public HeroReadModel? Model;
            }
            """);
    }

    [Theory(DisplayName = "Ordinary methods with formatting names do not execute an element's formatter")]
    [InlineData("_ = ExternalText.Format(items[0]);")]
    [InlineData("_ = ExternalText.AppendFormat(items[0]);")]
    [InlineData("_ = ExternalText.AppendJoin(items[0]);")]
    [InlineData("_ = ExternalText.Append(items[0]);")]
    [InlineData("_ = ExternalText.AppendFormatted(items[0]);")]
    [InlineData("ExternalText.Write(items[0]);")]
    [InlineData("_ = ExternalText.Combine(items[0]);")]
    [InlineData("_ = ExternalText.ToString();")]
    [InlineData("_ = ExternalText.ToString(items[0]);")]
    [InlineData("Console.WriteLine();")]
    [InlineData("Console.WriteLine(0);")]
    [InlineData("_ = new System.Text.StringBuilder().Append(char.MaxValue, 1);")]
    public async Task FormattingLookalikes(string statement)
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            public static class ExternalText
            {
                public static string Format(object value) => "";
                public static string AppendFormat(object value) => "";
                public static string AppendJoin(object value) => "";
                public static string Append(object value) => "";
                public static string AppendFormatted(object value) => "";
                public static int Combine<T>(T value) => 0;
                public static void Write(object value) { }
                public static new string ToString() => "";
                public static string ToString(object value) => "";
            }
            """);
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{statement}}
                return items;
            }
            """, "", """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override string ToString() { SortKey++; return "hero"; }
                public override int GetHashCode() => ++SortKey;
            }
            """, references: reference);
    }

    [Fact(DisplayName = "A record printer from metadata keeps independent query evidence intact")]
    public async Task ReferencedRecordPrinter()
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            public record ExternalRecord
            {
                protected virtual bool PrintMembers(System.Text.StringBuilder builder) => false;
            }
            """);
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = string.Concat((object)new LocalRecord(42));
                return items;
            }
            """, "", "internal sealed record LocalRecord(int Value) : ExternalRecord;", references: reference);
    }

    [Fact(DisplayName = "An incomplete record printer preserves independent repository ordering")]
    public async Task IncompleteRecordPrinter()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = string.Concat((object)new LocalRecord());
                return items;
            }
            """, "", """
            internal sealed record LocalRecord
            {
                private void PrintMembers(System.Text.StringBuilder builder) { }
            }
            """, compile: false);
    }

    [Theory(DisplayName = "Third-party methods with array mutation names do not inherit framework effects")]
    [InlineData("ExternalArrays.Copy(new HeroReadModel[1], items, 1);")]
    [InlineData("ExternalArrays.ConstrainedCopy(new HeroReadModel[1], 0, items, 0, 1);")]
    [InlineData("_ = ExternalArrays.TryCopyTo(new HeroReadModel[1], items);")]
    [InlineData("ExternalArrays.Replace(items.AsSpan(), new HeroReadModel(), new HeroReadModel());")]
    [InlineData("ExternalArrays.Write(items.AsSpan());")]
    [InlineData("ExternalArrays.Shuffle(items.AsSpan());")]
    [InlineData("ExternalArrays.GetItems<HeroReadModel>(new HeroReadModel[1], items.AsSpan());")]
    [InlineData("ExternalArrays.Fill(items, new HeroReadModel());")]
    [InlineData("ExternalArrays.Clear(items);")]
    [InlineData("ExternalArrays.Sort(items);")]
    public async Task ArrayMutationLookalikes(string statement)
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            using System;
            public static class ExternalArrays
            {
                public static void Copy<T>(T[] sourceArray, T[] destinationArray, int length) { }
                public static void ConstrainedCopy<T>(T[] sourceArray, int sourceIndex, T[] destinationArray, int destinationIndex, int length) { }
                public static bool TryCopyTo<T>(T[] source, T[] destination) => false;
                public static void Replace<T>(Span<T> span, T oldValue, T newValue) { }
                public static void Write<T>(Span<T> destination) { }
                public static void Shuffle<T>(Span<T> values) { }
                public static void GetItems<T>(ReadOnlySpan<T> choices, Span<T> destination) { }
                public static void Fill<T>(T[] array, T value) { }
                public static void Clear<T>(T[] array) { }
                public static void Sort<T>(T[] array) { }
            }
            """);
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{statement}}
                return items;
            }
            """, "", references: reference);
    }

    [Theory(DisplayName = "Synthesized record comparison visits its stored fields and auto-properties")]
    [InlineData("_ = new HashSet<Box>().Add(new Box(items[0]));", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = EqualityComparer<Box>.Default.GetHashCode(new Box(items[0]));", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = new HashSet<Box>(new[] { new Box(items[0]) });", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = EqualityComparer<Outer>.Default.GetHashCode(new Outer(new Box(items[0])));", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = EqualityComparer<StructBox>.Default.GetHashCode(new StructBox(items[0]));", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = EqualityComparer<OuterStruct>.Default.GetHashCode(new OuterStruct(new StructBox(items[0])));", "SortKey++;", "", "", "PEF021")]
    [InlineData("var key = new StructBox(items[0]); var copy = key; key = new StructBox(new HeroReadModel()); _ = EqualityComparer<StructBox>.Default.GetHashCode(copy);", "SortKey++;", "", "", "PEF021")]
    [InlineData("var key = new StructBox(items[0]); var copy = key; key = new StructBox(new HeroReadModel()); _ = EqualityComparer<StructBox>.Default.GetHashCode(key);", "SortKey++;", "", "", "")]
    [InlineData("_ = EqualityComparer<Box>.Default.Equals(new Box(items[0]), new Box(items[1]));", "", "SortKey++;", "", "PEF021")]
    [InlineData("_ = EqualityComparer<PrivateBox>.Default.GetHashCode(new PrivateBox(items[0]));", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = new[] { new Box(items[0]) }.Distinct().ToArray();", "SortKey++;", "", "", "PEF021")]
    [InlineData("Box[] boxes = [.. new[] { new Box(items[0]) }]; _ = boxes.Distinct().ToArray();", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = new[] { new Box(items[0]) }.SequenceEqual(new[] { new Box(new HeroReadModel()) });", "", "SortKey++;", "", "PEF021")]
    [InlineData("var map = new Dictionary<Box, int>(new[] { KeyValuePair.Create(new Box(items[0]), 0) }); map.Add(new Box(new HeroReadModel()), 1);", "", "SortKey++;", "", "PEF021")]
    [InlineData("Box[] keys = [.. new[] { new Box(items[0]) }]; _ = EqualityComparer<Box>.Default.GetHashCode(keys[0]);", "SortKey++;", "", "", "PEF021")]
    [InlineData("var keys = new Box[,] { { new Box(items[0]) } }; _ = EqualityComparer<Box>.Default.GetHashCode(keys[0, 0]);", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = new HashSet<Box>().Add(new Box(new HeroReadModel()));", "SortKey++;", "", "", "")]
    [InlineData("_ = new HashSet<Box>().Add(new Box(items[0]));", "_ = SortKey;", "", "", "")]
    [InlineData("_ = new HashSet<Box>().Add(new Box(items[0]));", "SortKey++;", "", "public override int GetHashCode() => 0;", "")]
    [InlineData("Box.Static = items[0]; _ = new HashSet<Box>().Add(new Box(new HeroReadModel()));", "SortKey++;", "",
        "public static HeroReadModel Static = null!;", "")]
    [InlineData("try { _ = new HashSet<Box>().Add(new Box(items[0])); } catch (InvalidOperationException) { }",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "", "", "PEF021")]
    public async Task SynthesizedRecordComparerEffects(string operation, string hash, string equals, string boxMethods, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override int GetHashCode() { {{hash}} return 0; }
                public bool Equals(HeroReadModel? other) { {{equals}} return ReferenceEquals(this, other); }
            }
            internal sealed record Box
            {
                public Box(HeroReadModel model) => Model = model;
                public HeroReadModel Model { get; }
                {{boxMethods}}
            }
            internal sealed record Outer
            {
                public Outer(Box inner) => Inner = inner;
                public Box Inner { get; }
            }
            internal readonly record struct StructBox(HeroReadModel Model);
            internal readonly record struct OuterStruct(StructBox Inner);
            internal sealed record PrivateBox
            {
                private readonly HeroReadModel _model;
                public PrivateBox(HeroReadModel model) => _model = model;
            }
            """);
    }

    [Theory(DisplayName = "Synthesized comparison calls the applicable base record members")]
    [InlineData("_ = new HashSet<Derived>().Add(new Derived());", "Model.SortKey++;", "", "", "PEF021")]
    [InlineData("_ = EqualityComparer<Derived>.Default.GetHashCode(new Derived());", "Model.SortKey++;", "", "", "PEF021")]
    [InlineData("_ = EqualityComparer<Derived>.Default.Equals(new Derived(), new Derived());", "", "Model.SortKey++;", "", "PEF021")]
    [InlineData("_ = new HashSet<Derived>().Add(new Derived());", "Model.SortKey++;", "", "public override int GetHashCode() => 0;", "")]
    [InlineData("_ = EqualityComparer<Derived>.Default.Equals(new Derived(), new Derived());", "Model.SortKey++;", "", "", "")]
    public async Task InheritedRecordComparerEffects(string operation, string hash, string equals, string derivedMembers, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                BaseRecord.Model = items[0];
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal record BaseRecord
            {
                internal static HeroReadModel Model = null!;
                public override int GetHashCode() { {{hash}} return 0; }
                public virtual bool Equals(BaseRecord? other) { {{equals}} return ReferenceEquals(this, other); }
            }
            internal sealed record Derived : BaseRecord
            {
                {{derivedMembers}}
            }
            """);
    }

    [Theory(DisplayName = "Synthesized equality and hashing observe fields introduced by a base record")]
    [InlineData("_ = EqualityComparer<DerivedEntry>.Default.GetHashCode(value);", "items[0]", "PEF021")]
    [InlineData("_ = EqualityComparer<DerivedEntry>.Default.GetHashCode(value);", "new HeroReadModel()", "")]
    [InlineData("_ = EqualityComparer<DerivedEntry>.Default.Equals(value, new DerivedEntry(new HeroReadModel()));", "items[0]", "PEF021")]
    public async Task SynthesizedBaseRecordFieldComparer(string operation, string model, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var value = new DerivedEntry({{model}});
                {{operation}}
                return items;
            }
            """, expected, """
            internal record BaseEntry
            {
                private readonly HeroReadModel _entry;
                protected BaseEntry(HeroReadModel entry) => _entry = entry;
            }
            internal sealed record DerivedEntry : BaseEntry
            {
                public DerivedEntry(HeroReadModel entry) : base(entry) { }
            }
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override int GetHashCode() => ++SortKey;
                public bool Equals(HeroReadModel? other) => ++SortKey == other?.SortKey;
            }
            """);
    }

    [Theory(DisplayName = "Convert.ToString follows the actual object's formatting callback")]
    [InlineData("_ = Convert.ToString(items[0]);", "SortKey++;", "", "PEF021")]
    [InlineData("_ = Convert.ToString(provider: null, value: items[0]);", "SortKey++;", "", "PEF021")]
    [InlineData("Func<object?, string?> convert = Convert.ToString; _ = convert(items[0]);", "SortKey++;", "", "PEF021")]
    [InlineData("_ = Convert.ToString(items[0], null);", "", "SortKey++;", "PEF021")]
    [InlineData("_ = Convert.ToString(items[0]);", "SortKey++;", "_ = SortKey;", "")]
    [InlineData("_ = Convert.ToString(new HeroReadModel());", "SortKey++;", "", "")]
    [InlineData("_ = Convert.ToString((object?)null);", "SortKey++;", "", "")]
    [InlineData("try { _ = Convert.ToString(items[0]); } catch (InvalidOperationException) { }", "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "", "PEF021")]
    [InlineData("try { _ = Convert.ToString(items[0]); } catch (InvalidOperationException) { }", "", "throw new InvalidOperationException();", "")]
    public async Task ConvertObjectStringEffects(string operation, string formatter, string formattable, string expected)
    {
        var contract = formattable.Length == 0 ? "" : ": IFormattable";
        var formattingMethod = formattable.Length == 0 ? ""
            : $"string IFormattable.ToString(string? format, IFormatProvider? provider) {{ {formattable} return \"hero\"; }}";
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel {{contract}}
            {
                public int SortKey { get; set; }
                public override string ToString() { {{formatter}} return "hero"; }
                {{formattingMethod}}
            }
            """);
    }

    [Fact(DisplayName = "Convert.ToString prefers the applicable IConvertible callback")]
    public async Task ConvertObjectConvertibleEffects()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = Convert.ToString(new Convertible(items[0]));
                return items;
            }
            """, "PEF021", """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed class Convertible(HeroReadModel model) : IConvertible, IFormattable
            {
                private readonly HeroReadModel _model = model;
                public string ToString(IFormatProvider? provider) { _model.SortKey++; return "hero"; }
                public string ToString(string? format, IFormatProvider? provider) => "hero";
                public TypeCode GetTypeCode() => TypeCode.Object;
                public bool ToBoolean(IFormatProvider? provider) => throw new InvalidCastException();
                public byte ToByte(IFormatProvider? provider) => throw new InvalidCastException();
                public char ToChar(IFormatProvider? provider) => throw new InvalidCastException();
                public DateTime ToDateTime(IFormatProvider? provider) => throw new InvalidCastException();
                public decimal ToDecimal(IFormatProvider? provider) => throw new InvalidCastException();
                public double ToDouble(IFormatProvider? provider) => throw new InvalidCastException();
                public short ToInt16(IFormatProvider? provider) => throw new InvalidCastException();
                public int ToInt32(IFormatProvider? provider) => throw new InvalidCastException();
                public long ToInt64(IFormatProvider? provider) => throw new InvalidCastException();
                public sbyte ToSByte(IFormatProvider? provider) => throw new InvalidCastException();
                public float ToSingle(IFormatProvider? provider) => throw new InvalidCastException();
                public object ToType(Type conversionType, IFormatProvider? provider) => throw new InvalidCastException();
                public ushort ToUInt16(IFormatProvider? provider) => throw new InvalidCastException();
                public uint ToUInt32(IFormatProvider? provider) => throw new InvalidCastException();
                public ulong ToUInt64(IFormatProvider? provider) => throw new InvalidCastException();
            }
            """);
    }

    [Theory(DisplayName = "Framework hash combination visits the actual argument values")]
    [InlineData("_ = HashCode.Combine(items[0]);", "SortKey++;", "PEF021")]
    [InlineData("_ = HashCode.Combine(0, items[0], 1);", "SortKey++;", "PEF021")]
    [InlineData("_ = HashCode.Combine(value2: items[0], value1: 0);", "SortKey++;", "PEF021")]
    [InlineData("Func<HeroReadModel, int> hash = HashCode.Combine; _ = hash(items[0]);", "SortKey++;", "PEF021")]
    [InlineData("_ = HashCode.Combine<object>(items[0]);", "SortKey++;", "PEF021")]
    [InlineData("_ = HashCode.Combine((items[0], 0));", "SortKey++;", "PEF021")]
    [InlineData("_ = HashCode.Combine((items[0], items));", "SortKey++;", "PEF021")]
    [InlineData("_ = HashCode.Combine((items, 0));", "SortKey++;", "")]
    [InlineData("_ = HashCode.Combine(items);", "SortKey++;", "")]
    [InlineData("var hash = new HashCode(); hash.Add(items[0]);", "SortKey++;", "PEF021")]
    [InlineData("var hash = new HashCode(); hash.Add(items[0], null);", "SortKey++;", "PEF021")]
    [InlineData("var hash = new HashCode(); hash.Add(items[0], EqualityComparer<HeroReadModel>.Create(ReferenceEquals, value => ++value.SortKey));", "", "PEF021")]
    [InlineData("var hash = new HashCode(); hash.Add(items[0], ReferenceEqualityComparer.Instance);", "SortKey++;", "")]
    [InlineData("var hash = new HashCode(); _ = hash.ToHashCode();", "SortKey++;", "")]
    [InlineData("_ = HashCode.Combine<HeroReadModel?>(null);", "SortKey++;", "")]
    [InlineData("_ = HashCode.Combine(new HeroReadModel());", "SortKey++;", "")]
    [InlineData("_ = HashCode.Combine(items[0]);", "_ = SortKey;", "")]
    [InlineData("try { _ = HashCode.Combine(items[0]); } catch (InvalidOperationException) { }",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    public async Task FrameworkHashCombinationEffects(string operation, string hash, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override int GetHashCode() { {{hash}} return 0; }
            }
            """);
    }

    [Theory(DisplayName = "Direct default comparer calls dispatch to the actual evaluated operands")]
    [InlineData("_ = EqualityComparer<HeroReadModel>.Default.GetHashCode(items[0]);", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = EqualityComparer<HeroReadModel>.Default.GetHashCode(obj: items[0]);", "SortKey++;", "", "", "PEF021")]
    [InlineData("IEqualityComparer<HeroReadModel> comparer = EqualityComparer<HeroReadModel>.Default; _ = comparer.GetHashCode(items[0]);",
        "SortKey++;", "", "", "PEF021")]
    [InlineData("Func<HeroReadModel, int> hash = EqualityComparer<HeroReadModel>.Default.GetHashCode; _ = hash(items[0]);",
        "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = EqualityComparer<(HeroReadModel, int)>.Default.GetHashCode((items[0], 0));", "SortKey++;", "", "", "PEF021")]
    [InlineData("_ = EqualityComparer<HeroReadModel>.Default.Equals(items[0], items[1]);", "", "SortKey++;", "", "PEF021")]
    [InlineData("_ = EqualityComparer<HeroReadModel>.Default.Equals(y: items[0], x: new HeroReadModel());", "", "other!.SortKey++;", "", "PEF021")]
    [InlineData("_ = Comparer<HeroReadModel>.Default.Compare(items[0], items[1]);", "", "", "SortKey++;", "PEF021")]
    [InlineData("IComparer<HeroReadModel> comparer = Comparer<HeroReadModel>.Default; _ = comparer.Compare(items[0], items[1]);",
        "", "", "SortKey++;", "PEF021")]
    [InlineData("_ = EqualityComparer<HeroReadModel>.Default.Equals(items[0], null);", "", "SortKey++;", "", "")]
    [InlineData("_ = Comparer<HeroReadModel>.Default.Compare(items[0], null);", "", "", "SortKey++;", "")]
    [InlineData("_ = EqualityComparer<HeroReadModel>.Default.GetHashCode(new HeroReadModel());", "SortKey++;", "", "", "")]
    [InlineData("_ = EqualityComparer<HeroReadModel>.Default.GetHashCode(items[0]);", "_ = SortKey;", "", "", "")]
    [InlineData("_ = EqualityComparer<HeroReadModel>.Create(ReferenceEquals, _ => 0).GetHashCode(items[0]);", "SortKey++;", "", "", "")]
    [InlineData("try { _ = EqualityComparer<HeroReadModel>.Default.GetHashCode(items[0]); } catch (InvalidOperationException) { }",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "", "", "PEF021")]
    public async Task DirectDefaultComparerEffects(string operation, string hash, string equals, string compare, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : IComparable<HeroReadModel>
            {
                public int SortKey { get; set; }
                public override int GetHashCode() { {{hash}} return 0; }
                public bool Equals(HeroReadModel? other) { {{equals}} return ReferenceEquals(this, other); }
                int IComparable<HeroReadModel>.CompareTo(HeroReadModel? other) { {{compare}} return 0; }
            }
            """);
    }

    [Theory(DisplayName = "Span searches compare the actual value and span elements")]
    [InlineData("_ = items.AsSpan().IndexOf(items[0]);", "SortKey++;", "PEF021")]
    [InlineData("_ = items.AsSpan().LastIndexOf(items[0]);", "SortKey++;", "PEF021")]
    [InlineData("_ = items.AsSpan().IndexOf(new HeroReadModel());", "SortKey++;", "")]
    [InlineData("_ = items.AsSpan().LastIndexOf(new HeroReadModel());", "other!.SortKey++;", "PEF021")]
    [InlineData("_ = new[] { new HeroReadModel() }.AsSpan().IndexOf(items[0]);", "SortKey++;", "PEF021")]
    [InlineData("_ = new HeroReadModel[0].AsSpan().IndexOf(items[0]);", "SortKey++;", "")]
    [InlineData("_ = items.AsSpan().IndexOf((HeroReadModel)null!);", "other!.SortKey++;", "")]
    [InlineData("_ = items.AsSpan().LastIndexOf(new[] { items[0] }.AsSpan());", "SortKey++;", "PEF021")]
    [InlineData("_ = items.AsSpan().IndexOf(new HeroReadModel[0].AsSpan());", "SortKey++;", "")]
    [InlineData("_ = new[] { new HeroReadModel() }.AsSpan().IndexOf(items.AsSpan(0, 2));", "SortKey++;", "")]
    [InlineData("_ = MemoryExtensions.LastIndexOf<HeroReadModel>(value: new HeroReadModel(), span: items, comparer: EqualityComparer<HeroReadModel>.Default);", "SortKey++;", "PEF021")]
    [InlineData("var comparer = EqualityComparer<HeroReadModel>.Create((left, right) => ++left!.SortKey == 0); _ = ((ReadOnlySpan<HeroReadModel>)items).IndexOf(new HeroReadModel(), comparer);", "", "PEF021")]
    [InlineData("try { _ = items.AsSpan().IndexOf(items[0]); } catch (InvalidOperationException) { }",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    [InlineData("_ = MemoryExtensions.Count<HeroReadModel>(items.AsSpan(), items[1], comparer: null);", "SortKey++;", "PEF021")]
    [InlineData("_ = MemoryExtensions.Count<HeroReadModel>(items.AsSpan(), new HeroReadModel(), comparer: null);", "SortKey++;", "PEF021")]
    [InlineData("_ = items.AsSpan().Count(new HeroReadModel());", "SortKey++;", "")]
    [InlineData("_ = new[] { new HeroReadModel() }.AsSpan().Count(items[0]);", "SortKey++;", "PEF021")]
    [InlineData("_ = items.AsSpan().Count(new[] { new HeroReadModel() });", "other!.SortKey++;", "PEF021")]
    [InlineData("_ = items.AsSpan().Count(ReadOnlySpan<HeroReadModel>.Empty);", "SortKey++;", "")]
    [InlineData("_ = new[] { new HeroReadModel() }.AsSpan().Count(new[] { items[0], items[1] });", "SortKey++;", "")]
    [InlineData("try { _ = items.AsSpan().Count(items[0]); } catch (InvalidOperationException) { }",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    public async Task SpanIndexComparerEffects(string operation, string equals, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public bool Equals(HeroReadModel? other) { {{equals}} return ReferenceEquals(this, other); }
                public override int GetHashCode() => 0;
            }
            """);
    }

    [Theory(DisplayName = "Span boundary and sequence comparisons bind their actual operands")]
    [InlineData("_ = MemoryExtensions.StartsWith<HeroReadModel>(items.AsSpan(), new HeroReadModel[] { items[1] });", "SortKey++;", "PEF021")]
    [InlineData("_ = items.AsSpan().EndsWith(new[] { new HeroReadModel() });", "SortKey++;", "PEF021")]
    [InlineData("_ = new[] { new HeroReadModel() }.AsSpan().StartsWith(new[] { items[0] });", "SortKey++;", "")]
    [InlineData("_ = new[] { new HeroReadModel() }.AsSpan().EndsWith(new[] { items[0] });", "other!.SortKey++;", "PEF021")]
    [InlineData("_ = ((ReadOnlySpan<HeroReadModel>)items).StartsWith(new HeroReadModel());", "SortKey++;", "PEF021")]
    [InlineData("_ = ((ReadOnlySpan<HeroReadModel>)items).EndsWith((HeroReadModel)null!);", "SortKey++;", "PEF021")]
    [InlineData("_ = new HeroReadModel[0].AsSpan().StartsWith(new[] { items[0] });", "other!.SortKey++;", "")]
    [InlineData("_ = items.AsSpan().EndsWith(ReadOnlySpan<HeroReadModel>.Empty);", "SortKey++;", "")]
    [InlineData("_ = new[] { new HeroReadModel() }.AsSpan().StartsWith(new[] { items[0], items[1] });", "other!.SortKey++;", "")]
    [InlineData("var span = (ReadOnlySpan<HeroReadModel>)items; _ = span.StartsWith(span);", "SortKey++;", "")]
    [InlineData("_ = items.AsSpan().EndsWith(items.AsSpan());", "SortKey++;", "")]
    [InlineData("var comparer = EqualityComparer<HeroReadModel>.Create((left, right) => ++right!.SortKey == 0); _ = ((ReadOnlySpan<HeroReadModel>)new[] { new HeroReadModel() }).StartsWith(new[] { items[0] }, comparer);", "", "PEF021")]
    [InlineData("try { _ = items.AsSpan().StartsWith(new[] { new HeroReadModel() }); } catch (InvalidOperationException) { }",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    [InlineData("_ = items.AsSpan().SequenceCompareTo(new[] { new HeroReadModel() });", "SortKey++;", "PEF021")]
    [InlineData("_ = new[] { new HeroReadModel() }.AsSpan().SequenceCompareTo(new[] { items[0] });", "other!.SortKey++;", "PEF021")]
    [InlineData("_ = items.AsSpan().SequenceCompareTo(ReadOnlySpan<HeroReadModel>.Empty);", "SortKey++;", "")]
    [InlineData("var comparer = Comparer<HeroReadModel>.Create((left, right) => ++right!.SortKey); _ = ((ReadOnlySpan<HeroReadModel>)new[] { new HeroReadModel() }).SequenceCompareTo(new[] { items[0] }, comparer);", "", "PEF021")]
    [InlineData("_ = new[] { new HeroReadModel() }.AsSpan().SequenceEqual(new[] { items[0], items[1] });", "other!.SortKey++;", "")]
    public async Task SpanBoundaryComparerEffects(string operation, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : IComparable<HeroReadModel>
            {
                public int SortKey { get; set; }
                public bool Equals(HeroReadModel? other) { {{effect}} return ReferenceEquals(this, other); }
                public int CompareTo(HeroReadModel? other) { {{effect}} return 0; }
                public override int GetHashCode() => 0;
            }
            """);
    }

    [Theory(DisplayName = "List patterns evaluate source length, indexer and slice members")]
    [InlineData("_ = new TouchList(items[0]) is [var first];", "_model.SortKey++; return 1;", "", "", "PEF021")]
    [InlineData("_ = new TouchList(items[0]) is [1];", "return 1;", "_model.SortKey++;", "", "PEF021")]
    [InlineData("_ = new TouchList(items[0]) is not [1];", "return 1;", "_model.SortKey++;", "", "PEF021")]
    [InlineData("_ = new TouchList(items[0]) is [not 1];", "return 1;", "_model.SortKey++;", "", "PEF021")]
    [InlineData("_ = new TouchList(items[0]) is [1 or 2];", "return 1;", "_model.SortKey++;", "", "PEF021")]
    [InlineData("_ = new TouchList(items[0]) is [> 0 and < 3];", "return 1;", "_model.SortKey++;", "", "PEF021")]
    [InlineData("_ = new TouchList(items[0]) is [1, .. var rest];", "return 1;", "", "_model.SortKey++;", "PEF021")]
    [InlineData("_ = new TouchList(items[0]) is [1];", "return 0;", "_model.SortKey++;", "", "")]
    [InlineData("_ = new TouchList(items[0]) is [..];", "_model.SortKey++; return 1;", "", "", "")]
    [InlineData("_ = new TouchList(items[0]) is [_];", "return 1;", "_model.SortKey++;", "", "")]
    [InlineData("_ = new TouchList(items[0]) is [2, .. var rest];", "return 1;", "", "_model.SortKey++;", "")]
    [InlineData("_ = new TouchList(items[0]) is [2, .. var rest];", "return 1;", "if (Environment.TickCount != 0) return 2;", "_model.SortKey++;", "PEF021")]
    [InlineData("_ = new TouchList(items[0]) is [2, .. var rest];", "return 1;", "if (Environment.TickCount != 0) return 3;", "_model.SortKey++;", "")]
    [InlineData("_ = new TouchList(items[0]) is [2, .. var rest];", "return 1;", "if (Environment.TickCount >= 0) return Environment.TickCount;", "_model.SortKey++;", "PEF021")]
    [InlineData("_ = new TouchList(items[0]) is [1, ..];", "return 1;", "", "_model.SortKey++;", "")]
    [InlineData("_ = new TouchList(items[0]) is [1];", "return 1;", "", "", "")]
    [InlineData("_ = new TouchList(new HeroReadModel()) is [1];", "_model.SortKey++; return 1;", "_model.SortKey++;", "", "")]
    [InlineData("TouchList? list = null; _ = list is [1, .. var rest];", "_model.SortKey++; return 1;", "_model.SortKey++;", "_model.SortKey++;", "")]
    [InlineData("TouchList? list = DateTime.UtcNow.Ticks > 0 ? new TouchList(items[0]) : null; _ = list is [1];",
        "_model.SortKey++; return 1;", "", "", "PEF021")]
    [InlineData("try { _ = new TouchList(items[0]) is [1]; } catch (InvalidOperationException) { }",
        "_model.SortKey++; throw new InvalidOperationException();", "", "", "PEF021")]
    [InlineData("try { _ = new TouchList(items[0]) is [1]; } catch (InvalidOperationException) { }",
        "return 1;", "_model.SortKey++; throw new InvalidOperationException();", "", "PEF021")]
    [InlineData("try { _ = new TouchList(items[0]) is [1, .. var rest]; } catch (InvalidOperationException) { }",
        "return 1;", "", "_model.SortKey++; throw new InvalidOperationException();", "PEF021")]
    [InlineData("static bool Match(TouchList list) => list is [1]; try { _ = Match(new TouchList(items[0])); } catch (InvalidOperationException) { }",
        "_model.SortKey++; throw new InvalidOperationException();", "", "", "PEF021")]
    [InlineData("static bool Match(int[] values) => values is [1]; var values = new int[] { 1 }; try { _ = Match(values); } catch (InvalidOperationException) { }",
        "return 1;", "", "", "")]
    [InlineData("static bool Match(IReadOnlyList<int> values) => values is [1]; var values = new int[] { 1 }; try { _ = Match(values); } catch (InvalidOperationException) { }",
        "return 1;", "", "", "")]
    [InlineData("try { _ = ((IReadOnlyList<int>)(object)new TouchList(items[0])) is [1]; } catch (InvalidCastException) { }",
        "_model.SortKey++; return 1;", "", "", "")]
    public async Task ListPatternAccessorEffects(string operation, string count, string indexer, string slice, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed class TouchList
            {
                private readonly HeroReadModel _model;
                public TouchList(HeroReadModel model) => _model = model;
                public int Count { get { {{count}} } }
                public int this[int index] { get { {{indexer}} return 1; } }
                public TouchList Slice(int start, int length) { {{slice}} return this; }
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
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

    [Theory(DisplayName = "A captured list slice aliases its elements and keeps an independent list separate")]
    [InlineData("items.ToList()", "PEF021")]
    [InlineData("new List<HeroReadModel> { new() }", "")]
    [InlineData("items.AsSpan()", "PEF021", "Length")]
    [InlineData("new[] { new HeroReadModel() }.AsSpan()", "", "Length")]
    public async Task BoundListSliceContents(string source, string expected, string size = "Count")
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var list = {{source}};
                if (list is [.. var contents] && contents.{{size}} > 0)
                {
                    contents[0].SortKey++;
                }

                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Fact(DisplayName = "A range indexer from metadata can supply a slice independently of the returned query")]
    public async Task MetadataRangeIndexerSlice()
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            using System;
            namespace Sample.External;
            public sealed class SliceView
            {
                public int Length => 1;
                public int this[int index] => 1;
                public SliceView this[Range range] => this;
            }
            """);
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(Sample.External.SliceView view)
            {
                var items = {{Sorted}}.ToArray();
                _ = view is [.. var slice] && slice.Length > 0;
                return items;
            }
            """, "", references: reference);
    }

    [Theory(DisplayName = "Dictionary indexers use the comparer stored by the actual dictionary")]
    [InlineData("_ = map[1];", "items[0].SortKey++;", "PEF021")]
    [InlineData("_ = map[key: 1];", "items[0].SortKey++;", "PEF021")]
    [InlineData("IReadOnlyDictionary<int, int> alias = map; _ = alias[1];", "items[0].SortKey++;", "PEF021")]
    [InlineData("IDictionary<int, int> alias = map; _ = alias[1];", "items[0].SortKey++;", "PEF021")]
    [InlineData("var alias = map; _ = alias[1];", "items[0].SortKey++;", "PEF021")]
    [InlineData("map[1] = 2;", "items[0].SortKey++;", "PEF021")]
    [InlineData("var added = new Dictionary<int, int>(comparer); added[1] = 0; _ = added[1];", "items[0].SortKey++;", "PEF021")]
    [InlineData("try { _ = map[1]; } catch (InvalidOperationException) { }",
        "if (a == b) { items[0].SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    [InlineData("var other = new Dictionary<int, int> { [1] = 0 }; _ = other[1];", "items[0].SortKey++;", "")]
    [InlineData("_ = map[1];", "_ = items[0].SortKey;", "")]
    [InlineData("map.Clear(); try { _ = map[1]; } catch (KeyNotFoundException) { }", "items[0].SortKey++;", "")]
    public async Task DictionaryIndexerComparerEffects(string operation, string comparison, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var comparer = EqualityComparer<int>.Create((a, b) => { {{comparison}} return a == b; }, value => value);
                var map = new Dictionary<int, int>(new[] { new KeyValuePair<int, int>(1, 0) }, comparer);
                {{operation}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Set constructors observe source methods used by default comparers")]
    [InlineData("_ = new HashSet<HeroReadModel>(items);", "SortKey++;", "", "PEF021")]
    [InlineData("_ = new HashSet<HeroReadModel>(items, null);", "SortKey++;", "", "PEF021")]
    [InlineData("_ = new HashSet<HeroReadModel>(items, EqualityComparer<HeroReadModel>.Default);", "SortKey++;", "", "PEF021")]
    [InlineData("_ = new HashSet<HeroReadModel>(items, EqualityComparer<HeroReadModel>.Create((left, right) => ReferenceEquals(left, right), _ => 0));", "SortKey++;", "", "")]
    [InlineData("_ = new HashSet<HeroReadModel>(Array.Empty<HeroReadModel>());", "SortKey++;", "", "")]
    [InlineData("_ = new HashSet<HeroReadModel>(new[] { items[0] });", "SortKey++;", "", "PEF021")]
    [InlineData("_ = new SortedSet<HeroReadModel>(items);", "", "SortKey++;", "PEF021")]
    [InlineData("_ = new SortedSet<HeroReadModel>(new[] { items[0] });", "", "SortKey++;", "")]
    [InlineData("_ = new SortedSet<HeroReadModel>(items, Comparer<HeroReadModel>.Create((_, _) => 0));", "", "SortKey++;", "")]
    public async Task DefaultConstructorComparers(string operation, string hash, string compare, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : IComparable<HeroReadModel>
            {
                public int SortKey { get; set; }
                public override int GetHashCode() { {{hash}} return 0; }
                int IComparable<HeroReadModel>.CompareTo(HeroReadModel? other) { {{compare}} return 0; }
            }
            """);
    }

    [Theory(DisplayName = "Tuple-valued members preserve independent copies and shared element references")]
    [InlineData("var box = new Box { Value = (items[0], 0) }; box.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Value = (items[0], 0) }; box.Value.Item1.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Property = (items[0], 0) }; box.Property.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Value = (items[0], 0) }; var copy = box.Value; copy.Model = new(); box.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Value = (items[0], 0) }; var copy = box.Value; box.Value.Model = new(); copy.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Value = (items[0], 0) }; box.Value.Model = new(); box.Value.Model.SortKey++;", "")]
    [InlineData("var box = new Box { Value = (items[0], 0) }; box.Value = (new HeroReadModel(), 1); box.Value.Model.SortKey++;", "")]
    [InlineData("var box = new Box { Nested = ((items[0], 0), 1) }; box.Nested.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Nested = ((items[0], 0), 1) }; var copy = box.Nested; copy.Value.Model = new(); box.Nested.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Value = (items[0], 0) }; static void Update((HeroReadModel Model, int Tag) value) => value.Model.SortKey++; Update(box.Value);", "PEF021")]
    public async Task TupleMemberCopies(string operation, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed class Box
            {
                public (HeroReadModel Model, int Tag) Value;
                public (HeroReadModel Model, int Tag) Property { get; set; }
                public ((HeroReadModel Model, int Tag) Value, int Count) Nested;
            }
            """);
    }

    [Theory(DisplayName = "Composite formatting follows the model arguments selected by the format")]
    [InlineData("""_ = string.Format("{0}", items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Format("{1}", new HeroReadModel(), items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Format(arg1: items[0], format: "{1}", arg0: new HeroReadModel());""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Format("{1}", items[0], new HeroReadModel());""", "SortKey++;", "")]
    [InlineData("""_ = string.Format("{{0}}", items[0]);""", "SortKey++;", "")]
    [InlineData("""_ = string.Format("literal", items[0]);""", "SortKey++;", "")]
    [InlineData("""_ = string.Format(pattern, items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""try { _ = string.Format((string)null!, items[0]); } catch (ArgumentNullException) { }""", "SortKey++;", "")]
    [InlineData("""_ = string.Format("{0}", items[0]);""", "_ = SortKey;", "")]
    [InlineData("""_ = string.Format("{1}", new object?[] { null, items[0] });""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Format("{0}", new object?[1]);""", "SortKey++;", "")]
    [InlineData("""string format = "{0}"; _ = string.Format(format, items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""string format = pattern.Length > 0 ? "{1}" : "{0}"; _ = string.Format(format, items[0], new HeroReadModel());""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Format("{{{0}}}", items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""var format = System.Text.CompositeFormat.Parse(pattern); _ = string.Format(null, format, items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""try { var format = (System.Text.CompositeFormat)null!; _ = string.Format(null, format, items[0]); } catch (ArgumentNullException) { }""", "SortKey++;", "")]
    [InlineData("""object value = items[0]; object[] arguments = [value]; value = new HeroReadModel(); _ = string.Format("{0}", arguments);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0}", items[0]);""", "_ = SortKey;", "")]
    [InlineData("""_ = string.Format(new System.Globalization.CultureInfo("en-US"), "{0}", items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Format((IFormatProvider?)null, "{0}", items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Format("{0}", (object?)null);""", "SortKey++;", "")]
    [InlineData("""object?[] args = [.. items]; _ = string.Format("{0}", args);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Format(null, System.Text.CompositeFormat.Parse("{0}"), items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""try { _ = string.Format("{1}", items[0]); } catch (FormatException) { }""", "SortKey++;", "")]
    [InlineData("""_ = new System.Text.StringBuilder().Append((object)items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = new System.Text.StringBuilder().Insert(0, (object)items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = new System.Text.StringBuilder().AppendJoin(", ", new object[] { items[0] });""", "SortKey++;", "PEF021")]
    [InlineData("""_ = new System.Text.StringBuilder().Append($"hero {items[0]}");""", "SortKey++;", "PEF021")]
    [InlineData("""Console.Write((object)items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""Console.WriteLine("{0}", items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""System.IO.TextWriter writer = new System.IO.StringWriter(); writer.Write((object)items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""System.IO.TextWriter writer = System.IO.TextWriter.Null; writer.Write((object)items[0]);""", "SortKey++;", "")]
    [InlineData("""System.IO.TextWriter writer = System.IO.TextWriter.Null; writer.WriteLine("{0}", items[0]);""", "SortKey++;", "")]
    [InlineData("""System.IO.TextWriter writer = new System.IO.StringWriter(); writer.Write(items[0].SortKey);""", "SortKey++;", "")]
    [InlineData("""_ = string.Concat((object)items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Concat<object>([items[0], null!]);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Join<HeroReadModel>(", ", items);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = new System.Text.StringBuilder().AppendJoin<HeroReadModel>(", ", items);""", "SortKey++;", "PEF021")]
    [InlineData("""Func<HeroReadModel[], string> print = string.Concat<HeroReadModel>; _ = print(items);""", "SortKey++;", "PEF021")]
    [InlineData("""Func<HeroReadModel[], string> print = string.Concat<HeroReadModel>; _ = print(items);""", "_ = SortKey;", "")]
    [InlineData("""Func<HeroReadModel, System.Text.StringBuilder> append = new System.Text.StringBuilder().Append; _ = append(items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""Func<HeroReadModel, System.Text.StringBuilder> append = new System.Text.StringBuilder().Append; _ = append(items[0]);""", "_ = SortKey;", "")]
    public async Task CompositeFormattingEffects(string operation, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(string pattern)
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override string ToString() { {{effect}} return "hero"; }
            }
            """);
    }

    [Theory(DisplayName = "Composite formatting chooses the applicable span or string interface")]
    [InlineData("{0}", "", "SortKey++;", "PEF021")]
    [InlineData("{0,8:X}", "", "SortKey++;", "")]
    [InlineData("{0,-8:X}", "", "SortKey++;", "PEF021")]
    [InlineData("{0,8:X}", "SortKey++;", "", "PEF021")]
    public async Task CompositeFormattingInterfaces(string format, string textEffect, string spanEffect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = string.Format("{{format}}", items[0]);
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : ISpanFormattable
            {
                public int SortKey { get; set; }
                string IFormattable.ToString(string? format, IFormatProvider? provider) { {{textEffect}} return "hero"; }
                bool ISpanFormattable.TryFormat(Span<char> destination, out int written, ReadOnlySpan<char> format, IFormatProvider? provider)
                {
                    {{spanEffect}}
                    written = 0;
                    return true;
                }
            }
            """);
    }

    [Theory(DisplayName = "Composite formatting observes callbacks on the actual provider and formatter")]
    [InlineData("_ = string.Format(items[0], \"{0}\", 0);", "SortKey = int.MaxValue; return null;", "", "PEF021")]
    [InlineData("_ = string.Format(items[0], \"literal\", 0);", "SortKey++; return null;", "", "PEF021")]
    [InlineData("_ = string.Format(items[0], \"{0}\", 0);", "return this;", "SortKey++;", "PEF021")]
    [InlineData("_ = string.Format(items[0], \"literal\", 0);", "return this;", "SortKey++;", "")]
    [InlineData("_ = string.Format(items[0], \"{0}\", 0);", "return this;", "_ = SortKey;", "")]
    [InlineData("_ = string.Format(items[0], \"{0}\", 0);", "return null;", "SortKey++;", "")]
    [InlineData("try { _ = string.Format(items[0], \"{0}\", items[0]); } catch (InvalidCastException) { }", "return new object();", "SortKey++;", "")]
    [InlineData("_ = string.Format(items[0], \"{0}\", items[0]);", "return new object();", "SortKey++;", "")]
    [InlineData("try { _ = string.Format(items[0], \"{0}\", items[0]); } catch (InvalidCastException) { }", "SortKey++; return new object();", "", "PEF021")]
    [InlineData("try { _ = string.Format(items[0], \"{0}\", 0); } catch (InvalidCastException) { }", "return formatType;", "", "")]
    [InlineData("try { _ = string.Format(items[0], \"{0}\", 0); } catch (InvalidCastException) { }", "SortKey++; return formatType;", "", "PEF021")]
    [InlineData("_ = string.Format(new HeroReadModel(), \"{0}\", items[0]);", "return this;", "if (arg is HeroReadModel model) model.SortKey++;", "PEF021")]
    [InlineData("_ = string.Format(new HeroReadModel(), \"{0}\", items[0]);", "return this;", "_ = arg;", "")]
    [InlineData("_ = string.Format(new HeroReadModel(), \"{0}\", items[0]);", "return null;", "", "")]
    [InlineData("_ = string.Format(items[0], \"{0}\", 0);", "return this;", "SortKey++; return null!;", "PEF021")]
    [InlineData("try { _ = string.Format(items[0], \"{0}\", 0); } catch (InvalidOperationException) { }",
        "SortKey++; throw new InvalidOperationException();", "", "PEF021")]
    [InlineData("try { _ = string.Format(items[0], \"{0}\", 0); } catch (InvalidOperationException) { }",
        "return this;", "SortKey++; throw new InvalidOperationException();", "PEF021")]
    [InlineData("_ = string.Format(items[0], \"{0}\", items[0]);", "return formatType == typeof(ICustomFormatter) ? this : null;",
        "if (arg is HeroReadModel model) model.SortKey++;", "PEF021")]
    [InlineData("_ = new System.Text.StringBuilder().AppendFormat(items[0], \"{0}\", 0);", "SortKey++; return null;", "", "PEF021")]
    [InlineData("IFormatProvider provider = Environment.TickCount < 0 ? items[0] : new System.Globalization.CultureInfo(\"en-US\"); _ = string.Format(provider, \"{0}\", items[0]);",
        "SortKey++; return null;", "", "PEF021")]
    [InlineData("try { _ = string.Format(items[0], (string)null!, 0); } catch { }", "SortKey++; return null;", "", "")]
    [InlineData("try { _ = string.Format(items[0], \"{0}\", 0); } catch { }",
        "if (Environment.TickCount != 0) { SortKey++; throw new Exception(); } return null;", "", "PEF021")]
    public async Task CompositeFormattingProvider(string operation, string getFormat, string format, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : IFormatProvider, ICustomFormatter
            {
                public int SortKey { get; set; }
                object? IFormatProvider.GetFormat(Type? formatType) { {{getFormat}} }
                string ICustomFormatter.Format(string? format, object? arg, IFormatProvider? provider) { {{format}} return "hero"; }
            }
            """);
    }

    [Theory(DisplayName = "Fallback formatting callbacks receive the explicit format provider")]
    [InlineData("_ = string.Format(items[0], \"{0}\", new Formatter());", "return null;", "if (provider is HeroReadModel model) model.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("try { _ = string.Format(items[0], \"{0}\", new Formatter()); } catch (InvalidCastException) { }", "return new object();",
        "if (provider is HeroReadModel model) model.SortKey++;", "")]
    [InlineData("_ = new System.Text.StringBuilder().AppendFormat(items[0], \"{0}\", new Formatter());", "return null;",
        "if (provider is HeroReadModel model) model.SortKey++;", "PEF021")]
    [InlineData("_ = string.Format(new HeroReadModel(), \"{0}\", new Formatter());", "return null;",
        "if (provider is HeroReadModel model) model.SortKey++;", "")]
    [InlineData("_ = string.Format(\"{0}\", new Formatter());", "return null;", "if (provider is HeroReadModel model) model.SortKey++;", "")]
    [InlineData("_ = string.Format(items[0], \"{0}\", new Formatter());", "return this;",
        "if (provider is HeroReadModel model) model.SortKey++;", "")]
    [InlineData("try { _ = string.Format(items[0], \"{0}\", new Formatter()); } catch (InvalidOperationException) { }", "return null;",
        "if (provider is HeroReadModel model) { model.SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    [InlineData("try { _ = string.Format(items[0], \"{0}\", new Formatter()); } catch (InvalidOperationException) { }",
        "throw new InvalidOperationException();", "if (provider is HeroReadModel model) model.SortKey++;", "")]
    public async Task FallbackFormattingProviderEffects(string operation, string getFormat, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : IFormatProvider, ICustomFormatter
            {
                public int SortKey { get; set; }
                object? IFormatProvider.GetFormat(Type? formatType) { {{getFormat}} }
                string ICustomFormatter.Format(string? format, object? arg, IFormatProvider? provider) => "custom";
            }
            internal sealed class Formatter : IFormattable
            {
                string IFormattable.ToString(string? format, IFormatProvider? provider) { {{effect}} return "value"; }
            }
            """);
    }

    [Theory(DisplayName = "A source custom formatter controls whether formatting falls back to the value")]
    [InlineData("return \"custom\";", "")]
    [InlineData("if (arg is HeroReadModel model) model.SortKey++; return \"custom\";", "PEF021")]
    [InlineData("return null!;", "PEF021")]
    [InlineData("return Environment.TickCount >= 0 ? \"custom\" : null!;", "PEF021")]
    [InlineData("throw new InvalidOperationException();", "")]
    [InlineData("return \"custom\";", "PEF021", "_model.SortKey++; throw new InvalidOperationException();")]
    [InlineData("return \"custom\";", "", "throw new InvalidOperationException();")]
    [InlineData("return \"custom\";", "", "if (Environment.TickCount < 0) _ = string.Format(this, \"{0}\", 42); return new CustomFormatter();")]
    public async Task SeparateCustomFormatter(string format, string expected, string getFormat = "return new CustomFormatter();")
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                try { _ = string.Format(new FormatProvider(items[0]), "{0}", items[0]); }
                catch (InvalidOperationException) { }
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : IFormattable
            {
                public int SortKey { get; set; }
                string IFormattable.ToString(string? format, IFormatProvider? provider) { SortKey++; return "value"; }
            }
            internal sealed class FormatProvider(HeroReadModel model) : IFormatProvider
            {
                private readonly HeroReadModel _model = model;
                public object? GetFormat(Type? formatType) { {{getFormat}} }
            }
            internal sealed class CustomFormatter : ICustomFormatter
            {
                public string Format(string? format, object? arg, IFormatProvider? provider) { {{format}} }
            }
            """);
    }

    [Theory(DisplayName = "Formatting preserves the effects that occur before a source converter throws")]
    [InlineData("_ = $\"{items[0]}\";", "", "")]
    [InlineData("_ = $\"{items[0]}\";", "SortKey++;", "PEF021")]
    [InlineData("_ = string.Format(\"{0}\", items[0]);", "", "")]
    [InlineData("_ = string.Concat((object)items[0]);", "SortKey++;", "PEF021")]
    public async Task ThrowingTextConversion(string statement, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                try { {{statement}} }
                catch (InvalidOperationException) { }
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override string ToString() { {{effect}} throw new InvalidOperationException(); }
            }
            """);
    }

    [Theory(DisplayName = "An opaque formatter result can fall back to the actual supplied model")]
    [InlineData("items[0]", "PEF021")]
    [InlineData("new HeroReadModel()", "")]
    public async Task FormatterResultFromMetadata(string value, string expected)
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            using System;
            namespace Sample.External;
            public static class Formats
            {
                public static void Choose(ref string? output) => output = Environment.TickCount < 0 ? null : "custom";
            }
            """);
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = string.Format(new Formatter(), "{0}", {{value}});
                return items;
            }
            """, expected, """
            internal sealed class Formatter : IFormatProvider, ICustomFormatter
            {
                public object GetFormat(Type? formatType) => this;
                public string Format(string? format, object? argument, IFormatProvider? provider)
                {
                    string? output = "custom";
                    Sample.External.Formats.Choose(ref output);
                    return output!;
                }
            }
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override string ToString() { SortKey++; return "hero"; }
            }
            """, references: reference);
    }

    [Theory(DisplayName = "An opaque custom formatter may change a shared element passed to it")]
    [InlineData("items[0]", "PEF021")]
    [InlineData("new HeroReadModel()", "")]
    public async Task OpaqueCustomFormatter(string argument, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(ICustomFormatter formatter)
            {
                var items = {{Sorted}}.ToArray();
                _ = string.Format(new FormatProvider(formatter), "{0}", {{argument}});
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed class FormatProvider(ICustomFormatter formatter) : IFormatProvider
            {
                public object? GetFormat(Type? formatType) => formatter;
            }
            """);
    }

    [Theory(DisplayName = "Referenced custom providers and formatters cannot establish query evidence")]
    [InlineData("new Sample.External.ExternalProvider()", "items[0]", "PEF021")]
    [InlineData("new Sample.External.ExternalProvider()", "new HeroReadModel()", "")]
    [InlineData("new SourceProvider()", "items[0]", "PEF021")]
    [InlineData("new SourceProvider()", "new HeroReadModel()", "")]
    public async Task ReferencedFormattingCallbacks(string provider, string argument, string expected)
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            using System;
            namespace Sample.External;
            public sealed class ExternalProvider : IFormatProvider
            {
                public object? GetFormat(Type? formatType) => new ExternalFormatter();
            }
            public sealed class ExternalFormatter : ICustomFormatter
            {
                public string Format(string? format, object? arg, IFormatProvider? provider) => string.Empty;
            }
            """);

        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = string.Format({{provider}}, "{0}", {{argument}});
                return items;
            }
            """, expected, """
            internal sealed class SourceProvider : IFormatProvider
            {
                public object? GetFormat(Type? formatType) => new Sample.External.ExternalFormatter();
            }
            """, references: reference);
    }

    [Theory(DisplayName = "String joining and concatenation observe source conversions of their actual values")]
    [InlineData("""_ = string.Join<HeroReadModel>(",", items);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Join<HeroReadModel>(',', items);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Join<HeroReadModel>(",", new[] { items[0] });""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Join<HeroReadModel>(",", Array.Empty<HeroReadModel>());""", "SortKey++;", "")]
    [InlineData("""_ = string.Join<HeroReadModel>(",", new[] { new HeroReadModel() });""", "SortKey++;", "")]
    [InlineData("""_ = string.Join<HeroReadModel>(",", items);""", "_ = SortKey;", "")]
    [InlineData("""_ = string.Join(",", new object?[] { items[0], new HeroReadModel() });""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Join(",", new object?[] { new HeroReadModel() });""", "SortKey++;", "")]
    [InlineData("""_ = string.Join(',', (ReadOnlySpan<object?>)new object?[] { items[0] });""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Join(',', (ReadOnlySpan<string?>)new[] { "hero" });""", "SortKey++;", "")]
    [InlineData("""_ = string.Concat<HeroReadModel>(items);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Concat((object)items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Concat(new object?[] { items[0] });""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Concat((ReadOnlySpan<object?>)new object?[] { items[0] });""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Concat((ReadOnlySpan<string?>)new[] { "hero" });""", "SortKey++;", "")]
    [InlineData("""_ = string.Join(",", items.Select(model => { model.SortKey++; return "hero"; }));""", "_ = SortKey;", "PEF021")]
    [InlineData("""_ = new System.Text.StringBuilder().Append(items[0]);""", "SortKey = int.MaxValue;", "PEF021")]
    [InlineData("""_ = new System.Text.StringBuilder().Append(value: items[0]);""", "_ = SortKey;", "")]
    [InlineData("""_ = new System.Text.StringBuilder().Append(new HeroReadModel());""", "SortKey++;", "")]
    [InlineData("""_ = new System.Text.StringBuilder().Append((object?)null);""", "SortKey++;", "")]
    [InlineData("""_ = new System.Text.StringBuilder().Insert(value: items[0], index: 0);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = new System.Text.StringBuilder().AppendFormat(arg0: items[0], format: "{0}");""", "SortKey++;", "PEF021")]
    [InlineData("""_ = new System.Text.StringBuilder().AppendFormat("{1}", items[0], "hero");""", "SortKey++;", "")]
    [InlineData("""_ = new System.Text.StringBuilder().AppendJoin(',', items.AsEnumerable());""", "SortKey++;", "PEF021")]
    [InlineData("""_ = new System.Text.StringBuilder().AppendJoin(',', new object?[] { items[0] });""", "SortKey++;", "PEF021")]
    [InlineData("""_ = new System.Text.StringBuilder().AppendJoin(',', new[] { "hero" });""", "SortKey++;", "")]
    [InlineData("""_ = new System.Text.StringBuilder().Append($"{items[0]}");""", "SortKey++;", "PEF021")]
    [InlineData("""_ = new System.Text.StringBuilder().AppendLine($"{items[0]}");""", "SortKey++;", "PEF021")]
    [InlineData("""Func<object, System.Text.StringBuilder> append = new System.Text.StringBuilder().Append; _ = append(items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""try { _ = new System.Text.StringBuilder().Append(items[0]); } catch { }""",
        "if (Environment.TickCount != 0) { SortKey++; throw new Exception(); }", "PEF021")]
    public async Task StringSequenceConversions(string operation, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override string ToString() { {{effect}} return "hero"; }
            }
            """);
    }

    [Theory(DisplayName = "Enumerated text observes record printers, ordinary virtual methods, and empty inputs")]
    [InlineData("sealed partial record", "public int Display { get { SortKey++; return SortKey; } }", "items.AsEnumerable()", "PEF021")]
    [InlineData("sealed partial record", "public int Display => SortKey;", "items.AsEnumerable()", "")]
    [InlineData("sealed partial class", "", "items.AsEnumerable()", "")]
    [InlineData("sealed partial class", "public override extern string ToString();", "items.AsEnumerable()", "PEF021")]
    [InlineData("partial class", "public override string ToString() { SortKey++; return string.Empty; }", "items.AsEnumerable()", "PEF021")]
    [InlineData("sealed partial record", "public int Display { get { SortKey++; return SortKey; } }", "Array.Empty<HeroReadModel>().AsEnumerable()", "")]
    [InlineData("sealed partial class", "", "items.Select(static item => DayOfWeek.Monday)", "")]
    [InlineData("sealed partial class", "", "new object[] { new object() }", "")]
    [InlineData("sealed partial class", "public override string ToString() { SortKey++; return string.Empty; }", "new[] { items }", "")]
    public async Task EnumeratedTextOrigins(string model, string conversion, string source, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = string.Join(',', {{source}});
                return items;
            }
            """, expected, $$"""
            internal {{model}} HeroReadModel
            {
                public int SortKey { get; set; }
                {{conversion}}
            }
            """, modelDeclaration: model);
    }

    [Fact(DisplayName = "Joining an open generic sequence preserves independent repository query evidence")]
    public async Task OpenGenericStringJoining()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read<T>(IEnumerable<T> source)
            {
                var items = {{Sorted}}.ToArray();
                _ = string.Join<T>(',', source);
                return items;
            }
            """, "");
    }

    [Theory(DisplayName = "Console and TextWriter observe the formatting of the actual written values")]
    [InlineData("Console.WriteLine(items[0]);", "SortKey = int.MaxValue;", "PEF021")]
    [InlineData("Console.Write(value: items[0]);", "SortKey++;", "PEF021")]
    [InlineData("Action<object?> print = Console.WriteLine; print(items[0]);", "SortKey++;", "PEF021")]
    [InlineData("Console.WriteLine(new HeroReadModel());", "SortKey++;", "")]
    [InlineData("Console.WriteLine(items[0]);", "_ = SortKey;", "")]
    [InlineData("Console.WriteLine(\"{0}\", items[0]);", "SortKey++;", "PEF021")]
    [InlineData("Console.WriteLine(\"literal\", items[0]);", "SortKey++;", "")]
    [InlineData("new System.IO.StringWriter().WriteLine(items[0]);", "SortKey++;", "PEF021")]
    [InlineData("System.IO.TextWriter writer = new System.IO.StringWriter(); writer.Write(\"{1}\", new object?[] { 0, items[0] });", "SortKey++;", "PEF021")]
    [InlineData("var writer = System.IO.TextWriter.Null; writer.WriteLine(items[0]);", "SortKey++;", "")]
    [InlineData("try { Console.WriteLine(items[0]); } catch { }", "if (Environment.TickCount != 0) { SortKey++; throw new Exception(); }", "PEF021")]
    public async Task TextOutputFormatting(string operation, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override string ToString() { {{effect}} return "hero"; }
            }
            """);
    }

    [Fact(DisplayName = "An object write uses IFormattable without span formatting")]
    public async Task TextOutputFormattable()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                Console.WriteLine(items[0]);
                return items;
            }
            """, "PEF021", """
            internal sealed partial record HeroReadModel : ISpanFormattable
            {
                public int SortKey { get; set; }
                public override string ToString() => "hero";
                string IFormattable.ToString(string? format, IFormatProvider? provider) { SortKey++; return "hero"; }
                bool ISpanFormattable.TryFormat(Span<char> destination, out int written, ReadOnlySpan<char> format, IFormatProvider? provider)
                { written = 0; return false; }
            }
            """);
    }

    [Theory(DisplayName = "Struct copies have independent member storage and share element references")]
    [InlineData("var copy = holder; copy.Model = new(); holder.Model.SortKey++;", "PEF021")]
    [InlineData("var copy = holder; copy.Model.SortKey++;", "PEF021")]
    [InlineData("var copy = holder; copy.Model = new(); copy.Model.SortKey++;", "")]
    [InlineData("Holder copy = default; copy = holder; holder.Model = new(); copy.Model.SortKey++;", "PEF021")]
    [InlineData("ref var alias = ref holder; alias.Model = new(); holder.Model.SortKey++;", "")]
    [InlineData("static void Clear(Holder value) => value.Model = new(); Clear(holder); holder.Model.SortKey++;", "PEF021")]
    [InlineData("static void Clear(ref Holder value) => value.Model = new(); Clear(ref holder); holder.Model.SortKey++;", "")]
    [InlineData("static void Replace(out Holder value) => value = new Holder { Model = new() }; Replace(out _); holder.Model.SortKey++;", "PEF021")]
    [InlineData("static void Replace(out Holder value) => value = new Holder { Model = new() }; Replace(out holder); holder.Model.SortKey++;", "")]
    public async Task StructMemberCopies(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var holder = new Holder { Model = items[0] };
                {{statements}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal struct Holder { public HeroReadModel Model; }
            """);
    }

    [Theory(DisplayName = "LINQ extrema invoke the bound comparer when comparing multiple elements")]
    [InlineData("_ = new[] { 1, 2 }.Min(comparer);", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.Max(comparer);", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.MinBy(value => value, comparer);", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.MaxBy(value => value, comparer);", "PEF021")]
    [InlineData("_ = new[] { 1, 2 }.AsQueryable().Max(comparer);", "PEF021")]
    [InlineData("_ = new[] { 1 }.AsQueryable().Max(comparer);", "")]
    [InlineData("_ = new[] { 1 }.Min(comparer);", "")]
    [InlineData("_ = Array.Empty<int>().MaxBy(value => value, comparer);", "")]
    [InlineData("_ = new[] { 1, 2 }.Max(Comparer<int>.Create((left, right) => left.CompareTo(right)));", "")]
    [InlineData("_ = items.Max(Comparer<HeroReadModel>.Create((left, right) => ++left.SortKey));", "PEF021")]
    public async Task ExtremumComparerCallbacks(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var comparer = Comparer<int>.Create((left, right) =>
                {
                    items[0].SortKey = int.MaxValue;
                    return left.CompareTo(right);
                });
                {{statements}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Async LINQ extrema invoke the bound comparer")]
    [InlineData("1, 2", "MinAsync(comparer)", "PEF021")]
    [InlineData("1, 2", "MaxByAsync(value => value, comparer)", "PEF021")]
    [InlineData("1", "MinAsync(comparer)", "")]
    public async Task AsyncExtremumComparerCallbacks(string values, string extremum, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read()
            {
                var items = {{Sorted}}.ToArray();
                var comparer = Comparer<int>.Create((left, _) => left + ++items[0].SortKey);
                _ = await new[] { {{values}} }.ToAsyncEnumerable().{{extremum}};
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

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

    [Theory(DisplayName = "Value-type fields and properties preserve the references of nested members")]
    [InlineData("var box = new Box { Value = holder }; box.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Value = new Holder { Model = items[0] } }; box.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Property = holder }; box.Property.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Nested = new Outer { Value = holder } }; box.Nested.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Nested = new Outer { Value = holder } }; var copy = box.Nested; box.Nested.Value.Model = new(); copy.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Nested = new Outer { Value = holder } }; var copy = box.Nested; copy.Value.Model = new(); box.Nested.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Value = holder }; var copy = box.Value; copy.Model = new(); copy.Model.SortKey++;", "")]
    [InlineData("var box = new Box { Value = holder }; holder.Model = new(); box.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Value = holder }; box.Value = new Holder { Model = new() }; box.Value.Model.SortKey++;", "")]
    [InlineData("var box = new Box { Nested = new Outer { Value = holder } }; box.Nested = new Outer { Value = new Holder { Model = new() } }; box.Nested.Value.Model.SortKey++;", "")]
    [InlineData("var box = new Box { Value = holder }; var other = box; other.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Value = holder }; static void Edit(Holder value) => value.Model.SortKey++; Edit(box.Value);", "PEF021")]
    [InlineData("var box = new Box { Value = holder }; static void Clear(Holder value) => value.Model = new(); Clear(box.Value); box.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Value = holder }; ref var alias = ref box.Value; alias.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Value = holder }; ref var alias = ref box.Value; alias.Model = new(); box.Value.Model.SortKey++;", "")]
    [InlineData("var box = new Box { Value = holder }; static void Clear(ref Holder value) => value.Model = new(); Clear(ref box.Value); box.Value.Model.SortKey++;", "")]
    public async Task NestedStructMemberCopies(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var holder = new Holder { Model = items[0] };
                {{statements}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal struct Holder { public HeroReadModel Model; }
            internal struct Outer { public Holder Value; }
            internal sealed class Box
            {
                public Holder Value;
                public Holder Property { get; set; }
                public Outer Nested;
            }
            """);
    }

    [Theory(DisplayName = "Assignments through a conditional struct reference merge possible member values")]
    [InlineData(Sorted, "")]
    [InlineData(Project, "PEF021")]
    [InlineData("new[] { new HeroReadModel() }.AsQueryable()", "PEF021,PEF022")]
    [InlineData(Sorted, "", true)]
    [InlineData(Project, "PEF021", true)]
    [InlineData("new[] { new HeroReadModel() }.AsQueryable()", "PEF021,PEF022", true)]
    [InlineData(Sorted, "", false, true)]
    [InlineData(Project, "PEF021", false, true)]
    [InlineData("new[] { new HeroReadModel() }.AsQueryable()", "PEF021,PEF022", false, true)]
    public async Task ConditionalStructMemberCopies(string replacement, string expected, bool memberOnly = false, bool deconstruct = false)
    {
        var value = $"new Holder {{ Query = {replacement} }}";
        var assignment = memberOnly ? $"destination.Query = {replacement};"
            : deconstruct ? $"(destination, choice) = ({value}, false);" : $"destination = {value};";
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var first = new Holder { Query = {{Sorted}} };
                var second = new Holder { Query = {{Sorted}} };
                ref var destination = ref (choice ? ref first : ref second);
                {{assignment}}
                return first.Query.ToArray();
            }
            """, expected, "internal struct Holder { public IQueryable<HeroReadModel> Query; }");
    }

    [Theory(DisplayName = "Struct member assignments preserve the original value across possible receivers")]
    [InlineData("selected.Payload = first.Payload;", "")]
    [InlineData("selected.Payload = second.Payload;", "PEF021")]
    [InlineData("(selected.Payload, choice) = (first.Payload, false);", "")]
    [InlineData("(selected.Payload, choice) = (second.Payload, false);", "PEF021")]
    public async Task ConditionalStructFieldReceivers(string assignment, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var first = new Box { Payload = new Holder { Query = {{Sorted}} } };
                var second = new Box { Payload = new Holder { Query = {{Project}} } };
                var selected = choice ? first : second;
                {{assignment}}
                return first.Payload.Query.ToArray();
            }
            """, expected, """
            internal sealed class Box { public Holder Payload; }
            internal struct Holder { public IQueryable<HeroReadModel> Query; }
            """);
    }

    [Theory(DisplayName = "Assignments through a conditional tuple reference merge each possible component")]
    [InlineData(Sorted, "")]
    [InlineData(Project, "PEF021")]
    [InlineData("new[] { new HeroReadModel() }.AsQueryable()", "PEF021,PEF022")]
    public async Task ConditionalTupleMemberCopies(string replacement, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var first = (Query: {{Sorted}}, Marker: 0);
                var second = (Query: {{Sorted}}, Marker: 0);
                ref var destination = ref (choice ? ref first : ref second);
                destination = ({{replacement}}, 1);
                return first.Query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "A tuple component retains the returned sequence's ordering and mapping")]
    [InlineData(Sorted, "")]
    [InlineData(Project, "PEF021")]
    [InlineData("new[] { new HeroReadModel() }.AsQueryable()", "PEF021,PEF022")]
    public async Task TupleSequenceComponentEvidence(string sequence, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var tuple = (Query: {sequence}, Marker: 0); return tuple.Query.ToArray(); }}", expected);
    }

    [Theory(DisplayName = "Replacing a tuple drops evidence for a query supplied by a caller")]
    [InlineData("tuple = supplied;", "PEF021,PEF022")]
    [InlineData("tuple = choice ? supplied : tuple;", "PEF021,PEF022")]
    [InlineData("tuple = choice ? (" + Sorted + ", 1) : tuple;", "")]
    [InlineData("tuple = choice ? (" + Project + ", 1) : tuple;", "PEF021")]
    public async Task UnknownTupleReplacement(string statement, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read((IQueryable<HeroReadModel> Query, int Marker) supplied, bool choice)
            {
                var tuple = (Query: {{Sorted}}, Marker: 0);
                {{statement}}
                return tuple.Query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "A tuple value is captured before subsequent arguments while a ref follows storage")]
    [InlineData("ReadCopy(choice ? first : second, Replace())", "")]
    [InlineData("ReadRef(ref (choice ? ref first : ref second), Replace())", "PEF021")]
    [InlineData("ReadIn(in first, Replace())", "PEF021")]
    [InlineData("ReadIn(in first, 0)", "")]
    [InlineData("ReadIn((first.Query, 0), Replace())", "")]
    public async Task ConditionalTupleArgument(string call, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var first = (Query: {{Sorted}}, Marker: 0);
                var second = (Query: {{Sorted}}, Marker: 0);
                int Replace()
                {
                    first.Query = {{Project}};
                    second.Query = {{Project}};
                    return 0;
                }

                return {{call}};
            }
            private static HeroReadModel[] ReadCopy((IQueryable<HeroReadModel> Query, int Marker) value, int ignored) => value.Query.ToArray();
            private static HeroReadModel[] ReadRef(ref (IQueryable<HeroReadModel> Query, int Marker) value, int ignored) => value.Query.ToArray();
            private static HeroReadModel[] ReadIn(in (IQueryable<HeroReadModel> Query, int Marker) value, int ignored) => value.Query.ToArray();
            """, expected);
    }

    [Fact(DisplayName = "A converted readonly argument uses its evaluated temporary before later writes")]
    public async Task ConvertedReadOnlyArgumentKeepsItsSnapshot()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var query = {{Sorted}};
                int Replace() { query = {{Project}}; return 0; }
                return ReadEnumerable(query, Replace());
            }
            private static HeroReadModel[] ReadEnumerable(in IEnumerable<HeroReadModel> value, int ignored) => value.ToArray();
            """, "");
    }

    [Theory(DisplayName = "A source helper can mutate its model when a scalar ref has no tracked storage")]
    [InlineData("items[0]", "PEF021")]
    [InlineData("new HeroReadModel()", "")]
    public async Task SourceHelperWithRefScalarField(string value, string expected)
    {
        await AnalyzeAsync($$"""
            private static int _counter;

            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                Update(ref _counter, {{value}});
                return items;
            }

            private static void Update(ref int count, HeroReadModel model) { count++; model.SortKey++; }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Using statements preserve the actual receiver of source disposal")]
    [InlineData("using (items[0]) { } return items;", "void IDisposable.Dispose() => SortKey++;", "PEF021")]
    [InlineData("using var first = items[0]; return items;", "public void Dispose() => SortKey++;", "PEF021")]
    [InlineData("IDisposable disposable = items[0]; using (disposable) { } return items;", "void IDisposable.Dispose() => SortKey++;", "PEF021")]
    [InlineData("using (items[0]) { return items; }", "void IDisposable.Dispose() => SortKey++;", "PEF021")]
    [InlineData("using (items[0]) { } return items;", "public void Dispose() => _ = SortKey;", "")]
    [InlineData("using (new HeroReadModel()) { } return items;", "public void Dispose() => SortKey++;", "")]
    public async Task SourceDisposalEffects(string statements, string implementation, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var items = {Sorted}.ToArray(); {statements} }}", expected,
            $"internal sealed partial record HeroReadModel : IDisposable {{ public int SortKey {{ get; set; }} {implementation} }}");
    }

    [Fact(DisplayName = "Await using observes asynchronous source disposal before returning")]
    public async Task AsyncSourceDisposalEffects()
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read()
            {
                var items = {{Sorted}}.ToArray();
                await using var first = items[0];
                return items;
            }
            """, "PEF021", """
            internal sealed partial record HeroReadModel : IAsyncDisposable
            {
                public int SortKey { get; set; }
                async ValueTask IAsyncDisposable.DisposeAsync() { await Task.Yield(); SortKey++; }
            }
            """);
    }

    [Fact(DisplayName = "An overload on a sorter for another read model cannot establish sorting")]
    public async Task RequiresMatchingSorter()
    {
        await AnalyzeAsync("""
            public HeroReadModel[] Read(bool choice) => WrongSorter.ApplySorting(HeroMapper.ProjectTo(Query), SortingParameters.None).ToArray();
            """, "PEF021", """
            internal sealed record OtherReadModel : IReadModel;
            internal sealed class WrongSorter : IReadModelSorting<OtherReadModel>
            {
                public static SortingParameters DefaultSorting => SortingParameters.None;
                public static IQueryable<OtherReadModel> ApplySorting(IQueryable<OtherReadModel> query, SortingParameters sorting) => query;
                public static IQueryable<HeroReadModel> ApplySorting(IQueryable<HeroReadModel> query, SortingParameters sorting) => query;
            }
            """);
    }

    [Theory(DisplayName = "Branch assignments and unused calls are tracked separately")]
    [InlineData("if (choice) query = " + Project + ";", "PEF021")]
    [InlineData("if (choice) query = " + Sorted + ";", "")]
    [InlineData("if (choice) query = " + Project + "; else query = " + Project + "; _ = " + Sorted + ";", "PEF021")]
    public async Task Assignments(string branch, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                {{branch}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Async wrappers and pagination preserve sorting and mapping evidence")]
    [InlineData("Task<HeroReadModel[]>", "Task.FromResult(" + Sorted + ".ToArray())", "")]
    [InlineData("ValueTask<Result<HeroReadModel[]>>", "new(Result.Success(" + Sorted + ".ToArray()))", "")]
    [InlineData("Result<HeroReadModel[]>", "Result.Success(" + Project + ".ToArray())", "PEF021")]
    [InlineData("Result<HeroReadModel[]>", "Result.Failure<HeroReadModel[]>(Array.Empty<Error>())", "")]
    [InlineData("Task<PaginationResult<HeroReadModel>>", "GetPagedResultAsync<HeroReadModel, HeroMapper, HeroSorter>(Query, default!, SortingParameters.None, default)", "")]
    [InlineData("CursorPaginationResult<HeroReadModel>", "CursorPaginationResult<HeroReadModel>.Empty(5)", "")]
    [InlineData("Task<int[]>", "Task.FromResult(Query.Select(item => item.Id).ToArray())", "")]
    public async Task Wrapped(string type, string expression, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {expression};", expected);
    }

    [Fact(DisplayName = "Constrained mapper and sorter type parameters use the matching static contracts")]
    public async Task StaticAbstractCalls()
    {
        await AnalyzeAsync("""
            public HeroReadModel[] Read<TMapper, TSorter>(bool choice)
                where TMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>
                where TSorter : IReadModelSorting<HeroReadModel>
            {
                var projected = TMapper.ProjectTo(Query);
                return TSorter.ApplySorting(projected, SortingParameters.None).ToArray();
            }
            """, "");
    }

    [Fact(DisplayName = "EF repository helpers preserve evidence from constrained mapper and sorter arguments")]
    public async Task ConstrainedRepositoryHelpers()
    {
        await AnalyzeAsync("""
            public Task<PaginationResult<HeroReadModel>> Page<TMapper, TSorter>(PaginationParameters page)
                where TMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>
                where TSorter : IReadModelSorting<HeroReadModel> =>
                    GetPagedResultAsync<HeroReadModel, TMapper, TSorter>(Query, page, SortingParameters.None, default);

            public Task<HeroReadModel?> One<TMapper>(int id)
                where TMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel> =>
                    GetByIdAsync<HeroReadModel, TMapper>(id, default);

            public Task<HeroReadModel?> ThroughConstraint<TMapper, TContract>(int id)
                where TMapper : TContract
                where TContract : IHeroMapper =>
                    GetByIdAsync<HeroReadModel, TMapper>(id, default);
            """, "", "internal interface IHeroMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>;");
    }

    [Fact(DisplayName = "EF helper metadata with weaker constraints still requires matching mapper and sorter types")]
    public async Task UnconstrainedHelperArguments()
    {
        var library = PersistenceWorkspace.CompileReference("Alternative.Ef.Persistence", """
            using System.Threading.Tasks;
            using PANiXiDA.Core.Application.Querying;
            using PANiXiDA.Core.Application.Querying.Pagination;

            namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Read
            {
                public abstract class EfReadRepository<TContext, TId, TDbModel>
                {
                    protected Task<TModel?> GetByIdAsync<TModel, TMapper>(TId id) where TModel : class => throw new System.NotImplementedException();
                    protected Task<PaginationResult<TModel>> GetPagedResultAsync<TModel, TMapper, TSorter>() => throw new System.NotImplementedException();
                }
            }
            namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping
            {
                public interface IReadModelMapper<TId, TDbModel, TModel> where TModel : IReadModel;
            }
            namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting
            {
                public interface IReadModelSorting<TModel>;
            }
            """);
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Repository.cs", """
            using System.Threading;
            using System.Threading.Tasks;
            using PANiXiDA.Core.Application.Persistence;
            using PANiXiDA.Core.Application.Querying;
            using PANiXiDA.Core.Application.Querying.Pagination;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;

            namespace Sample.Game.Infrastructure;
            internal sealed record HeroReadModel : IReadModel;
            internal sealed record OtherReadModel : IReadModel;
            internal sealed class HeroDbModel;
            internal sealed class OtherDbModel;
            internal sealed class HeroMapper : IReadModelMapper<int, HeroDbModel, HeroReadModel>;
            internal sealed class WrongId : IReadModelMapper<long, HeroDbModel, HeroReadModel>;
            internal sealed class WrongDb : IReadModelMapper<int, OtherDbModel, HeroReadModel>;
            internal sealed class WrongResult : IReadModelMapper<int, HeroDbModel, OtherReadModel>;
            internal sealed class OtherSorter : IReadModelSorting<OtherReadModel>;
            internal sealed class Repository : EfReadRepository<object, int, HeroDbModel>, IReadRepository<int>
            {
                public Task<bool> AnyAsync(CancellationToken token) => Task.FromResult(false);
                public Task<bool> ExistsByIdAsync(int id, CancellationToken token) => Task.FromResult(false);
                public Task<HeroReadModel?> ById() => GetByIdAsync<HeroReadModel, WrongId>(0);
                public Task<HeroReadModel?> ByDatabaseModel() => GetByIdAsync<HeroReadModel, WrongDb>(0);
                public Task<HeroReadModel?> ByResult() => GetByIdAsync<HeroReadModel, WrongResult>(0);
                public Task<PaginationResult<HeroReadModel>> Page() => GetPagedResultAsync<HeroReadModel, HeroMapper, OtherSorter>();
                public Task<HeroReadModel?> ByRepeatedConstraint<TMapper, TFirst, TSecond, TContract>()
                    where TMapper : TFirst, TSecond
                    where TFirst : TContract
                    where TSecond : TContract
                    where TContract : IReadModelMapper<long, HeroDbModel, HeroReadModel> =>
                        GetByIdAsync<HeroReadModel, TMapper>(0);
            }
            """)]);
        var runtime = Assert.Single(compilation.References, reference =>
            Path.GetFileNameWithoutExtension(reference.Display) == "PANiXiDA.Core.Infrastructure.Persistence.Ef");
        var diagnostics = await PersistenceWorkspace.AnalyzeCompilationAsync(compilation.RemoveReferences(runtime).AddReferences(library),
            new PersistenceWorkspace.Configuration(["query"]), compile: true);

        Assert.Equal(["PEF021", "PEF022", "PEF022", "PEF022", "PEF022"], diagnostics.Select(diagnostic => diagnostic.Id));
    }

    [Fact(DisplayName = "An unrelated same-named repository helper cannot establish projection")]
    public async Task UnrelatedRepositoryHelper()
    {
        await AnalyzeAsync("""
            public HeroReadModel? Read(bool choice) => GetByIdAsync<HeroReadModel>(choice);
            private static HeroReadModel GetByIdAsync<T>(bool choice) where T : class => new();
            """, "PEF022");
    }

    [Theory(DisplayName = "Constructed source helpers retain matching mapper and sorter contracts")]
    [InlineData("Project<HeroReadModel, HeroMapper>().First()", "HeroReadModel")]
    [InlineData("Forward<HeroReadModel, HeroMapper>().First()", "HeroReadModel")]
    [InlineData("Sort<HeroReadModel, HeroSorter>(Project<HeroReadModel, HeroMapper>()).ToArray()", "HeroReadModel[]")]
    [InlineData("TypedProjection<HeroReadModel, HeroMapper>.Apply(Query).First()", "HeroReadModel")]
    public async Task ConstructedSourceHelpers(string expression, string result)
    {
        await AnalyzeAsync($$"""
            public {{result}} Read() => {{expression}};
            private IQueryable<TModel> Project<TModel, TMapper>()
                where TModel : IReadModel
                where TMapper : IReadModelMapper<int, HeroReadDbModel, TModel> => TMapper.ProjectTo(Query);
            private IQueryable<TModel> Forward<TModel, TMapper>()
                where TModel : IReadModel
                where TMapper : IReadModelMapper<int, HeroReadDbModel, TModel> => Project<TModel, TMapper>();
            private static IQueryable<TModel> Sort<TModel, TSorter>(IQueryable<TModel> source)
                where TModel : IReadModel
                where TSorter : IReadModelSorting<TModel> => TSorter.ApplySorting(source, SortingParameters.None);
            private static class TypedProjection<TModel, TMapper>
                where TModel : IReadModel
                where TMapper : IReadModelMapper<int, HeroReadDbModel, TModel>
            {
                public static IQueryable<TModel> Apply(IQueryable<HeroReadDbModel> source) => TMapper.ProjectTo(source);
            }
            """, "");
    }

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

    [Fact(DisplayName = "Apparent flow across a user-defined conversion cannot establish projection")]
    public async Task UserDefinedConversion()
    {
        await AnalyzeAsync("""
            public HeroReadModel Read(bool choice) => new Wrapper();
            """, "PEF022", """
            internal readonly record struct Wrapper
            {
                public static implicit operator HeroReadModel(Wrapper wrapper) => new();
            }
            """);
    }

    [Theory(DisplayName = "Explicit implementations and async iterator elements are verified")]
    [InlineData("await foreach (var item in " + Sorted + ".AsAsyncEnumerable()) yield return item;", "")]
    [InlineData("await foreach (var item in " + Sorted + ".AsAsyncEnumerable().WithCancellation(default).ConfigureAwait(false)) yield return item;", "")]
    [InlineData("await foreach (var item in " + Project + ".AsAsyncEnumerable().ConfigureAwait(false)) yield return item;", "PEF021")]
    [InlineData("await foreach (var item in " + Project + ".AsAsyncEnumerable()) yield return item;", "PEF021")]
    [InlineData("yield return new HeroReadModel();", "PEF021,PEF022")]
    public async Task AsyncSequence(string body, string expected)
    {
        await AnalyzeAsync($$"""
            async IAsyncEnumerable<HeroReadModel> IExample.Stream()
            {
                {{body}}
            }
            """, expected);
    }

    [Theory(DisplayName = "Cleanup propagates only the query changes it actually makes")]
    [InlineData("try { GC.KeepAlive(choice); } finally { GC.KeepAlive(choice); }", "")]
    [InlineData("using (var disposable = new System.IO.MemoryStream()) { GC.KeepAlive(choice); }", "")]
    [InlineData("try { GC.KeepAlive(choice); } finally { query = " + Project + "; }", "PEF021")]
    [InlineData("try { GC.KeepAlive(choice); } finally { if (choice) query = " + Project + "; }", "PEF021")]
    [InlineData("try { try { GC.KeepAlive(choice); } finally { query = " + Project + "; } } finally { query = " + Sorted + "; }", "")]
    public async Task Cleanup(string cleanup, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                {{cleanup}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Inserted items invalidate evidence from the original query")]
    [InlineData("return new List<HeroReadModel>(" + Sorted + ");", "")]
    [InlineData("return new List<HeroReadModel>();", "")]
    [InlineData("return new List<HeroReadModel>(4);", "")]
    [InlineData("return new List<HeroReadModel> { new HeroReadModel() };", "PEF021,PEF022")]
    [InlineData("return new List<HeroReadModel>(" + Sorted + ") { new HeroReadModel() };", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); list.Add(new HeroReadModel()); return list;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); list[0] = new HeroReadModel(); return list;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); ICollection<HeroReadModel> alias = list; alias.Add(new HeroReadModel()); return list;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); var alias = choice ? list : new List<HeroReadModel>(); alias.Add(new HeroReadModel()); return list;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Reverse(array); return array;", "PEF021")]
    [InlineData("var array = " + Sorted + ".ToArray(); Random.Shared.Shuffle(array); return array;", "PEF021")]
    [InlineData("var array = " + Sorted + ".ToArray(); var alias = array; Random.Shared.Shuffle(alias.AsSpan()); return array;", "PEF021")]
    [InlineData("var array = " + Sorted + ".ToArray(); Action<HeroReadModel[]> shuffle = Random.Shared.Shuffle; shuffle(array); return array;", "PEF021")]
    [InlineData("var array = " + Sorted + ".ToArray(); Random.Shared.Shuffle(new HeroReadModel[2]); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); Random.Shared.GetItems(new HeroReadModel[1], array.AsSpan()); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); _ = Random.Shared.GetItems(array.AsSpan(), 1); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); try { Random.Shared.GetItems(Array.Empty<HeroReadModel>(), array.AsSpan()); } catch (ArgumentException) { } return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); Random.Shared.GetItems(new HeroReadModel[1], array.AsSpan(0, 0)); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Fill(array, new HeroReadModel()); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Copy(destinationArray: array, sourceArray: new HeroReadModel[1], length: 1); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); var alias = array; Array.ConstrainedCopy(new HeroReadModel[1], 0, alias, 0, 1); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); new HeroReadModel[1].CopyTo(array, 0); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Clear(array); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Clear(array, 0, 0); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Fill(array, new HeroReadModel(), 0, 0); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Copy(new HeroReadModel[1], array, 0L); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Copy(new HeroReadModel[1], array, 1L); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.ConstrainedCopy(new HeroReadModel[1], 0, array, 0, 0); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Reverse(array, 0, 0); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Sort(array, 0, 0); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Sort(new int[array.Length], array); return array;", "PEF021")]
    [InlineData("var array = " + Sorted + ".ToArray(); new int[array.Length].AsSpan().Sort(array.AsSpan()); return array;", "PEF021")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Sort(array, items: (HeroReadModel[]?)null, Comparer<HeroReadModel>.Create((x, y) => 0)); return array;", "PEF021")]
    [InlineData("var array = " + Sorted + ".ToArray(); new List<HeroReadModel> { new() }.CopyTo(0, array, 0, 0); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Clear(array, 0, choice ? 0 : 1); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); array.SetValue(new HeroReadModel(), 0); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array alias = array; alias.SetValue(index: 0L, value: new HeroReadModel()); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); Action<object?, int> set = array.SetValue; set(new HeroReadModel(), 0); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); var other = new HeroReadModel[1]; Action<object?, int> set = other.SetValue; set(new HeroReadModel(), 0); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); new HeroReadModel[1].SetValue(new HeroReadModel(), 0); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Copy(array, new HeroReadModel[1], 1); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); var alias = array; new List<HeroReadModel> { new() }.CopyTo(array); return alias;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); ICollection<HeroReadModel> values = new List<HeroReadModel> { new() }; values.CopyTo(array, 0); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); Action<HeroReadModel[]> copy = new List<HeroReadModel> { new() }.CopyTo; copy(array); return array;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); list.CopyTo(new HeroReadModel[10]); return list.ToArray();", "")]
    [InlineData("var list = " + Sorted + ".ToList(); list.Reverse(); return list;", "PEF021")]
    [InlineData("var array = " + Sorted + ".ToArray(); array[0] = new HeroReadModel(); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); (array[0], choice) = (new HeroReadModel(), false); return array;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); (list[0], choice) = (new HeroReadModel(), false); return list;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); try { GC.KeepAlive(choice); } finally { list.Insert(0, new HeroReadModel()); } return list;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); try { return list; } finally { list.Add(new HeroReadModel()); }", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); try { return list; } finally { list = new List<HeroReadModel>(); }", "")]
    [InlineData("var list = " + Sorted + ".ToList(); var unused = new List<HeroReadModel>(); unused.Add(new HeroReadModel()); return list;", "")]
    [InlineData("var list = " + Sorted + ".ToList(); ((System.Collections.IList)list).Add(new HeroReadModel()); return list;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); System.Collections.IList view = list; view.Insert(0, new HeroReadModel()); return list;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); System.Collections.IList view = list; Func<object?, int> add = view.Add; _ = add(new HeroReadModel()); return list;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); ((System.Collections.IList)list).RemoveAt(0); return list;", "")]
    [InlineData("List<HeroReadModel> items; var alias = items = " + Sorted + ".ToList(); alias.Add(new()); return items;", "PEF021,PEF022")]
    [InlineData("List<HeroReadModel> items; var alias = items = " + Sorted + ".ToList(); items.Reverse(); return alias;", "PEF021")]
    [InlineData("List<HeroReadModel> items; var alias = items = " + Sorted + ".ToList(); alias = []; alias.Add(new()); return items;", "")]
    [InlineData("return [.." + Sorted + "];", "")]
    public async Task Mutations(string statements, string expected)
    {
        await AnalyzeAsync($"public IReadOnlyList<HeroReadModel> Read(bool choice) {{ {statements} }}", expected);
    }

    [Theory(DisplayName = "Writes through span and memory views invalidate aliases of the backing array")]
    [InlineData("items.AsSpan()[0] = new HeroReadModel();", "PEF021,PEF022")]
    [InlineData("var view = items.AsSpan().Slice(0, 1); view[0] = new HeroReadModel();", "PEF021,PEF022")]
    [InlineData("items.AsMemory().Slice(0, 1).Span[0] = new HeroReadModel();", "PEF021,PEF022")]
    [InlineData("ReadOnlyMemory<HeroReadModel> view = items; MemoryMarshal.AsMemory(view).Span[0] = new();", "PEF021,PEF022")]
    [InlineData("ReadOnlyMemory<HeroReadModel> view = items; var writable = MemoryMarshal.AsMemory(view).Slice(0, 1); writable.Span[0] = new();", "PEF021,PEF022")]
    [InlineData("ReadOnlyMemory<HeroReadModel> view = new HeroReadModel[1]; MemoryMarshal.AsMemory(view).Span[0] = new();", "")]
    [InlineData("new Span<HeroReadModel>(items)[0] = new HeroReadModel();", "PEF021,PEF022")]
    [InlineData("new Memory<HeroReadModel>(length: 1, array: items, start: 0).Span[0] = new HeroReadModel();", "PEF021,PEF022")]
    [InlineData("new Memory<HeroReadModel>(length: 1, array: new HeroReadModel[1], start: 0).Span[0] = new HeroReadModel();", "")]
    [InlineData("Span<HeroReadModel> view = items; view[0] = new HeroReadModel();", "PEF021,PEF022")]
    [InlineData("items.AsSpan().Fill(new HeroReadModel());", "PEF021,PEF022")]
    [InlineData("items.AsSpan().Replace(items[0], new HeroReadModel());", "PEF021,PEF022")]
    [InlineData("MemoryExtensions.Replace(newValue: new HeroReadModel(), oldValue: items[0], span: alias.AsSpan());", "PEF021,PEF022")]
    [InlineData("ReadOnlySpan<HeroReadModel> source = new HeroReadModel[items.Length]; source.Replace(items.AsSpan(), new(), new());", "PEF021,PEF022")]
    [InlineData("ReadOnlySpan<HeroReadModel> source = items; source.Replace(new HeroReadModel[items.Length], items[0], new());", "")]
    [InlineData("new HeroReadModel[] { new() }.AsSpan().CopyTo(items);", "PEF021,PEF022")]
    [InlineData("new HeroReadModel[] { new() }.CopyTo(items.AsSpan());", "PEF021,PEF022")]
    [InlineData("new HeroReadModel[] { new() }.CopyTo(items.AsMemory());", "PEF021,PEF022")]
    [InlineData("MemoryExtensions.CopyTo(destination: items.AsSpan(), source: new HeroReadModel[] { new() });", "PEF021,PEF022")]
    [InlineData("var source = new HeroReadModel[1]; Action<Span<HeroReadModel>> copy = source.CopyTo; copy(items.AsSpan());", "PEF021,PEF022")]
    [InlineData("items.CopyTo(new HeroReadModel[items.Length].AsSpan());", "")]
    [InlineData("items.CopyTo(new HeroReadModel[items.Length].AsMemory());", "")]
    [InlineData("Action<Span<HeroReadModel>> copy = items.CopyTo; copy(new HeroReadModel[items.Length].AsSpan());", "")]
    [InlineData("new HeroReadModel[items.Length].AsMemory().CopyTo(items.AsMemory());", "PEF021,PEF022")]
    [InlineData("ReadOnlyMemory<HeroReadModel> source = new HeroReadModel[items.Length]; _ = source.TryCopyTo(items.AsMemory());", "PEF021,PEF022")]
    [InlineData("items.AsMemory().CopyTo(new HeroReadModel[items.Length]);", "")]
    [InlineData("items.AsSpan().Reverse();", "PEF021")]
    [InlineData("new HeroReadModel[1].AsSpan()[0] = new HeroReadModel();", "")]
    [InlineData("Random.Shared.GetItems<HeroReadModel>(new HeroReadModel[] { new() }, items.AsSpan());", "PEF021,PEF022")]
    [InlineData("Random.Shared.GetItems<HeroReadModel>(destination: alias.AsSpan(), choices: new HeroReadModel[] { new() });", "PEF021,PEF022")]
    [InlineData("Random.Shared.GetItems<HeroReadModel>(items, new HeroReadModel[1].AsSpan());", "")]
    [InlineData("_ = Random.Shared.GetItems<HeroReadModel>(items, length: 1);", "")]
    [InlineData("Random.Shared.GetItems<HeroReadModel>(new HeroReadModel[] { new() }, items.AsSpan(0, 0));", "")]
    [InlineData("try { Random.Shared.GetItems<HeroReadModel>(Array.Empty<HeroReadModel>(), items.AsSpan()); } catch (ArgumentException) { }", "")]
    public async Task SpanViews(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var items = {Sorted}.ToArray(); var alias = items; {statements} return alias; }}", expected);
    }

    [Theory(DisplayName = "Writing a projected element can change the order of its collection")]
    [InlineData("items[0].SortKey = int.MaxValue;", "PEF021")]
    [InlineData("var element = items[0]; element.SortKey++;", "PEF021")]
    [InlineData("var element = items.First(); element.SortKey += 1;", "PEF021")]
    [InlineData("var element = items.AsQueryable().First(); element.SortKey += 1;", "PEF021")]
    [InlineData("var element = items.AsQueryable().SingleOrDefault(); element!.SortKey++;", "PEF021")]
    [InlineData("var query = " + Sorted + "; var element = query.First(); element.SortKey++; items = query.ToArray();", "")]
    [InlineData("var alias = items.AsSpan(); alias[0].SortKey = int.MaxValue;", "PEF021")]
    [InlineData("var list = items.ToList(); list[0].SortKey = int.MaxValue; items = list.ToArray();", "PEF021")]
    [InlineData("var list = items.ToList(); list.ForEach(item => item.SortKey = -item.SortKey); items = list.ToArray();", "PEF021")]
    [InlineData("Array.ForEach(items, item => { var alias = item; alias.SortKey++; });", "PEF021")]
    [InlineData("_ = items.Any(item => { item.SortKey++; return true; });", "PEF021")]
    [InlineData("_ = items.Aggregate((accumulator, item) => { accumulator.SortKey++; return accumulator; });", "PEF021")]
    [InlineData("_ = items.Aggregate(new HeroReadModel(), (accumulator, item) => { accumulator.SortKey++; return accumulator; });", "")]
    [InlineData("_ = items.Aggregate(seed: items[0], func: (accumulator, item) => { accumulator.SortKey++; return accumulator; });", "PEF021")]
    [InlineData("var list = items.ToList(); list.ForEach(item => { var copy = item with { SortKey = 0 }; copy.SortKey++; }); items = list.ToArray();", "")]
    [InlineData("var element = items[0] with { SortKey = 0 }; element.SortKey++;", "")]
    [InlineData("new HeroReadModel().SortKey = int.MaxValue;", "")]
    [InlineData("var sampled = new HeroReadModel[1]; Random.Shared.GetItems<HeroReadModel>(items, sampled.AsSpan()); sampled[0].SortKey++;", "PEF021")]
    [InlineData("var sampled = new HeroReadModel[1]; Random.Shared.GetItems<HeroReadModel>(new HeroReadModel[] { new() }, sampled.AsSpan()); sampled[0].SortKey++;", "")]
    [InlineData("var copy = Enumerable.Reverse(items).ToArray(); copy[0].SortKey++;", "PEF021")]
    public async Task ElementMemberWrites(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Reference aliases can change the order of their original collection")]
    [InlineData("ISortKey element = items[0]; element.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("SortableReadModel element = items[0]; element.SortKey++;", "PEF021")]
    [InlineData("((ISortKey)items.First()).SortKey++;", "PEF021")]
    [InlineData("ISortKey element = items.ToList()[0]; update(element);", "PEF021")]
    [InlineData("ISortKey element = choice ? items[0] : new HeroReadModel(); element.SortKey++;", "PEF021")]
    [InlineData("ISortKey element = new HeroReadModel(); element.SortKey++; update(element);", "")]
    [InlineData("var list = items.ToList(); list.Capacity++;", "")]
    public async Task ElementReferenceAliases(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice, Action<ISortKey> update) {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            """
            internal interface ISortKey { int SortKey { get; set; } }
            internal abstract record SortableReadModel : ISortKey { public int SortKey { get; set; } }
            internal sealed partial record HeroReadModel : SortableReadModel;
            """);
    }

    [Theory(DisplayName = "Nested reference members can change ordering through their owning elements")]
    [InlineData("var details = items[0].Details; details.SortKey++;", "PEF021")]
    [InlineData("var details = items[0].DetailField; details.SortKey++;", "PEF021")]
    [InlineData("var detail = items[0].Details.Inner; detail.SortKey++;", "PEF021")]
    [InlineData("var item = items[0]; var details = item.Details; item = new(); details.SortKey++;", "PEF021")]
    [InlineData("var details = choice ? items[0].Details : new HeroDetails(); details.SortKey++;", "PEF021")]
    [InlineData("var details = items.ToList()[0].Details; update(details);", "PEF021")]
    [InlineData("var details = new HeroReadModel().Details; details.SortKey++; update(details);", "")]
    [InlineData("var other = " + Sorted + ".ToArray(); var details = other[0].Details; details.SortKey++;", "")]
    [InlineData("var list = items.ToList(); list.Capacity++;", "")]
    public async Task NestedElementReferenceAliases(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice, Action<HeroDetails> update) {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            """
            internal sealed class HeroDetailKey { public int SortKey { get; set; } }
            internal sealed class HeroDetails
            {
                public int SortKey { get; set; }
                public HeroDetailKey Inner { get; } = new();
            }
            internal sealed partial record HeroReadModel
            {
                public HeroDetails Details { get; } = new();
                public HeroDetails DetailField = new();
            }
            """);
    }

    [Theory(DisplayName = "Unresolved callbacks can change the order of shared reference elements")]
    [InlineData("items.ForEach(update);", "PEF021")]
    [InlineData("Array.ForEach(items.ToArray(), update);", "PEF021")]
    [InlineData("_ = items.Any(match);", "PEF021")]
    [InlineData("var copy = new List<HeroReadModel>(items); copy.ForEach(update);", "PEF021")]
    [InlineData("Action<HeroReadModel> callback = choice ? update : item => { }; items.ForEach(callback);", "PEF021")]
    [InlineData("Action<HeroReadModel> callback = item => { }; callback += update; items.ForEach(callback);", "PEF021")]
    [InlineData("Action<Action<HeroReadModel>> each = items.ForEach; each(update);", "PEF021")]
    [InlineData("items.ForEach(UpdateKey);", "PEF021")]
    [InlineData("new List<HeroReadModel>().ForEach(update);", "")]
    [InlineData("var other = " + Sorted + ".ToList(); other.ForEach(update);", "")]
    [InlineData("items.ForEach(item => _ = item.SortKey);", "")]
    public async Task UnresolvedElementCallbacks(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read(bool choice, Action<HeroReadModel> update, Func<HeroReadModel, bool> match) { var items = {{Sorted}}.ToList(); {{statements}} return items; }
            private static void UpdateKey(HeroReadModel item) => item.SortKey++;
            """, expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Fact(DisplayName = "A callback taking a value model by value keeps collection ordering")]
    public async Task UnresolvedValueElementCallback()
    {
        await AnalyzeAsync($"public List<HeroReadModel> Read(Action<HeroReadModel> update) {{ var items = {Sorted}.ToList(); items.ForEach(update); return items; }}", "", modelAsStruct: true);
    }

    [Theory(DisplayName = "Shallow copies share projected elements and keep independent storage")]
    [InlineData("var copy = items.ToArray(); copy[0].SortKey = int.MaxValue;", "PEF021")]
    [InlineData("var copy = items.ToArray(); items[0].SortKey = int.MaxValue; items = copy;", "PEF021")]
    [InlineData("var copy = new List<HeroReadModel>(items); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = (HeroReadModel[])items.Clone(); var second = copy.ToList(); second[0].SortKey++;", "PEF021")]
    [InlineData("var copy = items[1..]; copy[0].SortKey++;", "PEF021")]
    [InlineData("HeroReadModel[] copy = [.. items]; copy[0].SortKey++;", "PEF021")]
    [InlineData("HeroReadModel[] copy = [items[0]]; copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { items[0] }; copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[,] { { items[0] } }; copy[0, 0].SortKey++;", "PEF021")]
    [InlineData("var model = items.First(); IReadOnlyList<HeroReadModel> copy = [model]; copy[0].SortKey++;", "PEF021")]
    [InlineData("HeroReadModel[] copy = [.. new[] { new HeroReadModel() }, items[0]]; copy[1].SortKey++;", "PEF021")]
    [InlineData("var copy = new List<HeroReadModel> { items[0] }; copy[0].SortKey++;", "PEF021")]
    [InlineData("HeroReadModel[] copy = [items[0]]; copy[0] = new();", "")]
    [InlineData("var copy = new[] { new HeroReadModel() }; copy[0].SortKey++;", "")]
    [InlineData("var other = " + Sorted + ".ToArray(); var copy = new List<HeroReadModel>(other) { items[0] }; copy[^1].SortKey++;", "PEF021")]
    [InlineData("var filtered = Array.FindAll(items, item => true); filtered[0].SortKey++;", "PEF021")]
    [InlineData("var list = items.ToList(); var filtered = list.FindAll(item => true); filtered[0].SortKey++;", "PEF021")]
    [InlineData("var filtered = Array.FindAll(items, item => true); filtered[0] = new();", "")]
    [InlineData("var copy = items.ToArray(); copy[0] = new();", "")]
    [InlineData("var copy = items.ToArray(); items[0] = new(); items = copy;", "")]
    [InlineData("var other = " + Sorted + ".ToArray(); var copy = other.ToArray(); copy[0].SortKey++;", "")]
    public async Task ShallowCollectionCopies(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Collection additions share reference elements with their source")]
    [InlineData("var copy = new List<HeroReadModel>(); copy.Add(items[0]); copy[0].SortKey++;", "PEF021")]
    [InlineData("ICollection<HeroReadModel> copy = new List<HeroReadModel>(); copy.Add(items[0]); copy.First().SortKey++;", "PEF021")]
    [InlineData("var copy = new List<HeroReadModel>(); Action<HeroReadModel> add = copy.Add; add(items[0]); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new List<HeroReadModel>(); copy.Insert(item: items[0], index: 0); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new List<HeroReadModel>(); copy.AddRange(items); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new List<HeroReadModel>(); copy.InsertRange(collection: new[] { items[0] }, index: 0); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new HashSet<HeroReadModel>(); copy.Add(items[0]); copy.First().SortKey++;", "PEF021")]
    [InlineData("var copy = new HashSet<HeroReadModel>(); copy.UnionWith(items); copy.First().SortKey++;", "PEF021")]
    [InlineData("var copy = new List<HeroReadModel>(); copy.Add(items[0]); copy[0] = new();", "")]
    [InlineData("var copy = new List<HeroReadModel>(); copy.Add(new()); copy[0].SortKey++;", "")]
    public async Task CollectionAdditionOrigins(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Assigning a reference element shares it between the original and destination storage")]
    [InlineData("var copy = new List<HeroReadModel> { new() }; copy[0] = items[0]; copy[0].SortKey++;", "PEF021")]
    [InlineData("IList<HeroReadModel> copy = new List<HeroReadModel> { new() }; copy[0] = items[0]; copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new HeroReadModel[1]; copy[0] = items[0]; copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new HeroReadModel[1]; ref var destination = ref copy[0]; destination = items[0]; copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new HeroReadModel[1]; copy.AsSpan()[0] = items[0]; copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new HeroReadModel[1]; ref var destination = ref MemoryMarshal.GetArrayDataReference(copy); destination = items[0]; copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new HeroReadModel[2]; (copy[0], copy[1]) = (items[0], items[1]); copy[1].SortKey++;", "PEF021")]
    [InlineData("var copy = new List<HeroReadModel> { new() }; copy[^1] = items[0]; copy[^1].SortKey++;", "PEF021")]
    [InlineData("var copy = new List<HeroReadModel> { new() }; copy[0] = items[0]; copy[0] = new();", "")]
    [InlineData("var copy = new HeroReadModel[1]; copy[0] = new(); copy[0].SortKey++;", "")]
    public async Task CollectionAssignmentOrigins(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Bulk writes share reference elements without sharing collection storage")]
    [InlineData("Array.Copy(items, copy, items.Length); copy[0].SortKey++;", "PEF021")]
    [InlineData("Array.ConstrainedCopy(destinationArray: copy, destinationIndex: 0, sourceArray: items, sourceIndex: 0, length: items.Length); copy[0].SortKey++;", "PEF021")]
    [InlineData("items.CopyTo(copy, 0); copy[0].SortKey++;", "PEF021")]
    [InlineData("Action<Array, int> write = items.CopyTo; write(copy, 0); copy[0].SortKey++;", "PEF021")]
    [InlineData("items.AsSpan().CopyTo(copy); copy[0].SortKey++;", "PEF021")]
    [InlineData("_ = ((ReadOnlySpan<HeroReadModel>)items).TryCopyTo(copy); copy[0].SortKey++;", "PEF021")]
    [InlineData("items.AsMemory().CopyTo(copy); copy[0].SortKey++;", "PEF021")]
    [InlineData("items.ToList().CopyTo(copy); copy[0].SortKey++;", "PEF021")]
    [InlineData("Array.Fill(copy, items[0]); copy[0].SortKey++;", "PEF021")]
    [InlineData("copy.AsSpan().Fill(items[0]); copy[0].SortKey++;", "PEF021")]
    [InlineData("copy.SetValue(items[0], 0); copy[0].SortKey++;", "PEF021")]
    [InlineData("((ReadOnlySpan<HeroReadModel>)items).Replace(copy, items[0], new()); copy[1].SortKey++;", "PEF021")]
    [InlineData("Array.Copy(items, copy, items.Length); copy[0] = new();", "")]
    [InlineData("Array.Copy(items, copy, 0); Array.Fill(copy, new HeroReadModel()); copy[0].SortKey++;", "")]
    public async Task BulkCollectionTransferOrigins(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var items = {Sorted}.ToArray(); var copy = new HeroReadModel[items.Length]; {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Queue and stack retrieval operations retain the stored reference origins")]
    [InlineData("var copy = new Queue<HeroReadModel>(items); copy.Peek().SortKey++;", "PEF021")]
    [InlineData("var copy = new Queue<HeroReadModel>(items); var item = copy.Dequeue(); item.SortKey++;", "PEF021")]
    [InlineData("var copy = new Stack<HeroReadModel>(items); copy.Peek().SortKey++;", "PEF021")]
    [InlineData("var copy = new Stack<HeroReadModel>(items); copy.Pop().SortKey++;", "PEF021")]
    [InlineData("var copy = new Queue<HeroReadModel>(items); if (copy.TryPeek(out var item)) item.SortKey++;", "PEF021")]
    [InlineData("var copy = new Queue<HeroReadModel>(items); if (copy.TryDequeue(out var item)) item.SortKey++;", "PEF021")]
    [InlineData("var copy = new Stack<HeroReadModel>(items); if (copy.TryPeek(out var item)) item.SortKey++;", "PEF021")]
    [InlineData("var copy = new Stack<HeroReadModel>(items); if (copy.TryPop(out var item)) item.SortKey++;", "PEF021")]
    [InlineData("var copy = new Queue<HeroReadModel>(); copy.Enqueue(items[0]); copy.Dequeue().SortKey++;", "PEF021")]
    [InlineData("var copy = new Stack<HeroReadModel>(); copy.Push(items[0]); copy.Peek().SortKey++;", "PEF021")]
    [InlineData("var copy = new Stack<HeroReadModel>(items); Func<HeroReadModel> pop = copy.Pop; pop().SortKey++;", "PEF021")]
    [InlineData("var copy = new Queue<HeroReadModel>(items); copy.ToArray()[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new Stack<HeroReadModel>(items); copy.Pop();", "")]
    [InlineData("var copy = new Queue<HeroReadModel>(); copy.Enqueue(new()); copy.Dequeue().SortKey++;", "")]
    public async Task QueueStackElementOrigins(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Queue and stack retrieval preserve mapping evidence from their actual contents")]
    [InlineData("return new Queue<HeroReadModel>(" + Project + ").Peek();", "")]
    [InlineData("return new Stack<HeroReadModel>(" + Project + ").Pop();", "")]
    [InlineData("var copy = new Stack<HeroReadModel>(" + Project + "); return copy.TryPop(out var value) ? value : null;", "")]
    [InlineData("var copy = new Queue<HeroReadModel>(" + Project + "); copy.Enqueue(new()); return copy.Peek();", "PEF022")]
    [InlineData("var copy = new Stack<HeroReadModel>(new[] { new HeroReadModel() }); return copy.Peek();", "PEF022")]
    public async Task QueueStackElementMapping(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel? Read() {{ {statements} }}", expected);
    }

    [Theory(DisplayName = "Dictionary values retain references returned during materialization")]
    [InlineData("var copy = items.ToDictionary(item => item.SortKey); copy[1].SortKey++;", "PEF021")]
    [InlineData("IReadOnlyDictionary<int, HeroReadModel> copy = items.ToDictionary(item => item.SortKey); copy[1].SortKey++;", "PEF021")]
    [InlineData("var copy = items.ToDictionary(item => item.SortKey); if (copy.TryGetValue(value: out var item, key: 1)) item.SortKey++;", "PEF021")]
    [InlineData("var copy = items.ToDictionary(item => item.SortKey); copy.Values.First().SortKey++;", "PEF021")]
    [InlineData("var copy = items.ToDictionary(item => item.SortKey); copy.First().Value.SortKey++;", "PEF021")]
    [InlineData("var copy = items.ToDictionary(elementSelector: item => item, keySelector: item => item.SortKey); copy[1].SortKey++;", "PEF021")]
    [InlineData("var copy = items.ToDictionary(item => item.SortKey, item => choice ? item : new HeroReadModel()); copy[1].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 1 }.ToDictionary(key => key, key => items[0]); copy[1].SortKey++;", "PEF021")]
    [InlineData("var copy = items.ToDictionary(item => item.SortKey, item => new HeroReadModel()); copy[1].SortKey++;", "")]
    [InlineData("var copy = items.ToDictionary(item => item.SortKey); copy[1] = new();", "")]
    public async Task DictionaryValueOrigins(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Fact(DisplayName = "A dictionary lookup preserves mapping evidence from the materialized values")]
    public async Task DictionaryLookupMapping()
    {
        await AnalyzeAsync($"public HeroReadModel Read() => {Project}.AsEnumerable().ToDictionary(item => item.GetHashCode())[0];", "");
    }

    [Theory(DisplayName = "Dictionary additions and copies retain the references of inserted values")]
    [InlineData("var copy = new Dictionary<int, HeroReadModel>(); copy.Add(0, items[0]); copy[0].SortKey++;", "PEF021")]
    [InlineData("IDictionary<int, HeroReadModel> copy = new Dictionary<int, HeroReadModel>(); copy.Add(value: items[0], key: 0); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new SortedDictionary<int, HeroReadModel>(); copy.Add(0, items[0]); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new Dictionary<int, HeroReadModel>(); Action<int, HeroReadModel> add = copy.Add; add(0, items[0]); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new Dictionary<int, HeroReadModel> { { 0, items[0] } }; copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new Dictionary<int, HeroReadModel>(); _ = copy.TryAdd(0, items[0]); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new Dictionary<int, HeroReadModel>(items.ToDictionary(item => item.SortKey)); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new Dictionary<int, HeroReadModel>(); copy.Add(0, items[0]); copy[0] = new();", "")]
    [InlineData("var copy = new Dictionary<int, HeroReadModel>(); copy.Add(0, new()); copy[0].SortKey++;", "")]
    public async Task DictionaryAdditionOrigins(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Fact(DisplayName = "A dictionary copy retains mapping evidence for its values")]
    public async Task DictionaryCopyMapping()
    {
        await AnalyzeAsync($"public HeroReadModel Read() => new Dictionary<int, HeroReadModel>({Project}.AsEnumerable().ToDictionary(item => item.GetHashCode()))[0];", "");
    }

    [Theory(DisplayName = "Asynchronous dictionary lookups keep the value selector's mapping evidence")]
    [InlineData("var values = await " + Project + ".AsAsyncEnumerable().ToDictionaryAsync(item => item.GetHashCode()); return values[0];", "")]
    [InlineData("var values = await " + Project + ".ToDictionaryAsync(item => item.GetHashCode()); return values[0];", "")]
    [InlineData("var values = await " + Project + ".AsAsyncEnumerable().ToDictionaryAsync(item => item.GetHashCode(), item => item).ConfigureAwait(false); return values[0];", "")]
    [InlineData("var values = await " + Project + ".ToDictionaryAsync(item => item.GetHashCode(), item => item); return values[0];", "")]
    [InlineData("var values = await " + Project + ".AsAsyncEnumerable().ToDictionaryAsync((item, token) => ValueTask.FromResult(0), (item, token) => ValueTask.FromResult(item)); return values[0];", "")]
    [InlineData("var pending = " + Project + ".AsAsyncEnumerable().ToDictionaryAsync(item => item.GetHashCode()); var values = await pending; return values[0];", "")]
    [InlineData("var values = await " + Project + ".AsAsyncEnumerable().ToDictionaryAsync(item => item.GetHashCode(), item => new HeroReadModel()); return values[0];", "PEF022")]
    [InlineData("var values = await new[] { new HeroReadModel() }.ToAsyncEnumerable().ToDictionaryAsync(item => item.GetHashCode()); return values[0];", "PEF022")]
    public async Task AsyncDictionaryLookupMapping(string statements, string expected)
    {
        await AnalyzeAsync($"public async Task<HeroReadModel> Read() {{ {statements} }}", expected);
    }

    [Theory(DisplayName = "Completed dictionary materialization can share the source collection's reference values")]
    [InlineData("var copy = await items.ToAsyncEnumerable().ToDictionaryAsync(item => item.SortKey); copy[1].SortKey++;", "PEF021")]
    [InlineData("var copy = await items.ToAsyncEnumerable().ToDictionaryAsync(item => item.SortKey, item => item); copy[1].SortKey++;", "PEF021")]
    [InlineData("var copy = await items.ToAsyncEnumerable().ToDictionaryAsync(item => item.SortKey, item => new HeroReadModel()); copy[1].SortKey++;", "")]
    public async Task AsyncDictionaryValueOrigins(string statements, string expected)
    {
        await AnalyzeAsync($"public async Task<HeroReadModel[]> Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Retrieving and removing dictionary values preserve the origins of shared references")]
    [InlineData("var values = items.ToDictionary(item => item.SortKey); if (values.Remove(1, out var removed)) removed.SortKey++;", "PEF021")]
    [InlineData("var values = items.ToDictionary(item => item.SortKey); if (values.Remove(value: out var removed, key: 1)) removed.SortKey++;", "PEF021")]
    [InlineData("IDictionary<int, HeroReadModel> values = items.ToDictionary(item => item.SortKey); if (values.Remove(1, out var removed)) removed.SortKey++;", "PEF021")]
    [InlineData("IReadOnlyDictionary<int, HeroReadModel> values = items.ToDictionary(item => item.SortKey); if (values.GetValueOrDefault(1) is { } value) value.SortKey++;", "PEF021")]
    [InlineData("var values = items.ToDictionary(item => item.SortKey); var value = values.GetValueOrDefault(1); if (value is not null) value.SortKey++;", "PEF021")]
    [InlineData("var values = new Dictionary<int, HeroReadModel>(); values.GetValueOrDefault(1, items[0]).SortKey++;", "PEF021")]
    [InlineData("var values = items.ToDictionary(item => item.SortKey); values.Remove(1, out _);", "")]
    [InlineData("var values = items.ToDictionary(item => item.SortKey, item => new HeroReadModel()); if (values.Remove(1, out var removed)) removed.SortKey++;", "")]
    public async Task DictionaryReturnedValuesOrigins(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Dictionary removal and default-value lookups preserve the correct projection evidence")]
    [InlineData("if (values.Remove(0, out var removed)) return removed; return null;", "")]
    [InlineData("IDictionary<int, HeroReadModel> collection = values; return collection.Remove(0, out var removed) ? removed : null;", "")]
    [InlineData("return values.GetValueOrDefault(0);", "")]
    [InlineData("return values.GetValueOrDefault(0, " + Project + ".First());", "")]
    [InlineData("return values.GetValueOrDefault(0) switch { HeroReadModel matched => matched, _ => null };", "")]
    [InlineData("if (values.GetValueOrDefault(0) is HeroReadModel matched) return matched; return null;", "")]
    [InlineData("return values.GetValueOrDefault(0, new HeroReadModel());", "PEF022")]
    [InlineData("values[0] = new HeroReadModel(); return values.Remove(0, out var removed) ? removed : null;", "PEF022")]
    [InlineData("return values.GetValueOrDefault(0);", "PEF022", true)]
    [InlineData("return values.GetValueOrDefault(0, " + Project + ".First());", "", true)]
    public async Task DictionaryReturnedValuesMapping(string statements, string expected, bool valueModel = false)
    {
        await AnalyzeAsync($"public HeroReadModel? Read() {{ var values = {Project}.ToDictionary(item => 0); {statements} }}", expected,
            modelAsStruct: valueModel);
    }

    [Theory(DisplayName = "Keyed collections keep references to keys separate from their values")]
    [InlineData("var map = items.ToDictionary(item => item, _ => 0); map.Keys.First().SortKey++;", "PEF021")]
    [InlineData("var map = items.ToDictionary(item => item, _ => 0); map.First().Key.SortKey++;", "PEF021")]
    [InlineData("var map = items.ToDictionary(item => item, _ => 0); foreach (var pair in map) pair.Key.SortKey++;", "PEF021")]
    [InlineData("var map = items.ToDictionary(item => item, _ => 0); var keys = map.Keys.ToArray(); keys[0].SortKey++;", "PEF021")]
    [InlineData("var map = new Dictionary<HeroReadModel, int>(items.ToDictionary(item => item, _ => 0)); map.Keys.First().SortKey++;", "PEF021")]
    [InlineData("var map = new Dictionary<HeroReadModel, int>(); var keys = map.Keys; map.Add(items[0], 0); keys.First().SortKey++;", "PEF021")]
    [InlineData("var map = new Dictionary<HeroReadModel, int>(); map[items[0]] = 0; map.Keys.First().SortKey++;", "PEF021")]
    [InlineData("var map = items.ToDictionary(item => item, _ => new HeroReadModel()); map.Values.First().SortKey++;", "")]
    [InlineData("var map = items.ToDictionary(item => new HeroReadModel(), item => item); map.Keys.First().SortKey++;", "")]
    [InlineData("var map = items.ToDictionary(item => item, _ => 0); var keys = map.Keys; map = new(); keys.First().SortKey++;", "PEF021")]
    [InlineData("var lookup = items.ToLookup(item => item, _ => 0); lookup.First().Key.SortKey++;", "PEF021")]
    [InlineData("var map = await items.ToAsyncEnumerable().ToDictionaryAsync(item => item, _ => 0); map.Keys.First().SortKey++;", "PEF021")]
    public async Task KeyedCollectionKeysOrigins(string statements, string expected)
    {
        var signature = statements.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        await AnalyzeAsync($"public {signature} Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Dictionary and lookup key retrieval use the key selector's mapping evidence")]
    [InlineData(Project + ".ToDictionary(item => item, _ => 0).Keys.First()", "")]
    [InlineData(Project + ".ToDictionary(item => item, _ => 0).First().Key", "")]
    [InlineData(Project + ".ToLookup(item => item, _ => 0).First().Key", "")]
    [InlineData("(choice ? " + Project + ".ToDictionary(item => item, _ => 0) : " + Project + ".ToDictionary(item => item, _ => 1)).Keys.First()", "")]
    [InlineData(Project + ".ToDictionary(item => new HeroReadModel(), item => item).Keys.First()", "PEF022")]
    public async Task KeyedCollectionKeysMapping(string expression, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel Read(bool choice) => {expression};", expected);
    }

    [Theory(DisplayName = "Repeat retains the reference origins of the repeated element")]
    [InlineData("var copy = Enumerable.Repeat(items[0], 1).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("Enumerable.Repeat(count: 2, element: items[0]).First().SortKey++;", "PEF021")]
    [InlineData("var copy = await AsyncEnumerable.Repeat(items[0], 1).ToArrayAsync(); copy[0].SortKey++;", "PEF021")]
    [InlineData("_ = Enumerable.Repeat(items[0], 1).AsQueryable().Where(item => Change(item)).ToArray();", "PEF021")]
    [InlineData("Enumerable.Repeat(new HeroReadModel(), 1).First().SortKey++;", "")]
    [InlineData("Enumerable.Repeat(items[0], 0).Concat(new[] { new HeroReadModel() }).First().SortKey++;", "")]
    [InlineData("Enumerable.Repeat(new HeroReadModel(), 1).DefaultIfEmpty(items[0]).First().SortKey++;", "")]
    public async Task RepeatedElementOrigins(string statements, string expected)
    {
        var signature = statements.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        const string helper = "private static bool Change(HeroReadModel item) { item.SortKey = -item.SortKey; return true; }";
        await AnalyzeAsync($"public {signature} Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }} {helper}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Repeat preserves mapping of the repeated values and accepts an empty result")]
    [InlineData("HeroReadModel", "Enumerable.Repeat(" + Project + ".First(), 1).First()", "")]
    [InlineData("HeroReadModel", "Enumerable.Repeat(new HeroReadModel(), 1).First()", "PEF022")]
    [InlineData("HeroReadModel[]", "Enumerable.Repeat(new HeroReadModel(), 0).ToArray()", "")]
    [InlineData("HeroReadModel[]", "Enumerable.Repeat(" + Project + ".First(), 1).ToArray()", "PEF021")]
    public async Task RepeatedElementMapping(string type, string expression, string expected)
    {
        await AnalyzeAsync($"public {type} Read() => {expression};", expected);
    }

    [Theory(DisplayName = "Append and Prepend preserve the owner of an added reference element")]
    [InlineData("var copy = Array.Empty<HeroReadModel>().Append(items[0]).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = Array.Empty<HeroReadModel>().Prepend(element: items[0]).ToList(); copy[0].SortKey++;", "PEF021")]
    [InlineData("Array.Empty<HeroReadModel>().Append(items[0]).First().SortKey++;", "PEF021")]
    [InlineData("var copy = Array.Empty<HeroReadModel>().AsQueryable().Append(items[0]).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = await Array.Empty<HeroReadModel>().ToAsyncEnumerable().Prepend(items[0]).ToArrayAsync(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = Array.Empty<HeroReadModel>().Append(new HeroReadModel()).ToArray(); copy[0].SortKey++;", "")]
    public async Task AppendedElementOrigins(string statements, string expected)
    {
        var signature = statements.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        await AnalyzeAsync($"public {signature} Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "GroupBy output selectors obtain reference origins from group keys and elements")]
    [InlineData("var copy = items.GroupBy(item => 0, (key, group) => group.First()).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = items.GroupBy(item => item, _ => 0, (key, group) => key).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 0 }.GroupBy(item => item, (key, group) => items[0]).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = items.GroupBy(item => item, (key, group) => new HeroReadModel()).ToArray(); copy[0].SortKey++;", "")]
    [InlineData("var copy = items.GroupBy(item => item, _ => new HeroReadModel(), (key, group) => group.First()).ToArray(); copy[0].SortKey++;", "")]
    [InlineData("var copy = await items.ToAsyncEnumerable().GroupBy(item => 0, (key, group) => group.First()).ToArrayAsync(); copy[0].SortKey++;", "PEF021")]
    public async Task GroupResultOrigins(string statements, string expected)
    {
        var signature = statements.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        await AnalyzeAsync($"public {signature} Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "GroupBy output selectors determine the mapping evidence of the returned value")]
    [InlineData("new[] { 0 }.GroupBy(item => item, (key, group) => " + Project + ".First()).First()", "")]
    [InlineData("items.GroupBy(item => 0, (key, group) => group.First()).First()", "")]
    [InlineData("items.GroupBy(item => item, _ => 0, (key, group) => key).First()", "")]
    [InlineData("items.GroupBy(item => 0, _ => new HeroReadModel(), (key, group) => group.First()).First()", "PEF022")]
    public async Task GroupResultMapping(string expression, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel Read() {{ var items = {Project}.ToArray(); return {expression}; }}", expected);
    }

    [Theory(DisplayName = "Chunks preserve the evidence for their original elements")]
    [InlineData("HeroReadModel", Project + ".AsEnumerable().Chunk(2).First()[0]", "")]
    [InlineData("HeroReadModel[]", Sorted + ".AsEnumerable().Chunk(2).First()", "")]
    [InlineData("HeroReadModel[]", Project + ".AsEnumerable().Chunk(2).First()", "PEF021")]
    [InlineData("HeroReadModel", "new[] { new HeroReadModel() }.Chunk(2).First()[0]", "PEF022")]
    [InlineData("async Task<HeroReadModel>", "(await " + Project + ".AsAsyncEnumerable().Chunk(2).FirstAsync())[0]", "")]
    public async Task ChunkElementMapping(string type, string expression, string expected)
    {
        await AnalyzeAsync($"public {type} Read() => {expression};", expected);
    }

    [Theory(DisplayName = "Chunks share element references and keep their array slots independent")]
    [InlineData("items.Chunk(2).First()[0].SortKey++;", "PEF021")]
    [InlineData("var chunk = items.Chunk(2).First(); chunk[0].SortKey++;", "PEF021")]
    [InlineData("var chunk = items.Chunk(2).First(); chunk[0] = new();", "")]
    [InlineData("foreach (var chunk in items.Chunk(2)) chunk[0].SortKey++;", "PEF021")]
    [InlineData("(await items.ToAsyncEnumerable().Chunk(2).FirstAsync())[0].SortKey++;", "PEF021")]
    [InlineData("_ = items.Chunk(2).Select(chunk => ++chunk[0].SortKey).ToArray();", "PEF021")]
    [InlineData("_ = items.Chunk(2).Select(chunk => chunk[0]).ToArray();", "")]
    [InlineData("_ = items.Chunk(2).Select(chunk => { chunk[0] = new(); return chunk; }).ToArray();", "")]
    [InlineData("_ = items.Chunk(2).AsQueryable().Select(chunk => chunk[0].Change()).ToArray();", "PEF021")]
    public async Task ChunkElementOrigins(string statements, string expected)
    {
        var signature = statements.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        await AnalyzeAsync($"public {signature} Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } public int Change() => ++SortKey; }");
    }

    [Theory(DisplayName = "Tuple literals retain the references of their individual components")]
    [InlineData("var pair = (Model: items[0], Other: 0); pair.Model.SortKey++;", "PEF021")]
    [InlineData("var pair = (0, items[0]); pair.Item2.SortKey++;", "PEF021")]
    [InlineData("var pair = ((Model: items[0], Other: 0), 1); pair.Item1.Model.SortKey++;", "PEF021")]
    [InlineData("var pair = (Model: items[0], Other: 0); var (model, _) = pair; model.SortKey++;", "PEF021")]
    [InlineData("var pair = choice ? (Model: items[0], Other: 0) : (Model: new HeroReadModel(), Other: 1); pair.Model.SortKey++;", "PEF021")]
    [InlineData("var pair = (Model: items[0], Other: new HeroReadModel()); pair.Other.SortKey++;", "")]
    [InlineData("var pair = (Model: items[0], Other: 0); pair.Model = new(); pair.Model.SortKey++;", "")]
    [InlineData("var pair = (Model: items[0], Other: 0); var copy = pair; copy.Model = new(); pair.Model.SortKey++;", "PEF021")]
    [InlineData("var tuple = (0, 1, 2, 3, 4, 5, 6, items[0]); tuple.Rest.Item1.SortKey++;", "PEF021")]
    [InlineData("var tuple = (0, 1, 2, 3, 4, 5, 6, new HeroReadModel()); tuple.Rest.Item1.SortKey++;", "")]
    [InlineData("var tuple = (0, 1, 2, 3, 4, 5, 6, items[0]); var tail = tuple.Rest; tail.Item1.SortKey++;", "PEF021")]
    [InlineData("var tuple = (0, 1, 2, 3, 4, 5, 6, items[0]); tuple.Rest.Item1 = new(); tuple.Item8.SortKey++;", "")]
    [InlineData("var tuple = (0, 1, 2, 3, 4, 5, 6, items[0]); var tail = tuple.Rest; tail.Item1 = new(); tuple.Item8.SortKey++;", "PEF021")]
    public async Task LiteralTupleOrigins(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Tuple literal reads and writes keep their own projection evidence")]
    [InlineData("var pair = (Model: " + Project + ".First(), Other: 0); return pair.Model;", "")]
    [InlineData("var pair = (Model: " + Project + ".First(), Other: 0); pair.Model = new(); return pair.Model;", "PEF022")]
    [InlineData("var pair = (Model: " + Project + ".First(), Other: new HeroReadModel()); return pair.Other;", "PEF022")]
    [InlineData("var tuple = (0, 1, 2, 3, 4, 5, 6, Model: " + Project + ".First()); return tuple.Item8;", "")]
    [InlineData("var tuple = (0, 1, 2, 3, 4, 5, 6, Model: " + Project + ".First()); return tuple.Rest.Item1;", "")]
    [InlineData("var tuple = (0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, " + Project + ".First()); return tuple.Rest.Rest.Item1;", "")]
    [InlineData("var tuple = (0, 1, 2, 3, 4, 5, 6, new HeroReadModel(), " + Project + ".First()); return tuple.Rest.Item1;", "PEF022")]
    [InlineData("var tuple = (0, 1, 2, 3, 4, 5, 6, " + Project + ".First()); var tail = tuple.Rest; return tail.Item1;", "")]
    [InlineData("var tuple = (0, 1, 2, 3, 4, 5, 6, " + Project + ".First()); tuple.Rest.Item1 = new(); return tuple.Item8;", "PEF022")]
    [InlineData("var tuple = (0, 1, 2, 3, 4, 5, 6, " + Project + ".First()); var other = (0, 1, 2, 3, 4, 5, 6, new HeroReadModel()); tuple.Rest = other.Rest; return tuple.Item8;", "PEF022")]
    public async Task LiteralTupleMapping(string body, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel Read() {{ {body} }}", expected);
    }

    [Fact(DisplayName = "An opaque replacement of the tuple tail drops its previous projection evidence")]
    public async Task OpaqueTupleTailReplacement()
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            namespace Sample.External;
            public static class Values
            {
                public static T Choose<T>(T current, T replacement) => System.Environment.TickCount > 0 ? current : replacement;
            }
            """);
        await AnalyzeAsync($$"""
            public HeroReadModel Read()
            {
                var tuple = (0, 1, 2, 3, 4, 5, 6, {{Project}}.First());
                tuple.Rest = Sample.External.Values.Choose(tuple.Rest, new ValueTuple<HeroReadModel>(new()));
                return tuple.Item8;
            }
            """, "PEF022", references: reference);
    }

    [Theory(DisplayName = "Replacing the tail of an aliased tuple joins the evidence of each possible owner")]
    [InlineData("new HeroReadModel()", "PEF022")]
    [InlineData(Project + ".First()", "")]
    public async Task AliasedTupleTailReplacement(string replacement, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel Read(bool choice)
            {
                var tuple = (0, 1, 2, 3, 4, 5, 6, {{Project}}.First());
                var left = new Holder { Data = tuple };
                var right = new Holder { Data = tuple };
                var other = (0, 1, 2, 3, 4, 5, 6, {{replacement}});
                var selected = choice ? left : right;
                selected.Data.Rest = other.Rest;
                return left.Data.Item8;
            }
            """, expected, """
            internal sealed class Holder
            {
                internal (int First, int Second, int Third, int Fourth, int Fifth, int Sixth, int Seventh, HeroReadModel Model) Data;
            }
            """);
    }

    [Theory(DisplayName = "Tuple Zip keeps the references of its individual inputs separate")]
    [InlineData("new[] { 0 }.Zip(items).First().Second.SortKey++;", "PEF021")]
    [InlineData("var pair = new[] { 0 }.Zip(items).First(); pair.Item2.SortKey++;", "PEF021")]
    [InlineData("Enumerable.Zip(third: items, second: new[] { 0 }, first: new[] { 0 }).First().Third.SortKey++;", "PEF021")]
    [InlineData("new[] { new HeroReadModel() }.Zip(items).First().First.SortKey++;", "")]
    [InlineData("var pairs = new[] { 0 }.Zip(items).ToArray(); pairs[0].Second.SortKey++;", "PEF021")]
    [InlineData("var pairs = new[] { 0 }.Zip(items).ToList(); pairs[0].Second.SortKey++;", "PEF021")]
    [InlineData("new[] { 0 }.Zip(items).OrderBy(pair => pair.First).First().Second.SortKey++;", "PEF021")]
    [InlineData("new[] { 0 }.Zip(items).Where(pair => pair.First == 0).First().Second.SortKey++;", "PEF021")]
    [InlineData("var (_, item) = new[] { 0 }.Zip(items).First(); item.SortKey++;", "PEF021")]
    [InlineData("new[] { 0 }.Zip(items).Select(pair => pair.Second).First().SortKey++;", "PEF021")]
    [InlineData("_ = new[] { 0 }.AsQueryable().Zip(items).Where(pair => Change(pair.Second)).ToArray();", "PEF021")]
    [InlineData("(await new[] { 0 }.ToAsyncEnumerable().Zip(items.ToAsyncEnumerable()).FirstAsync()).Second.SortKey++;", "PEF021")]
    public async Task TupleZipOrigins(string statements, string expected)
    {
        var signature = statements.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        const string helper = "private static bool Change(HeroReadModel item) { item.SortKey = -item.SortKey; return true; }";
        await AnalyzeAsync($"public {signature} Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }} {helper}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Tuple Zip reads the mapping evidence of the selected input")]
    [InlineData("return new[] { 0 }.Zip(items).First().Second;", "")]
    [InlineData("return items.Zip(new[] { new HeroReadModel() }).First().Second;", "PEF022")]
    [InlineData("var (_, item) = new[] { 0 }.Zip(items).First(); return item;", "")]
    [InlineData("return new[] { 0 }.Zip(items).ToArray()[0].Second;", "")]
    public async Task TupleZipMapping(string body, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel Read() {{ var items = {Project}.ToArray(); {body} }}", expected);
    }

    [Theory(DisplayName = "Zip and join result selectors determine the exposed references")]
    [InlineData("var copy = new[] { 0 }.Zip(new[] { 0 }, (left, right) => items[0]).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 0 }.Zip(items, (left, right) => right).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 0 }.Zip(new[] { 0 }.Select(_ => items[0]), (left, right) => right).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = items.Zip(new[] { 0 }, (left, right) => new HeroReadModel()).ToArray(); copy[0].SortKey++;", "")]
    [InlineData("var copy = items.Join(new[] { 0 }, left => 0, right => 0, (left, right) => left).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 0 }.GroupJoin(items, left => 0, right => 0, (left, right) => right.First()).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = items.Join(new[] { 0 }, left => left, right => new HeroReadModel(), (left, right) => new HeroReadModel()).ToArray(); copy[0].SortKey++;", "")]
    [InlineData("var copy = await new[] { 0 }.ToAsyncEnumerable().Zip(items.ToAsyncEnumerable(), (left, right) => right).ToArrayAsync(); copy[0].SortKey++;", "PEF021")]
    [InlineData("_ = new[] { 0 }.Zip(new[] { 0 }, (left, right) => items[0]);", "")]
    public async Task ZippedReturnedElementOrigins(string statements, string expected)
    {
        var signature = statements.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        await AnalyzeAsync($"public {signature} Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Zip and join results use the result selector's projection evidence")]
    [InlineData("new[] { 0 }.Zip(items, (left, right) => right).First()", "")]
    [InlineData("items.Zip(new[] { 0 }, (left, right) => new HeroReadModel()).First()", "PEF022")]
    [InlineData("items.Join(new[] { 0 }, left => 0, right => 0, (left, right) => left).First()", "")]
    [InlineData("new[] { 0 }.GroupJoin(items, left => 0, right => 0, (left, right) => right.First()).First()", "")]
    public async Task ZippedReturnedElementMapping(string expression, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel Read() {{ var items = {Project}.ToArray(); return {expression}; }}", expected);
    }

    [Theory(DisplayName = "SelectMany retains the actual references returned by its collection and result selectors")]
    [InlineData("var copy = new[] { 0 }.SelectMany(_ => items).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 0 }.SelectMany(_ => new[] { items[0] }).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 0 }.SelectMany(_ => items, (_, item) => item).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = items.SelectMany(_ => new[] { 0 }, (item, _) => item).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 0 }.SelectMany(_ => items, (_, _) => new HeroReadModel()).ToArray(); copy[0].SortKey++;", "")]
    [InlineData("var copy = items.SelectMany(_ => new[] { new HeroReadModel() }).ToArray(); copy[0].SortKey++;", "")]
    [InlineData("var copy = new[] { 0 }.AsQueryable().SelectMany(_ => items).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = await new[] { 0 }.ToAsyncEnumerable().SelectMany(_ => items.ToAsyncEnumerable()).ToArrayAsync(); copy[0].SortKey++;", "PEF021")]
    [InlineData("_ = new[] { 0 }.SelectMany(_ => items);", "")]
    public async Task FlattenedReturnedElementOrigins(string statements, string expected)
    {
        var signature = statements.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        await AnalyzeAsync($"public {signature} Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Flattening uses the mapping evidence of the actual elements")]
    [InlineData("HeroReadModel", "return new[] { 0 }.SelectMany(_ => items).First();", "")]
    [InlineData("HeroReadModel", "return new[] { 0 }.SelectMany(_ => items, (_, item) => item).First();", "")]
    [InlineData("HeroReadModel", "return new[] { 0 }.SelectMany(_ => items, (_, _) => new HeroReadModel()).First();", "PEF022")]
    [InlineData("IEnumerable<HeroReadModel>", "return new[] { 0 }.SelectMany(_ => items);", "PEF021")]
    [InlineData("IAsyncEnumerable<HeroReadModel>", "return new[] { 0 }.ToAsyncEnumerable().SelectMany(_ => items.ToAsyncEnumerable());", "PEF021")]
    public async Task FlattenedReturnedElementMapping(string type, string statements, string expected)
    {
        await AnalyzeAsync($"public {type} Read() {{ var items = {Project}.ToArray(); {statements} }}", expected);
    }

    [Theory(DisplayName = "Materialized Select results retain the reference origins returned by their selectors")]
    [InlineData("var copy = new[] { 0 }.Select(_ => items[0]).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 0 }.Select((_, index) => items[index]).ToList(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = items.Select(item => choice ? item : new HeroReadModel()).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = items.Select(item => new HeroReadModel()).ToArray(); copy[0].SortKey++;", "")]
    [InlineData("var select = new[] { 0 }.Select(_ => items[0]); select.First().SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 0 }.AsQueryable().Select(_ => items[0]).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 0 }.Order().AsQueryable().Select(_ => items[0]).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new[] { 0 }.Order().AsQueryable().Select(_ => new HeroReadModel()).ToArray(); copy[0].SortKey++;", "")]
    [InlineData("var query = items.AsQueryable().Select(item => item).Where(item => Change(item)); _ = query.ToArray();", "PEF021")]
    [InlineData("var copy = await new[] { 0 }.ToAsyncEnumerable().Select(_ => items[0]).ToArrayAsync(); copy[0].SortKey++;", "PEF021")]
    [InlineData("_ = new[] { 0 }.Select(_ => items[0]);", "")]
    public async Task SelectReturnedElementOrigins(string statements, string expected)
    {
        var signature = statements.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        const string helper = "private static bool Change(HeroReadModel item) { item.SortKey = -item.SortKey; return true; }";
        await AnalyzeAsync($"public {signature} Read(bool choice) {{ var items = {Sorted}.ToArray(); {statements} return items; }} {helper}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Actual selected values establish mapping independently of identity ordering")]
    [InlineData("HeroReadModel", "var items = " + Project + ".ToArray(); return new[] { 0 }.Select(_ => items[0]).First();", "")]
    [InlineData("HeroReadModel[]", "return " + Sorted + ".AsEnumerable().Select(item => item).ToArray();", "")]
    [InlineData("HeroReadModel[]", "var items = " + Project + ".ToArray(); return new[] { 0 }.Select(_ => items[0]).ToArray();", "PEF021")]
    [InlineData("IEnumerable<HeroReadModel>", "var items = " + Project + ".ToArray(); return new[] { 0 }.Select(_ => items[0]);", "PEF021")]
    [InlineData("IAsyncEnumerable<HeroReadModel>", "var items = " + Project + ".ToArray(); return new[] { 0 }.ToAsyncEnumerable().Select(_ => items[0]);", "PEF021")]
    [InlineData("HeroReadModel", "var items = " + Project + ".ToArray(); return new[] { 0 }.Select(_ => choice ? items[0] : new HeroReadModel()).First();", "PEF022")]
    public async Task SelectReturnedElementMapping(string type, string statements, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) {{ {statements} }}", expected);
    }

    [Theory(DisplayName = "Explicit fallback values keep their reference origins when read from a sequence")]
    [InlineData("Array.Empty<HeroReadModel>().DefaultIfEmpty(items[0]).First()", "PEF021")]
    [InlineData("Array.Empty<HeroReadModel>().AsQueryable().DefaultIfEmpty(defaultValue: items[0]).First()", "PEF021")]
    [InlineData("Array.Empty<HeroReadModel>().FirstOrDefault(defaultValue: items[0])", "PEF021")]
    [InlineData("Array.Empty<HeroReadModel>().LastOrDefault(items[0])", "PEF021")]
    [InlineData("Array.Empty<HeroReadModel>().SingleOrDefault(items[0])", "PEF021")]
    [InlineData("Array.Empty<HeroReadModel>().DefaultIfEmpty(items[0]).ToArray()[0]", "PEF021")]
    [InlineData("new[] { new HeroReadModel() }.FirstOrDefault(item => false, defaultValue: items[0])", "PEF021")]
    [InlineData("Array.Empty<HeroReadModel>().DefaultIfEmpty(new HeroReadModel()).First()", "")]
    [InlineData("new[] { new HeroReadModel() }.DefaultIfEmpty(items[0]).First()", "")]
    public async Task ExplicitFallbackOrigins(string expression, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var items = {Sorted}.ToArray(); var item = {expression}; item.SortKey++; return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "In-memory queryable callbacks affect shared elements when the query is executed")]
    [InlineData("_ = items.AsQueryable().Where(item => Change(item)).ToArray();", "PEF021")]
    [InlineData("var query = items.AsQueryable().Where(item => Change(item)); _ = query.Any();", "PEF021")]
    [InlineData("var source = items.AsQueryable(); var query = choice ? source.Select(item => item) : source.Select(item => item); _ = query.Where(item => Change(item)).ToArray();", "PEF021")]
    [InlineData("var source = items.AsQueryable(); var query = choice ? source.Select(item => item) : source.Select(item => item); _ = query.Where(item => item.SortKey > 0).Any();", "")]
    [InlineData("_ = items.AsQueryable().Any(item => Change(item));", "PEF021")]
    [InlineData("_ = Queryable.Where(items.AsQueryable(), item => Change(item)).ToArray();", "PEF021")]
    [InlineData("var query = items.AsQueryable().Where(item => true).Where(item => Change(item)); _ = query.First();", "PEF021")]
    [InlineData("var query = items.AsQueryable(); _ = query.OrderBy(item => Change(item)).ToArray();", "PEF021")]
    [InlineData("_ = items.AsQueryable().Where(item => Change(item));", "")]
    [InlineData("_ = items.AsQueryable().Where(item => item.SortKey > 0).ToArray();", "")]
    [InlineData("var first = items[0]; _ = Query.AsQueryable().Where(item => Change(first)).ToArray();", "")]
    [InlineData("var first = items[0]; _ = " + Project + ".Where(item => Change(first)).ToArray();", "")]
    [InlineData("_ = items.Chunk(2).AsQueryable().Select(chunk => Change(chunk[0])).ToArray();", "PEF021")]
    [InlineData("_ = items.AsQueryable().Select(item => item).Where(item => Change(item)).Where(item => true).ToArray();", "PEF021")]
    [InlineData("var q = items.AsQueryable(); _ = q.Concat(q).Where(item => Change(item)).ToArray();", "PEF021")]
    public async Task InMemoryQueryableCallbacks(string statements, string expected)
    {
        const string helper = "private static bool Change(HeroReadModel item) { item.SortKey = -item.SortKey; return true; }";
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var items = {Sorted}.ToArray(); {statements} return items; }} {helper}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Deferred grouping keeps shared keys and selected elements distinct")]
    [InlineData("var groups = items.GroupBy(_ => 0); groups.First().First().SortKey++;", "PEF021")]
    [InlineData("var groups = items.GroupBy(item => 0, item => item); groups.First().First().SortKey++;", "PEF021")]
    [InlineData("var groups = items.GroupBy(keySelector: item => 0, elementSelector: item => choice ? item : new HeroReadModel()); groups.First().First().SortKey++;", "PEF021")]
    [InlineData("var groups = new[] { 0 }.GroupBy(_ => 0, _ => items[0]); groups.First().First().SortKey++;", "PEF021")]
    [InlineData("var groups = items.GroupBy(item => item, _ => 0); groups.First().Key.SortKey++;", "PEF021")]
    [InlineData("var groups = items.GroupBy(item => 0, item => new HeroReadModel()); groups.First().First().SortKey++;", "")]
    [InlineData("var groups = items.GroupBy(item => item, _ => new HeroReadModel()); groups.First().First().SortKey++;", "")]
    [InlineData("var groups = items.GroupBy(item => new HeroReadModel(), item => item); groups.First().Key.SortKey++;", "")]
    [InlineData("var groups = items.GroupBy(item => item, item => item); groups.First();", "")]
    [InlineData("_ = items.GroupBy(item => { item.SortKey++; return 0; });", "")]
    [InlineData("var groups = items.GroupBy(item => { item.SortKey++; return 0; }); _ = groups.ToArray();", "PEF021")]
    [InlineData("var groups = items.ToAsyncEnumerable().GroupBy(item => 0, item => item); (await groups.FirstAsync()).First().SortKey++;", "PEF021")]
    [InlineData("var groups = items.ToAsyncEnumerable().GroupBy(item => item, item => 0); (await groups.FirstAsync()).Key.SortKey++;", "PEF021")]
    [InlineData("var groups = items.ToAsyncEnumerable().GroupBy(item => 0, item => new HeroReadModel()); (await groups.FirstAsync()).First().SortKey++;", "")]
    public async Task GroupByElementOrigins(string statements, string expected)
    {
        var signature = statements.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        await AnalyzeAsync($"public {signature} Read(bool choice) {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Retrieving grouped elements and keys preserves their separate mapping evidence")]
    [InlineData(Project + ".AsEnumerable().GroupBy(item => 0).First().First()", "")]
    [InlineData(Project + ".AsEnumerable().GroupBy(item => 0, item => item).First().First()", "")]
    [InlineData(Project + ".AsEnumerable().GroupBy(item => item, _ => 0).First().Key", "")]
    [InlineData(Project + ".AsEnumerable().GroupBy(item => 0, _ => new HeroReadModel()).First().First()", "PEF022")]
    public async Task GroupByElementMapping(string expression, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel Read() => {expression};", expected);
    }

    [Theory(DisplayName = "Lookup groups preserve the materialized references of their elements")]
    [InlineData("var lookup = items.ToLookup(item => 0); lookup[0].First().SortKey++;", "PEF021")]
    [InlineData("var lookup = items.ToLookup(item => 0); lookup.First().First().SortKey++;", "PEF021")]
    [InlineData("var lookup = items.ToLookup(keySelector: item => 0, elementSelector: item => item); lookup[0].First().SortKey++;", "PEF021")]
    [InlineData("var lookup = items.ToLookup(item => 0, item => choice ? item : new HeroReadModel()); lookup[0].First().SortKey++;", "PEF021")]
    [InlineData("var lookup = items.ToLookup(item => 0, item => new HeroReadModel()); lookup[0].First().SortKey++;", "")]
    [InlineData("var lookup = await items.ToAsyncEnumerable().ToLookupAsync(item => 0); lookup[0].First().SortKey++;", "PEF021")]
    [InlineData("var lookup = await items.ToAsyncEnumerable().ToLookupAsync(item => 0, item => item); lookup[0].First().SortKey++;", "PEF021")]
    public async Task LookupElementOrigins(string statements, string expected)
    {
        var signature = statements.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        await AnalyzeAsync($"public {signature} Read(bool choice) {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Retrieving a lookup element preserves its mapping evidence")]
    [InlineData(Project + ".ToLookup(item => 0)[0].First()")]
    [InlineData(Project + ".ToLookup(item => 0).First().First()")]
    [InlineData("(await " + Project + ".AsAsyncEnumerable().ToLookupAsync(item => 0))[0].First()")]
    public async Task LookupElementMapping(string expression)
    {
        var signature = expression.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel>" : "HeroReadModel";
        await AnalyzeAsync($"public {signature} Read() => {expression};", "");
    }

    [Theory(DisplayName = "Converters share returned references and keep collection storage independent")]
    [InlineData("var copy = items.ConvertAll(item => item); copy[0].SortKey++; return items;", "PEF021")]
    [InlineData("var copy = items.ConvertAll(item => item); items[0].SortKey++; return copy;", "PEF021")]
    [InlineData("var copy = items.ConvertAll(item => item); copy[0] = new(); return items;", "")]
    [InlineData("var copy = items.ConvertAll(item => item); items[0] = new(); return copy;", "")]
    [InlineData("var copy = items.ConvertAll(item => item with { SortKey = 0 }); copy[0].SortKey++; return items;", "")]
    [InlineData("var copy = Array.ConvertAll(items.ToArray(), item => item); copy[0].SortKey++; return items;", "PEF021")]
    [InlineData("return Array.ConvertAll(items.ToArray(), item => item);", "")]
    [InlineData("HeroReadModel Identity(HeroReadModel item) => item; return items.ConvertAll(Identity);", "")]
    [InlineData("Func<Converter<HeroReadModel, HeroReadModel>, List<HeroReadModel>> convert = items.ConvertAll; var copy = convert(item => item); copy[0].SortKey++; return items;", "PEF021")]
    [InlineData("Converter<HeroReadModel, HeroReadModel> converter = choice ? item => item : item => new(); var copy = items.ConvertAll(converter); copy[0].SortKey++; return items;", "PEF021")]
    [InlineData("var copy = items.ConvertAll(item => choice ? item : new HeroReadModel()); copy[0].SortKey++; return items;", "PEF021")]
    [InlineData("var copy = Array.ConvertAll(items.ToArray(), item => choice ? new HeroReadModel() : item); copy[0].SortKey++; return items;", "PEF021")]
    [InlineData("HeroReadModel Select(HeroReadModel item) => choice ? item : new HeroReadModel(); var copy = items.ConvertAll(Select); copy[0].SortKey++; return items;", "PEF021")]
    [InlineData("var other = new List<HeroReadModel> { new() }; var copy = other.ConvertAll(item => items[0]); copy[0].SortKey++; return items;", "PEF021")]
    [InlineData("var copy = items.ConvertAll(item => choice ? item : new HeroReadModel()); copy[0] = new(); return items;", "")]
    [InlineData("var copy = items.ConvertAll(item => choice ? new HeroReadModel() : item with { }); copy[0].SortKey++; return items;", "")]
    [InlineData("return items.ConvertAll(item => choice ? item : " + Project + ".First());", "PEF021")]
    [InlineData("return new List<HeroReadModel>().ConvertAll(item => new HeroReadModel());", "")]
    [InlineData("return items.ConvertAll(item => new HeroReadModel());", "PEF021,PEF022")]
    public async Task CollectionConversionAliases(string statements, string expected)
    {
        await AnalyzeAsync($"public IReadOnlyList<HeroReadModel> Read(bool choice) {{ var items = {Sorted}.ToList(); {statements} }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Fact(DisplayName = "Replacing an array element preserves mapping of a previously read reference")]
    public async Task CapturedElementMapping()
    {
        await AnalyzeAsync($"public HeroReadModel Read(bool choice) {{ var items = {Sorted}.ToArray(); var element = items[0]; items[0] = new(); return element; }}", "");
    }

    [Theory(DisplayName = "Set lookups return the stored projection")]
    [InlineData("var set = " + Project + ".ToHashSet(); return set.TryGetValue(candidate, out var found) ? found : null;", "")]
    [InlineData("var set = new SortedSet<HeroReadModel>(" + Project + "); return set.TryGetValue(actualValue: out var found, equalValue: candidate) ? found : null;", "")]
    [InlineData("var set = " + Project + ".ToHashSet(); set.Add(new()); return set.TryGetValue(candidate, out var found) ? found : null;", "PEF022")]
    [InlineData("var set = " + Project + ".ToHashSet(); return set.TryGetValue(candidate, out _) ? candidate : null;", "PEF022")]
    public async Task SetLookupElements(string body, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel? Read(HeroReadModel candidate) {{ {body} }}", expected);
    }

    [Theory(DisplayName = "Set lookup writes projection evidence to a field or a reference property")]
    [InlineData(Project, "_matched", "")]
    [InlineData(Project, "Matched", "")]
    [InlineData("new[] { candidate }.AsQueryable()", "_matched", "PEF022")]
    [InlineData("new[] { candidate }.AsQueryable()", "Matched", "PEF022")]
    public async Task SetLookupMemberOutput(string source, string output, string expected)
    {
        await AnalyzeAsync($$"""
            private HeroReadModel _matched = null!;
            private ref HeroReadModel Matched => ref _matched;

            public HeroReadModel? Read(HeroReadModel candidate)
            {
                var set = {{source}}.ToHashSet();
                return set.TryGetValue(candidate, out {{output}}) ? _matched : null;
            }
            """, expected);
    }

    [Theory(DisplayName = "A bound set lookup invoked through a delegate preserves its projected output")]
    [InlineData(Project, "")]
    [InlineData("new[] { candidate }.AsQueryable()", "PEF022")]
    public async Task SetLookupThroughDelegate(string source, string expected)
    {
        await AnalyzeAsync($$"""
            private delegate bool Lookup(HeroReadModel equalValue, out HeroReadModel match);

            public HeroReadModel? Read(HeroReadModel candidate)
            {
                var set = {{source}}.ToHashSet();
                Lookup find = set.TryGetValue;
                return find(candidate, out var matched) ? matched : null;
            }
            """, expected);
    }

    [Theory(DisplayName = "Collection expressions apply the available partial Add implementation")]
    [InlineData("", "")]
    [InlineData("partial void Add(HeroReadModel model) => model.SortKey++;", "PEF021")]
    public async Task CollectionExpressionPartialAdd(string implementation, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                Inbox.Store(items[0]);
                return items;
            }
            """, expected, $$"""
            internal sealed partial class Inbox : IEnumerable<HeroReadModel>
            {
                internal static void Store(HeroReadModel model) { Inbox inbox = [model]; }
                partial void Add(HeroReadModel model);
                {{implementation}}
                public IEnumerator<HeroReadModel> GetEnumerator() => Enumerable.Empty<HeroReadModel>().GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "A collection expression targeting a set retains mapping without inheriting ordering")]
    [InlineData("SortedSet", Sorted, "PEF021")]
    [InlineData("HashSet", Sorted, "PEF021")]
    [InlineData("SortedSet", "new[] { new HeroReadModel() }", "PEF021,PEF022")]
    [InlineData("List", Sorted, "")]
    public async Task CollectionExpressionTargetOrdering(string type, string source, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ {type}<HeroReadModel> items = [.. {source}]; return items.ToArray(); }}", expected);
    }

    [Theory(DisplayName = "Collection expressions apply default comparer effects when inserting elements")]
    [InlineData("HashSet<HeroReadModel> set = [items[0]];", "SortKey = int.MaxValue;", "", "", "PEF021")]
    [InlineData("HashSet<HeroReadModel> set = [.. items];", "SortKey++;", "", "", "PEF021")]
    [InlineData("HashSet<HeroReadModel> set = [.. new[] { items[0] }];", "SortKey++;", "", "", "PEF021")]
    [InlineData("HashSet<HeroReadModel> set = [];", "SortKey++;", "", "", "")]
    [InlineData("HashSet<HeroReadModel> set = [.. Array.Empty<HeroReadModel>()];", "SortKey++;", "", "", "")]
    [InlineData("HashSet<HeroReadModel> set = [new HeroReadModel()];", "SortKey++;", "", "", "")]
    [InlineData("List<HeroReadModel> list = [items[0]];", "SortKey++;", "", "", "")]
    [InlineData("HashSet<HeroReadModel> set = [items[0]];", "", "SortKey++;", "", "")]
    [InlineData("HashSet<HeroReadModel> set = [items[0], new HeroReadModel()];", "", "SortKey++;", "", "PEF021")]
    [InlineData("SortedSet<HeroReadModel> set = [items[0]];", "", "", "SortKey++;", "")]
    [InlineData("SortedSet<HeroReadModel> set = [items[0], new HeroReadModel()];", "", "", "SortKey++;", "")]
    [InlineData("SortedSet<HeroReadModel> set = [new HeroReadModel(), items[0]];", "", "", "SortKey++;", "PEF021")]
    [InlineData("SortedSet<HeroReadModel> set = [items[0], new HeroReadModel()];", "", "", "other!.SortKey++;", "PEF021")]
    [InlineData("SortedSet<HeroReadModel> set = [.. new[] { items[0] }];", "", "", "SortKey++;", "")]
    [InlineData("SortedSet<HeroReadModel> set = [.. items];", "", "", "SortKey++;", "PEF021")]
    [InlineData("HashSet<HeroReadModel> set = []; set.Add(items[0]);", "SortKey++;", "", "", "PEF021")]
    [InlineData("HashSet<HeroReadModel> set = [items[0]]; _ = Enumerable.Contains(set, new HeroReadModel());", "", "SortKey++;", "", "PEF021")]
    [InlineData("try { HashSet<HeroReadModel> set = [items[0]]; } catch (InvalidOperationException) { }",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "", "", "PEF021")]
    public async Task CollectionExpressionComparerEffects(string operation, string hash, string equals, string compare, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : IComparable<HeroReadModel>
            {
                public int SortKey { get; set; }
                public override int GetHashCode() { {{hash}} return 0; }
                public bool Equals(HeroReadModel? other) { {{equals}} return ReferenceEquals(this, other); }
                int IComparable<HeroReadModel>.CompareTo(HeroReadModel? other) { {{compare}} return 0; }
            }
            """);
    }

    [Theory(DisplayName = "Collection expressions analyze a bound source collection builder")]
    [InlineData("TouchSequence value = [1];", "Holder.Model.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("TouchSequence value = [];", "Holder.Model.SortKey++;", "PEF021")]
    [InlineData("TouchSequence value = [.. new[] { 1 }];", "Holder.Model.SortKey++;", "PEF021")]
    [InlineData("TouchSequence value = [1];", "_ = Holder.Model.SortKey;", "")]
    [InlineData("Holder.Model = new HeroReadModel(); TouchSequence value = [1];", "Holder.Model.SortKey++;", "")]
    [InlineData("try { TouchSequence value = [1]; } catch (InvalidOperationException) { }",
        "if (Holder.Model.SortKey >= 0) { Holder.Model.SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    [InlineData("TouchSequence value = [1];", "", "PEF021", "static TouchBuilder() { Holder.Model.SortKey++; }")]
    public async Task CollectionBuilderEffects(string statement, string effect, string expected, string initializer = "")
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                Holder.Model = items[0];
                {{statement}}
                return items;
            }
            """, expected, $$"""
            [System.Runtime.CompilerServices.CollectionBuilder(typeof(TouchBuilder), nameof(TouchBuilder.Create))]
            internal sealed class TouchSequence : IEnumerable<int>
            {
                public IEnumerator<int> GetEnumerator() => Enumerable.Empty<int>().GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal static class TouchBuilder
            {
                {{initializer}}
                public static TouchSequence Create(ReadOnlySpan<int> items) { {{effect}} return new TouchSequence(); }
            }
            internal static class Holder { internal static HeroReadModel Model = null!; }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Source collection builders receive the captured element origins")]
    [InlineData("items[0]", "PEF021")]
    [InlineData(".. items", "PEF021")]
    [InlineData("new HeroReadModel()", "")]
    public async Task CollectionBuilderElementEffects(string elements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                TouchSequence value = [{{elements}}];
                return items;
            }
            """, expected, """
            [System.Runtime.CompilerServices.CollectionBuilder(typeof(TouchBuilder), nameof(TouchBuilder.Create))]
            internal sealed class TouchSequence : IEnumerable<HeroReadModel>
            {
                public IEnumerator<HeroReadModel> GetEnumerator() => Enumerable.Empty<HeroReadModel>().GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal static class TouchBuilder
            {
                public static TouchSequence Create(ReadOnlySpan<HeroReadModel> items)
                {
                    items[0].SortKey++;
                    return new TouchSequence();
                }
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Collection expressions execute source constructors before evaluating elements")]
    [InlineData("TouchCollection values = [1];", "public TouchCollection() { Holder.Model.SortKey++; }", "", "PEF021")]
    [InlineData("TouchCollection values = [];", "public TouchCollection() { Holder.Model.SortKey++; }", "", "PEF021")]
    [InlineData("TouchCollection values = [.. new[] { 1 }];", "", "private readonly int _state = Holder.Mutate();", "PEF021")]
    [InlineData("TouchCollection values = [Switch()];", "public TouchCollection() { Holder.Model.SortKey++; }", "", "PEF021")]
    [InlineData("Holder.Model = new HeroReadModel(); TouchCollection values = [1];", "public TouchCollection() { Holder.Model.SortKey++; }", "", "")]
    [InlineData("try { TouchCollection values = [1]; } catch (InvalidOperationException) { }",
        "public TouchCollection() { if (Holder.Model.SortKey >= 0) { Holder.Model.SortKey++; throw new InvalidOperationException(); } }", "", "PEF021")]
    public async Task CollectionExpressionSourceConstructorEffects(string operation, string constructor, string initializer, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                Holder.Model = items[0];
                int Switch() { Holder.Model = new HeroReadModel(); return 1; }
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed class TouchCollection : IEnumerable<int>
            {
                {{constructor}}
                {{initializer}}
                public void Add(int value) { }
                public IEnumerator<int> GetEnumerator() => Enumerable.Empty<int>().GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal static class Holder
            {
                internal static HeroReadModel Model = null!;
                internal static int Mutate() => ++Model.SortKey;
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Collection expression insertions follow the bound Add overload")]
    [InlineData("TouchCollection values = [1];", "Holder.Model.SortKey = int.MaxValue;", "", "PEF021")]
    [InlineData("TouchCollection values = [.. new[] { 1 }];", "Holder.Model.SortKey++;", "", "PEF021")]
    [InlineData("TouchCollection values = [];", "Holder.Model.SortKey++;", "", "")]
    [InlineData("TouchCollection values = [.. Array.Empty<int>()];", "Holder.Model.SortKey++;", "", "")]
    [InlineData("TouchCollection values = [1.0];", "Holder.Model.SortKey++;", "", "", "double")]
    [InlineData("TouchCollection values = [1.0];", "", "Holder.Model.SortKey++;", "PEF021", "double")]
    [InlineData("TouchCollection values = [1];", "Holder.Model.SortKey++;", "", "PEF021", "double")]
    [InlineData("TouchCollection values = [.. new[] { 1.0 }];", "", "Holder.Model.SortKey++;", "PEF021", "double")]
    [InlineData("InheritedCollection values = [1];", "Holder.Model.SortKey++;", "", "")]
    [InlineData("InheritedCollection values = [.. items.Select(item => { item.SortKey++; return 1; })];", "", "", "PEF021")]
    [InlineData("TouchCollection values = [1, Switch()];", "Holder.Model.SortKey++;", "", "PEF021")]
    [InlineData("Holder.Model = new HeroReadModel(); TouchCollection values = [1];", "Holder.Model.SortKey++;", "", "")]
    [InlineData("try { TouchCollection values = [1]; } catch (InvalidOperationException) { }", "if (Holder.Model.SortKey >= 0) { Holder.Model.SortKey++; throw new InvalidOperationException(); }", "", "PEF021")]
    public async Task CollectionExpressionInsertionEffects(string operation, string integral, string real, string expected, string element = "int")
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                Holder.Model = items[0];
                int Switch() { Holder.Model = new HeroReadModel(); return 1; }
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed class TouchCollection : IEnumerable<{{element}}>
            {
                public void Add(int value) { {{integral}} }
                public void Add(double value) { {{real}} }
                public IEnumerator<{{element}}> GetEnumerator() => Enumerable.Empty<{{element}}>().GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal sealed class InheritedCollection : List<int>;
            internal static class Holder { internal static HeroReadModel Model = null!; }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Collection expression insertions bind generic extension Add arguments")]
    [InlineData("T", "T", "items[0]", "PEF021")]
    [InlineData("T, TValue", "TValue", "items[0]", "PEF021")]
    [InlineData("T, TValue", "TValue", ".. items", "PEF021")]
    [InlineData("T, TValue", "TValue", "new HeroReadModel()", "")]
    public async Task CollectionExpressionExtensionInsertion(string parameters, string valueType, string elements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                TouchCollection<HeroReadModel> values = [{{elements}}];
                return items;
            }
            """, expected, $$"""
            internal sealed class TouchCollection<T> : IEnumerable<T>
            {
                public IEnumerator<T> GetEnumerator() => Enumerable.Empty<T>().GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal static class InsertionExtensions
            {
                public static void Add<{{parameters}}>(this TouchCollection<T> collection, {{valueType}} value)
                {
                    if (value is HeroReadModel model) model.SortKey++;
                }
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Collection insertion binds null elements to the applicable overload")]
    [InlineData("null", "PEF021")]
    [InlineData("(string?)null", "PEF021")]
    [InlineData("(object?)null", "")]
    [InlineData(".. new string?[] { null }", "PEF021")]
    public async Task CollectionExpressionNullInsertion(string elements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                TouchCollection.Model = items[0];
                TouchCollection values = [{{elements}}];
                return items;
            }
            """, expected, """
            internal sealed class TouchCollection : IEnumerable<object?>
            {
                internal static HeroReadModel Model = null!;
                public void Add(string? value) => Model.SortKey++;
                public void Add(object? value) { }
                public IEnumerator<object?> GetEnumerator() => Enumerable.Empty<object?>().GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Dictionary value searches use the stored values and the searched value")]
    [InlineData("var map = new Dictionary<int, HeroReadModel> { [0] = items[0] }; _ = map.ContainsValue(items[1]);", "SortKey = int.MaxValue;", "PEF021")]
    [InlineData("var map = new SortedDictionary<int, HeroReadModel> { [0] = items[0] }; _ = map.ContainsValue(new HeroReadModel());", "SortKey++;", "PEF021")]
    [InlineData("var map = new Dictionary<int, HeroReadModel> { { 0, items[0] } }; var alias = map; _ = alias.ContainsValue(new());", "SortKey++;", "PEF021")]
    [InlineData("var map = new Dictionary<int, HeroReadModel>(); map.TryAdd(0, items[0]); _ = map.ContainsValue(new());", "SortKey++;", "PEF021")]
    [InlineData("var map = new Dictionary<int, HeroReadModel> { [0] = new() }; _ = map.ContainsValue(items[0]);", "other!.SortKey++;", "PEF021")]
    [InlineData("var map = new Dictionary<int, HeroReadModel> { [0] = new() }; _ = map.ContainsValue(items[0]);", "SortKey++;", "")]
    [InlineData("var map = new Dictionary<int, HeroReadModel>(); _ = map.ContainsValue(items[0]);", "other!.SortKey++;", "")]
    [InlineData("var map = new Dictionary<int, HeroReadModel?> { [0] = items[0] }; _ = map.ContainsValue(null);", "SortKey++;", "")]
    [InlineData("var map = new Dictionary<int, HeroReadModel> { [0] = items[0] }; map.Clear(); map.Add(1, new()); _ = map.ContainsValue(new());", "SortKey++;", "")]
    [InlineData("var map = new Dictionary<int, HeroReadModel> { [0] = items[0] }; _ = map.ContainsKey(0);", "SortKey++;", "")]
    [InlineData("var map = new Dictionary<int, HeroReadModel> { [0] = items[0] }; var copy = new Dictionary<int, HeroReadModel>(map); _ = copy.ContainsValue(new());", "SortKey++;", "PEF021")]
    [InlineData("var map = new Dictionary<int, HeroReadModel> { [0] = items[0] }; try { _ = map.ContainsValue(new()); } catch (InvalidOperationException) { }",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    public async Task DictionaryValueComparerEffects(string operation, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public bool Equals(HeroReadModel? other) { {{effect}} return ReferenceEquals(this, other); }
                public override int GetHashCode() => 0;
            }
            """);
    }

    [Theory(DisplayName = "Queue, stack and linked-list searches apply equality to the stored and searched elements")]
    [InlineData("var collection = new Queue<HeroReadModel>(); collection.Enqueue(items[0]); _ = collection.Contains(items[1]);", "SortKey++;", "PEF021")]
    [InlineData("var collection = new Stack<HeroReadModel>(); collection.Push(items[0]); _ = collection.Contains(items[1]);", "SortKey++;", "PEF021")]
    [InlineData("var collection = new Queue<HeroReadModel>(items); _ = collection.Contains(new HeroReadModel());", "SortKey++;", "PEF021")]
    [InlineData("var collection = new Stack<HeroReadModel>(); collection.Push(new()); _ = collection.Contains(item: items[0]);", "other!.SortKey++;", "PEF021")]
    [InlineData("var collection = new Queue<HeroReadModel>(); collection.Enqueue(new()); _ = collection.Contains(items[0]);", "SortKey++;", "")]
    [InlineData("var collection = new Queue<HeroReadModel>(); _ = collection.Contains(items[0]);", "other!.SortKey++;", "")]
    [InlineData("var collection = new Stack<HeroReadModel>(); collection.Push(items[0]); collection.Clear(); collection.Push(new()); _ = collection.Contains(items[1]);", "SortKey++;", "")]
    [InlineData("var collection = new Queue<HeroReadModel?>(); collection.Enqueue(items[0]); _ = collection.Contains(null);", "SortKey++;", "")]
    [InlineData("var collection = new LinkedList<HeroReadModel>(items); _ = collection.Contains(new HeroReadModel());", "SortKey++;", "PEF021")]
    [InlineData("var collection = new LinkedList<HeroReadModel>(); collection.AddLast(new HeroReadModel()); _ = collection.FindLast(items[0]);", "other!.SortKey++;", "PEF021")]
    [InlineData("var collection = new LinkedList<HeroReadModel>(); _ = collection.Find(items[0]);", "other!.SortKey++;", "")]
    [InlineData("var collection = new LinkedList<HeroReadModel>(new[] { items[0] }); _ = collection.Remove(items[1]);", "SortKey++;", "PEF021")]
    [InlineData("var collection = new LinkedList<HeroReadModel>(new[] { new HeroReadModel() }); _ = collection.Remove(value: items[0]);", "other!.SortKey++;", "PEF021")]
    [InlineData("var collection = new LinkedList<HeroReadModel>(items); collection.Remove(collection.First!);", "SortKey++;", "")]
    [InlineData("var collection = new LinkedList<HeroReadModel>(); _ = collection.Remove(items[0]);", "other!.SortKey++;", "")]
    [InlineData("var collection = new LinkedList<HeroReadModel?>(items); _ = collection.Remove(value: null);", "SortKey++;", "")]
    [InlineData("var collection = new LinkedList<HeroReadModel>(items); try { _ = collection.Remove(new HeroReadModel()); } catch (InvalidOperationException) { }",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    [InlineData("var collection = new Stack<HeroReadModel>(); collection.Push(items[0]); try { _ = collection.Contains(new()); } catch (InvalidOperationException) { }",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    public async Task QueueStackComparerEffects(string operation, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public bool Equals(HeroReadModel? other) { {{effect}} return ReferenceEquals(this, other); }
                public override int GetHashCode() => 0;
            }
            """);
    }

    [Theory(DisplayName = "MemoryMarshal.TryGetArray preserves the origins of its output segment")]
    [InlineData("if (MemoryMarshal.TryGetArray<HeroReadModel>(items.AsMemory(), out var segment)) segment.Array![0] = new(); return items;", "PEF021,PEF022")]
    [InlineData("ReadOnlyMemory<HeroReadModel> view = items.AsMemory(0, 1); if (MemoryMarshal.TryGetArray(segment: out var segment, memory: view)) segment[0] = new(); return items;", "PEF021,PEF022")]
    [InlineData("GetArray get = MemoryMarshal.TryGetArray; if (get(items, out var segment)) segment[0] = new(); return items;", "PEF021,PEF022")]
    [InlineData("ReadOnlyMemory<HeroReadModel> view = new HeroReadModel[1]; if (MemoryMarshal.TryGetArray(view, out var segment)) segment[0] = new(); return items;", "")]
    [InlineData("ReadOnlyMemory<HeroReadModel> view = items; return MemoryMarshal.TryGetArray(view, out var segment) ? segment.ToArray() : [];", "")]
    public async Task RecoveredArraySegments(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var items = {Sorted}.ToArray(); {statements} }}", expected, """
            internal delegate bool GetArray(ReadOnlyMemory<HeroReadModel> memory, out ArraySegment<HeroReadModel> segment);
            """);
    }

    [Theory(DisplayName = "An array recovered into an instance field still has its original aliases")]
    [InlineData("items", "_segment", "PEF021,PEF022")]
    [InlineData("new HeroReadModel[1]", "_segment", "")]
    [InlineData("items", "holder.Segment", "PEF021,PEF022")]
    [InlineData("new HeroReadModel[1]", "holder.Segment", "")]
    public async Task RecoveredArraySegmentField(string backing, string storage, string expected)
    {
        await AnalyzeAsync($$"""
            private ArraySegment<HeroReadModel> _segment;

            public HeroReadModel[] Read(Holder holder)
            {
                var items = {{Sorted}}.ToArray();
                if (MemoryMarshal.TryGetArray<HeroReadModel>({{backing}}, out {{storage}}))
                {
                    {{storage}}.Array![0] = new();
                }

                return items;
            }
            """, expected, """
            internal sealed class Holder
            {
                internal ArraySegment<HeroReadModel> Segment;
            }
            """);
    }

    [Theory(DisplayName = "Reinterpreted spans retain the identity of their backing array")]
    [InlineData("MemoryMarshal.AsBytes(items.AsSpan())[0] = 42; return items;", "PEF021,PEF022")]
    [InlineData("MemoryMarshal.Cast<HeroReadModel, byte>(items.AsSpan())[0] = 42; return items;", "PEF021,PEF022")]
    [InlineData("var value = new HeroReadModel(); MemoryMarshal.Write(MemoryMarshal.AsBytes(items.AsSpan()), in value); return items;", "PEF021,PEF022")]
    [InlineData("var value = new HeroReadModel(); _ = MemoryMarshal.TryWrite(MemoryMarshal.AsBytes(items.AsSpan()), in value); return items;", "PEF021,PEF022")]
    [InlineData("var value = new HeroReadModel(); MemoryMarshal.Write(MemoryMarshal.AsBytes(new HeroReadModel[1].AsSpan()), in value); return items;", "")]
    [InlineData("MemoryMarshal.AsBytes(items.AsSpan()).ReplaceAny(System.Buffers.SearchValues.Create(new byte[] { 0 }), (byte)42); return items;", "PEF021,PEF022")]
    [InlineData("MemoryMarshal.AsBytes(items.AsSpan()).ReplaceAnyExcept(System.Buffers.SearchValues.Create(new byte[] { 0 }), (byte)42); return items;", "PEF021,PEF022")]
    [InlineData("MemoryExtensions.ReplaceAny((ReadOnlySpan<byte>)new byte[] { 0 }, MemoryMarshal.AsBytes(items.AsSpan()), System.Buffers.SearchValues.Create(new byte[] { 0 }), (byte)42); return items;", "PEF021,PEF022")]
    [InlineData("ReadOnlySpan<byte> source = MemoryMarshal.AsBytes(items.AsSpan()); source.ReplaceAnyExcept(new byte[source.Length], System.Buffers.SearchValues.Create(new byte[] { 0 }), (byte)42); return items;", "")]
    [InlineData("return MemoryMarshal.Cast<HeroReadModel, HeroReadModel>(items.AsSpan()).ToArray();", "")]
    public async Task ReinterpretedSpans(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var items = {Sorted}.ToArray(); {statements} }}", expected, modelAsStruct: true);
    }

    [Theory(DisplayName = "Array segments share the backing array and preserve evidence when copied")]
    [InlineData("var segment = new ArraySegment<HeroReadModel>(items); segment[0] = new(); return items;", "PEF021,PEF022")]
    [InlineData("var segment = new ArraySegment<HeroReadModel>(items, 0, 1).Slice(0, 1); segment[0] = new(); return items;", "PEF021,PEF022")]
    [InlineData("ArraySegment<HeroReadModel> segment = items; segment.Array![0] = new(); return items;", "PEF021,PEF022")]
    [InlineData("var segment = new ArraySegment<HeroReadModel>(items); new ArraySegment<HeroReadModel>(new HeroReadModel[1]).CopyTo(segment); return items;", "PEF021,PEF022")]
    [InlineData("var segment = new ArraySegment<HeroReadModel>(items); items[0] = new(); return segment.ToArray();", "PEF021,PEF022")]
    [InlineData("var segment = new ArraySegment<HeroReadModel>(items).Slice(0, 1); return segment.ToArray();", "")]
    [InlineData("var segment = new ArraySegment<HeroReadModel>(items); var copy = segment.ToArray(); segment[0] = new(); return copy;", "")]
    [InlineData("var segment = new ArraySegment<HeroReadModel>(new HeroReadModel[1]); segment[0] = new(); return items;", "")]
    public async Task ArraySegmentViews(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var items = {Sorted}.ToArray(); {statements} }}", expected);
    }

    [Theory(DisplayName = "CollectionsMarshal span writes invalidate the backing list")]
    [InlineData("System.Runtime.InteropServices.CollectionsMarshal.AsSpan(items)[0] = new HeroReadModel();", "PEF021,PEF022")]
    [InlineData("var view = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(items).Slice(0, 1); view[0] = new HeroReadModel();", "PEF021,PEF022")]
    [InlineData("System.Runtime.InteropServices.CollectionsMarshal.AsSpan(new List<HeroReadModel> { new() })[0] = new HeroReadModel();", "")]
    public async Task ListSpanViews(string statements, string expected)
    {
        await AnalyzeAsync($"public List<HeroReadModel> Read(bool choice) {{ var items = {Sorted}.ToList(); var alias = items; {statements} return alias; }}", expected);
    }

    [Theory(DisplayName = "CollectionsMarshal dictionary references distinguish the slot and its stored value")]
    [InlineData("CollectionsMarshal.GetValueRefOrNullRef(map, 0).SortKey++;", "PEF021")]
    [InlineData("ref var value = ref CollectionsMarshal.GetValueRefOrNullRef(key: 0, dictionary: map); value.SortKey++;", "PEF021")]
    [InlineData("ref var value = ref CollectionsMarshal.GetValueRefOrAddDefault(map, 0, out var exists); if (exists) value!.SortKey++;", "PEF021")]
    [InlineData("ref var value = ref CollectionsMarshal.GetValueRefOrNullRef(map, 0); value = new(); value.SortKey++;", "")]
    [InlineData("ref var value = ref CollectionsMarshal.GetValueRefOrNullRef(map, 0); value = items[1]; value.SortKey++;", "PEF021")]
    [InlineData("var other = new Dictionary<int, HeroReadModel> { [0] = new() }; CollectionsMarshal.GetValueRefOrNullRef(other, 0).SortKey++;", "")]
    [InlineData("static void Touch(ref HeroReadModel value) => value.SortKey++; Touch(ref CollectionsMarshal.GetValueRefOrNullRef(map, 0));", "PEF021")]
    [InlineData("ref var value = ref CollectionsMarshal.GetValueRefOrAddDefault(map, 1, out _); value = new();", "")]
    [InlineData("var comparer = new MutatingDictionaryComparer(); var compared = new Dictionary<int, HeroReadModel>(comparer) { [0] = new() }; comparer.Model = items[0]; _ = CollectionsMarshal.GetValueRefOrNullRef(compared, 0);", "PEF021")]
    public async Task DictionaryMarshalReferences(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var map = new Dictionary<int, HeroReadModel> { [0] = items[0] };
                {{statements}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed class MutatingDictionaryComparer : IEqualityComparer<int>
            {
                public HeroReadModel? Model;
                public bool Equals(int left, int right) => left == right;
                public int GetHashCode(int key)
                {
                    if (Model is { } model) model.SortKey++;
                    return key;
                }
            }
            """);
    }

    [Theory(DisplayName = "Dictionary marshal projection distinguishes mapped stored values and synthesized value defaults")]
    [InlineData("GetValueRefOrNullRef(map, 0)", false, "")]
    [InlineData("GetValueRefOrNullRef(map, 0)", true, "")]
    [InlineData("GetValueRefOrAddDefault(map, 1, out _)", false, "")]
    [InlineData("GetValueRefOrAddDefault(map, 1, out _)", true, "PEF022")]
    public async Task DictionaryMarshalProjection(string lookup, bool valueModel, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel Read()
            {
                var map = new Dictionary<int, HeroReadModel> { [0] = {{Project}}.First() };
                return CollectionsMarshal.{{lookup}};
            }
            """, expected, modelAsStruct: valueModel);
    }

    [Theory(DisplayName = "CollectionsMarshal.SetCount invalidates the list when its length can grow")]
    [InlineData("CollectionsMarshal.SetCount(items, items.Count + 1);", "PEF021,PEF022")]
    [InlineData("CollectionsMarshal.SetCount(count: items.Count + 1, list: alias);", "PEF021,PEF022")]
    [InlineData("Action<List<HeroReadModel>, int> resize = CollectionsMarshal.SetCount; resize(alias, items.Count + 1);", "PEF021,PEF022")]
    [InlineData("var prior = items.Count; items.RemoveAt(0); CollectionsMarshal.SetCount(items, prior);", "PEF021,PEF022")]
    [InlineData("CollectionsMarshal.SetCount(items, items.Count - 1);", "")]
    [InlineData("CollectionsMarshal.SetCount(items, items.Count + -1);", "")]
    [InlineData("CollectionsMarshal.SetCount(items, items.Count - -1);", "PEF021,PEF022")]
    [InlineData("CollectionsMarshal.SetCount(items, alias.Count);", "")]
    [InlineData("var selected = choice ? items : new List<HeroReadModel>(); CollectionsMarshal.SetCount(selected, selected.Count);", "")]
    [InlineData("var selected = choice ? items : new List<HeroReadModel>(); CollectionsMarshal.SetCount(count: selected.Count - 1, list: selected);", "")]
    [InlineData("var selected = choice ? items : new List<HeroReadModel>(); CollectionsMarshal.SetCount(selected, selected.Count + 1);", "PEF021,PEF022")]
    [InlineData("var selected = choice ? items : new List<HeroReadModel>(); CollectionsMarshal.SetCount(selected, alias.Count);", "PEF021,PEF022")]
    [InlineData("var other = new List<HeroReadModel> { new(), new() }; CollectionsMarshal.SetCount(items, other.Count);", "PEF021,PEF022")]
    [InlineData("CollectionsMarshal.SetCount(items, 0);", "")]
    [InlineData("var other = new List<HeroReadModel>(); CollectionsMarshal.SetCount(other, 1);", "")]
    public async Task ListCountChanges(string statements, string expected)
    {
        await AnalyzeAsync($"public List<HeroReadModel> Read(bool choice) {{ var items = {Sorted}.ToList(); var alias = items; {statements} return alias; }}",
            expected, modelAsStruct: true);
    }

    [Theory(DisplayName = "Replacing a collection element through a ref invalidates the backing array")]
    [InlineData("ref var first = ref items[0]; first = new();", "PEF021,PEF022")]
    [InlineData("ref var first = ref items.AsSpan()[0]; first = new();", "PEF021,PEF022")]
    [InlineData("var iterator = items.AsSpan().GetEnumerator(); if (iterator.MoveNext()) { ref var first = ref iterator.Current; first = new(); }", "PEF021,PEF022")]
    [InlineData("ref var first = ref MemoryMarshal.GetArrayDataReference(items); first = new();", "PEF021,PEF022")]
    [InlineData("ref var first = ref MemoryMarshal.GetReference(items.AsSpan()); first = new();", "PEF021,PEF022")]
    [InlineData("static void Replace(ref HeroReadModel value) => value = new(); Replace(ref MemoryMarshal.GetArrayDataReference(items));", "PEF021,PEF022")]
    [InlineData("ArrayReference get = MemoryMarshal.GetArrayDataReference; ref var first = ref get(items); first = new();", "PEF021,PEF022")]
    [InlineData("var other = new HeroReadModel[1]; ref var first = ref MemoryMarshal.GetArrayDataReference(other); first = new();", "")]
    [InlineData("static void Replace(ref HeroReadModel value) => value = new(); Replace(ref items[0]);", "PEF021,PEF022")]
    [InlineData("static ref HeroReadModel Element(HeroReadModel[] values) => ref values[0]; ref var first = ref Element(items); first = new();", "PEF021,PEF022")]
    [InlineData("var other = new HeroReadModel[1]; ref var first = ref other[0]; first = new();", "")]
    public async Task RefElements(string body, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var items = {Sorted}.ToArray(); var alias = items; {body} return alias; }}",
            expected, "internal delegate ref HeroReadModel ArrayReference(HeroReadModel[] items);");
    }

    [Theory(DisplayName = "Catch handlers preserve input evidence across possible exceptional paths")]
    [InlineData("var result = query.ToArray(); try { return result; } catch { return [new()]; }", "")]
    [InlineData("var result = query.ToArray(); try { if (choice) return result; return result; } catch { return [new()]; }", "")]
    [InlineData("var result = query.ToArray(); try { GC.KeepAlive(choice); return result; } catch { return [new()]; }", "PEF021,PEF022")]
    [InlineData("try { GC.KeepAlive(choice); } catch { return query.ToArray(); }", "")]
    [InlineData("try { query = " + Project + "; GC.KeepAlive(choice); } catch { return query.ToArray(); }", "PEF021")]
    [InlineData("try { GC.KeepAlive(choice); } catch (Exception) when (choice) { return query.ToArray(); } catch { return query.ToArray(); }", "")]
    [InlineData("try { throw new Exception(); } catch (Exception) when ((query = " + Project + ") == null) { throw; } catch { return query.ToArray(); }", "PEF021")]
    [InlineData("try { throw new Exception(); } catch (Exception) when (choice && (query = " + Project + ") == null) { throw; } catch (Exception) when (choice) { return query.ToArray(); } catch { return query.ToArray(); }", "PEF021")]
    [InlineData("try { throw new Exception(); } catch (Exception) when ((query = " + Sorted + ") == null) { throw; } catch { return query.ToArray(); }", "")]
    [InlineData("try { try { throw new Exception(); } catch (Exception) when ((query = " + Project + ") == null) { throw; } } catch { return query.ToArray(); }", "PEF021")]
    [InlineData("try { try { throw new Exception(); } finally { query = " + Project + "; } } catch (Exception) when ((query = " + Sorted + ") != null) { return query.ToArray(); }", "PEF021")]
    [InlineData("try { try { throw new Exception(); } finally { query = prior; } } catch (Exception) when ((query = " + Project + ") != null) { return query.ToArray(); }", "")]
    [InlineData("try { try { throw new Exception(); } finally { query = prior; if (choice) throw new InvalidOperationException(); } } catch (Exception) when ((query = " + Project + ") != null) { return query.ToArray(); }", "PEF021")]
    [InlineData("try { try { throw new Exception(); } finally { query = prior; } } catch (Exception) when ((prior = " + Project + ") == null) { throw; } catch { return query.ToArray(); }", "PEF021")]
    [InlineData("bool Reject() { query = " + Project + "; throw new InvalidOperationException(); } try { throw new Exception(); } catch (Exception) when (Reject()) { throw; } catch { return query.ToArray(); }", "PEF021")]
    [InlineData("bool Reject() { query = " + Project + "; throw new InvalidOperationException(); } try { throw new Exception(); } catch (Exception) when (Reject()) { throw; } catch { return " + Sorted + ".ToArray(); }", "")]
    [InlineData("try { try { throw new ArgumentException(); } finally { query = " + Project + "; throw new InvalidOperationException(); } } catch (InvalidOperationException) { return query.ToArray(); }", "PEF021")]
    [InlineData("try { try { throw new ArgumentException(); } finally { query = " + Sorted + "; throw new InvalidOperationException(); } } catch (InvalidOperationException) { return query.ToArray(); }", "")]
    [InlineData("do { if (choice) { query = " + Project + "; break; } } while (choice);", "PEF021")]
    [InlineData("try { try { GC.KeepAlive(choice); } finally { query = " + Project + "; } } catch { return query.ToArray(); }", "PEF021")]
    [InlineData("try { GC.KeepAlive(choice); } finally { while (choice) { query = " + Project + "; choice = false; } }", "PEF021")]
    [InlineData("try { GC.KeepAlive(choice); } finally { while (choice) { query = " + Sorted + "; choice = false; } }", "")]
    [InlineData("try { GC.KeepAlive(choice); } finally { while (choice) { query = Array.Empty<HeroReadModel>().AsQueryable(); choice = false; } }", "")]
    public async Task CatchPaths(string statement, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var query = {Sorted}; var prior = query; {statement} return query.ToArray(); }}", expected);
    }

    [Theory(DisplayName = "Caller exception handlers observe effects of synchronous helpers on throwing paths")]
    [InlineData("void Change() { if (choice) { query = " + Project + "; throw new Exception(); } } try { Change(); } catch { }", "PEF021")]
    [InlineData("void Change() { if (choice) { query = " + Project + "; throw new Exception(); } } void Outer() => Change(); try { Outer(); } catch { }", "PEF021")]
    [InlineData("void Change() { if (choice) { query = " + Project + "; GC.KeepAlive(choice); query = " + Sorted + "; } } try { Change(); } catch { }", "PEF021")]
    [InlineData("void Change() { if (choice) { query = " + Project + "; throw new Exception(); } } try { Change(); } catch (Exception) when (choice) { return query.ToArray(); }", "PEF021")]
    [InlineData("void Change() { if (choice) { query = " + Project + "; throw new Exception(); } } try { Change(); } catch { query = " + Sorted + "; }", "")]
    [InlineData("void Change() { if (choice) { query = " + Project + "; throw new Exception(); } } Change();", "")]
    [InlineData("void Change() { if (choice) { try { query = " + Project + "; throw new Exception(); } catch { query = prior; } } } try { Change(); } catch { }", "")]
    [InlineData("void Change() { if (choice) { try { throw new Exception(); } finally { query = " + Project + "; } } } try { Change(); } catch { }", "PEF021")]
    [InlineData("void Change() { if (choice) { try { throw new Exception(); } catch (Exception) when ((query = " + Project + ") == null) { query = prior; } } } try { Change(); } catch { }", "PEF021")]
    [InlineData("try { throw new InvalidOperationException(); } catch (InvalidOperationException) when (false) { query = " + Project + "; } catch (InvalidOperationException) { }", "")]
    [InlineData("try { throw new InvalidOperationException(); } catch (InvalidOperationException) when (true) { query = " + Project + "; }", "PEF021")]
    [InlineData("bool Reject() { query = " + Project + "; return false; } try { throw new InvalidOperationException(); } catch (Exception) when (Reject()) { } catch { }", "PEF021")]
    [InlineData("bool Reject() { query = prior; return false; } try { throw new InvalidOperationException(); } catch (Exception) when (Reject()) { query = " + Project + "; } catch { }", "")]
    [InlineData("bool Reject() { if (choice) return false; return false; } try { throw new Exception(); } catch (Exception) when (Reject()) { query = " + Project + "; } catch { }", "")]
    [InlineData("bool Accept() { if (choice) return true; return true; } try { throw new Exception(); } catch (Exception) when (Accept()) { query = " + Project + "; } catch { }", "PEF021")]
    [InlineData("bool Maybe() { if (choice) return false; return true; } try { throw new Exception(); } catch (Exception) when (Maybe()) { query = " + Project + "; } catch { }", "PEF021")]
    [InlineData("bool Verify() => choice; try { throw new Exception(); } catch (Exception) when (Verify()) { query = " + Project + "; } catch { }", "PEF021")]
    public async Task HelperExceptionalPaths(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var query = {Sorted}; var prior = query; {statements} return query.ToArray(); }}", expected);
    }

    [Theory(DisplayName = "Dynamic operator binding can leave a different query on the caught path")]
    [InlineData("_ = unknown + 0;", "PEF021")]
    [InlineData("_ = 0 + unknown;", "PEF021")]
    [InlineData("_ = ~unknown;", "PEF021")]
    [InlineData("_ = null + unknown;", "PEF021")]
    [InlineData("unknown++;", "PEF021")]
    [InlineData("_ = unchecked(number + 1);", "")]
    public async Task DynamicArithmeticExceptionalPaths(string statement, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(dynamic unknown, int number)
            {
                var sorted = {{Sorted}};
                var unsorted = {{Project}};
                var current = sorted;
                void Update()
                {
                    current = unsorted;
                    {{statement}}
                    current = sorted;
                }
                try { Update(); } catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
                return current.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Reading storage on the containing instance cannot reach a null-receiver catch path")]
    [InlineData("_marker", "")]
    [InlineData("this._marker", "")]
    [InlineData("other!._marker", "PEF021")]
    [InlineData("Marker", "")]
    [InlineData("this.Marker", "")]
    [InlineData("other!.Marker", "PEF021")]
    [InlineData("CustomMarker", "PEF021")]
    [InlineData("FieldBackedMarker", "PEF021")]
    [InlineData("PartialMarker", "PEF021")]
    [InlineData("WritableMarker", "PEF021")]
    public async Task MemberReadExceptionalPaths(string member, string expected)
    {
        await AnalyzeAsync($$"""
            private readonly int _marker = 1;
            private int Marker { get; } = 1;
            private static int CustomMarker => throw new NullReferenceException();
            private int FieldBackedMarker
            {
                get
                {
                    if (Environment.TickCount > 0) throw new NullReferenceException();
                    return field;
                }
            } = 1;
            private partial int PartialMarker { get; }
            private partial int PartialMarker { get => throw new NullReferenceException(); }
            private int WritableMarker { get => throw new NullReferenceException(); set { } }

            public HeroReadModel[] Read(Adapter? other)
            {
                var sorted = {{Sorted}};
                var unsorted = {{Project}};
                var current = sorted;
                void Update()
                {
                    current = unsorted;
                    _ = {{member}};
                    current = sorted;
                }
                try { Update(); } catch (NullReferenceException) { }
                return current.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Writing through a ref property executes its getter before the write")]
    [InlineData("Reference = 0;", "PEF021")]
    [InlineData("Ordinary = 0;", "")]
    public async Task ReferencePropertyGetterEffects(string statement, string expected)
    {
        await AnalyzeAsync($$"""
            private HeroReadModel[] _items = [];
            private int _storage;

            private ref int Reference
            {
                get { Array.Reverse(_items); return ref _storage; }
            }

            private int Ordinary
            {
                get { Array.Reverse(_items); return _storage; }
                set { }
            }

            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _items = items;
                {{statement}}
                return items;
            }
            """, expected);
    }

    [Theory(DisplayName = "A ref property writes the evidence in the storage returned by its getter")]
    [InlineData(Sorted, "Reference = " + Project + ";", "_stored", "PEF021")]
    [InlineData(Project, "Reference = " + Sorted + ";", "_stored", "")]
    [InlineData(Sorted, "ref var alias = ref Reference; alias = " + Project + ";", "_stored", "PEF021")]
    [InlineData(Sorted, "", "ReadOnlyReference", "")]
    [InlineData(Sorted, "", "_stored", "")]
    [InlineData(Sorted, "", "this._stored", "")]
    public async Task ReferencePropertyQueryStorage(string initial, string assignment, string returned, string expected)
    {
        await AnalyzeAsync($$"""
            private IQueryable<HeroReadModel> _stored = null!;
            private ref IQueryable<HeroReadModel> Reference => ref _stored;
            private ref readonly IQueryable<HeroReadModel> ReadOnlyReference => ref _stored;

            public HeroReadModel[] Read()
            {
                _stored = {{initial}};
                {{assignment}}
                return {{returned}}.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Incoming and outgoing references prove query evidence only after a matching assignment")]
    [InlineData("IQueryable<HeroReadModel>", "", "PEF021,PEF022")]
    [InlineData("in IQueryable<HeroReadModel>", "", "PEF021,PEF022")]
    [InlineData("ref IQueryable<HeroReadModel>", "query = " + Project + ";", "PEF021")]
    [InlineData("out IQueryable<HeroReadModel>", "query = " + Sorted + ";", "")]
    public async Task IncomingAndOutgoingQueryReferences(string declaration, string assignment, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read({{declaration}} query)
            {
                {{assignment}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Checked built-in operations preserve state at a caught overflow")]
    [InlineData("_ = checked(value + 1);", "", "PEF021")]
    [InlineData("_ = checked(value - 1);", "", "PEF021")]
    [InlineData("_ = checked(value * 2);", "", "PEF021")]
    [InlineData("_ = checked(value / divisor);", "", "PEF021")]
    [InlineData("_ = checked(value / 2);", "", "")]
    [InlineData("_ = value / -2;", "", "")]
    [InlineData("_ = value % 2;", "", "")]
    [InlineData("_ = value / -1;", "", "PEF021")]
    [InlineData("_ = value % -1;", "", "PEF021")]
    [InlineData("_ = wide % -1L;", "", "PEF021")]
    [InlineData("_ = checked(wide / 2L);", "", "")]
    [InlineData("_ = checked(unsigned / 2u);", "", "")]
    [InlineData("_ = wideUnsigned % 2UL;", "", "")]
    [InlineData("_ = checked(optional / (int?)2);", "", "")]
    [InlineData("_ = optional / unchecked((int?)4294967295L);", "", "PEF021")]
    [InlineData("_ = optional / unchecked((int?)wideOptional);", "", "PEF021")]
    [InlineData("checked { value /= 2; }", "", "")]
    [InlineData("checked { value %= -1; }", "", "PEF021")]
    [InlineData("_ = checked(value >> divisor);", "", "")]
    [InlineData("_ = checked(value & divisor);", "", "")]
    [InlineData("_ = checked(-value);", "", "PEF021")]
    [InlineData("_ = checked(int.MaxValue - 1);", "", "")]
    [InlineData("_ = checked(-12);", "", "")]
    [InlineData("_ = checked(-default(int?));", "", "")]
    [InlineData("_ = checked((byte)value);", "", "PEF021")]
    [InlineData("_ = checked((byte?)optional);", "", "PEF021")]
    [InlineData("_ = checked((long?)optional);", "", "")]
    [InlineData("_ = checked((byte?)(int?)null);", "", "")]
    [InlineData("_ = unchecked((byte?)optional);", "", "")]
    [InlineData("_ = checked((DayOfWeek)value);", "", "")]
    [InlineData("_ = checked((byte)day);", "", "PEF021")]
    [InlineData("checked { _ = (byte)day; }", "", "PEF021")]
    [InlineData("unchecked { _ = (byte)day; }", "", "")]
    [InlineData("_ = unchecked((byte)day);", "", "")]
    [InlineData("_ = (byte)day;", "", "")]
    [InlineData("checked { _ = unchecked((byte)day); }", "", "")]
    [InlineData("_ = checked((DayOfWeek)(long)value);", "", "PEF021")]
    [InlineData("_ = checked((int)(dynamic)value);", "", "PEF021")]
    [InlineData("_ = checked((nuint)value);", "", "PEF021")]
    [InlineData("_ = checked((nint)value);", "", "")]
    [InlineData("_ = checked(+value);", "", "")]
    [InlineData("_ = checked(~value);", "", "")]
    [InlineData("checked { value++; }", "", "PEF021")]
    [InlineData("checked { value += 1; }", "", "PEF021")]
    [InlineData("_ = unchecked(value + 1);", "", "")]
    [InlineData("_ = checked(value == 1);", "", "")]
    [InlineData("_ = checked((long)value);", "", "")]
    [InlineData("_ = checked((double)value + 1);", "", "")]
    [InlineData("_ = checked(value + 1);", "query = sorted;", "")]
    [InlineData("_ = (byte)day;", "", "PEF021", true)]
    [InlineData("_ = (byte?)optional;", "", "PEF021", true)]
    [InlineData("unchecked { _ = (byte)day; }", "", "", true)]
    public async Task CheckedOverflowPaths(string statement, string handler, string expected, bool checkOverflow = false)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(int value, DayOfWeek day, int? optional, int divisor, long wide, long? wideOptional, uint unsigned, ulong wideUnsigned)
            {
                var sorted = {{Sorted}};
                var candidate = {{Project}};
                var query = sorted;
                void Change(int value)
                {
                    query = candidate;
                    {{statement}}
                    query = sorted;
                }
                try { Change(value); } catch (OverflowException) { {{handler}} }
                return query.ToArray();
            }
            """, expected, checkOverflow: checkOverflow);
    }

    [Theory(DisplayName = "Decimal arithmetic can overflow independently of the checked context")]
    [InlineData("_ = unchecked(value + 1m);", "", "PEF021")]
    [InlineData("_ = unchecked(value - 1m);", "", "PEF021")]
    [InlineData("_ = unchecked(value * 2m);", "", "PEF021")]
    [InlineData("_ = unchecked(optional + 1m);", "", "PEF021")]
    [InlineData("unchecked { value += 1m; }", "", "PEF021")]
    [InlineData("unchecked { value -= 1m; }", "", "PEF021")]
    [InlineData("unchecked { value *= 2m; }", "", "PEF021")]
    [InlineData("unchecked { value++; }", "", "PEF021")]
    [InlineData("unchecked { --optional; }", "", "PEF021")]
    [InlineData("_ = checked(value + 1m);", "", "PEF021")]
    [InlineData("_ = unchecked(-value);", "", "")]
    [InlineData("_ = checked(-value);", "", "")]
    [InlineData("_ = unchecked(value + 0m);", "", "")]
    [InlineData("_ = unchecked(0m - value);", "", "")]
    [InlineData("_ = unchecked(value * -1m);", "", "")]
    [InlineData("_ = unchecked(0.5m * value);", "", "")]
    [InlineData("_ = unchecked(value / 2m);", "", "")]
    [InlineData("_ = unchecked(optional / -1m);", "", "")]
    [InlineData("value /= -2m;", "", "")]
    [InlineData("_ = value % 0.25m;", "", "")]
    [InlineData("optional %= 0.25m;", "", "")]
    [InlineData("_ = value / value;", "", "PEF021")]
    [InlineData("_ = value % value;", "", "PEF021")]
    [InlineData("_ = value / 0.5m;", "", "PEF021")]
    [InlineData("_ = value / 0m;", "", "PEF021")]
    [InlineData("_ = value % 0m;", "", "PEF021")]
    [InlineData("_ = unchecked((decimal?)null * optional);", "", "")]
    [InlineData("_ = unchecked(optional * (decimal?)null);", "", "")]
    [InlineData("_ = unchecked(optional + (decimal?)null);", "", "")]
    [InlineData("_ = unchecked((decimal?)null - optional);", "", "")]
    [InlineData("_ = optional + default(decimal?);", "", "")]
    [InlineData("optional *= default(decimal?);", "", "")]
    [InlineData("_ = optional / (decimal?)null;", "", "")]
    [InlineData("value *= 0.5m;", "", "")]
    [InlineData("_ = unchecked(1m + 2m);", "", "")]
    [InlineData("_ = unchecked(value == 1m);", "", "")]
    [InlineData("_ = unchecked(value + 1m);", "query = sorted;", "")]
    public async Task DecimalArithmeticExceptionalPaths(string statement, string handler, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(decimal value, decimal? optional)
            {
                var sorted = {{Sorted}};
                var candidate = {{Project}};
                var query = sorted;
                void Change()
                {
                    query = candidate;
                    {{statement}}
                    query = sorted;
                }
                try { Change(); } catch (OverflowException) { {{handler}} }
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Decimal conversions can overflow independently of the checked context")]
    [InlineData("_ = unchecked((int)value);", "PEF021")]
    [InlineData("_ = (long)value;", "PEF021")]
    [InlineData("_ = unchecked((int?)optional);", "PEF021")]
    [InlineData("_ = unchecked((DayOfWeek)value);", "PEF021")]
    [InlineData("_ = unchecked((decimal)floating);", "PEF021")]
    [InlineData("_ = unchecked((decimal)(float)floating);", "PEF021")]
    [InlineData("_ = unchecked((decimal?)optional);", "")]
    [InlineData("_ = unchecked((decimal?)integer);", "")]
    [InlineData("_ = unchecked((long?)optional);", "PEF021")]
    [InlineData("_ = unchecked((double)value);", "")]
    [InlineData("_ = unchecked((float)value);", "")]
    [InlineData("_ = unchecked((decimal)integer);", "")]
    [InlineData("_ = (decimal?)value;", "")]
    public async Task DecimalConversionExceptionalPaths(string statement, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(decimal value, decimal? optional, double floating, long integer)
            {
                var sorted = {{Sorted}};
                var candidate = {{Project}};
                var query = sorted;
                void Change()
                {
                    query = candidate;
                    {{statement}}
                    query = sorted;
                }
                try { Change(); } catch (OverflowException) { }
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Potentially failing casts preserve exceptional helper state without treating safe casts as throws")]
    [InlineData("_ = (string)value;", "InvalidCastException", "", "PEF021")]
    [InlineData("_ = (IComparable)value;", "InvalidCastException", "", "PEF021")]
    [InlineData("_ = (string[])value;", "InvalidCastException", "", "PEF021")]
    [InlineData("static T Convert<T>(object input) => (T)input; _ = Convert<string>(value);", "InvalidCastException", "", "PEF021")]
    [InlineData("static T Convert<T>(object input) where T : struct => (T)input; _ = Convert<int>(value);", "InvalidCastException", "", "PEF021")]
    [InlineData("_ = (string)(dynamic)value;", "Exception", "", "PEF021")]
    [InlineData("_ = (dynamic)value;", "InvalidCastException", "", "")]
    [InlineData("_ = (object)(dynamic)value;", "InvalidCastException", "", "")]
    [InlineData("_ = (int)value;", "InvalidCastException", "", "PEF021")]
    [InlineData("_ = (int?)value;", "InvalidCastException", "", "PEF021")]
    [InlineData("_ = (int)optional;", "InvalidOperationException", "", "PEF021")]
    [InlineData("_ = (int)(object?)null!;", "NullReferenceException", "", "PEF021")]
    [InlineData("_ = value as string;", "InvalidCastException", "", "")]
    [InlineData("_ = value is string;", "InvalidCastException", "", "")]
    [InlineData("_ = (object)text;", "InvalidCastException", "", "")]
    [InlineData("_ = (object)optional;", "InvalidCastException", "", "")]
    [InlineData("_ = (string)(object?)null!;", "InvalidCastException", "", "")]
    [InlineData("_ = (string)value;", "InvalidCastException", "query = sorted;", "")]
    public async Task BuiltInCastExceptionalPaths(string statement, string catchType, string handler, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(object value, int? optional, string text)
            {
                var sorted = {{Sorted}};
                var candidate = {{Project}};
                var query = sorted;
                void Change()
                {
                    query = candidate;
                    {{statement}}
                    query = sorted;
                }
                try { Change(); } catch ({{catchType}}) { {{handler}} }
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Compound integral division and remainder expose exceptional paths through helpers")]
    [InlineData("number /= divisor;", "", "PEF021")]
    [InlineData("number %= divisor;", "", "PEF021")]
    [InlineData("unchecked { number /= divisor; }", "", "PEF021")]
    [InlineData("unchecked { number %= divisor; }", "", "PEF021")]
    [InlineData("optional /= nullableDivisor;", "", "PEF021")]
    [InlineData("optional /= default(int?);", "", "")]
    [InlineData("_ = optional % (int?)null;", "", "")]
    [InlineData("_ = (int?)null / nullableDivisor;", "", "")]
    [InlineData("decimalNumber %= decimalDivisor;", "", "PEF021")]
    [InlineData("_ = number / divisor;", "", "PEF021")]
    [InlineData("_ = number % divisor;", "", "PEF021")]
    [InlineData("_ = 12 / 3;", "", "")]
    [InlineData("_ = 13 % 3;", "", "")]
    [InlineData("floating /= fraction;", "", "")]
    [InlineData("floating %= fraction;", "", "")]
    [InlineData("_ = floating / fraction;", "", "")]
    [InlineData("number /= divisor;", "query = sorted;", "")]
    public async Task CompoundDivisionExceptionalPaths(string statement, string handler, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(int divisor, double fraction, decimal decimalDivisor, int? nullableDivisor)
            {
                var sorted = {{Sorted}};
                var candidate = {{Project}};
                var query = sorted;
                void Change()
                {
                    var number = 1;
                    var floating = 1d;
                    var decimalNumber = 1m;
                    int? optional = 1;
                    query = candidate;
                    {{statement}}
                    query = sorted;
                }
                try { Change(); } catch (DivideByZeroException) { {{handler}} }
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Caller handlers observe mutations from exceptional delegate paths")]
    [InlineData("Action change = () => { if (choice) { query = " + Project + "; throw new Exception(); } }; try { change(); } catch { }", "PEF021")]
    [InlineData("Action change = delegate { if (choice) { query = " + Project + "; throw new Exception(); } }; try { change(); } catch (Exception) when (choice) { }", "PEF021")]
    [InlineData("void Change() { if (choice) { query = " + Project + "; throw new Exception(); } } Action change = Change; try { change(); } catch { }", "PEF021")]
    [InlineData("Action change = () => { if (choice) { query = " + Project + "; throw new Exception(); } }; Action outer = () => change(); try { outer(); } catch { }", "PEF021")]
    [InlineData("Action change = () => { if (choice) { query = " + Project + "; throw new Exception(); } }; change += () => query = prior; try { change(); } catch { }", "PEF021")]
    [InlineData("Action change = () => { if (choice) { query = " + Project + "; throw new Exception(); } }; Action keep = () => query = prior; change += keep; change -= keep; try { change(); } catch { }", "PEF021")]
    [InlineData("Action change = () => { if (choice) { query = " + Project + "; throw new Exception(); } }; try { change(); } catch { query = prior; }", "")]
    [InlineData("Action change = () => { if (choice) { query = " + Project + "; throw new Exception(); } }; change();", "")]
    [InlineData("Action change = () => { if (choice) { try { query = " + Project + "; throw new Exception(); } catch { query = prior; } } }; try { change(); } catch { }", "")]
    public async Task DelegateExceptionalPaths(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var query = {Sorted}; var prior = query; {statements} return query.ToArray(); }}", expected);
    }

    [Fact(DisplayName = "An ordinary source delegate method propagates ref writes before a caught throw")]
    public async Task MethodGroupExceptionalPath()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                QueryChange change = Change;
                try { change(ref query, choice); } catch { }
                return query.ToArray();
            }
            private void Change(ref IQueryable<HeroReadModel> query, bool choice)
            {
                if (choice)
                {
                    query = {{Project}};
                    throw new Exception();
                }
            }
            """, "PEF021", "internal delegate void QueryChange(ref IQueryable<HeroReadModel> query, bool choice);");
    }

    [Theory(DisplayName = "Constant loop conditions exclude impossible backward edges")]
    [InlineData("false", "")]
    [InlineData("1 == 2", "")]
    [InlineData("choice", "PEF021")]
    public async Task LoopConditions(string condition, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var next = {{Sorted}};
                var query = {{Project}};
                do
                {
                    query = next;
                    next = {{Project}};
                }
                while ({{condition}});
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Explicit LINQ fallback values require their own mapper evidence")]
    [InlineData("FirstOrDefault", "new HeroReadModel()", "PEF022")]
    [InlineData("SingleOrDefault", "new HeroReadModel()", "PEF022")]
    [InlineData("SingleOrDefault", "HeroMapper.ProjectTo(Query).First()", "")]
    [InlineData("LastOrDefault", "new HeroReadModel()", "PEF022")]
    [InlineData("LastOrDefault", "HeroMapper.ProjectTo(Query).First()", "")]
    public async Task ExplicitFallback(string method, string fallback, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel? Read(bool choice) => {Project}.AsEnumerable().{method}({fallback});", expected);
    }

    [Theory(DisplayName = "DefaultIfEmpty checks the source and any non-null default value")]
    [InlineData("HeroReadModel?", Project + ".DefaultIfEmpty().First()", false, "")]
    [InlineData("HeroReadModel", Project + ".DefaultIfEmpty().First()", true, "PEF022")]
    [InlineData("HeroReadModel?", Project + ".DefaultIfEmpty(new HeroReadModel()).First()", false, "PEF022")]
    [InlineData("HeroReadModel?", Project + ".DefaultIfEmpty(" + Project + ".First()).First()", false, "")]
    [InlineData("IEnumerable<HeroReadModel?>", Sorted + ".DefaultIfEmpty()", false, "")]
    public async Task DefaultIfEmpty(string type, string expression, bool modelAsStruct, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {expression};", expected, modelAsStruct: modelAsStruct);
    }

    [Theory(DisplayName = "Element selectors validate implicit value-type defaults")]
    [InlineData("HeroReadModel", "FirstOrDefault()", "PEF022")]
    [InlineData("HeroReadModel", "SingleOrDefault()", "PEF022")]
    [InlineData("HeroReadModel", "LastOrDefault()", "PEF022")]
    [InlineData("HeroReadModel", "ElementAtOrDefault(0)", "PEF022")]
    [InlineData("Task<HeroReadModel>", "FirstOrDefaultAsync()", "PEF022")]
    [InlineData("Task<HeroReadModel>", "LastOrDefaultAsync()", "PEF022")]
    [InlineData("HeroReadModel", "FirstOrDefault(" + Project + ".First())", "")]
    [InlineData("HeroReadModel", "First()", "")]
    public async Task StructFallback(string type, string selector, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) => {Project}.{selector};", expected, modelAsStruct: true);
    }

    [Theory(DisplayName = "Nullable value-type read models still require mapping")]
    [InlineData("HeroReadModel?", "new HeroReadModel()", "PEF022")]
    [InlineData("Task<HeroReadModel?>", "Task.FromResult<HeroReadModel?>(new HeroReadModel())", "PEF022")]
    [InlineData("HeroReadModel?", Project + ".First()", "")]
    public async Task NullableValueModel(string result, string expression, string expected)
    {
        await AnalyzeAsync($"public {result} Read(bool choice) => {expression};", expected, modelAsStruct: true);
    }

    [Fact(DisplayName = "Sorting applies to a plain read repository but projection applies only to EF")]
    public async Task SortingOfNonEfResults()
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Plain.cs", """
            using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            using PANiXiDA.Core.Application.Persistence;
            using PANiXiDA.Core.Application.Querying;
            using PANiXiDA.Core.Application.Querying.Sorting;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;
            namespace Sample.Game.Infrastructure;
            internal sealed class HeroReadDbModel : ReadDbModel<int>;
            internal sealed record HeroReadModel : IReadModel;
            internal sealed class HeroMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>
            {
                public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> query) => query.Select(item => new HeroReadModel());
            }
            internal sealed class HeroSorter : IReadModelSorting<HeroReadModel>
            {
                public static SortingParameters DefaultSorting => SortingParameters.None;
                public static IQueryable<HeroReadModel> ApplySorting(IQueryable<HeroReadModel> query, SortingParameters sorting) => query;
            }
            internal sealed class Plain : IReadRepository<int>
            {
                public Task<bool> AnyAsync(CancellationToken token) => Task.FromResult(false);
                public Task<bool> ExistsByIdAsync(int id, CancellationToken token) => Task.FromResult(false);
                public HeroReadModel One() => new();
                public HeroReadModel[] Multiple() => [new HeroReadModel()];
                public static HeroReadModel[] Static() => [new HeroReadModel()];
                public HeroReadModel[] Sorted(IQueryable<HeroReadDbModel> query) => HeroSorter.ApplySorting(HeroMapper.ProjectTo(query), SortingParameters.None).ToArray();
            }
            """)], ["query"]);
        Assert.Equal(["PEF021"], diagnostics.Select(diagnostic => diagnostic.Id));
    }

    [Theory(DisplayName = "Inherited public queries are analyzed in their concrete repository context")]
    [InlineData("public HeroReadModel[] Read() => [new()];", "", "PEF021")]
    [InlineData("public HeroReadModel[] Read() => [];", "", "")]
    [InlineData("protected HeroReadModel[] Read() => [new()];", "", "")]
    [InlineData("public static HeroReadModel[] Read() => [new()];", "", "")]
    [InlineData("public virtual HeroReadModel[] Read() => [new()];", "public override HeroReadModel[] Read() => [];", "")]
    [InlineData("public HeroReadModel[] Read() => [new()];", "public new HeroReadModel[] Read() => [];", "")]
    [InlineData("public HeroReadModel[] Read(int count) => [new()];", "public HeroReadModel[] Read() => [];", "PEF021")]
    [InlineData("public HeroReadModel[] Read<TArgument>(TArgument argument) => [new()];", "public new HeroReadModel[] Read<TOther>(TOther argument) => [];", "")]
    [InlineData("public HeroReadModel[] Read<TArgument>(TArgument argument) => [new()];", "public HeroReadModel[] Read(int argument) => [];", "PEF021")]
    [InlineData("public HeroReadModel[] Read(ref int count) => [new()];", "public HeroReadModel[] Read(int count) => [];", "PEF021")]
    [InlineData("public HeroReadModel[] Read(int count) => [new()];", "public HeroReadModel[] Read(long count) => [];", "PEF021")]
    [InlineData("public HeroReadModel[] Read() => [new()];", "public int Read => 0;", "")]
    [InlineData("public T[] Read() => [new()];", "", "PEF021")]
    [InlineData("public partial T[] Read(); public partial T[] Read() => [new()];", "", "PEF021")]
    [InlineData("public partial T[] Read(); public partial T[] Read() => [];", "", "")]
    [InlineData("public extern HeroReadModel[] Read();", "", "")]
    public async Task InheritedPlainQueries(string baseMethod, string repositoryMethod, string expected)
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("QueryBase.cs", $$"""
            using PANiXiDA.Core.Application.Querying;
            namespace Sample.Game.Infrastructure;
            internal sealed record HeroReadModel : IReadModel;
            internal abstract partial class QueryBase<T> where T : class, new()
            {
                {{baseMethod}}
            }
            """), ("Repository.cs", $$"""
            using System.Threading;
            using System.Threading.Tasks;
            using PANiXiDA.Core.Application.Persistence;
            namespace Sample.Game.Infrastructure;
            internal sealed class Repository : QueryBase<HeroReadModel>, IReadRepository<int>
            {
                public Task<bool> AnyAsync(CancellationToken token) => Task.FromResult(false);
                public Task<bool> ExistsByIdAsync(int id, CancellationToken token) => Task.FromResult(false);
                {{repositoryMethod}}
            }
            """)], ["query"]);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Theory(DisplayName = "A referenced project's query body stays outside the current compilation")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InheritedExternalQuery(bool sourceReference)
    {
        const string external = """
            using PANiXiDA.Core.Application.Querying;
            namespace Sample.Shared;
            public sealed record HeroReadModel : IReadModel;
            public abstract class QueryBase
            {
                public HeroReadModel[] Read() => [new()];
            }
            """;
        var reference = sourceReference
            ? PersistenceWorkspace.Create("Sample.Shared", [("Queries.cs", external)]).ToMetadataReference()
            : (Microsoft.CodeAnalysis.MetadataReference)PersistenceWorkspace.CompileReference("Sample.Shared", external);

        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Repository.cs", """
            using System.Threading;
            using System.Threading.Tasks;
            using PANiXiDA.Core.Application.Persistence;
            using Sample.Shared;
            namespace Sample.Game.Infrastructure;
            internal sealed class Repository : QueryBase, IReadRepository<int>
            {
                public Task<bool> AnyAsync(CancellationToken token) => Task.FromResult(false);
                public Task<bool> ExistsByIdAsync(int id, CancellationToken token) => Task.FromResult(false);
            }
            """)], ["query"], references: reference);

        Assert.Empty(diagnostics);
    }

    [Theory(DisplayName = "Inherited generic EF queries use the constructed model and repository receiver")]
    [InlineData(Sorted, "")]
    [InlineData(Project, "PEF021")]
    [InlineData("new[] { new HeroReadModel() }.AsQueryable()", "PEF021,PEF022")]
    public async Task InheritedEfQueries(string source, string expected)
    {
        await AnalyzeAsync("", expected, $$"""
            internal abstract class QueryBase<T>(GameReadDbContext context)
                : EfReadRepository<GameReadDbContext, int, HeroReadDbModel>(context) where T : class
            {
                protected abstract IQueryable<T> Source();
                public T[] Read() => Source().ToArray();
            }
            internal sealed class Repository(GameReadDbContext context) : QueryBase<HeroReadModel>(context)
            {
                protected override IQueryable<HeroReadModel> Source() => {{source}};
            }
            """);
    }

    [Theory(DisplayName = "An inherited query with the same repository contract and pagination is reported once")]
    [InlineData(Project, "PEF021")]
    [InlineData(Sorted, "")]
    public async Task InheritedQueryDoesNotDuplicateDeclaration(string query, string expected)
    {
        await AnalyzeAsync("", expected, $$"""
            internal class QueryBase(GameReadDbContext context)
                : EfReadRepository<GameReadDbContext, int, HeroReadDbModel>(context)
            {
                public HeroReadModel[] Read() => {{query}}.ToArray();
            }
            internal sealed class Repository(GameReadDbContext context) : QueryBase(context);
            """);
    }

    [Fact(DisplayName = "A source declaration for an external inherited query has no body to certify")]
    public async Task InheritedExternQuery()
    {
        await AnalyzeAsync("", "", """
            internal abstract class QueryBase
            {
                [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.InternalCall)]
                public extern HeroReadModel[] Read();
            }
            internal sealed class Repository : QueryBase, IReadRepository<int>
            {
                public Task<bool> AnyAsync(System.Threading.CancellationToken token) => Task.FromResult(false);
                public Task<bool> ExistsByIdAsync(int id, System.Threading.CancellationToken token) => Task.FromResult(false);
            }
            """);
    }

    [Theory(DisplayName = "Inherited overloads are exposed unless a declaration hides the same signature")]
    [InlineData("long", "", "PEF021")]
    [InlineData("int", "ref ", "PEF021")]
    [InlineData("int", "", "")]
    public async Task InheritedQueryOverload(string parameterType, string refKind, string expected)
    {
        await AnalyzeAsync("", expected, $$"""
            internal abstract class QueryBase
            {
                public HeroReadModel[] Read(int value) => [new()];
            }
            internal sealed class Repository : QueryBase, IReadRepository<int>
            {
                public {{(parameterType == "int" && refKind.Length == 0 ? "new " : "")}}HeroReadModel[] Read({{refKind}}{{parameterType}} value) => [];
                public Task<bool> AnyAsync(System.Threading.CancellationToken token) => Task.FromResult(false);
                public Task<bool> ExistsByIdAsync(int id, System.Threading.CancellationToken token) => Task.FromResult(false);
            }
            """);
    }

    [Theory(DisplayName = "A generic inherited overload is hidden only by matching parameter types")]
    [InlineData("TItem", "new ", "")]
    [InlineData("TItem[]", "", "PEF021")]
    public async Task InheritedGenericQueryOverload(string parameterType, string modifier, string expected)
    {
        await AnalyzeAsync("", expected, $$"""
            internal abstract class QueryBase
            {
                public HeroReadModel[] Read<T>(T value) => [new()];
            }
            internal sealed class Repository : QueryBase, IReadRepository<int>
            {
                public {{modifier}}HeroReadModel[] Read<TItem>({{parameterType}} value) => [];
                public Task<bool> AnyAsync(System.Threading.CancellationToken token) => Task.FromResult(false);
                public Task<bool> ExistsByIdAsync(int id, System.Threading.CancellationToken token) => Task.FromResult(false);
            }
            """);
    }

    [Theory(DisplayName = "Inherited diagnostics use the author-source location of the concrete repository")]
    [InlineData("Repository.cs", true)]
    [InlineData("Generated/Repository.cs", false)]
    public async Task InheritedQuerySourceLocation(string repositoryPath, bool reported)
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([
            ("QueryBase.cs", """
                using PANiXiDA.Core.Application.Querying;
                namespace Sample.Game.Infrastructure;
                internal sealed record Model : IReadModel;
                internal class QueryBase { public Model[] Read() => [new()]; }
                """),
            (repositoryPath, """
                using System.Threading;
                using System.Threading.Tasks;
                using PANiXiDA.Core.Application.Persistence;
                namespace Sample.Game.Infrastructure;
                internal sealed class Repository : QueryBase, IReadRepository<int>
                {
                    public Task<bool> AnyAsync(CancellationToken token) => Task.FromResult(false);
                    public Task<bool> ExistsByIdAsync(int id, CancellationToken token) => Task.FromResult(false);
                }
                """)], ["query"]);

        if (reported)
        {
            var diagnostic = Assert.Single(diagnostics);
            Assert.Equal("PEF021", diagnostic.Id);
            Assert.EndsWith(repositoryPath, diagnostic.Location.SourceTree!.FilePath, StringComparison.Ordinal);
        }
        else
        {
            Assert.Empty(diagnostics);
        }
    }

    [Theory(DisplayName = "Inherited queries bind array identifiers and nested database model type arguments")]
    [InlineData("T", "")]
    [InlineData("long", "PEF022")]
    public async Task InheritedConstructedMapper(string itemType, string expected)
    {
        await AnalyzeAsync("", expected, $$"""
            internal readonly record struct Identifier<T>(T Value);
            internal static class Models<T>
            {
                internal sealed class DbModel : ReadDbModel<Identifier<T[]>>;
            }
            internal sealed class Mapper<T> : IReadModelMapper<Identifier<T[]>, Models<T>.DbModel, HeroReadModel>
            {
                public static IQueryable<HeroReadModel> ProjectTo(IQueryable<Models<T>.DbModel> input) =>
                    input.Select(_ => new HeroReadModel());
            }
            internal abstract class QueryBase<T, TResult>(GameReadDbContext context)
                : EfReadRepository<GameReadDbContext, Identifier<T[]>, Models<T>.DbModel>(context) where TResult : class
            {
                public TResult Read() => (TResult)(object)Mapper<{{itemType}}>.ProjectTo(default!).First();
            }
            internal sealed class Repository(GameReadDbContext context) : QueryBase<int, HeroReadModel>(context);
            """);
    }

    [Theory(DisplayName = "An interface can expose an inherited query")]
    [InlineData("public HeroReadModel[] Read() => [new()];", "public new HeroReadModel[] Read() => [];")]
    [InlineData("public HeroReadModel[] Read() => [new()];", "public new int Read => 0;")]
    [InlineData("HeroReadModel[] IQueries.Read() => [new()];", "public HeroReadModel[] Read() => [];")]
    public async Task InheritedInterfaceQueries(string baseMethod, string repositoryMethod)
    {
        await AnalyzeAsync("", "PEF021", $$"""
            internal interface IQueries { HeroReadModel[] Read(); }
            internal class QueryBase : IQueries
            {
                {{baseMethod}}
            }
            internal sealed class Repository : QueryBase, IReadRepository<int>
            {
                {{repositoryMethod}}
                public Task<bool> AnyAsync(System.Threading.CancellationToken token) => Task.FromResult(false);
                public Task<bool> ExistsByIdAsync(int id, System.Threading.CancellationToken token) => Task.FromResult(false);
            }
            """);
    }

    [Theory(DisplayName = "Reimplementing an interface replaces the inherited explicit query")]
    [InlineData("public HeroReadModel[] Read() => [];", "")]
    [InlineData("HeroReadModel[] IQueries.Read() => [new()];", "PEF021")]
    public async Task ReimplementedInterfaceQueries(string implementation, string expected)
    {
        await AnalyzeAsync("", expected, $$"""
            internal interface IQueries { HeroReadModel[] Read(); }
            internal class QueryBase : IQueries { HeroReadModel[] IQueries.Read() => [new()]; }
            internal sealed class Repository : QueryBase, IQueries, IReadRepository<int>
            {
                {{implementation}}
                public Task<bool> AnyAsync(System.Threading.CancellationToken token) => Task.FromResult(false);
                public Task<bool> ExistsByIdAsync(int id, System.Threading.CancellationToken token) => Task.FromResult(false);
            }
            """);
    }

    [Theory(DisplayName = "Empty iterators and paths that always throw do not return unverified models")]
    [InlineData("public HeroReadModel[] Read(bool choice) => throw new Exception();")]
    [InlineData("public IEnumerable<HeroReadModel> Read(bool choice) { yield break; }")]
    [InlineData("public HeroReadModel[] Read(bool choice) { try { return [new HeroReadModel()]; } finally { throw new Exception(); } }")]
    public async Task NoReturnedValues(string method)
    {
        await AnalyzeAsync(method, "");
    }

    [Theory(DisplayName = "Read repository query diagnostics honor the method's source location and opt-in")]
    [InlineData("Repository.cs", true, "PEF021,PEF022")]
    [InlineData("Repository.cs", false, "")]
    [InlineData("Generated/Repository.cs", true, "")]
    [InlineData("Persistence/Core/Migrations/Repository.cs", true, "")]
    public async Task QuerySourceOptions(string file, bool enabled, string expected)
    {
        await AnalyzeAsync("public HeroReadModel[] Read() => [new()];", expected, sourcePath: file, enableQuery: enabled);
    }

    [Theory(DisplayName = "Mutating a source affects its deferred and wrapped results, while copies keep their evidence")]
    [InlineData("IEnumerable<HeroReadModel>", "list.AsEnumerable()", "PEF021,PEF022")]
    [InlineData("IEnumerable<HeroReadModel>", "list.Where(item => choice).Take(1)", "PEF021,PEF022")]
    [InlineData("IEnumerable<HeroReadModel>", "list.Where(item => choice).ToList()", "")]
    [InlineData("Task<List<HeroReadModel>>", "Task.FromResult(list)", "PEF021,PEF022")]
    [InlineData("Result<List<HeroReadModel>>", "Result.Success(list)", "PEF021,PEF022")]
    [InlineData("PaginationResult<HeroReadModel>", "PaginationResult<HeroReadModel>.Create(list, 1, 1, 1)", "PEF021,PEF022")]
    public async Task DeferredReturn(string resultType, string expression, string expected)
    {
        await AnalyzeAsync($$"""
            public {{resultType}} Read(bool choice)
            {
                var list = {{Sorted}}.ToList();
                var result = {{expression}};
                list.Add(new HeroReadModel());
                return result;
            }
            """, expected);
    }

    [Theory(DisplayName = "Deconstruction reassigns flow evidence simultaneously")]
    [InlineData("(query, choice) = (" + Project + ", false);", "PEF021")]
    [InlineData("(query, choice) = (" + Sorted + ", false);", "")]
    [InlineData("var unsorted = " + Project + "; (query, unsorted) = (unsorted, query);", "PEF021")]
    [InlineData("(query, choice) = Change();", "PEF021,PEF022")]
    [InlineData("var (mapped, count) = (" + Sorted + ", 0); count++; count += 1; query = mapped.Take(count);", "")]
    [InlineData("var (mapped, (sorted, unused)) = (" + Project + ", (query, false)); (query, choice) = (sorted, unused);", "")]
    public async Task Deconstruction(string assignment, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                {{assignment}}
                return query.ToArray();
            }

            private (IQueryable<HeroReadModel>, bool) Change() => ({{Project}}, false);
            """, expected);
    }

    [Theory(DisplayName = "Nested deconstruction follows the tuple returned by the bound source method")]
    [InlineData(Sorted, "")]
    [InlineData(Project, "PEF021")]
    [InlineData(Sorted, "", false)]
    [InlineData(Project, "PEF021", false)]
    public async Task NestedSourceDeconstruction(string source, string expected, bool nested = true)
    {
        var assignment = nested ? $"var ((query, _), _) = new Selection({source}); return query.ToArray();"
            : $"var (parts, _) = new Selection({source}); return parts.Item1.ToArray();";
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                {{assignment}}
            }

            private sealed class Selection
            {
                private readonly IQueryable<HeroReadModel> _source;

                internal Selection(IQueryable<HeroReadModel> source) => _source = source;

                public void Deconstruct(out (IQueryable<HeroReadModel>, int) selection, out bool found)
                {
                    selection = (_source, 1);
                    found = true;
                }
            }
            """, expected);
    }

    [Fact(DisplayName = "Tuple deconstruction from metadata clears the previous proof for replaced storage")]
    public async Task OpaqueDeconstructionReplacesTuple()
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            namespace Sample.External;
            public sealed class Selection<T>(T value)
            {
                public void Deconstruct(out (T Query, int Marker) selection, out bool found)
                { selection = (value, 1); found = true; }
            }
            """);
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var tuple = (Query: {{Sorted}}, Marker: 0);
                (tuple, _) = new Sample.External.Selection<IQueryable<HeroReadModel>>({{Project}});
                return tuple.Query.ToArray();
            }
            """, "PEF021,PEF022", references: reference);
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

    [Theory(DisplayName = "Invoked delegates transfer captured writes and collection argument origins")]
    [InlineData("Action change = () => query = " + Project + "; change();", "PEF021")]
    [InlineData("Action change = () => query = " + Project + ";", "")]
    [InlineData("Action change = choice ? () => query = " + Project + " : () => query = " + Sorted + "; change();", "PEF021")]
    [InlineData("void Reset() => query = " + Project + "; Action change = Reset; change();", "PEF021")]
    [InlineData("Action change = () => { Action inner = () => query = " + Project + "; inner(); }; change();", "PEF021")]
    [InlineData("Action change = () => GC.KeepAlive(choice); change();", "")]
    [InlineData("Action log = Console.WriteLine; log();", "")]
    [InlineData("Action change = choice ? Console.WriteLine : () => query = " + Project + "; change();", "PEF021")]
    [InlineData("Action change = choice ? Console.WriteLine : () => query = " + Sorted + "; change();", "")]
    public async Task DelegateEffects(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var query = {Sorted}; {statements} return query.ToArray(); }}", expected);
    }

    [Fact(DisplayName = "A local delegate can mutate a list through a parameter")]
    public async Task DelegateArgument()
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read(bool choice)
            {
                var list = {{Sorted}}.ToList();
                Action<ICollection<HeroReadModel>> append = items => items.Add(new());
                append(list);
                return list;
            }
            """, "PEF021,PEF022");
    }

    [Theory(DisplayName = "Returned method-group invocations follow the bound mapper, sorter and sequence operators")]
    [InlineData("Func<IQueryable<HeroReadDbModel>, IQueryable<HeroReadModel>> project = HeroMapper.ProjectTo; return project(Query).ToArray();", "PEF021")]
    [InlineData("Func<IQueryable<HeroReadDbModel>, bool, IQueryable<HeroReadModel>> project = HeroMapper.ProjectTo; return project(Query, false).ToArray();", "PEF021,PEF022")]
    [InlineData("Func<IQueryable<HeroReadDbModel>, IQueryable<HeroReadModel>> project = HeroMapper.ProjectTo; _ = project(Query); return [new()];", "PEF021,PEF022")]
    [InlineData("Func<IQueryable<HeroReadModel>, SortingParameters, IQueryable<HeroReadModel>> sort = HeroSorter.ApplySorting; return sort(" + Project + ", SortingParameters.None).ToArray();", "")]
    [InlineData("Func<IQueryable<HeroReadModel>, SortingParameters, IQueryable<HeroReadModel>> sort = HeroSorter.ApplySorting; return sort(Array.Empty<HeroReadModel>().AsQueryable(), SortingParameters.None).ToArray();", "")]
    [InlineData("Func<IQueryable<HeroReadModel>, SortingParameters, IQueryable<HeroReadModel>> sort = HeroSorter.ApplySorting; return sort(new[] { new HeroReadModel() }.AsQueryable(), SortingParameters.None).ToArray();", "PEF022")]
    [InlineData("Func<IEnumerable<HeroReadModel>, HeroReadModel[]> materialize = Enumerable.ToArray; return materialize(" + Sorted + ");", "")]
    [InlineData("var query = " + Sorted + "; Func<HeroReadModel[]> materialize = query.ToArray; return materialize();", "")]
    [InlineData("Func<IEnumerable<HeroReadModel>, HeroReadModel, IEnumerable<HeroReadModel>> fallback = Enumerable.DefaultIfEmpty; return fallback(" + Sorted + ", new());", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); Func<HeroReadModel[]> materialize = list.ToArray; list.Add(new()); return materialize();", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); Func<HeroReadModel[]> materialize = list.ToArray; list = [new()]; return materialize();", "")]
    [InlineData("var list = " + Sorted + ".ToList(); Func<IReadOnlyList<HeroReadModel>> view = list.AsReadOnly; var alias = view(); list.Add(new()); return alias;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); var other = list.ToList(); Func<HeroReadModel[]> materialize = choice ? list.ToArray : other.ToArray; return materialize();", "")]
    [InlineData("var list = " + Sorted + ".ToList(); var other = new List<HeroReadModel> { new() }; Func<HeroReadModel[]> materialize = choice ? list.ToArray : other.ToArray; return materialize();", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); Func<IEnumerable<HeroReadModel>, Func<HeroReadModel, bool>, IEnumerable<HeroReadModel>> filter = Enumerable.Where; var sequence = filter(list, item => { list.Add(new()); return true; }); _ = sequence.ToArray(); return list;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); Func<IEnumerable<HeroReadModel>, HeroReadModel[]> materialize = Enumerable.ToArray; _ = materialize(list.Where(item => { list.Add(new()); return true; })); return list;", "PEF021,PEF022")]
    public async Task DelegateQueryResult(string statements, string expected)
    {
        await AnalyzeAsync($"public IEnumerable<HeroReadModel> Read(bool choice) {{ {statements} }}", expected);
    }

    [Fact(DisplayName = "A matching mapper method group can produce the scalar returned model")]
    public async Task DelegateProjectionResult()
    {
        await AnalyzeAsync("""
            public HeroReadModel Read(bool choice)
            {
                Func<IQueryable<HeroReadDbModel>, IQueryable<HeroReadModel>> project = HeroMapper.ProjectTo;
                return project(Query).First();
            }
            """, "");
    }

    [Theory(DisplayName = "Delegate factories preserve the callable targets of their returned values")]
    [InlineData("HeroReadModel", "Func<IQueryable<HeroReadDbModel>, IQueryable<HeroReadModel>> Create() => HeroMapper.ProjectTo; var project = Create(); return project(Query).First();", "")]
    [InlineData("HeroReadModel", "Func<IQueryable<HeroReadDbModel>, IQueryable<HeroReadModel>> Create() => input => HeroMapper.ProjectTo(input); return Create()(Query).First();", "")]
    [InlineData("HeroReadModel", "Func<IQueryable<HeroReadDbModel>, IQueryable<HeroReadModel>> Create() => choice ? HeroMapper.ProjectTo : UnknownProjection.Create(); return Create()(Query).First();", "PEF022")]
    [InlineData("HeroReadModel", "var project = Task.FromResult<Func<IQueryable<HeroReadDbModel>, IQueryable<HeroReadModel>>>(HeroMapper.ProjectTo).GetAwaiter().GetResult(); return project(Query).First();", "")]
    [InlineData("HeroReadModel", "var project = Task.FromResult<Func<IQueryable<HeroReadDbModel>, IQueryable<HeroReadModel>>>(UnknownProjection.Create()).GetAwaiter().GetResult(); return project(Query).First();", "PEF022")]
    [InlineData("async Task<HeroReadModel>", "var project = await Task.FromResult<Func<IQueryable<HeroReadDbModel>, IQueryable<HeroReadModel>>>(HeroMapper.ProjectTo); return project(Query).First();", "")]
    [InlineData("HeroReadModel[]", "static HeroReadModel Keep(HeroReadModel item) => item; Func<HeroReadModel, HeroReadModel> Create() => Keep; return " + Sorted + ".AsEnumerable().Select(Create()).ToArray();", "")]
    [InlineData("HeroReadModel[]", "var query = " + Project + "; Action<int> Create() => item => query = " + Sorted + "; new List<int> { 0 }.ForEach(Create()); return query.ToArray();", "")]
    public async Task DelegateFactories(string type, string body, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) {{ {body} }}", expected, """
            internal static class UnknownProjection
            {
                public static Func<IQueryable<HeroReadDbModel>, IQueryable<HeroReadModel>> Create() =>
                    source => source.Select(item => new HeroReadModel());
            }
            """);
    }

    [Theory(DisplayName = "Control flow in a nested action preserves evidence for the independent returned query")]
    [InlineData("choice ? 1 : 0", Project, "PEF021")]
    [InlineData("choice ? 1 : 0", Sorted, "")]
    [InlineData("number.GetValueOrDefault() + 1", Sorted, "")]
    [InlineData("number ?? 0", Sorted, "")]
    [InlineData("Convert.ToInt32(choice && number.HasValue)", Sorted, "")]
    [InlineData("Convert.ToInt32(choice || number.HasValue)", Sorted, "")]
    [InlineData("number?.ToString().Length ?? 0", Sorted, "", false)]
    [InlineData("number switch { null => 0, _ => 1 }", Sorted, "", false)]
    [InlineData("number ?? throw new InvalidOperationException()", Project, "PEF021", false)]
    public async Task MaterializedActionWithControlFlow(string argument, string returnedQuery, string expected, bool compile = true)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice, int? number)
            {
                var query = {{returnedQuery}};
                var action = new[] { 0 }.AsQueryable().Select(_ => (Action)(() => Observe({{argument}}))).First();
                action();
                return query.ToArray();
            }

            private static void Observe(int value) => _ = value;
            """, expected, compile: compile);
    }

    [Theory(DisplayName = "Multicast removal preserves the effects of the remaining callbacks")]
    [InlineData("Action<List<HeroReadModel>> handlers = Observe; handlers += Reverse; handlers -= Reverse; handlers(items);", "")]
    [InlineData("Action<List<HeroReadModel>> handlers = Reverse; handlers += Observe; handlers -= Observe; handlers(items);", "PEF021")]
    [InlineData("Action<List<HeroReadModel>> reverse = Reverse; Action<List<HeroReadModel>> observe = Observe; var pair = observe + reverse; var handlers = pair + pair; handlers -= pair; handlers(items);", "PEF021")]
    [InlineData("Action<List<HeroReadModel>> handlers = Observe; handlers += ReverseInstance; handlers -= this.ReverseInstance; handlers(items);", "")]
    [InlineData("var other = new Adapter(context); Action<List<HeroReadModel>> handlers = Observe; handlers += ReverseInstance; handlers -= other.ReverseInstance; handlers(items);", "PEF021")]
    [InlineData("var other = new Adapter(context); Action<List<HeroReadModel>> handlers = Observe; handlers += other.ReverseInstance; handlers -= ReverseInstance; handlers(items);", "PEF021")]
    [InlineData("Action<List<HeroReadModel>> handlers = Reverse; handlers += Observe; handlers -= ReverseInstance; handlers(items);", "PEF021")]
    [InlineData("Action<List<HeroReadModel>> reverse = values => values.Reverse(); Action<List<HeroReadModel>> handlers = Observe; handlers += reverse; handlers -= reverse; handlers(items);", "")]
    [InlineData("void ReverseLocal(List<HeroReadModel> values) => values.Reverse(); Action<List<HeroReadModel>> handlers = Observe; handlers += ReverseLocal; handlers -= ReverseLocal; handlers(items);", "")]
    [InlineData("Action<List<HeroReadModel>>? none = null; Action<List<HeroReadModel>> handlers = Reverse; handlers -= none; handlers?.Invoke(items);", "PEF021")]
    [InlineData("Action<List<HeroReadModel>>? none = null; Action<List<HeroReadModel>> handlers = Observe; handlers -= none; handlers?.Invoke(items);", "")]
    [InlineData("static void Insert(List<HeroReadModel> values) => values.Add(new()); Action<List<HeroReadModel>>? handlers = Observe; for (var i = 0; i < 2; i++) handlers += Insert; handlers -= Insert; handlers?.Invoke(items);", "PEF021,PEF022")]
    [InlineData("static void Insert(List<HeroReadModel> values) => values.Add(new()); Action<List<HeroReadModel>>? handlers = Observe; for (var i = 0; i < 2; i++) handlers += Insert; handlers?.Invoke(items);", "PEF021,PEF022")]
    public async Task MulticastRemoval(string body, string expected)
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read()
            {
                var items = {{Sorted}}.ToList();
                {{body}}
                return items;
            }
            private static void Observe(List<HeroReadModel> values) => _ = values.Count;
            private static void Reverse(List<HeroReadModel> values) => values.Reverse();
            private void ReverseInstance(List<HeroReadModel> values) => values.Reverse();
            """, expected);
    }

    [Theory(DisplayName = "Removing a reduced extension delegate respects the captured receiver")]
    [InlineData("reverse", "")]
    [InlineData("other.Reverse", "PEF021")]
    public async Task ReducedDelegateRemoval(string removed, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                IEnumerable<HeroReadModel> original = {{Sorted}}.ToArray();
                IEnumerable<HeroReadModel> other = new[] { new HeroReadModel() };
                Func<IEnumerable<HeroReadModel>> keep = () => original;
                Func<IEnumerable<HeroReadModel>> reverse = original.Reverse;
                var handlers = keep + reverse;
                handlers -= {{removed}};
                return handlers!().ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Removing an unbound extension delegate compares the static methods")]
    [InlineData("Enumerable.Reverse", "")]
    [InlineData("Enumerable.AsEnumerable", "PEF021")]
    public async Task UnboundExtensionDelegateRemoval(string removed, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                IEnumerable<HeroReadModel> original = {{Sorted}}.ToArray();
                Func<IEnumerable<HeroReadModel>, IEnumerable<HeroReadModel>> keep = values => values;
                var handlers = keep + Enumerable.Reverse;
                handlers -= {{removed}};
                return handlers!(original).ToArray();
            }
            """, expected);
    }

    [Fact(DisplayName = "Awaiting a delegate factory preserves the mapper target")]
    public async Task AsynchronousDelegateFactory()
    {
        await AnalyzeAsync("""
            public async Task<HeroReadModel> Read(bool choice)
            {
                async Task<Func<IQueryable<HeroReadDbModel>, IQueryable<HeroReadModel>>> Create()
                {
                    await Task.Yield();
                    return HeroMapper.ProjectTo;
                }

                var project = await Create().ConfigureAwait(false);
                return project(Query).First();
            }
            """, "");
    }

    [Theory(DisplayName = "A collection mutation through a method group follows the bound receiver or argument")]
    [InlineData("Action<HeroReadModel> add = list.Add; add(new());", "PEF021,PEF022", false)]
    [InlineData("Action reverse = list.Reverse; reverse();", "PEF021", false)]
    [InlineData("var alias = list; Action<HeroReadModel> add = alias.Add; alias = []; add(new());", "PEF021,PEF022", false)]
    [InlineData("var separate = new List<HeroReadModel>(); Action<HeroReadModel> add = separate.Add; add(new());", "", false)]
    [InlineData("Action<HeroReadModel[], HeroReadModel> fill = Array.Fill; fill(array, new());", "PEF021,PEF022", true)]
    public async Task DelegateCollectionMutation(string statement, string expected, bool useArray)
    {
        await AnalyzeAsync($$"""
            public IEnumerable<HeroReadModel> Read(bool choice)
            {
                var list = {{Sorted}}.ToList();
                var array = list.ToArray();
                {{statement}}
                return {{(useArray ? "array" : "list")}};
            }
            """, expected);
    }

    [Theory(DisplayName = "Local functions propagate ref writes and mutations to aliased collections")]
    [InlineData("void Change(ref List<HeroReadModel> items) => items.Add(new()); Change(ref list); return alias;", "PEF021,PEF022")]
    [InlineData("void Change(ref List<HeroReadModel> items) => items.Reverse(); Change(ref list); return alias;", "PEF021")]
    [InlineData("void Change(ref List<HeroReadModel> items) => GC.KeepAlive(items); Change(ref list); return list;", "")]
    [InlineData("void Change(ref List<HeroReadModel> items) => items = [new()]; Change(ref list); return alias;", "")]
    [InlineData("void Change(ref List<HeroReadModel> items) => items = [new()]; Change(ref list); return list;", "PEF021,PEF022")]
    [InlineData("void Change(out List<HeroReadModel> items) => items = " + Sorted + ".ToList(); Change(out list); return list;", "")]
    [InlineData("int Reset() { list = []; return 1; } void Change(ref List<HeroReadModel> items, int count) => items.Add(new()); Change(ref list, Reset()); return alias;", "")]
    [InlineData("void Change(out List<HeroReadModel> items) { items = []; items.Add(new()); } Change(out list); return alias;", "")]
    public async Task ByReferenceArguments(string statements, string expected)
    {
        await AnalyzeAsync($"public List<HeroReadModel> Read(bool choice) {{ var list = {Sorted}.ToList(); var alias = list; {statements} }}", expected);
    }

    [Theory(DisplayName = "Ref locals share storage with the variables they reference")]
    [InlineData("ref var alias = ref query; alias = " + Project + "; return query.ToArray();", "PEF021")]
    [InlineData("ref var alias = ref query; query = " + Project + "; return alias.ToArray();", "PEF021")]
    [InlineData("ref var alias = ref query; var other = query; alias = ref other; alias = " + Project + "; return query.ToArray();", "")]
    [InlineData("ref var alias = ref query; ref var second = ref alias; second = " + Project + "; return query.ToArray();", "PEF021")]
    [InlineData("var other = query; ref var alias = ref (choice ? ref query : ref other); alias = " + Project + "; return query.ToArray();", "PEF021")]
    [InlineData("var other = query; ref var alias = ref query; if (choice) alias = ref other; alias = " + Project + "; return query.ToArray();", "PEF021")]
    [InlineData("ref var alias = ref query; void Change(ref IQueryable<HeroReadModel> value) => value = " + Project + "; Change(ref alias); return query.ToArray();", "PEF021")]
    public async Task RefLocals(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var query = {Sorted}; {statements} }}", expected);
    }

    [Theory(DisplayName = "By-reference parameters share live caller storage")]
    [InlineData(Sorted, "void Reset(ref IQueryable<HeroReadModel> first, ref IQueryable<HeroReadModel> second) => first = " + Project
        + "; Reset(ref query, ref query); return query.ToArray();", "PEF021")]
    [InlineData(Sorted, "IQueryable<HeroReadModel> Reset(ref IQueryable<HeroReadModel> first, ref IQueryable<HeroReadModel> second) { first = "
        + Project + "; return second; } return Reset(ref query, ref query).ToArray();", "PEF021")]
    [InlineData(Project, "IQueryable<HeroReadModel> Reset(ref IQueryable<HeroReadModel> first, ref IQueryable<HeroReadModel> second) { first = "
        + Sorted + "; return second; } return Reset(ref query, ref query).ToArray();", "")]
    [InlineData(Sorted, "ref var alias = ref query; void Reset(out IQueryable<HeroReadModel> first, ref IQueryable<HeroReadModel> second) => first = "
        + Project + "; Reset(out alias, ref query); return query.ToArray();", "PEF021")]
    [InlineData(Sorted, "var other = query; void Reset(ref IQueryable<HeroReadModel> first, ref IQueryable<HeroReadModel> second) => first = "
        + Project + "; Reset(ref other, ref query); return query.ToArray();", "")]
    public async Task SharedRefParameters(string initial, string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var query = {initial}; {statements} }}", expected);
    }

    [Theory(DisplayName = "By-reference assignments update the field that owns the returned query")]
    [InlineData(Sorted, Project, "ref", "holder.Query", "PEF021")]
    [InlineData(Project, Sorted, "ref", "holder.Query", "")]
    [InlineData(Sorted, Project, "out", "holder.Query", "PEF021")]
    [InlineData(Project, Sorted, "out", "holder.Query", "")]
    [InlineData(Sorted, Project, "ref", "Holder.Shared", "PEF021")]
    [InlineData(Project, Sorted, "out", "Holder.Shared", "")]
    public async Task ByReferenceField(string initial, string replacement, string passingMode, string storage, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var holder = new Holder();
                {{storage}} = {{initial}};
                void Replace({{passingMode}} IQueryable<HeroReadModel> value) => value = {{replacement}};
                Replace({{passingMode}} {{storage}});
                return {{storage}}.ToArray();
            }
            """, expected, """
            internal sealed class Holder
            {
                internal IQueryable<HeroReadModel> Query = null!;
                internal static IQueryable<HeroReadModel> Shared = null!;
            }
            """);
    }

    [Fact(DisplayName = "A ref field argument keeps the receiver evaluated before a later argument")]
    public async Task ByReferenceFieldReceiverEvaluation()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var holder = new Holder { Query = {{Sorted}} };
                var original = holder;
                var other = new Holder { Query = {{Sorted}} };
                int Reassign() { holder = other; return 0; }
                void Replace(ref IQueryable<HeroReadModel> value, int ignored) => value = {{Project}};
                Replace(ref holder.Query, Reassign());
                return original.Query.ToArray();
            }
            """, "PEF021", """
            internal sealed class Holder
            {
                internal IQueryable<HeroReadModel> Query = null!;
            }
            """);
    }

    [Fact(DisplayName = "An opaque ref field write invalidates evidence for the previous field value")]
    public async Task OpaqueByReferenceField()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var holder = new Holder { Query = {{Sorted}} };
                _ = System.Threading.Interlocked.Exchange(ref holder.Query, new HeroReadModel[] { new() }.AsQueryable());
                return holder.Query.ToArray();
            }
            """, "PEF021,PEF022", """
            internal sealed class Holder
            {
                internal IQueryable<HeroReadModel> Query = null!;
            }
            """);
    }

    [Theory(DisplayName = "Variable argument calls preserve the effects of their bound reference arguments")]
    [InlineData("Replace(ref query, __arglist(1));", "PEF021")]
    [InlineData("Sample.External.Operations.Use(ref unrelated, __arglist(1));", "")]
    [InlineData("Sample.External.Operations.Use(ref query, __arglist(1));", "PEF021,PEF022")]
    public async Task BoundReferenceArgumentsInVarargCalls(string statement, string expected)
    {
        var external = PersistenceWorkspace.CompileReference("Sample.External", """
            namespace Sample.External;
            public static class Operations
            {
                public static void Use(ref System.Linq.IQueryable value, __arglist) { value = null!; }
            }
            """);
        await AnalyzeAsync($$"""
            private void Replace(ref IQueryable value, __arglist) => value = {{Project}};

            public HeroReadModel[] Read()
            {
                IQueryable query = {{Sorted}};
                IQueryable unrelated = Array.Empty<int>().AsQueryable();
                {{statement}}
                return ((IQueryable<HeroReadModel>)query).ToArray();
            }
            """, expected, references: external);
    }

    [Theory(DisplayName = "A write through untracked tuple storage preserves independent query evidence")]
    [InlineData(Sorted, "")]
    [InlineData(Project, "PEF021")]
    public async Task OpaqueTupleStorage(string returnedQuery, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var query = {{returnedQuery}};
                try
                {
                    System.Runtime.CompilerServices.Unsafe.NullRef<(IQueryable<HeroReadModel> Values, int Count)>() = ({{Sorted}}, 1);
                }
                catch (NullReferenceException) { }
                return query.ToArray();
            }
            """, expected);
    }

    [Fact(DisplayName = "A ref local shares its field's query evidence after writing through the alias")]
    public async Task ReferenceFieldLocalAlias()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var holder = new Holder { Query = {{Sorted}} };
                ref var alias = ref holder.Query;
                alias = {{Project}};
                return holder.Query.ToArray();
            }
            """, "PEF021", """
            internal sealed class Holder
            {
                internal IQueryable<HeroReadModel> Query = null!;
            }
            """);
    }

    [Theory(DisplayName = "Local ref returns preserve the caller's storage identity")]
    [InlineData("ref var alias = ref Identity(ref query); alias = " + Project + "; return query.ToArray();", "PEF021")]
    [InlineData("Identity(ref query) = " + Project + "; return query.ToArray();", "PEF021")]
    [InlineData("var other = query; ref var alias = ref Identity(ref other); alias = " + Project + "; return query.ToArray();", "")]
    [InlineData("ref IQueryable<HeroReadModel> Forward(ref IQueryable<HeroReadModel> value) => ref Identity(ref value); ref var alias = ref Forward(ref query); alias = " + Project + "; return query.ToArray();", "PEF021")]
    [InlineData("var other = query; ref IQueryable<HeroReadModel> Pick(ref IQueryable<HeroReadModel> first, ref IQueryable<HeroReadModel> second) => ref (choice ? ref first : ref second); ref var alias = ref Pick(ref query, ref other); alias = " + Project + "; return query.ToArray();", "PEF021")]
    public async Task LocalRefReturn(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                ref IQueryable<HeroReadModel> Identity(ref IQueryable<HeroReadModel> value) => ref value;
                {{statements}}
            }
            """, expected);
    }

    [Theory(DisplayName = "Query inputs are evaluated before arguments that reassign or mutate the source")]
    [InlineData(Project, "query = " + Sorted, "query.Take(Prepare()).ToArray()", "PEF021")]
    [InlineData(Sorted, "query = " + Project, "query.Take(Prepare()).ToArray()", "")]
    [InlineData(Project, "query = " + Sorted, "Queryable.Take(source: query, count: Prepare()).ToArray()", "PEF021")]
    [InlineData(Project, "query = " + Sorted, "Queryable.Take(count: Prepare(), source: query).ToArray()", "")]
    [InlineData(Sorted + ".ToList()", "query.Add(new())", "query.Take(Prepare()).ToArray()", "PEF021,PEF022")]
    [InlineData(Sorted, "query = " + Project, "new List<HeroReadModel>(query.Take(Prepare())).ToArray()", "")]
    public async Task ArgumentOrder(string initial, string argument, string expression, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{initial}};
                int Prepare() { {{argument}}; return 1; }
                return {{expression}};
            }
            """, expected);
    }

    [Theory(DisplayName = "Synchronous collection callbacks propagate possible captured writes")]
    [InlineData("new List<int> { 0 }.ForEach(_ => query = " + Project + ");", "PEF021")]
    [InlineData("new List<int>().ForEach(_ => query = " + Project + ");", "")]
    [InlineData("System.Array.ForEach(new[] { 0 }, _ => query = " + Project + ");", "PEF021")]
    [InlineData("_ = new[] { 0 }.Any(_ => { query = " + Project + "; return true; });", "PEF021")]
    [InlineData("_ = new[] { 0 }.Where(_ => { query = " + Project + "; return true; });", "")]
    [InlineData("void Reset(int item) => query = " + Project + "; new List<int> { 0 }.ForEach(Reset);", "PEF021")]
    [InlineData("Action<int> act = choice ? _ => query = " + Project + " : Console.WriteLine; new List<int> { 0 }.ForEach(act);", "PEF021")]
    [InlineData("new List<int> { 0 }.ForEach(Console.WriteLine);", "")]
    [InlineData("var next = query; new List<int> { 0, 1 }.ForEach(_ => { query = next; next = " + Project + "; });", "PEF021")]
    public async Task SynchronousCallbacks(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var query = {Sorted}; {statements} return query.ToArray(); }}", expected);
    }

    [Theory(DisplayName = "Concurrent dictionary factories update captured values and return query evidence")]
    [InlineData(Sorted, "_ = new ConcurrentDictionary<int, int>().GetOrAdd(0, _ => { query = " + Project + "; return 0; });", "PEF021")]
    [InlineData(Project, "_ = new ConcurrentDictionary<int, int>().GetOrAdd(0, _ => { query = " + Sorted + "; return 0; });", "")]
    [InlineData(Sorted, "_ = new ConcurrentDictionary<IQueryable<HeroReadModel>, int>().GetOrAdd(" + Project
        + ", key => { query = key; return 0; });", "PEF021")]
    [InlineData(Sorted, "_ = new ConcurrentDictionary<int, int>().GetOrAdd(factoryArgument: " + Project
        + ", valueFactory: (_, input) => { query = input; return 0; }, key: 0);", "PEF021")]
    [InlineData(Sorted, "try { _ = new ConcurrentDictionary<int, int>().GetOrAdd(0, _ => { query = " + Project
        + "; throw new InvalidOperationException(); }); } catch (InvalidOperationException) { return query.ToArray(); } query = " + Sorted + ";", "PEF021")]
    [InlineData(Project, "query = new ConcurrentDictionary<int, IQueryable<HeroReadModel>>().GetOrAdd(0, _ => " + Sorted + ");", "")]
    [InlineData(Sorted, "var cache = new ConcurrentDictionary<int, int>(); _ = cache.GetOrAdd(0, _ => { query = " + Project + "; return 0; });", "PEF021")]
    [InlineData(Project, "_ = new ConcurrentDictionary<int, int> { [0] = 0 }.GetOrAdd(0, _ => { query = "
        + Sorted + "; return 0; });", "PEF021")]
    [InlineData(Project, "_ = new ConcurrentDictionary<int, int>(new[] { new KeyValuePair<int, int>(0, 0) }).GetOrAdd(0, _ => { query = "
        + Sorted + "; return 0; });", "PEF021")]
    [InlineData(Sorted, "var next = query; var cache = new ConcurrentDictionary<int, int>(); _ = cache.GetOrAdd(0, _ => { query = next; next = "
        + Project + "; return 0; });", "")]
    [InlineData(Sorted, "Func<int, int> value = _ => { query = " + Project
        + "; return 0; }; _ = new ConcurrentDictionary<int, Func<int, int>>().GetOrAdd(0, value);", "")]
    [InlineData(Sorted, "var cache = new ConcurrentDictionary<int, int>(); Func<int, Func<int, int>, int> read = cache.GetOrAdd; _ = read(0, _ => { query = "
        + Project + "; return 0; });", "PEF021")]
    [InlineData(Sorted, "_ = new UnrelatedCache().GetOrAdd(0, _ => { query = " + Project + "; return 0; });", "")]
    public async Task ConcurrentDictionaryFactories(string initial, string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var query = {{initial}};
                {{statements}}
                return query.ToArray();
            }
            """, expected, """
            internal sealed class UnrelatedCache
            {
                public int GetOrAdd(int key, Func<int, int> valueFactory) => key;
            }
            """);
    }

    [Theory(DisplayName = "Concurrent dictionary updates follow the applicable value factories")]
    [InlineData(Sorted, "_ = new ConcurrentDictionary<int, int>().AddOrUpdate(0, _ => { query = " + Project
        + "; return 0; }, (_, old) => old);", "PEF021")]
    [InlineData(Sorted, "_ = new ConcurrentDictionary<int, int>().AddOrUpdate(0, _ => 0, (_, old) => { query = " + Project
        + "; return old; });", "")]
    [InlineData(Sorted, "var cache = new ConcurrentDictionary<int, int> { [0] = 0 }; _ = cache.AddOrUpdate(0, 0, (_, old) => { query = "
        + Project + "; return old; });", "PEF021")]
    [InlineData(Sorted, "var cache = new ConcurrentDictionary<int, int>(); _ = cache.AddOrUpdate(key: 0, factoryArgument: " + Project
        + ", addValueFactory: (_, input) => { query = input; return 0; }, updateValueFactory: (_, old, input) => { query = input; return old; });", "PEF021")]
    [InlineData(Project, "query = new ConcurrentDictionary<int, IQueryable<HeroReadModel>>().AddOrUpdate(0, " + Sorted
        + ", (_, _) => " + Project + ");", "")]
    [InlineData(Project, "var cache = new ConcurrentDictionary<int, int>(); _ = cache.AddOrUpdate(0, _ => { query = " + Sorted
        + "; return 0; }, (_, old) => { query = " + Sorted + "; return old; });", "")]
    [InlineData(Sorted, "try { var cache = new ConcurrentDictionary<int, int> { [0] = 0 }; _ = cache.AddOrUpdate(0, 0, (_, old) => { query = "
        + Project + "; throw new InvalidOperationException(); }); } catch (InvalidOperationException) { return query.ToArray(); } query = " + Sorted
        + ";", "PEF021")]
    public async Task ConcurrentDictionaryUpdates(string initial, string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var query = {{initial}};
                {{statements}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Concurrent dictionary value factories preserve evidence from stored values")]
    [InlineData("var cache = new ConcurrentDictionary<int, IQueryable<HeroReadModel>> { [0] = sorted };",
        "cache.AddOrUpdate(0, sorted, (_, old) => old)", "")]
    [InlineData("var cache = new ConcurrentDictionary<int, IQueryable<HeroReadModel>>(); cache[0] = sorted;",
        "cache.AddOrUpdate(key: 0, factoryArgument: sorted, addValueFactory: (_, input) => input, updateValueFactory: (_, old, _) => old)", "")]
    [InlineData("var cache = new ConcurrentDictionary<int, IQueryable<HeroReadModel>>(); cache.TryAdd(0, sorted);",
        "cache.AddOrUpdate(0, sorted, (_, old) => old)", "")]
    [InlineData("var cache = new ConcurrentDictionary<int, IQueryable<HeroReadModel>>(); _ = cache.GetOrAdd(0, _ => sorted);",
        "cache.AddOrUpdate(0, sorted, (_, old) => old)", "")]
    [InlineData("var cache = new ConcurrentDictionary<int, IQueryable<HeroReadModel>> { [0] = sorted }; var changed = false;",
        "cache.AddOrUpdate(0, sorted, (_, old) => { if (!changed) { changed = true; cache[0] = " + Project + "; } return old; })",
        "PEF021")]
    [InlineData("var cache = new ConcurrentDictionary<int, IQueryable<HeroReadModel>> { [0] = " + Project + " };",
        "cache.AddOrUpdate(0, sorted, (_, old) => old)", "PEF021")]
    [InlineData("var cache = new ConcurrentDictionary<int, IQueryable<HeroReadModel>> { [0] = sorted }; cache.TryUpdate(0, " + Project + ", sorted);",
        "cache.AddOrUpdate(0, sorted, (_, old) => old)", "PEF021")]
    [InlineData("var cache = new ConcurrentDictionary<int, IQueryable<HeroReadModel>> { [0] = sorted }; Sample.External.Cache.Change(cache);",
        "cache.AddOrUpdate(0, sorted, (_, old) => old)", "PEF021,PEF022")]
    [InlineData("var cache = external; cache[0] = sorted;",
        "cache.AddOrUpdate(0, sorted, (_, old) => old)", "PEF021,PEF022")]
    public async Task ConcurrentDictionaryStoredValues(string statements, string result, string expected)
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            using System.Collections.Concurrent;
            namespace Sample.External;
            public static class Cache
            {
                public static void Change<T>(ConcurrentDictionary<int, T> values) { }
            }
            """);
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(ConcurrentDictionary<int, IQueryable<HeroReadModel>> external)
            {
                var sorted = {{Sorted}};
                {{statements}}
                return {{result}}.ToArray();
            }
            """, expected, references: reference);
    }

    [Theory(DisplayName = "Span replacement observes equality callbacks and their actual operands")]
    [InlineData("new[] { new Touch() }.AsSpan().Replace(new Touch(), new Touch());", "Holder.Model.SortKey++;", "PEF021")]
    [InlineData("new[] { new Touch() }.AsSpan().Replace(new Touch { Model = items[0] }, new Touch());",
        "if (Model is { } model) model.SortKey++;", "PEF021")]
    [InlineData("new[] { new Touch() }.AsSpan().Replace(new Touch(), new Touch { Model = items[0] });",
        "if (Model is { } model) model.SortKey++;", "")]
    [InlineData("new[] { new Touch() }.AsSpan().Replace(null!, new Touch());", "Holder.Model.SortKey++;", "")]
    [InlineData("Span<Touch>.Empty.Replace(new Touch(), new Touch());", "Holder.Model.SortKey++;", "")]
    [InlineData("new[] { new Touch { Model = items[0] } }.AsSpan().Replace(new Touch(), new Touch(), comparer: null);",
        "if (Model is { } model) model.SortKey++;", "PEF021")]
    [InlineData("new[] { new Touch() }.AsSpan().Replace(null!, new Touch(), EqualityComparer<Touch>.Create((_, _) => { items[0].SortKey++; return false; }));",
        "", "PEF021")]
    [InlineData("new[] { new Touch() }.AsSpan().Replace(new Touch(), new Touch(), EqualityComparer<Touch>.Create((_, _) => false));",
        "Holder.Model.SortKey++;", "")]
    [InlineData("new[] { new int[1] }.AsSpan().Replace(new int[1], new int[1], comparer: null);", "Holder.Model.SortKey++;", "")]
    [InlineData("((ReadOnlySpan<Touch>)new[] { new Touch() }).Replace(new Touch[1], new Touch { Model = items[0] }, new Touch());",
        "if (Model is { } model) model.SortKey++;", "PEF021")]
    [InlineData("try { ((ReadOnlySpan<Touch>)new[] { new Touch() }).Replace(Span<Touch>.Empty, new Touch(), new Touch()); } catch (ArgumentException) { }",
        "Holder.Model.SortKey++;", "")]
    [InlineData("try { new[] { new Touch() }.AsSpan().Replace(new Touch(), new Touch()); } catch (InvalidOperationException) { return items; } return "
        + Sorted + ".ToArray();", "if (Holder.Model.SortKey >= 0) { Holder.Model.SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    public async Task SpanReplacementEquality(string statements, string equality, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                Holder.Model = items[0];
                {{statements}}
                return items;
            }
            """, expected, $$"""
            internal static class Holder { internal static HeroReadModel Model = null!; }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed class Touch : IEquatable<Touch>
            {
                public HeroReadModel? Model { get; init; }
                public bool Equals(Touch? other) { {{equality}} return false; }
            }
            """);
    }

    [Theory(DisplayName = "String creation invokes the buffer action at most once with the supplied state")]
    [InlineData(Sorted, "_ = string.Create(1, 0, (buffer, _) => { query = " + Project + "; buffer[0] = 'x'; });", "PEF021")]
    [InlineData(Sorted, "_ = string.Create(action: (buffer, value) => { query = value; buffer[0] = 'x'; }, state: " + Project
        + ", length: 1);", "PEF021")]
    [InlineData(Sorted, "_ = string.Create(0, 0, (_, _) => query = " + Project + ");", "")]
    [InlineData(Sorted, "try { _ = string.Create(-1, 0, (_, _) => query = " + Project + "); } catch (ArgumentOutOfRangeException) { }", "")]
    [InlineData(Project, "_ = string.Create(length, " + Sorted + ", (buffer, value) => { query = value; buffer[0] = 'x'; });", "PEF021")]
    [InlineData(Sorted, "var next = query; _ = string.Create(length, 0, (buffer, _) => { query = next; next = "
        + Project + "; buffer[0] = 'x'; });", "")]
    [InlineData(Sorted, "try { _ = string.Create(1, 0, (_, _) => { query = " + Project
        + "; throw new InvalidOperationException(); }); } catch (InvalidOperationException) { return query.ToArray(); } query = " + Sorted
        + ";", "PEF021")]
    [InlineData(Sorted, "Func<int, int, System.Buffers.SpanAction<char, int>, string> create = string.Create; _ = create(1, 0, (buffer, _) => { query = "
        + Project + "; buffer[0] = 'x'; });", "PEF021")]
    [InlineData(Sorted, "_ = string.Create(null, $\"{length}\");", "")]
    public async Task StringCreationCallback(string initial, string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(int length)
            {
                var query = {{initial}};
                {{statements}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Priority queue operations observe stored ordering comparers when a heap comparison can run")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.Enqueue(0, 0);", "")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.Enqueue(0, 0); queue.Enqueue(1, 1);", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.Enqueue(0, 0); queue.Clear(); queue.Enqueue(1, 1);", "")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); _ = queue.EnqueueDequeue(0, 0);", "")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.Enqueue(0, 0); _ = queue.EnqueueDequeue(1, 1);", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.Enqueue(0, 0); _ = queue.DequeueEnqueue(1, 1);", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(new[] { (0, 0), (1, 1) }, comparer);", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(new[] { (0, 0) }, comparer); queue.EnqueueRange(new[] { (1, 1) });", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.EnqueueRange(new[] { 0 }, 1);", "")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.EnqueueRange(new[] { 0, 1 }, 1);", "")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.Enqueue(0, 0); queue.EnqueueRange(new[] { 1 }, 1);", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.Enqueue(0, 0); _ = queue.TryDequeue(out _, out _); queue.Enqueue(1, 1);", "")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.Enqueue(0, 0); _ = queue.TryPeek(out _, out _);", "")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.EnqueueRange(Array.Empty<(int, int)>());", "")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.Enqueue(0, 0); _ = queue.Remove(0, out _, out _);", "")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); _ = queue.Remove(0, out _, out _); _ = queue.TryDequeue(out _, out _);", "")]
    [InlineData("var queue = new PriorityQueue<int, int>(new[] { (0, 0), (1, 1), (2, 2) }, comparer); _ = queue.Dequeue();", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(new[] { (0, 0), (1, 1), (2, 2) }, comparer); _ = queue.DequeueEnqueue(4, 4);",
        "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); configure(queue); queue.Enqueue(0, 0);", "PEF021")]
    [InlineData("external.Enqueue(0, 0); _ = external.TryDequeue(out _, out _);", "")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.Enqueue(0, 0); queue.EnqueueRange(new[] { (1, 1), (2, 2) });",
        "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(externalItems, comparer); queue.Enqueue(0, 0);", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.EnqueueRange(new[] { (0, 0), (1, 1) });", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.EnqueueRange(externalItems);", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); configure(queue); _ = queue.TryDequeue(out _, out _);", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); configure(queue); _ = queue.EnqueueDequeue(0, 0);", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); configure(queue); _ = queue.Remove(0, out _, out _);", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.Enqueue(0, 0); queue.Enqueue(1, 1); items = "
        + Sorted + ".ToArray(); _ = queue.Remove(0, out _, out _);", "PEF021")]
    public async Task PriorityQueueComparers(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(Action<PriorityQueue<int, int>> configure, PriorityQueue<int, int> external, IEnumerable<(int, int)> externalItems)
            {
                var items = {{Sorted}}.ToArray();
                var comparer = Comparer<int>.Create((left, right) => { items[0].SortKey = int.MaxValue; return left.CompareTo(right); });
                {{statements}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Priority queue callbacks receive the new priority and the stored priority")]
    [InlineData("query = left;", "PEF021")]
    [InlineData("query = right;", "")]
    [InlineData("query = left; throw new InvalidOperationException();", "PEF021")]
    public async Task PriorityQueueComparerPriorities(string callback, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var query = {{Sorted}};
                var comparer = Comparer<IQueryable<HeroReadModel>>.Create((left, right) =>
                {
                    {{callback}}
                    return 0;
                });
                var queue = new PriorityQueue<IQueryable<HeroReadModel>, IQueryable<HeroReadModel>>(comparer);
                queue.Enqueue({{Project}}, query);
                try
                {
                    queue.Enqueue(query, {{Project}});
                }
                catch (InvalidOperationException)
                {
                    return query.ToArray();
                }
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Priority queues use the priority type's default comparer")]
    [InlineData("new Touch(items[0])", "new Touch(null)", "")]
    [InlineData("new Touch(null)", "new Touch(items[0])", "PEF021")]
    public async Task PriorityQueueDefaultComparer(string existing, string incoming, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var queue = new PriorityQueue<int, Touch>();
                queue.Enqueue(0, {{existing}});
                queue.Enqueue(1, {{incoming}});
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed record Touch(HeroReadModel? Model) : IComparable<Touch>
            {
                public int CompareTo(Touch? other)
                {
                    if (Model is { } model) model.SortKey++;
                    return 0;
                }
            }
            """);
    }

    [Fact(DisplayName = "Priority queues support explicit comparers on array priorities")]
    public async Task PriorityQueueArrayPriority()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var comparer = Comparer<int[]>.Create((_, _) => { items[0].SortKey++; return 0; });
                var queue = new PriorityQueue<int, int[]>(comparer);
                queue.Enqueue(0, new int[1]);
                queue.Enqueue(1, new int[1]);
                return items;
            }
            """, "PEF021", "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Fact(DisplayName = "Priority queues invoke only the comparer for their priority type")]
    public async Task PriorityQueueComparerContract()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var queue = new PriorityQueue<int, int>(new DualComparer(items[0]));
                queue.Enqueue(0, 0);
                queue.Enqueue(1, 1);
                return items;
            }
            """, "", """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed class DualComparer(HeroReadModel model) : IComparer<int>, IComparer<string>
            {
                int IComparer<int>.Compare(int left, int right) => left.CompareTo(right);
                int IComparer<string>.Compare(string? left, string? right) { model.SortKey++; return 0; }
            }
            """);
    }

    [Theory(DisplayName = "Priority queue removal uses equality on the searched and stored elements")]
    [InlineData("queue.Enqueue(new Touch(), 0); _ = queue.Remove(new Touch(), out _, out _);", "Holder.Model.SortKey++;", "PEF021")]
    [InlineData("_ = queue.Remove(new Touch(), out _, out _);", "Holder.Model.SortKey++;", "")]
    [InlineData("queue.Enqueue(new Touch(), 0); _ = queue.Remove(new Touch { Model = items[0] }, out _, out _);",
        "if (Model is { } item) item.SortKey++;", "PEF021")]
    [InlineData("queue.Enqueue(new Touch { Model = items[0] }, 0); _ = queue.Remove(new Touch(), out _, out _);",
        "if (other?.Model is { } item) item.SortKey++;", "PEF021")]
    [InlineData("queue.Enqueue(new Touch { Model = items[0] }, 0); _ = queue.Remove(new Touch(), out _, out _);",
        "if (Model is { } item) item.SortKey++;", "")]
    [InlineData("queue.EnqueueRange(new[] { (new Touch { Model = items[0] }, 0) }); _ = queue.Remove(new Touch(), out _, out _);",
        "if (other?.Model is { } item) item.SortKey++;", "PEF021")]
    [InlineData("queue.EnqueueRange(new[] { new Touch { Model = items[0] } }, 0); _ = queue.Remove(new Touch(), out _, out _);",
        "if (other?.Model is { } item) item.SortKey++;", "PEF021")]
    [InlineData("queue = new(new[] { (new Touch { Model = items[0] }, 0) }); _ = queue.Remove(new Touch(), out _, out _);",
        "if (other?.Model is { } item) item.SortKey++;", "PEF021")]
    [InlineData("queue.Enqueue(new Touch { Model = items[0] }, 0); _ = queue.Remove(null!, out _, out _, EqualityComparer<Touch>.Create((left, right) =>"
        + " { if (right?.Model is { } item) item.SortKey++; return false; }));", "", "PEF021")]
    [InlineData("queue.Enqueue(new Touch(), 0); _ = queue.Remove(null!, out _, out _);", "Holder.Model.SortKey++;", "")]
    [InlineData("queue.Enqueue(null!, 0); _ = queue.Remove(new Touch(), out _, out _);", "Holder.Model.SortKey++;", "")]
    [InlineData("queue.Enqueue(null!, 0); populate(queue); _ = queue.Remove(new Touch(), out _, out _);", "Holder.Model.SortKey++;", "PEF021")]
    [InlineData("queue.Enqueue(new Touch(), 0); queue.Clear(); _ = queue.Remove(new Touch(), out _, out _);",
        "Holder.Model.SortKey++;", "")]
    [InlineData("queue.Enqueue(new Touch(), 0); try { _ = queue.Remove(new Touch(), out _, out _); } catch (InvalidOperationException) { return items; }"
        + " return " + Sorted + ".ToArray();",
        "if (Holder.Model.SortKey >= 0) { Holder.Model.SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    public async Task PriorityQueueRemovalEquality(string statements, string equality, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(Action<PriorityQueue<Touch, int>> populate)
            {
                var items = {{Sorted}}.ToArray();
                Holder.Model = items[0];
                var queue = new PriorityQueue<Touch, int>();
                {{statements}}
                return items;
            }
            """, expected, $$"""
            internal static class Holder { internal static HeroReadModel Model = null!; }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed class Touch : IEquatable<Touch>
            {
                public HeroReadModel? Model { get; init; }
                public bool Equals(Touch? other) { {{equality}} return false; }
            }
            """);
    }

    [Fact(DisplayName = "Priority queue removal uses an explicit comparer for array elements")]
    public async Task PriorityQueueRemovalEqualityArray()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var queue = new PriorityQueue<int[], int>();
                queue.Enqueue([0], 0);
                _ = queue.Remove([0], out _, out _, EqualityComparer<int[]>.Create((_, _) => { items[0].SortKey++; return false; }));
                return items;
            }
            """, "PEF021", "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "LazyInitializer runs the default constructor only when initialization is needed")]
    [InlineData("Touch? target = null; _ = System.Threading.LazyInitializer.EnsureInitialized(ref target);", "PEF021")]
    [InlineData("Touch? target = new Touch(0); _ = System.Threading.LazyInitializer.EnsureInitialized(ref target);", "")]
    [InlineData("_ = System.Threading.LazyInitializer.EnsureInitialized(ref input);", "PEF021")]
    [InlineData("_ = System.Threading.LazyInitializer.EnsureInitialized(ref external);", "")]
    [InlineData("Touch? target = null; Holder.Model = new HeroReadModel(); _ = System.Threading.LazyInitializer.EnsureInitialized(ref target);"
        + " Holder.Model = items[0]; _ = System.Threading.LazyInitializer.EnsureInitialized(ref target);", "")]
    [InlineData("Touch? target = null; var initialized = false; object? sync = null;"
        + " _ = System.Threading.LazyInitializer.EnsureInitialized(ref target, ref initialized, ref sync);", "PEF021")]
    [InlineData("Touch? target = null; var initialized = true; object? sync = null;"
        + " _ = System.Threading.LazyInitializer.EnsureInitialized(ref target, ref initialized, ref sync);", "")]
    public async Task LazyInitializerDefaultConstructor(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read<T>(Touch? input, T? external) where T : class
            {
                var items = {{Sorted}}.ToArray();
                Holder.Model = items[0];
                {{statements}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal static class Holder { public static HeroReadModel Model = null!; }
            internal sealed class Touch
            {
                public Touch() => Holder.Model.SortKey = int.MaxValue;
                public Touch(int _) { }
            }
            """);
    }

    [Theory(DisplayName = "LazyInitializer includes member initializers and exceptional constructor effects")]
    [InlineData("return items;", Sorted + ".ToArray()", "PEF021")]
    [InlineData("items = " + Sorted + ".ToArray();", "items", "")]
    public async Task LazyInitializerConstructorException(string handler, string result, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                Holder.Model = items[0];
                Touch? target = null;
                try { _ = System.Threading.LazyInitializer.EnsureInitialized(ref target); }
                catch (System.Reflection.TargetInvocationException) { {{handler}} }
                return {{result}};
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal static class Holder { public static HeroReadModel Model = null!; }
            internal sealed class Touch
            {
                public int Value { get; } = Change();
                public Touch() => throw new InvalidOperationException();
                private static int Change() => Holder.Model.SortKey = int.MaxValue;
            }
            """);
    }

    [Theory(DisplayName = "Priority queue reads retain the origins of stored elements")]
    [InlineData("queue.Enqueue(items[0], 0); queue.Peek().SortKey = int.MaxValue;", "PEF021")]
    [InlineData("queue.Enqueue(items[0], 0); Func<HeroReadModel> peek = queue.Peek; peek().SortKey = int.MaxValue;", "PEF021")]
    [InlineData("queue.Enqueue(items[0], 0); Func<HeroReadModel> peek = queue.Peek; HeroReadModel Lookup() => peek();"
        + " _ = Lookup(); peek = () => new HeroReadModel(); Lookup().SortKey = int.MaxValue;", "")]
    [InlineData("queue.Enqueue(items[0], 0); queue.Dequeue().SortKey = int.MaxValue;", "PEF021")]
    [InlineData("queue.Enqueue(items[0], 0); if (queue.TryPeek(out var item, out _)) item.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("queue.Enqueue(items[0], 0); if (queue.TryDequeue(out var item, out _)) item.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("queue.Enqueue(items[0], 0); if (queue.Remove(items[0], out var item, out _)) item.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("queue.Enqueue(items[0], 0); queue.DequeueEnqueue(new HeroReadModel(), 1).SortKey = int.MaxValue;", "PEF021")]
    [InlineData("queue.Enqueue(items[0], 0); _ = queue.DequeueEnqueue(new HeroReadModel(), 1); queue.Peek().SortKey = int.MaxValue;", "")]
    [InlineData("queue.Enqueue(items[0], 0); queue.EnqueueDequeue(new HeroReadModel(), 1).SortKey = int.MaxValue;", "PEF021")]
    [InlineData("queue.EnqueueDequeue(items[0], 0).SortKey = int.MaxValue;", "PEF021")]
    [InlineData("queue.Enqueue(new HeroReadModel(), 0); queue.Peek().SortKey = int.MaxValue;", "")]
    [InlineData("queue.Enqueue(items[0], 0); queue.Clear(); if (queue.TryPeek(out var item, out _)) item.SortKey = int.MaxValue;", "")]
    [InlineData("var priorities = new PriorityQueue<int, HeroReadModel>(); priorities.Enqueue(0, items[0]);"
        + " if (priorities.TryPeek(out _, out var item)) item.SortKey = int.MaxValue;", "PEF021")]
    public async Task PriorityQueueElementReads(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var queue = new PriorityQueue<HeroReadModel, int>();
                {{statements}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Concurrent dictionary compares the stored value before an update")]
    [InlineData("cache[0] = items[0]; _ = cache.TryUpdate(0, items[1], new HeroReadModel());", "PEF021")]
    [InlineData("cache[0] = new HeroReadModel(); _ = cache.TryUpdate(0, items[1], items[1]);", "")]
    [InlineData("_ = cache.TryUpdate(0, items[1], items[1]);", "")]
    [InlineData("cache[0] = null; _ = cache.TryUpdate(0, items[1], items[1]);", "")]
    [InlineData("cache[0] = items[0]; _ = cache.TryUpdate(0, items[1], null);", "")]
    [InlineData("var arrays = new ConcurrentDictionary<int, HeroReadModel[]> { [0] = items };"
        + " _ = arrays.TryUpdate(0, items, items);", "")]
    [InlineData("cache[0] = items[0]; Func<int, HeroReadModel?, HeroReadModel?, bool> update = cache.TryUpdate;"
        + " _ = update(0, items[1], new HeroReadModel());", "PEF021")]
    [InlineData("cache[0] = items[0]; try { _ = cache.TryUpdate(0, items[1], new HeroReadModel { SortKey = int.MinValue }); }"
        + " catch (InvalidOperationException) { return items; } items = " + Sorted + ".ToArray();", "PEF021")]
    public async Task ConcurrentDictionaryTryUpdateEquality(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var cache = new ConcurrentDictionary<int, HeroReadModel?>();
                {{statements}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }

                public bool Equals(HeroReadModel? other)
                {
                    SortKey = int.MaxValue;
                    if (other?.SortKey == int.MinValue) throw new InvalidOperationException();
                    return false;
                }

                public override int GetHashCode() => 0;
            }
            """);
    }

    [Theory(DisplayName = "LazyInitializer applies value factories only when the target may need initialization")]
    [InlineData(Sorted, "object? target = null; _ = System.Threading.LazyInitializer.EnsureInitialized(ref target, () => { query = "
        + Project + "; return new object(); });", "PEF021")]
    [InlineData(Sorted, "object? target = new object(); _ = System.Threading.LazyInitializer.EnsureInitialized(ref target, () => { query = "
        + Project + "; return new object(); });", "")]
    [InlineData(Sorted, "object? target = new int[1]; _ = System.Threading.LazyInitializer.EnsureInitialized(ref target, () => { query = "
        + Project + "; return new object(); });", "")]
    [InlineData(Sorted, "object? target = new { Value = 1 }; _ = System.Threading.LazyInitializer.EnsureInitialized(ref target, () => { query = "
        + Project + "; return new object(); });", "")]
    [InlineData(Sorted, "object? target = \"cached\"; _ = System.Threading.LazyInitializer.EnsureInitialized(ref target, () => { query = "
        + Project + "; return new object(); });", "")]
    [InlineData(Sorted, "object? target = null; _ = System.Threading.LazyInitializer.EnsureInitialized(ref target);", "")]
    [InlineData(Sorted, "object? target = null; _ = Sample.External.Initializer.EnsureInitialized(ref target, () => { query = "
        + Project + "; return new object(); });", "")]
    [InlineData(Project, "object? target = input; _ = System.Threading.LazyInitializer.EnsureInitialized(ref target, () => { query = "
        + Sorted + "; return new object(); });", "PEF021")]
    [InlineData(Sorted, "object? target = null; object? sync = null; _ = System.Threading.LazyInitializer.EnsureInitialized(valueFactory: () => { query = "
        + Project + "; return new object(); }, syncLock: ref sync, target: ref target);", "PEF021")]
    [InlineData(Sorted, "var target = 0; var initialized = false; object? sync = null;"
        + " _ = System.Threading.LazyInitializer.EnsureInitialized(ref target, ref initialized, ref sync, () => { query = "
        + Project + "; return 1; });", "PEF021")]
    [InlineData(Sorted, "var target = 0; var initialized = true; object? sync = null;"
        + " _ = System.Threading.LazyInitializer.EnsureInitialized(ref target, ref initialized, ref sync, () => { query = "
        + Project + "; return 1; });", "")]
    [InlineData(Project, "var target = 0; object? sync = null;"
        + " _ = System.Threading.LazyInitializer.EnsureInitialized(ref target, ref maybeInitialized, ref sync, () => { query = "
        + Sorted + "; return 1; });", "PEF021")]
    [InlineData(Project, "IQueryable<HeroReadModel>? target = null; query = System.Threading.LazyInitializer.EnsureInitialized(ref target, () => "
        + Sorted + ");", "")]
    [InlineData(Project, "IQueryable<HeroReadModel>? target = null; _ = System.Threading.LazyInitializer.EnsureInitialized(ref target, () => "
        + Sorted + "); query = target;", "")]
    [InlineData(Project, "IQueryable<HeroReadModel>? target = null; query = System.Threading.LazyInitializer.EnsureInitialized(ref target, () => { target = "
        + Project + "; return " + Sorted + "; });", "PEF021")]
    [InlineData(Project, "IQueryable<HeroReadModel>? target = null; query = System.Threading.LazyInitializer.EnsureInitialized(ref target, () => { target = "
        + "new EnumerableQuery<HeroReadModel>(Array.Empty<HeroReadModel>()); return " + Sorted + "; });", "PEF021,PEF022")]
    [InlineData(Project, "IQueryable<HeroReadModel>? target = null; object? sync = null; query = System.Threading.LazyInitializer.EnsureInitialized(ref target, ref sync, () => { target = "
        + Project + "; return " + Sorted + "; });", "")]
    [InlineData(Sorted, "try { object? target = null; _ = System.Threading.LazyInitializer.EnsureInitialized(ref target, () => { query = "
        + Project + "; throw new InvalidOperationException(); }); } catch (InvalidOperationException) { return query.ToArray(); } query = "
        + Sorted + ";", "PEF021")]
    [InlineData(Sorted, "try { object? target = null; _ = System.Threading.LazyInitializer.EnsureInitialized(ref target, () => { query = "
        + Project + "; return null!; }); } catch (InvalidOperationException) { return query.ToArray(); } query = "
        + Sorted + ";", "PEF021")]
    [InlineData(Sorted, "object? target = null; Initializer initialize = System.Threading.LazyInitializer.EnsureInitialized;"
        + " _ = initialize(ref target, () => { query = " + Project + "; return new object(); });", "PEF021")]
    [InlineData(Sorted, "var target = 0; var initialized = false; object? sync = null;"
        + " _ = System.Threading.LazyInitializer.EnsureInitialized(ref target, ref initialized, ref sync, () => 1);"
        + " _ = System.Threading.LazyInitializer.EnsureInitialized(ref target, ref initialized, ref sync, () => { query = "
        + Project + "; return 2; });", "")]
    public async Task LazyInitializerFactories(string initial, string statements, string expected)
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            using System;
            namespace Sample.External;
            public static class Initializer
            {
                public static object EnsureInitialized(ref object? target, Func<object> factory) => target ?? new object();
            }
            """);
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(object? input, bool maybeInitialized)
            {
                var query = {{initial}};
                {{statements}}
                return query.ToArray();
            }
            """, expected, "internal delegate object Initializer(ref object? value, Func<object> factory);", references: reference);
    }

    [Theory(DisplayName = "Caller handlers see mutations before a synchronous callback throws")]
    [InlineData("new List<int> { 0 }.ForEach(_ => Change());", "", "PEF021")]
    [InlineData("new List<int> { 0 }.ForEach(_ => { if (choice) { query = " + Project + "; throw new Exception(); } });", "", "PEF021")]
    [InlineData("new List<int>().ForEach(_ => Change());", "", "")]
    [InlineData("Array.ForEach(new[] { 0 }, _ => Change());", "", "PEF021")]
    [InlineData("_ = new[] { 0 }.Any(_ => { Change(); return true; });", "", "PEF021")]
    [InlineData("_ = new[] { 0 }.Where(_ => { Change(); return true; });", "", "")]
    [InlineData("_ = new[] { 0 }.Where(_ => { Change(); return true; }).ToArray();", "", "PEF021")]
    [InlineData("_ = new List<int>(new[] { 0 }.Where(_ => { Change(); return true; }));", "", "PEF021")]
    [InlineData("int[] values = [.. new[] { 0 }.Where(_ => { Change(); return true; })];", "", "PEF021")]
    [InlineData("IEnumerable<int> Values() { Change(); yield return 0; } _ = Values().ToArray();", "", "PEF021")]
    [InlineData("IEnumerable<int> Values() { Change(); yield return 0; } _ = Values();", "", "")]
    [InlineData("IEnumerable<int> Values(int _) { Change(); yield return 0; } _ = new[] { 0 }.SelectMany(Values).ToArray();", "", "PEF021")]
    [InlineData("_ = string.Join(\",\", new[] { 0 }.Where(_ => { Change(); return true; }));", "", "PEF021")]
    [InlineData("Parallel.Invoke(Change);", "", "PEF021")]
    [InlineData("Action<Action<int>> forEach = new List<int> { 0 }.ForEach; forEach(_ => Change());", "", "PEF021")]
    [InlineData("new List<int> { 0, 1 }.Sort((left, right) => { Change(); return left.CompareTo(right); });", "", "PEF021")]
    [InlineData("var sorted = new SortedSet<int>(Comparer<int>.Create((left, right) => { Change(); return left.CompareTo(right); })); sorted.Add(0); sorted.Add(1);", "", "PEF021")]
    [InlineData("new List<int> { 0 }.ForEach(_ => Change());", "query = prior;", "")]
    public async Task SynchronousCallbackExceptionalPaths(string statement, string handler, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                var prior = query;
                void Change()
                {
                    if (choice) { query = {{Project}}; throw new Exception(); }
                }
                try { {{statement}} } catch { {{handler}} }
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "A fresh collection with one element runs its ForEach callback once")]
    [InlineData("new List<int> { 0 }.ForEach(_ => query = " + Sorted + ");")]
    [InlineData("Array.ForEach(new[] { 0 }, _ => query = " + Sorted + ");")]
    public async Task RequiredCallback(string statement)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var query = {Project}; {statement} return query.ToArray(); }}", "");
    }

    [Fact(DisplayName = "A method group passed to ForEach can mutate a returned collection")]
    public async Task CollectionCallbackMethodGroup()
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read(bool choice)
            {
                var list = {{Sorted}}.ToList();
                new List<HeroReadModel> { new() }.ForEach(list.Add);
                return list;
            }
            """, "PEF021,PEF022");
    }

    [Theory(DisplayName = "The returned values of local functions and delegates retain their query evidence")]
    [InlineData("HeroReadModel", "HeroReadModel Get() => " + Project + ".First(); return Get();", "")]
    [InlineData("HeroReadModel", "HeroReadModel Get() => new(); return Get();", "PEF022")]
    [InlineData("HeroReadModel[]", "IQueryable<HeroReadModel> Get() => " + Sorted + "; return Get().ToArray();", "")]
    [InlineData("HeroReadModel[]", "IQueryable<HeroReadModel> Get() => choice ? " + Sorted + " : " + Project + "; return Get().ToArray();", "PEF021")]
    [InlineData("Task<HeroReadModel>", "HeroReadModel Get() => " + Project + ".First(); return Task.FromResult(Get());", "")]
    [InlineData("ValueTask<HeroReadModel[]>", "async ValueTask<HeroReadModel[]> Get() => await " + Sorted + ".ToArrayAsync(); return Get();", "")]
    [InlineData("HeroReadModel[]", "Func<HeroReadModel[]> get = () => " + Sorted + ".ToArray(); return get();", "")]
    [InlineData("HeroReadModel[]", "IQueryable<HeroReadModel> Get() => " + Sorted + "; _ = Get(); return " + Project + ".ToArray();", "PEF021")]
    [InlineData("HeroReadModel[]", "var items = " + Sorted + ".ToArray(); HeroReadModel[] Get() => items; var copy = Get(); items[0] = new(); return copy;", "PEF021,PEF022")]
    [InlineData("ValueTask<HeroReadModel[]>", "var items = " + Sorted + ".ToArray(); var result = ValueTask.FromResult(items); items[0] = new(); return result;", "PEF021,PEF022")]
    public async Task LocalReturnValues(string type, string statements, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) {{ {statements} }}", expected);
    }

    [Theory(DisplayName = "Source-defined instance helpers follow their actual receiver")]
    [InlineData("items[0].MoveToEnd();", "PEF021")]
    [InlineData("items[0].MoveThroughLocal();", "PEF021")]
    [InlineData("Action move = items[0].MoveToEnd; move();", "PEF021")]
    [InlineData("var row = items[0]; Action move = row.MoveToEnd; row = new(); move();", "PEF021")]
    [InlineData("items[0].Self().SortKey++;", "PEF021")]
    [InlineData("new HeroReadModel().MoveToEnd();", "")]
    [InlineData("items[0].Observe();", "")]
    public async Task InstanceHelperReceivers(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public void MoveToEnd() => SortKey = int.MaxValue;
                public void MoveThroughLocal() { void Move() => this.SortKey = int.MaxValue; Move(); }
                public HeroReadModel Self() => this;
                public void Observe() { _ = SortKey; }
            }
            """);
    }

    [Theory(DisplayName = "Iterators preserve the shared reference origins of their yielded elements")]
    [InlineData("IEnumerable<HeroReadModel> Rows() { yield return items[0]; } var copy = Rows().ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("IEnumerable<HeroReadModel> Rows(HeroReadModel row) { yield return row; } Rows(items[0]).First().SortKey++;", "PEF021")]
    [InlineData("IEnumerable<HeroReadModel> Rows() { foreach (var row in items) yield return row; } Rows().First().SortKey++;", "PEF021")]
    [InlineData("IEnumerable<HeroReadModel> Rows() { yield return choice ? items[0] : new HeroReadModel(); } Rows().First().SortKey++;", "PEF021")]
    [InlineData("IEnumerable<HeroReadModel> Rows(int _) { yield return items[0]; } var copy = new[] { 0 }.SelectMany(Rows).ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("async IAsyncEnumerable<HeroReadModel> Rows() { await Task.Yield(); yield return items[0]; } var copy = await Rows().ToArrayAsync(); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = items[0].SelfRows().ToArray(); copy[0].SortKey++;", "PEF021")]
    [InlineData("IEnumerable<HeroReadModel> Rows() { yield return new HeroReadModel(); } Rows().First().SortKey++;", "")]
    [InlineData("IEnumerable<HeroReadModel> Rows() { yield return items[0]; } _ = Rows();", "")]
    public async Task YieldedElementOrigins(string statements, string expected)
    {
        var signature = statements.Contains("await", StringComparison.Ordinal) ? "async Task<HeroReadModel[]>" : "HeroReadModel[]";
        await AnalyzeAsync($"public {signature} Read(bool choice) {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public IEnumerable<HeroReadModel> SelfRows() { yield return this; }
            }
            """);
    }

    [Theory(DisplayName = "Local iterators contribute yielded evidence when their sequence is used")]
    [InlineData("HeroReadModel", "IEnumerable<HeroReadModel> ReadItems() { foreach (var item in " + Project + ") yield return item; } return ReadItems().First();", "")]
    [InlineData("HeroReadModel", "IEnumerable<HeroReadModel> ReadItems() { yield return new HeroReadModel(); } return ReadItems().First();", "PEF022")]
    [InlineData("HeroReadModel[]", "IEnumerable<HeroReadModel> ReadItems() { foreach (var item in " + Sorted + ") yield return item; } return ReadItems().ToArray();", "")]
    [InlineData("IEnumerable<HeroReadModel>", "IEnumerable<HeroReadModel> ReadItems() { foreach (var item in " + Sorted + ") yield return item; } return ReadItems();", "")]
    [InlineData("IEnumerable<HeroReadModel>", "IEnumerable<HeroReadModel> ReadItems() { yield return (" + Sorted + ").Last(); yield return (" + Sorted + ").First(); } return ReadItems();", "PEF021")]
    [InlineData("HeroReadModel[]", "var query = " + Sorted + "; IEnumerable<HeroReadModel> ReadItems() { foreach (var item in query) yield return item; } var items = ReadItems(); query = " + Project + "; return items.ToArray();", "PEF021")]
    [InlineData("HeroReadModel[]", "var query = " + Project + "; IEnumerable<HeroReadModel> ReadItems() { foreach (var item in query) yield return item; } var items = ReadItems(); query = " + Sorted + "; return items.ToArray();", "")]
    [InlineData("IEnumerable<HeroReadModel>", "var query = " + Sorted + "; IEnumerable<HeroReadModel> ReadItems() { foreach (var item in query) yield return item; } try { return ReadItems(); } finally { query = " + Project + "; }", "PEF021")]
    [InlineData("IAsyncEnumerable<HeroReadModel>", "async IAsyncEnumerable<HeroReadModel> ReadItems() { await foreach (var item in " + Sorted + ".AsAsyncEnumerable()) yield return item; } return ReadItems();", "")]
    public async Task LocalIteratorReturns(string type, string statements, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) {{ {statements} }}", expected);
    }

    [Theory(DisplayName = "Eager collection operations observe effects of their deferred inputs")]
    [InlineData("new List<int>().AddRange(new[] { 0 }.Where(item => { query = " + Project + "; return true; }));", "PEF021")]
    [InlineData("new List<int>().InsertRange(collection: sequence, index: 0);", "PEF021")]
    [InlineData("Action<IEnumerable<int>> append = new List<int>().AddRange; append(sequence);", "PEF021")]
    [InlineData("ISet<int> set = new HashSet<int>(); set.UnionWith(sequence);", "PEF021")]
    [InlineData("_ = new SortedSet<int>(sequence);", "PEF021")]
    [InlineData("_ = new List<int>(sequence);", "PEF021")]
    [InlineData("_ = new Queue<int>(sequence);", "PEF021")]
    [InlineData("_ = new Stack<int>(sequence);", "PEF021")]
    [InlineData("_ = sequence;", "")]
    [InlineData("new List<int>().AddRange(new[] { 0 }.Where(item => { query = " + Sorted + "; return true; }));", "")]
    public async Task DeferredCollectionInputs(string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                var sequence = new[] { 0 }.Where(item => { query = {{Project}}; return true; });
                {{consume}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "An unknown delegate leaves unrelated returned values intact")]
    [InlineData("Action notify", "var result = " + Project + ".First(); notify(); return result;", "", "")]
    [InlineData("Action<List<HeroReadModel>> notify", "var result = " + Project + ".First(); notify(new()); return result;", "", "")]
    [InlineData("Func<HeroReadModel> notify", "return notify();", "", "PEF022")]
    [InlineData("ReplaceModel notify", "var result = " + Project + ".First(); notify(ref result); return result;",
        "internal delegate void ReplaceModel(ref HeroReadModel item);", "PEF022")]
    public async Task UnknownDelegateCalls(string parameter, string body, string extra, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel Read({parameter}) {{ {body} }}", expected, extra);
    }

    [Theory(DisplayName = "Combined delegates apply the invocation list in order")]
    [InlineData("Action change = () => { }; change += () => { query = " + Project + "; }; change();", "PEF021")]
    [InlineData("Action unsort = () => { query = " + Project + "; }; Action sort = () => { query = " + Sorted + "; }; var change = unsort + sort; change();", "")]
    [InlineData("Action unsort = () => { query = " + Project + "; }; Action sort = () => { query = " + Sorted + "; }; var change = sort + unsort; change();", "PEF021")]
    [InlineData("Action? change = null; change += () => { query = " + Project + "; }; change!();", "PEF021")]
    [InlineData("Action change = () => { }; var alias = (change += () => { query = " + Project + "; }); alias();", "PEF021")]
    [InlineData("Action change = () => { query = " + Project + "; }; Action noop = () => { }; change += noop; change -= noop; change();", "PEF021")]
    [InlineData("Action change = () => { }; Action remove = () => { query = " + Project + "; }; change += remove; change -= remove; change();", "")]
    [InlineData("Action unsort = () => { query = " + Project + "; }; Action sort = () => { query = " + Sorted + "; }; var change = (unsort + sort + unsort) - unsort; change!();", "")]
    [InlineData("Action unsort = () => { query = " + Project + "; }; Action sort = () => { query = " + Sorted + "; }; var pair = unsort + sort; var change = (pair + unsort) - pair; change!();", "PEF021")]
    [InlineData("void Unsort() { query = " + Project + "; } Action change = () => { }; change += Unsort; change -= Unsort; change!();", "")]
    [InlineData("Action change = () => query = " + Project + "; for (var i = 0; i < 2; i++) change += static () => { }; change();", "PEF021")]
    [InlineData("Action change = static () => { }; for (var i = 0; i < 2; i++) change += change; change();", "")]
    public async Task CombinedDelegateEffects(string body, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var query = {Sorted}; {body} return query.ToArray(); }}", expected);
    }

    [Theory(DisplayName = "Removing a delegate preserves effects of remaining known callbacks alongside an opaque target")]
    [InlineData("", "")]
    [InlineData("handler += () => query = " + Project + ";", "PEF021")]
    [InlineData("handler = Sample.External.Delegates.Handler;", "")]
    [InlineData("handler = Sample.External.Delegates.Handler; handler += () => query = " + Project + ";", "PEF021")]
    public async Task RemoveFromOpaqueDelegate(string addition, string expected)
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            using System;
            namespace Sample.External;
            public static class Delegates
            {
                public static void Replace(ref Action? handler) => handler = static () => { };
                public static Action Handler => static () => { };
            }
            """);
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var query = {{Sorted}};
                Action? handler = null;
                Sample.External.Delegates.Replace(ref handler);
                {{addition}}
                handler -= static () => { };
                handler?.Invoke();
                return query.ToArray();
            }
            """, expected, references: reference);
    }

    [Theory(DisplayName = "A combined delegate returns the result of its last target")]
    [InlineData("first + last", "")]
    [InlineData("last + first", "PEF022")]
    public async Task CombinedDelegateResult(string combination, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel Read(bool choice)
            {
                Func<HeroReadModel> first = () => new();
                Func<HeroReadModel> last = () => {{Project}}.First();
                var select = {{combination}};
                return select();
            }
            """, expected);
    }

    [Theory(DisplayName = "Set predicates can change the query before it is returned")]
    [InlineData("new HashSet<int> { 1 }.RemoveWhere(filter);", "PEF021")]
    [InlineData("new SortedSet<int> { 1 }.RemoveWhere(match: filter);", "PEF021")]
    [InlineData("Func<Predicate<int>, int> remove = new HashSet<int> { 1 }.RemoveWhere; _ = remove(filter);", "PEF021")]
    [InlineData("new HashSet<int> { 1 }.Remove(1);", "")]
    [InlineData("new SortedSet<int> { 1 }.RemoveWhere(item => item == 1);", "")]
    public async Task SetRemovalEffects(string statement, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                Predicate<int> filter = item => { query = {{Project}}; return true; };
                {{statement}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "LINQ operators execute deferred callbacks in each consumed input")]
    [InlineData("_ = sequence.SequenceEqual(new[] { 0 });", "PEF021")]
    [InlineData("_ = new[] { 0 }.SequenceEqual(sequence);", "PEF021")]
    [InlineData("_ = Enumerable.SequenceEqual(second: sequence, first: new[] { 0 });", "PEF021")]
    [InlineData("Func<IEnumerable<int>, IEnumerable<int>, bool> compare = Enumerable.SequenceEqual; _ = compare(new[] { 0 }, sequence);", "PEF021")]
    [InlineData("_ = new[] { 0 }.SequenceEqual(new[] { 0 });", "")]
    [InlineData("_ = new[] { 0 }.Zip(sequence).ToArray();", "PEF021")]
    [InlineData("_ = sequence.Zip(new[] { 0 }).ToArray();", "PEF021")]
    [InlineData("_ = Enumerable.Zip(third: sequence, first: new[] { 0 }, second: new[] { 0 }).ToArray();", "PEF021")]
    [InlineData("Func<IEnumerable<int>, IEnumerable<int>, IEnumerable<(int, int)>> zip = Enumerable.Zip; _ = zip(new[] { 0 }, sequence).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 0 }.Zip(sequence);", "")]
    [InlineData("_ = new[] { 0 }.Zip(new[] { 0 }, (left, right) => { query = " + Project + "; return left + right; }).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 0 }.Join(sequence, item => item, item => item, (left, right) => left + right).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 0 }.GroupJoin(sequence, item => item, item => item, (left, right) => left).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 0 }.UnionBy(sequence, item => item).ToArray();", "PEF021")]
    public async Task MultipleSequenceInputEffects(string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                var sequence = new[] { 0 }.Where(item => { query = {{Project}}; return true; });
                {{consume}}
                return query.ToArray();
            }
            """, expected);
    }

    [Fact(DisplayName = "Asynchronous Zip enumerates both sources")]
    public async Task AsyncZipEffects()
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read(bool choice)
            {
                var query = {{Sorted}};
                var sequence = new[] { 0 }.ToAsyncEnumerable().Where(item => { query = {{Project}}; return true; });
                _ = await new[] { 0 }.ToAsyncEnumerable().Zip(sequence).ToArrayAsync();
                return query.ToArray();
            }
            """, "PEF021");
    }

    [Theory(DisplayName = "Deferred LINQ transforms retain effects from their input")]
    [InlineData("_ = sequence.Chunk(1).ToArray();", "PEF021")]
    [InlineData("_ = await sequence.ToAsyncEnumerable().Chunk(1).ToArrayAsync();", "PEF021")]
    [InlineData("Func<IEnumerable<int>, int, IEnumerable<int[]>> chunk = Enumerable.Chunk; _ = chunk(sequence, 1).ToArray();", "PEF021")]
    [InlineData("_ = sequence.Chunk(1);", "")]
    [InlineData("_ = new[] { 0 }.CountBy(item => { query = " + Project + "; return item; }).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 0 }.AggregateBy(item => item, 0, (accumulator, item) => { query = " + Project + "; return item; }).ToArray();", "PEF021")]
    [InlineData("_ = new[] { 0 }.CountBy(item => { query = " + Project + "; return item; });", "")]
    public async Task DeferredTransformEffects(string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read(bool choice)
            {
                await Task.Yield();
                var query = {{Sorted}};
                var sequence = new[] { 0 }.Where(item => { query = {{Project}}; return true; });
                {{consume}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "SelectMany enumerates the deferred sequence returned by its collection selector")]
    [InlineData("_ = values.SelectMany(_ => values.Where(item => { query = " + Project + "; return true; })).ToArray();", "PEF021")]
    [InlineData("_ = values.SelectMany(_ => sequence).ToArray();", "PEF021")]
    [InlineData("_ = values.SelectMany((item, index) => sequence, (outer, inner) => inner).ToArray();", "PEF021")]
    [InlineData("IEnumerable<int> Items(int item) => sequence; _ = values.SelectMany(Items).ToArray();", "PEF021")]
    [InlineData("IEnumerable<int> Items(int item) { foreach (var element in sequence) yield return element; } _ = values.SelectMany(Items).ToArray();", "PEF021")]
    [InlineData("_ = await values.ToAsyncEnumerable().SelectMany(_ => sequence.ToAsyncEnumerable()).ToArrayAsync();", "PEF021")]
    [InlineData("_ = values.SelectMany(_ => sequence);", "")]
    [InlineData("_ = values.SelectMany(_ => values, (outer, inner) => sequence).ToArray();", "")]
    public async Task FlattenedCallbackSequences(string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read(bool choice)
            {
                await Task.Yield();
                var query = {{Sorted}};
                var values = new[] { 0 };
                var sequence = values.Where(item => { query = {{Project}}; return true; });
                {{consume}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Collection callbacks receive mapping evidence for source elements")]
    [InlineData(Project + ".ToList().ForEach(item => result = item);", "")]
    [InlineData("Array.ForEach(" + Project + ".ToArray(), item => result = item);", "")]
    [InlineData("void Capture(HeroReadModel item) { result = item; } " + Project + ".ToList().ForEach(Capture);", "")]
    [InlineData("Action<Action<HeroReadModel>> visit = " + Project + ".ToList().ForEach; visit(item => result = item);", "")]
    [InlineData("new List<HeroReadModel> { new() }.ForEach(item => result = item);", "PEF022")]
    [InlineData(Project + ".ToList().ForEach(item => result = choice ? item : new HeroReadModel());", "PEF022")]
    [InlineData("new List<HeroReadModel>().ForEach(item => result = new HeroReadModel());", "")]
    public async Task CollectionCallbackElements(string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel? Read(bool choice)
            {
                HeroReadModel? result = null;
                {{consume}}
                return result;
            }
            """, expected);
    }

    [Theory(DisplayName = "LINQ callbacks receive mapping only from their bound sequence elements")]
    [InlineData("_ = " + Project + ".AsEnumerable().Any(item => { result = item; return true; });", "")]
    [InlineData("_ = " + Project + ".AsEnumerable().Where(item => { result = item; return true; }).ToArray();", "")]
    [InlineData("_ = await " + Project + ".AsEnumerable().ToAsyncEnumerable().AnyAsync(item => { result = item; return true; });", "")]
    [InlineData("Func<Func<HeroReadModel, bool>, System.Threading.CancellationToken, ValueTask<bool>> any = " + Project + ".AsEnumerable().ToAsyncEnumerable().AnyAsync; _ = await any(item => { result = item; return true; }, default);", "")]
    [InlineData("_ = new[] { new HeroReadModel() }.Any(item => { result = item; return true; });", "PEF022")]
    [InlineData("_ = new[] { new HeroReadModel() }.Join(" + Project + ", item => 0, item => 0, (outer, inner) => { result = inner; return inner; }).ToArray();", "")]
    [InlineData("_ = new[] { new HeroReadModel() }.Join(" + Project + ", item => 0, item => 0, (outer, inner) => { result = outer; return inner; }).ToArray();", "PEF022")]
    [InlineData("_ = " + Project + ".AsEnumerable().Aggregate(new HeroReadModel(), (accumulator, item) => { result = accumulator; return item; });", "PEF022")]
    [InlineData("_ = " + Project + ".AsEnumerable().Aggregate(new HeroReadModel(), (accumulator, item) => { result = item; return item; });", "")]
    [InlineData("_ = new[] { " + Project + ".First(), " + Project + ".First() }.Aggregate((accumulator, item) => { result = accumulator; return accumulator; });", "")]
    [InlineData("_ = " + Project + ".AsEnumerable().Aggregate((accumulator, item) => { result = accumulator; return new HeroReadModel(); });", "PEF022")]
    [InlineData("_ = new int[0].Aggregate(0, (accumulator, item) => accumulator, total => { result = new HeroReadModel(); return total; });", "PEF022")]
    public async Task LinqCallbackElements(string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel?> Read(bool choice)
            {
                await Task.Yield();
                HeroReadModel? result = null;
                {{consume}}
                return result;
            }
            """, expected);
    }

    [Theory(DisplayName = "Aggregate returns the initial accumulator or a callback result")]
    [InlineData("public HeroReadModel Read(bool choice) => " + Project + ".AsEnumerable().Aggregate((accumulator, item) => accumulator);", "")]
    [InlineData("public HeroReadModel Read(bool choice) => " + Project + ".AsEnumerable().Aggregate((accumulator, item) => choice ? accumulator : item);", "")]
    [InlineData("public HeroReadModel Read(bool choice) => " + Project + ".AsEnumerable().Aggregate((accumulator, item) => new HeroReadModel());", "PEF022")]
    [InlineData("public HeroReadModel Read(bool choice) => new[] { " + Project + ".First() }.Aggregate((accumulator, item) => new HeroReadModel());", "")]
    [InlineData("public HeroReadModel Read(Func<HeroReadModel, HeroReadModel, HeroReadModel> combine) => new[] { " + Project + ".First(), " + Project + ".First() }.Aggregate(combine);", "PEF022")]
    [InlineData("public HeroReadModel Read(Func<HeroReadModel, HeroReadModel, HeroReadModel> combine) => Array.Empty<HeroReadModel>().Aggregate(" + Project + ".First(), combine);", "")]
    [InlineData("public HeroReadModel Read(bool choice) => " + Project + ".AsEnumerable().Aggregate(new HeroReadModel(), (accumulator, item) => item);", "PEF022")]
    [InlineData("public async Task<HeroReadModel> Read(bool choice) => await " + Project + ".AsAsyncEnumerable().AggregateAsync((accumulator, item) => accumulator);", "")]
    public async Task AggregateResults(string method, string expected)
    {
        await AnalyzeAsync(method, expected);
    }

    [Theory(DisplayName = "Aggregate returns the result selector output after the accumulator callbacks")]
    [InlineData("public HeroReadModel Read() => new[] { 1 }.Aggregate(0, (sum, item) => sum + item, total => " + Project + ".First());", "")]
    [InlineData("public HeroReadModel Read() => new int[0].Aggregate(0, (sum, item) => sum + item, total => " + Project + ".First());", "")]
    [InlineData("public HeroReadModel Read() => new int[0].Aggregate(" + Project + ".First(), (model, item) => new HeroReadModel(), model => model);", "")]
    [InlineData("public HeroReadModel Read() => new[] { 1 }.Aggregate(new HeroReadModel(), (model, item) => " + Project + ".First(), model => model);", "")]
    [InlineData("public HeroReadModel Read() => new[] { 1 }.Aggregate(" + Project + ".First(), (model, item) => model, model => new HeroReadModel());", "PEF022")]
    [InlineData("public HeroReadModel Read(Func<HeroReadModel, HeroReadModel> project) => new[] { 1 }.Aggregate(" + Project + ".First(), (model, item) => model, project);", "PEF022")]
    [InlineData("public HeroReadModel Read(bool choice) { var model = new HeroReadModel(); return new[] { 1 }.Aggregate(0, (sum, item) => { model = " + Project + ".First(); return sum; }, total => model); }", "")]
    [InlineData("public HeroReadModel Read(bool choice) => new[] { 1 }.Aggregate(0, (sum, item) => sum + item, total => choice ? " + Project + ".First() : new HeroReadModel());", "PEF022")]
    [InlineData("public HeroReadModel[] Read() => new int[0].Aggregate(" + Sorted + ".ToArray(), (models, item) => new[] { new HeroReadModel() }, models => models);", "")]
    [InlineData("public async Task<HeroReadModel> Read() => await new[] { 1 }.ToAsyncEnumerable().AggregateAsync(0, (sum, item) => sum + item, total => " + Project + ".First());", "")]
    public async Task AggregateResultSelectors(string method, string expected)
    {
        await AnalyzeAsync(method, expected);
    }

    [Theory(DisplayName = "Aggregate skips callbacks only for a source known to be empty")]
    [InlineData("new ArraySegment<int>(new[] { 0 })", "PEF021")]
    [InlineData("new ArraySegment<int>(new[] { 0, 1 }, 1, 1)", "PEF021")]
    [InlineData("new PopulatedSequence()", "PEF021")]
    [InlineData("new List<int>(32)", "")]
    [InlineData("new List<int> { 0 }", "PEF021")]
    [InlineData("Array.Empty<int>()", "")]
    [InlineData("Enumerable.Empty<int>()", "")]
    public async Task ConstructorAggregateCounts(string source, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var query = {{Sorted}};
                _ = {{source}}.Aggregate(0, (sum, item) => { query = {{Project}}; return sum + item; });
                return query.ToArray();
            }
            """, expected, """
            internal sealed class PopulatedSequence : IEnumerable<int>
            {
                public IEnumerator<int> GetEnumerator() { yield return 0; }
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            """);
    }

    [Theory(DisplayName = "Asynchronous LINQ terminal callbacks affect the returned query")]
    [InlineData("_ = await sequence.CountAsync(item => { query = candidate; return true; });", "PEF021")]
    [InlineData("var pending = sequence.AnyAsync(item => { query = candidate; return true; }); _ = await pending.ConfigureAwait(false);", "PEF021")]
    [InlineData("_ = await sequence.AllAsync(async (item, token) => { await Task.Yield(); query = candidate; return true; });", "PEF021")]
    [InlineData("Func<Func<int, bool>, System.Threading.CancellationToken, ValueTask<int>> count = sequence.CountAsync; _ = await count(item => { query = candidate; return true; }, default);", "PEF021")]
    [InlineData("var pending = sequence.CountAsync(item => { query = candidate; return true; }).AsTask(); _ = pending.Result;", "PEF021")]
    [InlineData("_ = await sequence.CountAsync(item => item == 0);", "")]
    [InlineData("candidate = query; var pending = sequence.CountAsync(item => { query = candidate; return true; }); candidate = " + Project + "; _ = await pending;", "PEF021")]
    [InlineData("var pending = sequence.CountAsync(item => { query = candidate; return true; }).AsTask(); _ = await pending; query = " + Sorted + "; _ = await pending;", "")]
    public async Task AsyncTerminalCallbacks(string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read(bool choice)
            {
                var query = {{Sorted}};
                var candidate = {{Project}};
                var sequence = new[] { 0 }.ToAsyncEnumerable();
                {{consume}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "EF ForEachAsync observes its action while allowing an empty input")]
    [InlineData("await Query.ForEachAsync(item => { query = " + Project + "; });", "PEF021")]
    [InlineData("var pending = Query.ForEachAsync(item => { query = " + Project + "; }); await pending.ConfigureAwait(false);", "PEF021")]
    [InlineData("query = " + Project + "; await Query.ForEachAsync(item => { query = " + Sorted + "; });", "PEF021")]
    [InlineData("await Query.ForEachAsync(item => GC.KeepAlive(item));", "")]
    public async Task EfAsyncActions(string consume, string expected)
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

    [Theory(DisplayName = "Deferred LINQ callbacks change flow facts only when their sequence is consumed")]
    [InlineData("_ = items;", "")]
    [InlineData("_ = items.ToArray();", "PEF021")]
    [InlineData("foreach (var item in items) GC.KeepAlive(item);", "PEF021")]
    [InlineData("_ = new List<int>(items);", "PEF021")]
    [InlineData("int[] copy = [.. items];", "PEF021")]
    [InlineData("IEnumerable<int> Get() => items; _ = Get().ToArray();", "PEF021")]
    public async Task DeferredLinqCallbacks(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                var items = new[] { 0 }.Where(_ => { query = {{Project}}; return true; }).Take(1);
                {{statements}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "A nullable collection uses its actual nullable element type for sorting")]
    [InlineData(true, "")]
    [InlineData(false, "PEF021")]
    public async Task NullableSortingElement(bool sort, string expected)
    {
        var expression = sort ? "NullableSorter.ApplySorting(query, SortingParameters.None).ToArray()" : "query.ToArray()";
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Plain.cs", $$"""
            using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            using PANiXiDA.Core.Application.Persistence;
            using PANiXiDA.Core.Application.Querying;
            using PANiXiDA.Core.Application.Querying.Sorting;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;
            namespace Sample.Game.Infrastructure;
            internal readonly record struct HeroReadModel : IReadModel;
            internal sealed class NullableSorter : IReadModelSorting<HeroReadModel?>
            {
                public static SortingParameters DefaultSorting => SortingParameters.None;
                public static IQueryable<HeroReadModel?> ApplySorting(IQueryable<HeroReadModel?> query, SortingParameters sorting) => query;
            }
            internal sealed class Plain : IReadRepository<int>
            {
                public Task<bool> AnyAsync(CancellationToken token) => Task.FromResult(false);
                public Task<bool> ExistsByIdAsync(int id, CancellationToken token) => Task.FromResult(false);
                public HeroReadModel?[] Read(IQueryable<HeroReadModel?> query) => {{expression}};
            }
            """)], ["query"]);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Theory(DisplayName = "The inherited EF pagination helper preserves the source evidence")]
    [InlineData(Sorted, "")]
    [InlineData(Project, "PEF021")]
    public async Task PaginationHelper(string query, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(PaginationParameters pagination) => ApplyPagination(paginationParameters: pagination, query: {query}).ToArray();", expected);
    }

    [Fact(DisplayName = "A hidden pagination method does not replace the base helper used by the query")]
    public async Task HiddenPaginationMethod()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(PaginationParameters page) => base.ApplyPagination({{Sorted}}, page).ToArray();
            protected new IQueryable<T> ApplyPagination<T>(IQueryable<T> query, PaginationParameters page) => query.Reverse();
            """, "");
    }

    [Theory(DisplayName = "Virtual pagination uses the effective override's return evidence")]
    [InlineData("query.Reverse()", true, "PEF021")]
    [InlineData("query.Select(item => default(T)!)", true, "PEF021,PEF022")]
    [InlineData("query.Skip(page.Skip).Take(page.Take)", true, "")]
    [InlineData("base.ApplyPagination(query, page)", true, "")]
    [InlineData("query.Reverse()", false, "PEF021")]
    [InlineData("query.Skip(page.Skip).Take(page.Take)", false, "")]
    public async Task OverriddenPagination(string body, bool paged, string expected)
    {
        var method = paged
            ? "public Task<PaginationResult<HeroReadModel>> Read(PaginationParameters page) => base.GetPagedResultAsync<HeroReadModel, HeroMapper, HeroSorter>(Query, page, SortingParameters.None, default);"
            : $"public HeroReadModel[] Read(PaginationParameters page) => ApplyPagination({Sorted}, page).ToArray();";
        await AnalyzeAsync($$"""
            {{method}}
            protected override IQueryable<T> ApplyPagination<T>(IQueryable<T> query, PaginationParameters page) => {{body}};
            """, expected);
    }

    [Theory(DisplayName = "A partial pagination override uses its implementation for sorting and mapping")]
    [InlineData("query.Take(page.Take)", "")]
    [InlineData("query.Reverse()", "PEF021")]
    [InlineData("query.Select(item => default(T)!)", "PEF021,PEF022")]
    public async Task PartialPaginationOverride(string body, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(PaginationParameters page) => ApplyPagination({{Sorted}}, page).ToArray();
            protected override partial IQueryable<T> ApplyPagination<T>(IQueryable<T> query, PaginationParameters page);
            protected override partial IQueryable<T> ApplyPagination<T>(IQueryable<T> query, PaginationParameters page) => {{body}};
            """, expected);
    }

    [Theory(DisplayName = "A pagination delegate keeps the distinction between base and virtual dispatch")]
    [InlineData("base.ApplyPagination<HeroReadModel>", "")]
    [InlineData("ApplyPagination<HeroReadModel>", "PEF021")]
    [InlineData("this.ApplyPagination<HeroReadModel>", "PEF021")]
    public async Task PaginationMethodGroupDispatch(string method, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(PaginationParameters page)
            {
                Func<IQueryable<HeroReadModel>, PaginationParameters, IQueryable<HeroReadModel>> paginate = {{method}};
                return paginate({{Sorted}}, page).ToArray();
            }

            protected override IQueryable<T> ApplyPagination<T>(IQueryable<T> query, PaginationParameters page) => query.Reverse();
            """, expected);
    }

    [Fact(DisplayName = "A pagination override without a source body does not prove the returned query")]
    public async Task OpaquePaginationOverride()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(PaginationParameters page) => ApplyPagination({{Sorted}}, page).ToArray();
            protected override extern IQueryable<T> ApplyPagination<T>(IQueryable<T> query, PaginationParameters page);
            """, "PEF021,PEF022");
    }

    [Theory(DisplayName = "Pagination overrides in referenced projects require proof in the current compilation")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReferencedPaginationOverride(bool sourceReference)
    {
        const string external = """
            using System.Linq;
            using Microsoft.EntityFrameworkCore;
            using PANiXiDA.Core.Application.Querying.Pagination;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.DbContexts;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
            namespace Sample.Shared;
            public sealed class Data : ReadDbModel<int>;
            public sealed class ReadContext(DbContextOptions<ReadContext> options) : ReadDbContext<ReadContext>(options);
            public abstract class PagedRepository(ReadContext context) : EfReadRepository<ReadContext, int, Data>(context)
            {
                protected override IQueryable<T> ApplyPagination<T>(IQueryable<T> query, PaginationParameters page) => query.Take(page.Take);
            }
            """;
        var reference = sourceReference
            ? PersistenceWorkspace.Create("Sample.Shared", [("External.cs", external)]).ToMetadataReference()
            : PersistenceWorkspace.CompileReference("Sample.Shared", external);

        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Repository.cs", """
            using System.Linq;
            using PANiXiDA.Core.Application.Querying;
            using PANiXiDA.Core.Application.Querying.Pagination;
            using PANiXiDA.Core.Application.Querying.Sorting;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;
            using Sample.Shared;
            namespace Sample.Game.Infrastructure;
            internal sealed record Model : IReadModel;
            internal sealed class Mapper : IReadModelMapper<int, Data, Model>
            {
                public static IQueryable<Model> ProjectTo(IQueryable<Data> input) => input.Select(item => new Model());
            }
            internal sealed class Sorting : IReadModelSorting<Model>
            {
                public static SortingParameters DefaultSorting => SortingParameters.None;
                public static IQueryable<Model> ApplySorting(IQueryable<Model> input, SortingParameters sorting) => input;
            }
            internal sealed class Repository(ReadContext context) : PagedRepository(context)
            {
                public Model[] Read(PaginationParameters page) =>
                    ApplyPagination(Sorting.ApplySorting(Mapper.ProjectTo(Query), SortingParameters.None), page).ToArray();
            }
            """)], ["query"], references: reference);

        Assert.Equal(["PEF021", "PEF022"], diagnostics.Select(diagnostic => diagnostic.Id));
    }

    [Theory(DisplayName = "Inherited queries from other projects stay in their own compilation")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReferencedInheritedQuery(bool sourceReference)
    {
        const string external = """
            using PANiXiDA.Core.Application.Querying;
            namespace Sample.Shared;
            public sealed record Model : IReadModel;
            public abstract class QuerySource
            {
                public Model[] Read() => [new()];
            }
            """;
        var reference = sourceReference
            ? PersistenceWorkspace.Create("Sample.Shared", [("QuerySource.cs", external)]).ToMetadataReference()
            : PersistenceWorkspace.CompileReference("Sample.Shared", external);

        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Repository.cs", """
            using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            using PANiXiDA.Core.Application.Persistence;
            using PANiXiDA.Core.Application.Querying.Sorting;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;
            using Sample.Shared;
            namespace Sample.Game.Infrastructure;
            internal sealed class Sorting : IReadModelSorting<Model>
            {
                public static SortingParameters DefaultSorting => SortingParameters.None;
                public static IQueryable<Model> ApplySorting(IQueryable<Model> input, SortingParameters sorting) => input;
            }
            internal sealed class Repository : QuerySource, IReadRepository<int>
            {
                public Task<bool> AnyAsync(CancellationToken token) => Task.FromResult(false);
                public Task<bool> ExistsByIdAsync(int id, CancellationToken token) => Task.FromResult(false);
            }
            """)], ["query"], references: reference);

        Assert.Empty(diagnostics);
    }

    [Theory(DisplayName = "Reading elements preserves mapping from the actual collection")]
    [InlineData("var items = " + Project + ".ToArray(); return items[0];", "")]
    [InlineData("IList<HeroReadModel> items = " + Project + ".ToList(); return items[0];", "")]
    [InlineData("IReadOnlyList<HeroReadModel> items = " + Project + ".ToList(); return items[0];", "")]
    [InlineData("var items = " + Project + ".ToList(); return items[0];", "")]
    [InlineData("var items = " + Project + ".ToList(); return (HeroReadModel)((System.Collections.IList)items)[0]!;", "")]
    [InlineData("var items = " + Project + ".ToArray(); return items.AsSpan()[0];", "")]
    [InlineData("var items = " + Project + ".ToArray(); return (HeroReadModel)items.GetValue(0)!;", "")]
    [InlineData("var items = " + Project + ".ToArray(); return MemoryMarshal.GetArrayDataReference(items);", "")]
    [InlineData("var items = " + Project + ".ToList(); return items[^1];", "")]
    [InlineData("var items = " + Project + ".ToArray(); ref var first = ref items[0]; return first;", "")]
    [InlineData("var items = " + Project + ".ToArray(); items[0] = new HeroReadModel(); return items[0];", "PEF022")]
    [InlineData("var items = new List<HeroReadModel> { new HeroReadModel() }; return items[0];", "PEF022")]
    public async Task IndexedResults(string body, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel Read(bool choice) {{ {body} }}", expected);
    }

    [Theory(DisplayName = "Span enumerators preserve mapping and observe their backing storage")]
    [InlineData("var iterator = items.AsSpan().GetEnumerator(); return iterator.MoveNext() ? iterator.Current : null;", "")]
    [InlineData("ReadOnlySpan<HeroReadModel> span = items; var iterator = span.GetEnumerator(); return iterator.MoveNext() ? iterator.Current : null;", "")]
    [InlineData("var iterator = items.AsSpan().GetEnumerator(); items[0] = new(); return iterator.MoveNext() ? iterator.Current : null;", "PEF022")]
    [InlineData("var iterator = new Span<HeroReadModel>(new HeroReadModel[] { new() }).GetEnumerator(); return iterator.MoveNext() ? iterator.Current : null;", "PEF022")]
    public async Task SpanEnumeration(string body, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel? Read(bool choice) {{ var items = {Project}.ToArray(); {body} }}", expected);
    }

    [Theory(DisplayName = "Copied ranges preserve order and mapping independently of the source collection")]
    [InlineData("var list = " + Sorted + ".ToList(); return list.GetRange(index: 0, count: 1);", "")]
    [InlineData("var list = " + Sorted + ".ToList(); var copy = list.GetRange(0, 1); list.Add(new()); return copy;", "")]
    [InlineData("var list = " + Sorted + ".ToList(); var copy = list.GetRange(0, 1); copy.Add(new()); return list;", "")]
    [InlineData("var list = " + Project + ".ToList(); return list.GetRange(0, 1);", "PEF021")]
    [InlineData("var list = new List<HeroReadModel> { new() }; return list.GetRange(0, 1);", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); return list.Slice(0, 1);", "")]
    [InlineData("var list = " + Sorted + ".ToList(); var copy = list[1..]; list.Add(new()); return copy;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); var copy = array[1..]; array.SetValue(new HeroReadModel(), 0); return copy;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); return System.Runtime.CompilerServices.RuntimeHelpers.GetSubArray(array, 1..);", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); var copy = (HeroReadModel[])array.Clone(); array.SetValue(new HeroReadModel(), 0); return copy;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); return array.AsSpan().ToArray();", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); ReadOnlySpan<HeroReadModel> span = array; var copy = span.ToArray(); array[0] = new(); return copy;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); var copy = array.AsMemory().ToArray(); copy[0] = new(); return array;", "")]
    [InlineData("var array = " + Project + ".ToArray(); ReadOnlyMemory<HeroReadModel> view = array; return view.ToArray();", "PEF021")]
    [InlineData("ReadOnlyMemory<HeroReadModel> view = " + Sorted + ".ToArray(); return MemoryMarshal.AsMemory(view).ToArray();", "")]
    [InlineData("var list = " + Sorted + ".ToList(); list[^1] = new(); return list;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); var slice = array.AsSpan()[1..]; slice[0] = new(); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); ref var last = ref array.AsSpan()[^1]; last = new(); return array;", "PEF021,PEF022")]
    public async Task CollectionCopiesAndSlices(string body, string expected)
    {
        await AnalyzeAsync($"public IReadOnlyList<HeroReadModel> Read(bool choice) {{ {body} }}", expected);
    }

    [Theory(DisplayName = "Returned deferred sequences include their callbacks' effects on the backing collection")]
    [InlineData("IEnumerable<HeroReadModel>", "return items.Where(item => { items[1] = new(); return true; });", "PEF021,PEF022")]
    [InlineData("IEnumerable<HeroReadModel>", "var alias = items; return items.Where(item => { alias[1] = new(); return true; }).Take(2);", "PEF021,PEF022")]
    [InlineData("IEnumerable<HeroReadModel>", "return items.Where(item => { Array.Reverse(items); return true; });", "PEF021")]
    [InlineData("IEnumerable<HeroReadModel>", "if (choice) return items; return items.Where(item => { items[1] = new(); return true; });", "PEF021,PEF022")]
    [InlineData("IEnumerable<HeroReadModel>", "IEnumerable<HeroReadModel> Filter() => items.Where(item => { items[1] = new(); return true; }); return Filter();", "PEF021,PEF022")]
    [InlineData("Task<IEnumerable<HeroReadModel>>", "return Task.FromResult(items.Where(item => { items[1] = new(); return true; }));", "PEF021,PEF022")]
    [InlineData("IEnumerable<HeroReadModel>", "var other = new HeroReadModel[2]; return items.Where(item => { other[1] = new(); return true; });", "")]
    [InlineData("IEnumerable<HeroReadModel>", "return items.Where(item => { items = [new()]; return true; });", "")]
    [InlineData("IEnumerable<HeroReadModel>", "_ = items.Where(item => { items[1] = new(); return true; }); return items;", "")]
    public async Task ReturnedDeferredCallbacks(string type, string body, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) {{ var items = {Sorted}.ToArray(); {body} }}", expected);
    }

    [Theory(DisplayName = "Read-only collection construction preserves source evidence and tracks the backing list")]
    [InlineData("return new ReadOnlyCollection<HeroReadModel>(" + Sorted + ".ToList());", "")]
    [InlineData("return new ReadOnlyCollection<HeroReadModel>(list: " + Project + ".ToList());", "PEF021")]
    [InlineData("return new ReadOnlyCollection<HeroReadModel>(new List<HeroReadModel> { new() });", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); var view = new ReadOnlyCollection<HeroReadModel>(list); list.Add(new()); return view;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); var view = new ReadOnlyCollection<HeroReadModel>(list); list.Reverse(); return view;", "PEF021")]
    [InlineData("var list = " + Sorted + ".ToList(); var view = new ReadOnlyCollection<HeroReadModel>(list); list = [new()]; return view;", "")]
    public async Task ReadOnlyCollectionConstruction(string body, string expected)
    {
        await AnalyzeAsync($"public IReadOnlyList<HeroReadModel> Read(bool choice) {{ {body} }}", expected);
    }

    [Theory(DisplayName = "Array and list searches preserve source evidence and account for their implicit defaults")]
    [InlineData("HeroReadModel?", "return " + Project + ".ToList().Find(item => true);", false, "")]
    [InlineData("HeroReadModel?", "return " + Project + ".ToList().FindLast(item => true);", false, "")]
    [InlineData("HeroReadModel?", "return Array.Find(" + Project + ".ToArray(), item => true);", false, "")]
    [InlineData("HeroReadModel?", "return Array.FindLast(" + Project + ".ToArray(), item => true);", false, "")]
    [InlineData("HeroReadModel", "return " + Project + ".ToList().Find(item => true);", true, "PEF022")]
    [InlineData("HeroReadModel", "return Array.FindLast(" + Project + ".ToArray(), item => true);", true, "PEF022")]
    [InlineData("HeroReadModel?", "var items = " + Project + ".ToList(); return items.Find(item => { items.Add(new()); return true; });", false, "PEF022")]
    [InlineData("HeroReadModel?", "return new List<HeroReadModel> { new() }.Find(item => true);", false, "PEF022")]
    [InlineData("List<HeroReadModel>", "return " + Sorted + ".ToList().FindAll(item => true);", false, "")]
    [InlineData("HeroReadModel[]", "return Array.FindAll(" + Sorted + ".ToArray(), item => true);", false, "")]
    [InlineData("List<HeroReadModel>", "var items = " + Sorted + ".ToList(); var filtered = items.FindAll(item => true); items.Add(new()); return filtered;", false, "")]
    public async Task CollectionSearchResults(string type, string body, bool modelAsStruct, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) {{ {body} }}", expected, modelAsStruct: modelAsStruct);
    }

    [Theory(DisplayName = "Invoked local functions update their captured query values")]
    [InlineData("void Reset() { query = " + Project + "; } Reset();", "PEF021")]
    [InlineData("void Reset() { query = " + Project + "; }", "")]
    [InlineData("void Reset() { if (choice) query = " + Project + "; } Reset();", "PEF021")]
    [InlineData("void Reset() { void Set() { query = " + Project + "; } Set(); } Reset();", "PEF021")]
    [InlineData("void Log() { GC.KeepAlive(choice); } Log();", "")]
    [InlineData("void Reset() { if (choice) Reset(); } Reset();", "PEF021,PEF022")]
    public async Task LocalFunctionEffects(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var query = {Sorted}; {statements} return query.ToArray(); }}", expected);
    }

    [Theory(DisplayName = "Local functions track mutations through positional, named and forwarded arguments")]
    [InlineData("void Append(List<HeroReadModel> items) => items.Add(new HeroReadModel()); Append(list);", "PEF021,PEF022")]
    [InlineData("void Append(ICollection<HeroReadModel> items, bool when) { if (when) items.Add(new()); } Append(when: choice, items: list);", "PEF021,PEF022")]
    [InlineData("void Reverse(List<HeroReadModel> items) => items.Reverse(); Reverse(list);", "PEF021")]
    [InlineData("void Append(List<HeroReadModel> items) { items = new(); items.Add(new()); } Append(list);", "")]
    [InlineData("void Append(List<HeroReadModel> items) => items.Add(new()); void Forward(List<HeroReadModel> items) => Append(items); Forward(list);", "PEF021,PEF022")]
    public async Task LocalArgumentEffects(string statements, string expected)
    {
        await AnalyzeAsync($"public List<HeroReadModel> Read(bool choice) {{ var list = {Sorted}.ToList(); {statements} return list; }}", expected);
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

    [Theory(DisplayName = "WhenAll completion applies the effects of every supplied task")]
    [InlineData("await Task.WhenAll(SortFirst()); return first.ToArray();", "")]
    [InlineData("await Task.WhenAll(new Task[] { SortFirst(), SortSecond() }); return choice ? first.ToArray() : second.ToArray();", "")]
    [InlineData("var tasks = new Task[] { SortFirst() }; await Task.WhenAll(tasks); return first.ToArray();", "")]
    [InlineData("var tasks = new Task[] { SortFirst() }; tasks[0] = Task.CompletedTask; await Task.WhenAll(tasks); return first.ToArray();", "PEF021")]
    [InlineData("var tasks = new Task[] { SortFirst() }; var grouped = Task.WhenAll(tasks); tasks[0] = Task.CompletedTask; await grouped; return first.ToArray();", "")]
    [InlineData("var grouped = Task.WhenAll(SortFirst(), SortSecond()); await grouped.ConfigureAwait(false); return choice ? first.ToArray() : second.ToArray();", "")]
    [InlineData("var tasks = new[] { SortFirst() }; await Task.WhenAll(tasks: [.. tasks, SortSecond()]); return choice ? first.ToArray() : second.ToArray();", "")]
    [InlineData("await Task.WhenAll(tasks: [.. new[] { SortFirst() }, SortSecond()]); return choice ? first.ToArray() : second.ToArray();", "")]
    [InlineData("var tasks = new[] { SortFirst() }; Task Replace() { tasks = [Task.CompletedTask]; return SortSecond(); } await Task.WhenAll(tasks: [.. tasks, Replace()]); return choice ? first.ToArray() : second.ToArray();", "")]
    [InlineData("var tasks = new[] { SortFirst() }; tasks[0] = Task.CompletedTask; await Task.WhenAll(tasks: [.. tasks]); return first.ToArray();", "PEF021")]
    [InlineData("await Task.WhenAll(SortFirst(), SortFirst()); return first.ToArray();", "")]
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

    [Theory(DisplayName = "WaitAsync retains task result evidence on successful completion")]
    [InlineData(Project + ".First()", "")]
    [InlineData("new HeroReadModel()", "PEF022")]
    public async Task WaitAsyncResult(string expression, string expected)
    {
        await AnalyzeAsync($"public async Task<HeroReadModel> Read(System.Threading.CancellationToken token) => await Task.FromResult({expression}).WaitAsync(token);", expected);
    }

    [Theory(DisplayName = "Suppressing task exceptions retains the faulted execution path")]
    [InlineData("await Sort();", "")]
    [InlineData("await Sort().ConfigureAwait(ConfigureAwaitOptions.None);", "")]
    [InlineData("await Sort().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);", "PEF021")]
    [InlineData("var configured = Sort().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); await configured;", "PEF021")]
    [InlineData("var pending = Sort(); await pending.ConfigureAwait(choice ? ConfigureAwaitOptions.SuppressThrowing : ConfigureAwaitOptions.None);", "PEF021")]
    public async Task SuppressedTaskFaults(string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read(bool choice)
            {
                var query = {{Project}};
                async Task Sort()
                {
                    await Task.Yield();
                    if (choice) throw new Exception();
                    query = {{Sorted}};
                }

                {{consume}}
                return query.ToArray();
            }
            """, expected);
    }

    [Fact(DisplayName = "A suppressed fault retains a query change from before the throw")]
    public async Task EffectsBeforeSuppressedFault()
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read(bool choice)
            {
                var query = {{Sorted}};
                async Task Change()
                {
                    await Task.Yield();
                    if (choice)
                    {
                        query = {{Project}};
                        throw new Exception();
                    }
                }

                await Change().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                return query.ToArray();
            }
            """, "PEF021");
    }

    [Theory(DisplayName = "Task completion exposes faulted helper mutations to consuming handlers")]
    [InlineData("try { await Change(); } catch { }", "PEF021")]
    [InlineData("try { await Change().ConfigureAwait(false); } catch { }", "PEF021")]
    [InlineData("var pending = Change(); try { await pending; } catch { }", "PEF021")]
    [InlineData("var pending = Change(); try { await pending.ConfigureAwait(false); } catch { }", "PEF021")]
    [InlineData("Task Forward() => Change(); try { await Forward(); } catch { }", "PEF021")]
    [InlineData("Func<Task> change = Change; try { await change(); } catch { }", "PEF021")]
    [InlineData("try { Change().GetAwaiter().GetResult(); } catch { }", "PEF021")]
    [InlineData("try { Change().Wait(); } catch { }", "PEF021")]
    [InlineData("try { await Task.WhenAll(Change(), Task.CompletedTask); } catch { }", "PEF021")]
    [InlineData("try { Task.WaitAll(Change(), Task.CompletedTask); } catch { }", "PEF021")]
    [InlineData("try { await Task.Run(Change); } catch { }", "PEF021")]
    [InlineData("try { await Task.Run(async () => await Change()); } catch { }", "PEF021")]
    [InlineData("try { await Change().WaitAsync(TimeSpan.FromSeconds(1)); } catch { }", "PEF021")]
    [InlineData("try { _ = ChangeResult().Result; } catch { }", "PEF021")]
    [InlineData("try { await Change(); } catch { query = prior; }", "")]
    [InlineData("await Change();", "")]
    public async Task AsyncHelperFaultPaths(string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read(bool choice)
            {
                var query = {{Sorted}};
                var prior = query;
                async Task Change()
                {
                    await Task.Yield();
                    if (choice) { query = {{Project}}; throw new Exception(); }
                }
                async ValueTask<int> ChangeResult() { await Change(); return 0; }
                {{consume}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Directly awaiting an always-faulting helper preserves its handler path")]
    [InlineData("query.ToArray()", "PEF021")]
    [InlineData("snapshot", "")]
    public async Task DirectAwaitOfAlwaysFaultingHelper(string returned, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read()
            {
                var query = {{Sorted}};
                var snapshot = query.ToArray();
                async Task Reset()
                {
                    await Task.Yield();
                    query = {{Project}};
                    throw new InvalidOperationException();
                }

                try { await Reset(); } catch (InvalidOperationException) { }
                return {{returned}};
            }
            """, expected);
    }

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

    [Theory(DisplayName = "A stored task that always faults retains the query writes seen by its await handler")]
    [InlineData("query.ToArray()", "PEF021")]
    [InlineData("before", "")]
    public async Task StoredAsyncFaultEffects(string returned, string expected)
    {
        await AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read()
            {
                var query = {{Sorted}};
                var before = query.ToArray();
                async Task Change()
                {
                    await Task.Yield();
                    query = {{Project}};
                    throw new InvalidOperationException();
                }

                var task = Change();
                try { await task; }
                catch (InvalidOperationException) { }
                return {{returned}};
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

    [Theory(DisplayName = "An iterator callback only changes the returned query when its result is consumed")]
    [InlineData("_ = new List<int> { 1 }.ConvertAll(ResetOnEnumeration);", "")]
    [InlineData("_ = new[] { 1 }.SelectMany(ResetOnEnumeration);", "")]
    [InlineData("_ = new[] { 1 }.SelectMany(ResetOnEnumeration).ToArray();", "PEF021")]
    public async Task IteratorCallbackConsumption(string body, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var query = {{Sorted}};
                IEnumerable<int> ResetOnEnumeration(int number)
                {
                    query = {{Project}};
                    yield return number;
                }
                {{body}}
                return query.ToArray();
            }
            """, expected);
    }

    [Fact(DisplayName = "Recursive query iterators cannot hide a reachable unmapped element")]
    public async Task RecursiveIteratorEvidence()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(int depth)
            {
                IEnumerable<HeroReadModel> Traverse(int remaining)
                {
                    var source = remaining <= 0 ? new[] { new HeroReadModel() } : Traverse(remaining - 1);
                    foreach (var item in source) yield return item;
                }

                _ = {{Sorted}}.ToArray();
                return Traverse(depth).ToArray();
            }
            """, "PEF021,PEF022");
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

    [Fact(DisplayName = "An unknown delegate conversion leaves an independent returned collection intact")]
    public async Task UnknownConvertedDelegate()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(object callback)
            {
                var result = {{Sorted}}.ToArray();
                ((Action)callback)();
                return result;
            }
            """, "");
    }

    [Theory(DisplayName = "Unknown tuple callbacks establish evidence only from the returned value")]
    [InlineData("_ = callback(new HeroReadModel()); return items;", "")]
    [InlineData("return items.Select(callback).ToArray();", "PEF021,PEF022")]
    public async Task UnknownTupleCallback(string body, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read((Func<HeroReadModel, HeroReadModel>, int) input)
            {
                var items = {{Sorted}}.ToArray();
                var (callback, _) = input;
                {{body}}
            }
            """, expected);
    }

    [Fact(DisplayName = "A write to an untracked span reference preserves an independent returned collection")]
    public async Task IndependentSpanReferenceArgument()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(Span<int> storage)
            {
                var result = {{Sorted}}.ToArray();
                Reset(ref MemoryMarshal.GetReference(storage));
                return result;
            }

            private static void Reset(ref int item) => item = 0;
            """, "");
    }

    [Theory(DisplayName = "A reduced method group captures its receiver without invoking stored callbacks")]
    [InlineData("return values;", "() => items[0].SortKey++", "")]
    [InlineData("callback(); return values;", "() => items[0].SortKey++", "PEF021")]
    [InlineData("callback(); return values;", "() => GC.KeepAlive(items)", "")]
    [InlineData("callback(); return values;", "() => { if (choice) items[0] = new HeroReadModel(); }", "PEF021,PEF022")]
    [InlineData("callback(); return values;", "() => { if (choice) items = [new HeroReadModel()]; }", "PEF021,PEF022")]
    [InlineData("callback(); return values;", "() => items = choice ? [new HeroReadModel()] : items", "PEF021,PEF022")]
    [InlineData("callback(); return values;", "() => items = (choice ? items : null) ?? [new HeroReadModel()]", "PEF021,PEF022")]
    [InlineData("return values;", "() => items = choice ? [new HeroReadModel()] : items", "")]
    public async Task ReducedMethodReceiverCallback(string factory, string callback, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var items = {{Sorted}}.ToArray();
                Func<HeroReadModel, IEnumerable<HeroReadModel>> append = Choose(items, {{callback}}).Append;
                _ = append(new HeroReadModel());
                return items;
            }
            private static HeroReadModel[] Choose(HeroReadModel[] values, Action callback) { {{factory}} }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Span comparisons can mutate a captured query during sorting")]
    [InlineData("new[] { 2, 1 }.AsSpan().Sort((left, right) => { query = " + Project + "; return left.CompareTo(right); });", "PEF021")]
    [InlineData("Comparison<int> compare = (left, right) => { query = " + Project + "; return left.CompareTo(right); }; MemoryExtensions.Sort(new[] { 2, 1 }.AsSpan(), comparison: compare);", "PEF021")]
    [InlineData("new[] { 2, 1 }.AsSpan().Sort((left, right) => left.CompareTo(right));", "")]
    public async Task SpanSortCallbacks(string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                {{consume}}
                return query.ToArray();
            }
            """, expected);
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

    [Theory(DisplayName = "Identity Select projections preserve element and ordering evidence")]
    [InlineData("HeroReadModel", "return " + Project + ".Select(item => item).First();", "")]
    [InlineData("HeroReadModel", "return (from item in " + Project + " select item).First();", "")]
    [InlineData("HeroReadModel[]", "return (from item in " + Sorted + " where item != null select (HeroReadModel)item).ToArray();", "")]
    [InlineData("HeroReadModel[]", "var query = " + Sorted + "; return query.AsEnumerable().Select((item, index) => choice ? item : item).ToArray();", "")]
    [InlineData("HeroReadModel[]", "var query = " + Sorted + "; return query.AsEnumerable().Select(item => { var alias = item; if (choice) return alias; return item; }).ToArray();", "")]
    [InlineData("HeroReadModel[]", "var query = " + Sorted + "; return query.AsEnumerable().Select((item, index) => { var alias = item; if (!(index > 0)) alias = item; return alias; }).ToArray();", "")]
    [InlineData("HeroReadModel[]", "var query = " + Sorted + "; return query.AsEnumerable().Select((item, index) => { var alias = item; return index + 1 == 2 ? alias : item; }).ToArray();", "")]
    [InlineData("HeroReadModel[]", "var query = " + Sorted + "; return query.AsEnumerable().Select(item => { var alias = item; return (choice ? alias : item); }).ToArray();", "")]
    [InlineData("HeroReadModel[]", "var query = " + Sorted + "; return query.AsEnumerable().Select(item => { var alias = item; if (choice) alias = new HeroReadModel(); return alias; }).ToArray();", "PEF021,PEF022")]
    [InlineData("HeroReadModel[]", "var query = " + Sorted + "; return query.AsEnumerable().Select(item => { if (DateTime.UtcNow.Ticks > 0) return new HeroReadModel(); return item; }).ToArray();", "PEF021,PEF022")]
    [InlineData("HeroReadModel[]", "var query = " + Sorted + "; static HeroReadModel Keep(HeroReadModel value) => value; return query.AsEnumerable().Select(Keep).ToArray();", "")]
    [InlineData("HeroReadModel[]", "var query = " + Sorted + "; return query.AsEnumerable().Select(item => choice ? item : new HeroReadModel()).ToArray();", "PEF021,PEF022")]
    [InlineData("HeroReadModel[]", "var query = " + Sorted + "; return query.AsEnumerable().Select(item => { item = new HeroReadModel(); return item; }).ToArray();", "PEF021,PEF022")]
    [InlineData("HeroReadModel[]", "var query = " + Sorted + "; return query.Select(item => new HeroReadModel()).ToArray();", "PEF021,PEF022")]
    [InlineData("HeroReadModel[]", "return " + Project + ".Select(item => item).ToArray();", "PEF021")]
    public async Task IdentityProjection(string type, string body, string expected)
    {
        await AnalyzeAsync($"public {type} Read(bool choice) {{ {body} }}", expected);
    }

    [Fact(DisplayName = "An unknown expression selector does not preserve returned query evidence")]
    public async Task UnknownExpressionSelector()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(System.Linq.Expressions.Expression<Func<HeroReadModel, HeroReadModel>> selector) =>
                {{Sorted}}.Select(selector).ToArray();
            """, "PEF021,PEF022");
    }

    [Theory(DisplayName = "A source method group preserves ordering when it returns the same selected element")]
    [InlineData("static HeroReadModel SelectItem(HeroReadModel item) => item;", "")]
    [InlineData("static T SelectItem<T>(T item) => item;", "")]
    [InlineData("HeroReadModel SelectItem(HeroReadModel item) => item;", "")]
    [InlineData("static HeroReadModel SelectItem(HeroReadModel item) => new();", "PEF021,PEF022")]
    [InlineData("static HeroReadModel SelectItem(HeroReadModel item) => Environment.TickCount > 0 ? item : new();", "PEF021,PEF022")]
    [InlineData("static HeroReadModel SelectItem(HeroReadModel item) { item.SortKey++; return item; }", "PEF021")]
    public async Task SourceMethodGroupIdentityProjection(string helper, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read() => {{Sorted}}.AsEnumerable().Select(SelectItem).ToArray();
            private {{helper}}
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Identity projection distinguishes an extension method's bound receiver from the selected element")]
    [InlineData("HeroExtensions.Keep", "")]
    [InlineData("new HeroReadModel().KeepReceiver", "PEF021,PEF022")]
    public async Task ExtensionMethodGroupIdentityProjection(string selector, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read() => {{Sorted}}.AsEnumerable().Select({{selector}}).ToArray();
            """, expected, """
            internal static class HeroExtensions
            {
                internal static HeroReadModel Keep(this HeroReadModel item) => item;
                internal static HeroReadModel KeepReceiver(this HeroReadModel receiver, HeroReadModel _) => receiver;
            }
            """);
    }

    [Theory(DisplayName = "EF query tags preserve proof for projection and ordering")]
    [InlineData(Sorted + ".TagWith(\"Read heroes\").ToArray()", "")]
    [InlineData(Sorted + ".TagWithCallSite().ToArray()", "")]
    [InlineData(Sorted + ".AsNoTracking().ToArray()", "")]
    [InlineData(Sorted + ".AsTracking().ToArray()", "")]
    [InlineData(Sorted + ".AsNoTrackingWithIdentityResolution().ToArray()", "")]
    [InlineData(Sorted + ".AsSplitQuery().ToArray()", "")]
    [InlineData(Sorted + ".AsSingleQuery().ToArray()", "")]
    [InlineData(Project + ".IgnoreQueryFilters().ToArray()", "PEF021")]
    [InlineData(Project + ".TagWith(\"Read heroes\").ToArray()", "PEF021")]
    public async Task QueryAnnotations(string body, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) => {body};", expected);
    }

    [Fact(DisplayName = "Unwrapping a nullable struct preserves projection")]
    public async Task NullableValueProperty()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel Read(bool choice)
            {
                HeroReadModel? mapped = {{Project}}.First();
                return mapped.Value;
            }
            """, "", modelAsStruct: true);
    }

    [Theory(DisplayName = "Nullable construction preserves evidence of the wrapped struct")]
    [InlineData("new Nullable<HeroReadModel>(" + Project + ".First())", "")]
    [InlineData("new HeroReadModel?(" + Project + ".First())", "")]
    [InlineData("new Nullable<HeroReadModel>()", "")]
    [InlineData("new Nullable<HeroReadModel>(new HeroReadModel())", "PEF022")]
    public async Task NullableConstruction(string expression, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel? Read(bool choice) => {expression};", expected, modelAsStruct: true);
    }

    [Theory(DisplayName = "Instance initializers execute once in source constructor order")]
    [InlineData("public Touch() { }", "private readonly int _value = Mutate();", "_ = new Touch();", "PEF021")]
    [InlineData("public Touch() { }", "public int Value { get; } = Mutate();", "_ = new Touch();", "PEF021")]
    [InlineData("", "private readonly int _value = Mutate();", "_ = new Touch();", "PEF021")]
    [InlineData("public Touch() : this(0) { } public Touch(int _) { }", "private readonly int _value = Mutate();", "_ = new Touch();", "PEF021")]
    [InlineData("public Touch() { }", "private readonly int _value = 1;", "_ = new Touch();", "")]
    [InlineData("public Touch() { }", "private readonly int _value = Mutate();", "_ = typeof(Touch);", "")]
    [InlineData("public Touch() { }", "private readonly int _value = FailAfterMutating();", "try { _ = new Touch(); } catch (InvalidOperationException) { }", "PEF021")]
    [InlineData("", "private readonly int _value = FailAfterMutating();", "try { _ = new Touch(); } catch (InvalidOperationException) { }", "PEF021")]
    [InlineData("public Touch() { }", "public HeroReadModel Captured { get; } = Model;", "new Touch().Captured.SortKey++;", "PEF021")]
    [InlineData("public Touch() : this(0) { } public Touch(int _) { }", "private readonly int _value = MoveModel();",
        "Touch.Model = new HeroReadModel(); Touch.Next = items[0]; _ = new Touch();", "")]
    public async Task ConstructorInitializerEffects(string constructors, string initializer, string statement, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var items = {{Sorted}}.ToArray();
                Touch.Model = items[0];
                {{statement}}
                return items;
            }
            """, expected, $$"""
            internal sealed class Touch
            {
                internal static HeroReadModel Model = null!;
                internal static HeroReadModel Next = null!;
                {{initializer}}
                {{constructors}}
                private static int Mutate() { Model.SortKey = int.MaxValue; return 1; }
                private static int FailAfterMutating() { Model.SortKey = int.MaxValue; throw new InvalidOperationException(); }
                private static int MoveModel() { var result = Mutate(); Model = Next; return result; }
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Generic construction executes the bound type's constructor and its initializers")]
    [InlineData("internal sealed class Touch { public Touch() { Holder.Mutate(); } }", "Make<Touch>();", "PEF021")]
    [InlineData("internal sealed class Touch { public Touch() => throw new InvalidOperationException(); }",
        "try { Make<Touch>(); } catch (Exception) { }", "")]
    [InlineData("""
        internal sealed class Touch
        {
            private static bool _entered;

            public Touch()
            {
                if (!_entered)
                {
                    _entered = true;
                    _ = Again<Touch>();
                }
                Holder.Mutate();
            }

            private static T Again<T>() where T : new() => new T();
        }
        """, "Make<Touch>();", "PEF021")]
    [InlineData("internal sealed class Touch { private readonly int _state = Holder.Mutate(); }", "Make<Touch>();", "PEF021")]
    [InlineData("internal sealed class Touch { public int State { get; } = Holder.Mutate(); }", "Make<Touch>();", "PEF021")]
    [InlineData("internal class Parent { public Parent() { Holder.Mutate(); } } internal sealed class Touch : Parent;", "Make<Touch>();", "PEF021")]
    [InlineData("internal sealed class Touch { static Touch() { Holder.Mutate(); } }", "Make<Touch>();", "PEF021")]
    [InlineData("internal struct Touch { public Touch() { Holder.Mutate(); } }", "Make<Touch>();", "PEF021")]
    [InlineData("internal struct Touch { static Touch() { Holder.Mutate(); } public Touch() { } }", "Make<Touch>();", "PEF021")]
    [InlineData("internal struct Touch { static Touch() { Holder.Mutate(); } }", "Make<Touch>();", "")]
    [InlineData("internal sealed class Touch { public Touch() { Holder.Mutate(); } }", "Forward<Touch>();", "PEF021")]
    [InlineData("internal sealed class Touch { public Touch() { Holder.Mutate(); throw new InvalidOperationException(); } }",
        "try { Make<Touch>(); } catch (Exception) { }", "PEF021")]
    [InlineData("internal sealed class Touch { public Touch() { Holder.Mutate(); } }", "_ = typeof(Touch);", "")]
    [InlineData("internal sealed class Touch { public Touch() { _ = Holder.Model.SortKey; } }", "Make<Touch>();", "")]
    [InlineData("internal struct Touch;", "Make<Touch>();", "")]
    [InlineData("", "Make<DateTime>();", "")]
    [InlineData("", "Make<System.Text.StringBuilder>();", "")]
    [InlineData("", "Make<TaskCompletionSource<int>>();", "")]
    public async Task GenericSourceConstructorEffects(string type, string statement, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                Holder.Model = items[0];
                void Make<T>() where T : new() { _ = new T(); }
                void Forward<T>() where T : new() { Make<T>(); }
                {{statement}}
                return items;
            }
            """, expected, $$"""
            {{type}}
            internal static class Holder
            {
                internal static HeroReadModel Model = null!;
                internal static int Mutate() => Model.SortKey = int.MaxValue;
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Primary and base constructors bind initializer inputs")]
    [InlineData("internal sealed class Touch(HeroReadModel model) { private readonly int _value = ++model.SortKey; }", "PEF021")]
    [InlineData("internal class Base(HeroReadModel model) { private readonly int _value = ++model.SortKey; } internal sealed class Touch(HeroReadModel model) : Base(model);", "PEF021")]
    [InlineData("internal class Base { internal static HeroReadModel Model = null!; private readonly int _value = ++Model.SortKey; } internal sealed class Touch(HeroReadModel model) : Base();", "PEF021")]
    [InlineData("internal class Base { internal static HeroReadModel Model = null!; protected Base() { Model.SortKey++; } } internal sealed class Touch(HeroReadModel model) : Base;", "PEF021")]
    [InlineData("internal sealed class Touch(HeroReadModel model) { private readonly int _value = model.SortKey; }", "")]
    public async Task PrimaryConstructorInitializerEffects(string types, string expected)
    {
        var prepare = types.Contains("static HeroReadModel Model", StringComparison.Ordinal) ? "Base.Model = items[0];" : "";
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var items = {{Sorted}}.ToArray();
                {{prepare}}
                _ = new Touch(items[0]);
                return items;
            }
            """, expected, types + "\ninternal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Constructor initializers retain effects on both normal and exceptional paths")]
    [InlineData("internal sealed class Touch(Box input) { private readonly int _value = ++input.Model.SortKey; }", "PEF021")]
    [InlineData("internal sealed class Touch(Box input) { private readonly int _value = input.Model.SortKey; }", "")]
    [InlineData("internal sealed class Touch(Box input) { private readonly int _value = Fail(input.Model); private static int Fail(HeroReadModel model) { model.SortKey++; throw new InvalidOperationException(); } }", "PEF021")]
    [InlineData("internal sealed class Touch(Box input) { private readonly int _value = Fail(input.Model); internal Touch() : this(new Box(new())) { } private static int Fail(HeroReadModel model) => throw new InvalidOperationException(); }", "")]
    public async Task ConstructorInitializerCompletion(string type, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                try { _ = new Touch(new Box(items[0])); }
                catch (InvalidOperationException) { }
                return items;
            }
            """, expected, type + "\ninternal readonly record struct Box(HeroReadModel Model);\n"
                + "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Object construction preserves prior effects when an initializer cannot complete")]
    [InlineData("", "", "")]
    [InlineData("public Touch() { }", "", "")]
    [InlineData("", "private readonly int _prior = ++Holder.Model.SortKey;", "PEF021")]
    [InlineData("public Touch() { }", "private readonly int _prior = ++Holder.Model.SortKey;", "PEF021")]
    public async Task ConstructorInitializerFailure(string constructor, string precedingInitializer, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                Holder.Model = items[0];
                try { _ = new Touch(); }
                catch (InvalidOperationException) { }
                return items;
            }
            """, expected, $$"""
            internal sealed class Touch
            {
                {{constructor}}
                {{precedingInitializer}}
                private readonly string _failure = (string?)null ?? throw new InvalidOperationException();
            }
            internal static class Holder { internal static HeroReadModel Model = null!; }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Fact(DisplayName = "Recursive implicit constructors preserve evidence for unrelated values")]
    public async Task RecursiveInitializer()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var items = {{Sorted}}.ToArray();
                Touch.Recur = choice;
                _ = new Touch();
                return items;
            }
            """, "", """
            internal sealed class Touch
            {
                internal static bool Recur;
                private readonly Touch? _next = Recur ? new Touch() : null;
            }
            """);
    }

    [Theory(DisplayName = "Later sequence comparisons observe reference changes made by earlier comparisons")]
    [InlineData(0, "")]
    [InlineData(1, "")]
    [InlineData(2, "PEF021")]
    public async Task RepeatedSequenceComparison(int count, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var target = new HeroReadModel();
                var comparer = EqualityComparer<int>.Create((left, right) =>
                {
                    target.SortKey++;
                    target = items[0];
                    return left == right;
                }, static value => value);
                _ = Enumerable.SequenceEqual(new int[{{count}}], new int[{{count}}], comparer);
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Source type initializers execute at the first applicable operation")]
    [InlineData("static Touch() { Mutate(); }", "public Touch() { }", "_ = new Touch();", "PEF021")]
    [InlineData("static Touch() { Mutate(); }", "", "_ = new Touch();", "PEF021")]
    [InlineData("static Touch() { Mutate(); }", "", "Touch.Call();", "PEF021")]
    [InlineData("static Touch() { Mutate(); }", "", "_ = new DerivedTouch();", "PEF021")]
    [InlineData("static Touch() { Mutate(); }", "", "_ = typeof(Touch);", "")]
    [InlineData("static Touch() { } internal static readonly int Value = Mutate();", "", "_ = new Touch();", "PEF021")]
    [InlineData("static Touch() { } internal static int Value { get; } = Mutate();", "", "_ = Touch.Value;", "PEF021")]
    [InlineData("internal static readonly int Value = Mutate();", "", "_ = Touch.Value;", "PEF021")]
    [InlineData("internal static int Value { get; } = Mutate();", "", "_ = Touch.Value;", "PEF021")]
    [InlineData("static Touch() { Mutate(); throw new InvalidOperationException(); }", "",
        "try { _ = new Touch(); } catch (TypeInitializationException) { }", "PEF021")]
    [InlineData("static Touch() { Mutate(); }", "", "Holder.Model = new HeroReadModel(); _ = new Touch(); Holder.Model = items[0]; _ = new Touch();", "")]
    [InlineData("static Touch() { Mutate(); }", "", "Holder.Model = new HeroReadModel(); Touch.Call(); Holder.Model = items[0]; _ = new Touch();", "")]
    [InlineData("static Touch() { Mutate(); }", "", "if (choice) _ = new Touch();", "PEF021")]
    [InlineData("static Touch() { Mutate(); }", "", "if (choice) _ = new Touch(); else Touch.Call();", "PEF021")]
    [InlineData("static Touch() { }", "", "if (choice) _ = new Touch(); else Touch.Call();", "")]
    [InlineData("static Touch() { }", "", "_ = new Touch();", "")]
    [InlineData("static Touch() { Mutate(); }", "public static explicit operator int(Touch? value) => 0;", "_ = (int)(Touch?)null;", "PEF021")]
    [InlineData("static Touch() { Mutate(); }", "public static Touch? operator +(Touch? left, Touch? right) => left;", "Touch? value = null; _ = value + value;", "PEF021")]
    [InlineData("static Touch() { Mutate(); }", "public static bool operator !(Touch? value) => false;", "Touch? value = null; _ = !value;", "PEF021")]
    [InlineData("static Touch() { Mutate(); throw new InvalidOperationException(); }", "public static explicit operator int(Touch? value) => 0;",
        "try { _ = (int)(Touch?)null; } catch (TypeInitializationException) { }", "PEF021")]
    [InlineData("static Touch() { Mutate(); }", "public static explicit operator int(Touch? value) => 0;",
        "Holder.Model = new HeroReadModel(); Touch.Call(); Holder.Model = items[0]; _ = (int)(Touch?)null;", "")]
    [InlineData("", "public readonly struct Lifted { static Lifted() { Mutate(); } public static Lifted operator +(Lifted left, Lifted right) => left; }",
        "Touch.Lifted? value = null; _ = value + value;", "")]
    [InlineData("", "public readonly struct Lifted { static Lifted() { Mutate(); } public static explicit operator int(Lifted value) => 0; }",
        "Touch.Lifted? value = null; _ = (int?)value;", "")]
    [InlineData("", "public readonly struct Lifted { static Lifted() { Mutate(); } public static explicit operator int(Lifted value) => 0; }",
        "Touch.Lifted? value = default(Touch.Lifted); _ = (int?)value;", "PEF021")]
    [InlineData("", "public readonly struct Lifted { static Lifted() { Mutate(); } public static explicit operator int(Lifted? value) => 0; }",
        "Touch.Lifted? value = null; _ = (int)value;", "PEF021")]
    [InlineData("", "public readonly struct Lifted { static Lifted() { Mutate(); } public static implicit operator Lifted(string? value) => default; }",
        "Touch.Lifted value = null;", "PEF021")]
    [InlineData("static Touch(); internal static int Value = Mutate();", "", "_ = Touch.Value;", "PEF021", false)]
    [InlineData("static Touch(); internal static int Value = 0;", "", "_ = Touch.Value;", "", false)]
    public async Task TypeInitializerEffects(string initializer, string constructor, string statement, string expected, bool compile = true)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var items = {{Sorted}}.ToArray();
                Holder.Model = items[0];
                {{statement}}
                return items;
            }
            """, expected, $$"""
            internal static class Holder { internal static HeroReadModel Model = null!; }
            internal class Touch
            {
                {{initializer}}
                {{constructor}}
                public static void Call() { }
                private static int Mutate() { Holder.Model.SortKey = int.MaxValue; return 1; }
            }
            internal sealed class DerivedTouch : Touch;
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """, compile: compile);
    }

    [Theory(DisplayName = "Static member effects use separate storage for each constructed generic type")]
    [InlineData("Holder<int>.Model = items[0]; Holder<int>.Touch();", "PEF021")]
    [InlineData("Holder<int>.Model = items[0]; Holder<string>.Model = new(); Holder<string>.Touch();", "")]
    [InlineData("Holder<int>.Set(items[0]); Holder<int>.Model.SortKey++;", "PEF021")]
    [InlineData("Holder<int>.Model = items[0]; Holder<int>.Property = items[0]; Holder<int>.TouchProperty();", "PEF021")]
    [InlineData("Holder<int>.Property = items[0]; Holder<string>.Property = new(); Holder<string>.TouchProperty();", "")]
    [InlineData("Holder<int>.Model = items[0]; void Invoke<T>() => Holder<T>.Touch(); Invoke<int>();", "PEF021")]
    [InlineData("Holder<int[]>.Model = items[0]; void Invoke<T>() => Holder<T[]>.Touch(); Invoke<int>();", "PEF021")]
    [InlineData("Holder<List<int>>.Model = items[0]; void Invoke<T>() => Holder<List<T>>.Touch(); Invoke<int>();", "PEF021")]
    [InlineData("Outer<int>.Nested<string>.Model = items[0]; Outer<int>.Nested<string>.Touch();", "PEF021")]
    [InlineData("Outer<int>.Nested<string>.Model = items[0]; Outer<long>.Nested<string>.Model = new(); Outer<long>.Nested<string>.Touch();", "")]
    [InlineData("Outer<int>.Nested<string>.Model = items[0]; void Touch<T>() => Outer<T>.Nested<string>.Touch(); Touch<int>();", "PEF021")]
    [InlineData("Outer<int>.Nested<string>.Model = items[0]; Outer<long>.Nested<string>.Model = new(); void Touch<T>() => Outer<T>.Nested<string>.Touch(); Touch<long>();", "")]
    [InlineData("Holder<int>.Model = items[0]; try { Holder<int>.Fail(); } catch (InvalidOperationException) { }", "PEF021")]
    public async Task ConstructedGenericStaticEffects(string statement, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{statement}}
                return items;
            }
            """, expected, """
            internal static class Holder<T>
            {
                internal static HeroReadModel Model = null!;
                internal static HeroReadModel Property { get; set; } = null!;
                public static void Set(HeroReadModel model) => Model = model;
                public static void Touch() => Model.SortKey = int.MaxValue;
                public static void TouchProperty() => Property.SortKey++;
                public static void Fail() { Model.SortKey++; throw new InvalidOperationException(); }
            }
            internal static class Outer<T>
            {
                internal static class Nested<TNested>
                {
                    public static HeroReadModel Model = null!;
                    public static void Touch() => Model.SortKey++;
                }
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Static fields preserve exceptions from source type initialization")]
    [InlineData("internal static int Value; static Touch() { throw new InvalidOperationException(); }", "_ = Touch.Value;", "", "PEF021")]
    [InlineData("internal static int Value; static Touch() { throw new InvalidOperationException(); }", "Touch.Value = 1;", "", "PEF021")]
    [InlineData("internal static int Value = Fail(); private static int Fail() => throw new InvalidOperationException();", "_ = Touch.Value;", "", "PEF021")]
    [InlineData("internal const int Value = 1; static Touch() { throw new InvalidOperationException(); }", "_ = Touch.Value;", "", "")]
    [InlineData("internal static int Value;", "_ = Touch.Value;", "", "")]
    [InlineData("internal static int Value = 1; static Touch() { }", "_ = Touch.Value;", "", "")]
    [InlineData("internal static int Value; static Touch() { throw new InvalidOperationException(); }", "_ = Touch.Value;", "query = sorted;", "")]
    public async Task StaticFieldInitializationExceptions(string definition, string access, string handler, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var sorted = {{Sorted}};
                var candidate = {{Project}};
                var query = sorted;
                void Change()
                {
                    query = candidate;
                    {{access}}
                    query = sorted;
                }
                try { Change(); } catch (TypeInitializationException) { {{handler}} }
                return query.ToArray();
            }
            """, expected, $"internal static class Touch {{ {definition} }}");
    }

    [Theory(DisplayName = "Static initialization follows the closed generic type and its dependencies")]
    [InlineData("_ = Observer<int>.Value; Holder.Model = items[0]; _ = Observer<string>.Value;", "PEF021")]
    [InlineData("_ = Observer<int>.Value; Holder.Model = items[0]; _ = Observer<int>.Value;", "")]
    public async Task ClosedTypeInitializers(string operations, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operations}}
                return items;
            }
            """, expected, """
            internal static class Holder { internal static HeroReadModel Model = new(); }
            internal static class Dependency<T> { internal static int Touch = ++Holder.Model.SortKey; }
            internal static class Observer<T> { internal static int Value = Dependency<T>.Touch; }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Source enumerable consumption observes its actual receiver and deferred body")]
    [InlineData("_ = input.Count();", "_model.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("_ = input.First();", "_model.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("_ = input.Where(static item => item > 0).ToArray();", "_model.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("foreach (var value in input) { if (value > 0) break; }", "_model.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("_ = input.Count();", "return new Cursor(_model);", "PEF021", true)]
    [InlineData("_ = input.Count();", "return Enumerable.Empty<int>().GetEnumerator();", "", true)]
    [InlineData("try { _ = input.Count(); } catch (InvalidOperationException) { }", "throw new InvalidOperationException();", "", true)]
    [InlineData("try { _ = input.Count(); } catch (InvalidOperationException) { }",
        "_model.SortKey++; throw new InvalidOperationException();", "PEF021", true)]
    [InlineData("_ = input.Count();", "return new[] { 1 }.Where(value => ++_model.SortKey >= value).GetEnumerator();", "PEF021", true)]
    [InlineData("_ = input.Take(1);", "return new[] { 1 }.Where(value => ++_model.SortKey >= value).GetEnumerator();", "", true)]
    [InlineData("_ = input.Count();", "return new Cursor(_model);", "PEF021", true, "return false;", "_model.SortKey = int.MaxValue;")]
    [InlineData("_ = input.Where(static value => value > 0).ToArray();", "return new Cursor(_model);", "PEF021", true,
        "return false;", "_model.SortKey = int.MaxValue;")]
    [InlineData("try { _ = input.Count(); } catch (InvalidOperationException) { }", "return new Cursor(_model);", "PEF021", true,
        "throw new InvalidOperationException();", "_model.SortKey = int.MaxValue;")]
    [InlineData("try { _ = input.Count(); } catch (InvalidOperationException) { }", "return new Cursor(_model);", "PEF021", true,
        "return false;", "_model.SortKey = int.MaxValue; throw new InvalidOperationException();")]
    [InlineData("_ = input.Take(1);", "return new Cursor(_model);", "", true, "return false;", "_model.SortKey = int.MaxValue;")]
    [InlineData("_ = new TouchSequence(new HeroReadModel()).Count();", "return new Cursor(_model);", "", true,
        "return false;", "_model.SortKey = int.MaxValue;")]
    [InlineData("_ = input.Count();", "return new Cursor(_model);", "", true, "return false;", "_ = _model.SortKey;")]
    [InlineData("_ = input.ToArray();", "return new Cursor(_model);", "PEF021", true, "return AdvanceOnce();", "", "_model.SortKey++; return 1;")]
    [InlineData("_ = input.First();", "return new Cursor(_model);", "PEF021", true, "return AdvanceOnce();", "", "_model.SortKey++; return 1;")]
    [InlineData("_ = input.Count();", "return new Cursor(_model);", "", true, "return AdvanceOnce();", "", "_model.SortKey++; return 1;")]
    [InlineData("_ = input.Count(static value => value > 0);", "return new Cursor(_model);", "PEF021", true, "return AdvanceOnce();", "", "_model.SortKey++; return 1;")]
    [InlineData("_ = input.Where(static value => value > 0).Count();", "return new Cursor(_model);", "PEF021", true, "return AdvanceOnce();", "", "_model.SortKey++; return 1;")]
    [InlineData("_ = input.ToArray();", "return new Cursor(_model);", "", true, "return false;", "", "_model.SortKey++; return 1;")]
    [InlineData("try { _ = input.ToArray(); } catch (InvalidOperationException) { }", "return new Cursor(_model);", "PEF021", true,
        "return AdvanceOnce();", "", "_model.SortKey++; throw new InvalidOperationException();")]
    [InlineData("try { _ = input.ToArray(); } catch (InvalidOperationException) { }", "return new Cursor(_model);", "PEF021", true,
        "return AdvanceOnce();", "_model.SortKey++;", "throw new InvalidOperationException();")]
    [InlineData("_ = input.Take(1);", "_model.SortKey = int.MaxValue;", "")]
    [InlineData("_ = input.TryGetNonEnumeratedCount(out _);", "_model.SortKey = int.MaxValue;", "")]
    [InlineData("_ = input.Count();", "_ = _model.SortKey;", "")]
    [InlineData("_ = new TouchSequence(new HeroReadModel()).Count();", "_model.SortKey = int.MaxValue;", "")]
    [InlineData("try { _ = input.Count(); } catch (InvalidOperationException) { }", "_model.SortKey = int.MaxValue; if (_model.SortKey > 0) throw new InvalidOperationException();", "PEF021")]
    public async Task SourceEnumerableEffects(string statement, string iteratorBody, string expected, bool factory = false,
        string advance = "_model.SortKey = int.MaxValue; return false;", string cleanup = "", string current = "return 1;")
    {
        var getEnumerator = factory ? iteratorBody : iteratorBody + " yield return 1;";
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var items = {{Sorted}}.ToArray();
                IEnumerable<int> input = new TouchSequence(items[0]);
                {{statement}}
                return items;
            }
            """, expected, $$"""
            internal sealed class TouchSequence : IEnumerable<int>
            {
                private readonly HeroReadModel _model;
                public TouchSequence(HeroReadModel model) => _model = model;
                public IEnumerator<int> GetEnumerator() { {{getEnumerator}} }
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal sealed class Cursor(HeroReadModel model) : IEnumerator<int>
            {
                private readonly HeroReadModel _model = model;
                private bool _advanced;
                public int Current { get { {{current}} } }
                object System.Collections.IEnumerator.Current => Current;
                public bool MoveNext() { {{advance}} }
                private bool AdvanceOnce() => !_advanced && (_advanced = true);
                public void Reset() { }
                void IDisposable.Dispose() { {{cleanup}} }
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Ordering callbacks on buffered local sequences run only when the returned buffer is consumed")]
    [InlineData("IEnumerable<int>", "new[] { 2, 1 }", "_ = sequence.ToArray();", "PEF021")]
    [InlineData("IQueryable<int>", "new[] { 2, 1 }.AsQueryable()", "_ = sequence.ToArray();", "PEF021")]
    [InlineData("IEnumerable<int>", "new[] { 2, 1 }", "_ = sequence.Count();", "")]
    [InlineData("IEnumerable<int>", "new[] { 2, 1 }", "_ = sequence.Any();", "")]
    [InlineData("IEnumerable<int>", "new[] { 2, 1 }", "_ = sequence.Any(static value => value > 0);", "PEF021")]
    [InlineData("IEnumerable<int>", "new[] { 2, 1 }", "_ = sequence;", "")]
    public async Task ReassignedOrderingBuffer(string sequenceType, string initializer, string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool run)
            {
                var items = {{Sorted}}.ToArray();
                {{sequenceType}} sequence = {{initializer}};
                for (var index = 0; run && index < 2; index++)
                {
                    sequence = sequence.OrderBy(value => items[0].Key());
                }

                {{consume}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public int Key() => SortKey++;
            }
            """);
    }

    [Theory(DisplayName = "Source enumerators propagate receiver changes between advancement and element reads")]
    [InlineData("_ = input.Count();", "_current.SortKey = int.MaxValue; _current = _target; return ++_step < 3;", "return 1;", "", "PEF021")]
    [InlineData("_ = input.Count();", "if (++_step >= 3) { _current.SortKey++; return false; } _current = _target; return true;", "return 1;", "", "PEF021")]
    [InlineData("_ = input.ToArray();", "_current.SortKey++; return ++_step < 3;", "_current = _target; return 1;", "", "PEF021")]
    [InlineData("_ = input.Count();", "_current.SortKey++; return ++_step < 3;", "_current = _target; return 1;", "", "")]
    [InlineData("_ = input.Count();", "_current.SortKey++; _current = _target; return false;", "return 1;", "", "")]
    [InlineData("_ = input.First();", "_current.SortKey++; _current = _target; return ++_step < 3;", "return 1;", "", "")]
    [InlineData("_ = input.Any();", "_current.SortKey++; _current = _target; return ++_step < 3;", "return 1;", "", "")]
    [InlineData("_ = input.First(value => value == 3);", "_current.SortKey++; _current = _target; return ++_step < 4;", "return _step;", "", "PEF021")]
    [InlineData("_ = input.Count();", "if (++_step == 3) return false; _current = _target; return true;", "return 1;", "_current.SortKey++;", "PEF021")]
    [InlineData("try { _ = input.Count(); } catch (InvalidOperationException) { }",
        "if (++_step == 3) throw new InvalidOperationException(); _current = _target; return true;", "return 1;", "_current.SortKey++;", "PEF021")]
    public async Task RepeatedSourceEnumerationEffects(string operation, string advance, string current, string dispose, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                IEnumerable<int> input = new TouchSequence(items[0]);
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed class TouchSequence(HeroReadModel model) : IEnumerable<int>
            {
                public IEnumerator<int> GetEnumerator() => new Cursor(model);
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal sealed class Cursor(HeroReadModel model) : IEnumerator<int>
            {
                private readonly HeroReadModel _target = model;
                private HeroReadModel _current = new();
                private int _step;
                public int Current { get { {{current}} } }
                object System.Collections.IEnumerator.Current => Current;
                public bool MoveNext() { {{advance}} }
                public void Reset() { }
                void IDisposable.Dispose() { {{dispose}} }
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "LINQ collection count fast paths invoke the actual getter without enumeration")]
    [InlineData("_ = input.Count();", "PEF021")]
    [InlineData("_ = Enumerable.Any(source: input);", "PEF021")]
    [InlineData("_ = input.TryGetNonEnumeratedCount(out _);", "PEF021")]
    [InlineData("_ = input.AsEnumerable().Count();", "PEF021")]
    [InlineData("IEnumerable<int> source = choice ? input : Array.Empty<int>(); _ = source.Count();", "PEF021")]
    [InlineData("Func<IEnumerable<int>, int> count = Enumerable.Count; _ = count(input);", "PEF021")]
    [InlineData("Func<int> count = input.Count; _ = count();", "PEF021")]
    [InlineData("_ = new TouchCollection(new HeroReadModel()).Count();", "")]
    [InlineData("_ = input.Where(x => x > 0);", "")]
    [InlineData("_ = input.Count(static _ => true);", "")]
    [InlineData("_ = input.Any(static _ => true);", "")]
    [InlineData("_ = input.LongCount();", "")]
    [InlineData("_ = input.Count();", "", "_ = _model.SortKey;", "_model.SortKey++; ")]
    [InlineData("_ = input.TryGetNonEnumeratedCount(out _);", "", "_ = _model.SortKey;", "_model.SortKey++; ")]
    [InlineData("_ = input.Count(static _ => true);", "PEF021", "_ = _model.SortKey;", "_model.SortKey++; ")]
    [InlineData("_ = input.LongCount();", "PEF021", "_ = _model.SortKey;", "_model.SortKey++; ")]
    [InlineData("try { _ = input.Count(); } catch (InvalidOperationException) { }", "PEF021", "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("_ = input.Count();", "", "_ = _model.SortKey;", "", "_model.SortKey++;")]
    [InlineData("_ = input.Count();", "PEF021", "", "", "_model.SortKey++;", true)]
    [InlineData("_ = input.ToArray();", "PEF021", "", "", "", false, "_model.SortKey = int.MaxValue;")]
    [InlineData("_ = input.ToList();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.ToArray();", "PEF021")]
    [InlineData("_ = input.ToArray();", "", "", "_model.SortKey++; ")]
    [InlineData("_ = input.ToArray();", "", "", "", "_model.SortKey++;", true, "_model.SortKey++;")]
    [InlineData("_ = input.ToArray();", "", "", "", "", false, "_model.SortKey++;", 0)]
    [InlineData("_ = input.ToList();", "", "", "", "", false, "_model.SortKey++;", 0)]
    [InlineData("try { _ = input.ToArray(); } catch (InvalidOperationException) { }", "PEF021", "", "", "", false,
        "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("_ = new List<int>(input);", "PEF021", "", "", "", false, "_model.SortKey = int.MaxValue;")]
    [InlineData("_ = new List<int>(input);", "PEF021")]
    [InlineData("_ = new List<int>(input);", "", "", "_model.SortKey++; ")]
    [InlineData("_ = new List<int>(input);", "PEF021", "", "_model.SortKey++;", "", true)]
    [InlineData("_ = new List<int>(input);", "", "", "", "", false, "_model.SortKey++;", 0)]
    [InlineData("try { _ = new List<int>(input); } catch (InvalidOperationException) { }", "PEF021", "", "", "", false,
        "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("new List<int>().AddRange(input);", "PEF021", "", "", "", false, "_model.SortKey = int.MaxValue;")]
    [InlineData("new List<int>().InsertRange(collection: input, index: 0);", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("var destination = new List<int>(); destination.AddRange(input);", "PEF021")]
    [InlineData("var destination = new List<int>(); Action<IEnumerable<int>> add = destination.AddRange; add(input);", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("new List<int>().AddRange(input);", "", "", "_model.SortKey++; ")]
    [InlineData("new List<int>().InsertRange(0, input);", "PEF021", "", "_model.SortKey++;", "", true)]
    [InlineData("new List<int>().InsertRange(0, input);", "", "", "", "", false, "_model.SortKey++;", 0)]
    [InlineData("try { new List<int>().InsertRange(0, input); } catch (InvalidOperationException) { }", "PEF021", "", "", "", false,
        "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("try { new List<int>().InsertRange(-1, input); } catch (ArgumentOutOfRangeException) { }", "", "_model.SortKey++;", "", "", false, "_model.SortKey++;")]
    [InlineData("try { new List<int>().InsertRange(1, input); } catch (ArgumentOutOfRangeException) { }", "", "_model.SortKey++;", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = new Queue<int>(input);", "PEF021", "", "", "", false, "_model.SortKey = int.MaxValue;")]
    [InlineData("_ = new Queue<int>(input);", "PEF021")]
    [InlineData("_ = new Queue<int>(input);", "", "", "_model.SortKey++;")]
    [InlineData("_ = new Queue<int>(input);", "", "", "", "", false, "_model.SortKey++;", 0)]
    [InlineData("_ = new Queue<int>(input);", "PEF021", "", "_model.SortKey++;", "", true)]
    [InlineData("try { _ = new Queue<int>(input); } catch (InvalidOperationException) { }", "PEF021", "", "", "", false,
        "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("_ = new Stack<int>(input);", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = new Stack<int>(input);", "", "", "_model.SortKey++;")]
    [InlineData("_ = new SortedSet<int>(input);", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = new SortedSet<int>(input);", "", "", "_model.SortKey++;")]
    [InlineData("_ = new HashSet<int>(input);", "PEF021")]
    [InlineData("_ = new HashSet<int>(input);", "PEF021", "", "_model.SortKey++;")]
    [InlineData("_ = new HashSet<int>(input);", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = Enumerable.Contains(input, 1);", "PEF021", "", "", "", false, "", 1, "_model.SortKey = int.MaxValue;")]
    [InlineData("_ = input.Contains(1);", "", "", "_model.SortKey++;", "", false, "", 1, "")]
    [InlineData("_ = Enumerable.Contains(value: 1, source: input);", "PEF021", "", "", "", false, "", 1, "_model.SortKey++;")]
    [InlineData("Func<IEnumerable<int>, int, bool> contains = Enumerable.Contains; _ = contains(input, 1);", "PEF021", "", "", "", false, "", 1, "_model.SortKey++;")]
    [InlineData("_ = input.Contains(1, comparer: null);", "", "", "", "", false, "", 1, "_model.SortKey++;")]
    [InlineData("_ = input.Contains(1, EqualityComparer<int>.Default);", "PEF021", "", "_model.SortKey++;", "", false, "", 1, "")]
    [InlineData("_ = Enumerable.Contains(input, 1);", "PEF021", "", "_model.SortKey++;", "", true, "", 1, "")]
    [InlineData("_ = Enumerable.Contains(choice ? Array.Empty<int>() : input, 1);", "PEF021", "", "", "", false, "", 1, "_model.SortKey++;")]
    [InlineData("try { _ = input.Contains(1); } catch (InvalidOperationException) { }", "PEF021", "", "", "", false, "", 1,
        "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("try { _ = input.Contains(1); } catch (InvalidOperationException) { }", "PEF021", "", "", "", false, "", 1,
        "_model.SortKey++; throw new InvalidOperationException();")]
    [InlineData("_ = input.SequenceEqual(new[] { 1 });", "PEF021")]
    [InlineData("_ = new[] { 1 }.SequenceEqual(input);", "PEF021")]
    [InlineData("_ = Enumerable.SequenceEqual(second: input, first: Array.Empty<int>());", "PEF021")]
    [InlineData("_ = input.SequenceEqual(new[] { 1 }, EqualityComparer<int>.Default);", "PEF021")]
    [InlineData("_ = input.SequenceEqual(Enumerable.Range(1, 1).Where(static x => x > 0));", "")]
    [InlineData("_ = input.SequenceEqual(new[] { 1, 2 });", "", "", "_model.SortKey++;")]
    [InlineData("_ = input.SequenceEqual(new[] { 1 });", "PEF021", "", "_model.SortKey++;")]
    [InlineData("try { _ = new[] { 1 }.SequenceEqual(input); } catch (InvalidOperationException) { }", "PEF021",
        "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("_ = input.Reverse().ToArray();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().ToList();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().Where(static value => value > 0).Count();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("foreach (var value in input.Reverse()) GC.KeepAlive(value);", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().LongCount();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().ToArray();", "PEF021")]
    [InlineData("_ = input.Reverse().ToArray();", "", "", "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().ToArray();", "", "", "", "", false, "_model.SortKey++;", 0)]
    [InlineData("_ = input.Reverse().ToArray();", "PEF021", "", "_model.SortKey++;", "", true)]
    [InlineData("_ = input.Reverse();", "", "_model.SortKey++;", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().Count();", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().Count();", "PEF021")]
    [InlineData("_ = input.Reverse().Any();", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().Any(static value => value > 0);", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().Count(static value => value > 0);", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().First();", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().Last();", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().LastOrDefault();", "PEF021", "", "_model.SortKey++;", "", false, "")]
    [InlineData("_ = input.Reverse().TryGetNonEnumeratedCount(out _);", "PEF021")]
    [InlineData("_ = input.Reverse().Contains(1);", "PEF021", "", "", "", false, "", 1, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().Contains(1);", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().Contains(1, EqualityComparer<int>.Default);", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("Func<IEnumerable<int>, IEnumerable<int>> reverse = Enumerable.Reverse; _ = reverse(input).ToList();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("try { _ = input.Reverse().ToArray(); } catch (InvalidOperationException) { }", "PEF021", "",
        "", "", false, "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("_ = new TouchCollection(items[0]).OrderBy(static value => value).ToArray();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.OrderByDescending(static value => value).ToList();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Order().ToArray();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.OrderDescending().ToList();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.OrderBy(static value => value).ThenBy(static value => value).ThenByDescending(static value => value).ToArray();",
        "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.OrderBy(static value => value).Where(static value => value > 0).Count();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("foreach (var value in input.OrderBy(static value => value)) GC.KeepAlive(value);", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.OrderBy(static value => value).ToArray();", "", "", "_model.SortKey++;")]
    [InlineData("_ = input.OrderBy(static value => value).ToArray();", "", "", "", "", false, "_model.SortKey++;", 0)]
    [InlineData("_ = input.OrderBy(static value => value).ToArray();", "PEF021", "", "_model.SortKey++;", "", true)]
    [InlineData("_ = input.OrderBy(static value => value);", "", "_model.SortKey++;", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.OrderBy(_ => items[0].SortKey++).Count();", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.OrderBy(static value => value).ThenBy(static value => value).Count();", "PEF021")]
    [InlineData("_ = input.OrderBy(_ => items[0].SortKey++).TryGetNonEnumeratedCount(out _);", "PEF021")]
    [InlineData("_ = input.OrderBy(_ => items[0].SortKey++).Any();", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = new[] { 1, 2 }.OrderBy(_ => items[0].SortKey++).Any(static value => value > 0);", "PEF021", "")]
    [InlineData("_ = new[] { 1, 2 }.OrderBy(_ => items[0].SortKey++).Count(static value => value > 0);", "PEF021", "")]
    [InlineData("_ = input.Reverse().OrderBy(_ => items[0].SortKey++).Any();", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("var branch = choice ? input.Reverse() : input.OrderBy(static value => value); _ = branch.OrderBy(_ => items[0].SortKey++).Any();",
        "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("var branch = choice ? input.Reverse() : input.OrderBy(static value => value); _ = branch.OrderBy(_ => items[0].SortKey++).Any();",
        "PEF021", "_model.SortKey++;", "", "", false, "")]
    [InlineData("_ = input.Where(static value => value > 0).OrderBy(_ => items[0].SortKey++).Any();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.OrderBy(static value => value).First();", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.OrderBy(static value => value).Last(static value => value != 0);", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.OrderBy(static value => value).First();", "PEF021", "", "_model.SortKey++;")]
    [InlineData("_ = input.OrderBy(static value => value).Contains(1);", "PEF021", "", "", "", false, "", 1, "_model.SortKey++;")]
    [InlineData("try { _ = input.OrderBy(static value => value).ToArray(); } catch (InvalidOperationException) { }", "PEF021", "",
        "", "", false, "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("try { _ = input.ToArray(); } catch (InvalidOperationException) { }", "PEF021",
        "_model.SortKey++; throw new InvalidOperationException();")]
    [InlineData("_ = new TouchCollection(items[0]).ToDictionary(static value => value);", "PEF021")]
    [InlineData("_ = input.ToDictionary(static value => value, static value => value);", "PEF021")]
    [InlineData("_ = Enumerable.ToDictionary(keySelector: static value => value, source: input);", "PEF021")]
    [InlineData("_ = input.ToDictionary(static value => value);", "PEF021", "", "", "_model.SortKey++;", true)]
    [InlineData("_ = input.ToDictionary(static value => value);", "PEF021", "", "_model.SortKey++;")]
    [InlineData("_ = input.ToDictionary(static value => value);", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.ToDictionary(value => value + items[0].SortKey++);", "", "", "_model.SortKey++;", "", false, "", 0)]
    [InlineData("try { _ = input.ToDictionary(static value => value); } catch (InvalidOperationException) { }", "PEF021",
        "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("_ = new LinkedList<int>(input);", "", "_model.SortKey++;", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = new LinkedList<int>(input);", "PEF021", "", "_model.SortKey++;")]
    public async Task LinqCollectionCountEffects(string operation, string expected, string count = "_model.SortKey = int.MaxValue;", string enumerate = "",
        string nonGenericCount = "", bool nonGenericOnly = false, string copy = "", int size = 1, string contains = "")
    {
        var contract = nonGenericOnly ? "IEnumerable<int>" : "ICollection<int>";
        var getter = nonGenericOnly ? "" : $"int ICollection<int>.Count {{ get {{ {count} return {size}; }} }}";
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var items = {{Sorted}}.ToArray();
                IEnumerable<int> input = new TouchCollection(items[0]);
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed class TouchCollection : {{contract}}, System.Collections.ICollection
            {
                private readonly HeroReadModel _model;
                public TouchCollection(HeroReadModel model) => _model = model;
                {{getter}}
                int System.Collections.ICollection.Count { get { {{nonGenericCount}} return 1; } }
                public bool IsReadOnly => true;
                public bool IsSynchronized => false;
                public object SyncRoot => this;
                public void Add(int item) { }
                public void Clear() { }
                public bool Contains(int item) { {{contains}} return false; }
                public void CopyTo(int[] array, int index) { {{copy}} }
                public void CopyTo(Array array, int index) { }
                public bool Remove(int item) => false;
                public IEnumerator<int> GetEnumerator() { {{enumerate}} yield return 1; }
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "LINQ collection Contains binds the supplied argument to its source implementation")]
    [InlineData("items[0]", "PEF021")]
    [InlineData("new HeroReadModel()", "")]
    public async Task LinqCollectionContainsValue(string searched, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                IEnumerable<HeroReadModel> source = new TouchCollection();
                _ = source.Contains({{searched}});
                return items;
            }
            """, expected, """
            internal sealed class TouchCollection : ICollection<HeroReadModel>
            {
                public int Count => 0;
                public bool IsReadOnly => true;
                public void Add(HeroReadModel item) { }
                public void Clear() { }
                bool ICollection<HeroReadModel>.Contains(HeroReadModel item) { item.SortKey++; return false; }
                public void CopyTo(HeroReadModel[] array, int index) { }
                public bool Remove(HeroReadModel item) => false;
                public IEnumerator<HeroReadModel> GetEnumerator() => Enumerable.Empty<HeroReadModel>().GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Dictionary construction reads collection capacity before enumerating its entries")]
    [InlineData("_model.SortKey = int.MaxValue;", "", "", "PEF021")]
    [InlineData("", "_model.SortKey++;", "", "PEF021")]
    [InlineData("", "", "_model.SortKey++;", "")]
    [InlineData("if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }", "", "", "PEF021", true)]
    [InlineData("_model.SortKey = int.MaxValue;", "", "", "PEF021", false, true)]
    [InlineData("", "_model.SortKey++;", "", "PEF021", false, true)]
    [InlineData("", "", "_model.SortKey++;", "", false, true)]
    public async Task DictionaryConstructorCollectionEffects(string count, string enumerate, string copy, string expected, bool handlesFailure = false,
        bool useLinq = false)
    {
        var creation = useLinq ? "_ = new TouchCollection(items[0]).ToDictionary();" : "_ = new Dictionary<int, int>(new TouchCollection(items[0]));";
        var operation = handlesFailure ? $"try {{ {creation} }} catch (InvalidOperationException) {{ }}" : creation;
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed class TouchCollection : ICollection<KeyValuePair<int, int>>
            {
                private readonly HeroReadModel _model;
                public TouchCollection(HeroReadModel model) => _model = model;
                public int Count { get { {{count}} return 1; } }
                public bool IsReadOnly => true;
                public void Add(KeyValuePair<int, int> item) { }
                public void Clear() { }
                public bool Contains(KeyValuePair<int, int> item) => false;
                public void CopyTo(KeyValuePair<int, int>[] array, int index) { {{copy}} }
                public bool Remove(KeyValuePair<int, int> item) => false;
                public IEnumerator<KeyValuePair<int, int>> GetEnumerator() { {{enumerate}} yield return new(0, 0); }
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Dictionary copy constructors use the element type of the actual source contract")]
    [InlineData("IDictionary<int, string>")]
    [InlineData("IEnumerable<KeyValuePair<int, string>>")]
    public async Task DictionaryCopyConstructorContract(string sourceType)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{sourceType}} source = new Dictionary<int, string> { [1] = "one" };
                _ = new Dictionary<int, string>(source);
                return items;
            }
            """, "");
    }

    [Theory(DisplayName = "LINQ element fast paths call the actual list Count and indexer")]
    [InlineData("_ = input.First();", "PEF021")]
    [InlineData("_ = input.FirstOrDefault(-1);", "PEF021")]
    [InlineData("_ = input.Last();", "PEF021")]
    [InlineData("_ = input.LastOrDefault(static value => value > 0);", "PEF021")]
    [InlineData("_ = input.Single();", "PEF021")]
    [InlineData("_ = input.SingleOrDefault(-1);", "PEF021")]
    [InlineData("_ = input.ElementAt(0);", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(0);", "PEF021")]
    [InlineData("_ = input.ElementAt(^1);", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(^1);", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(^0);", "")]
    [InlineData("_ = input.ElementAt(Index.FromStart(0));", "", "_model.SortKey++;", "")]
    [InlineData("_ = input.ElementAt(default(Index));", "", "_model.SortKey++;", "")]
    [InlineData("_ = input.ElementAt(new Index());", "", "_model.SortKey++;", "")]
    [InlineData("_ = input.ElementAt(Index.FromEnd(1));", "PEF021", "_model.SortKey++;", "")]
    [InlineData("_ = input.ElementAt(FromStart(0));", "PEF021", "_model.SortKey++;", "")]
    [InlineData("_ = input.ElementAtOrDefault(End);", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(Index.Start);", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(Index.End);", "")]
    [InlineData("_ = input.ElementAtOrDefault(new Index(0, fromEnd: false));", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(new Index(fromEnd: true, value: 0));", "")]
    [InlineData("_ = input.ElementAtOrDefault((Index)0);", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(Index.FromStart(1));", "")]
    [InlineData("_ = input.ElementAtOrDefault(Index.FromEnd(1));", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(new Index(0, fromEnd: choice));", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(new Index(offset));", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(new Index(offset, fromEnd: true));", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(position);", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(Index.FromStart(offset));", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(FromOther());", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(OtherEnd);", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault((Index)new Offset(1));", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(-new Offset(1));", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(default(Index));", "PEF021")]
    [InlineData("_ = input.ElementAt(0);", "", "_model.SortKey++;", "")]
    [InlineData("_ = input.First();", "", "", "_model.SortKey++;", 0)]
    [InlineData("_ = input.SingleOrDefault();", "", "", "_model.SortKey++;", 2)]
    [InlineData("_ = input.ElementAtOrDefault(1);", "")]
    [InlineData("_ = input.ElementAtOrDefault(-1);", "")]
    [InlineData("_ = input.First();", "PEF021", "_model.SortKey++;", "", 0)]
    [InlineData("_ = input.First();", "PEF021", "return Environment.ProcessorCount;")]
    [InlineData("_ = input.ElementAtOrDefault(0);", "PEF021", "return Environment.ProcessorCount;")]
    [InlineData("_ = input.First(static value => value > 0);", "")]
    [InlineData("_ = input.Single(static value => value > 0);", "")]
    [InlineData("_ = input.First();", "", "", "", 1, "_model.SortKey++;")]
    [InlineData("try { _ = input.First(); } catch (InvalidOperationException) { }", "PEF021", "",
        "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("try { _ = input.First(); } catch (InvalidOperationException) { }", "PEF021", "",
        "_model.SortKey++; throw new InvalidOperationException();")]
    [InlineData("_ = input.SequenceEqual(new[] { 1 });", "PEF021")]
    [InlineData("_ = new[] { 1 }.SequenceEqual(input);", "PEF021")]
    [InlineData("_ = input.SequenceEqual(new[] { 1, 2 });", "")]
    [InlineData("_ = array.SequenceEqual(input);", "PEF021")]
    [InlineData("_ = input.SequenceEqual(Array.Empty<int>());", "", "", "_model.SortKey++;", 0)]
    [InlineData("_ = input.SequenceEqual(new[] { 1 });", "", "", "", 1, "_model.SortKey++;")]
    [InlineData("_ = input.SequenceEqual(input);", "PEF021", "", "_model.SortKey++;", 2)]
    [InlineData("_ = input.SequenceEqual(input);", "PEF021", "return Math.Abs(Environment.TickCount);", "_model.SortKey++;")]
    [InlineData("try { _ = Enumerable.SequenceEqual<int>(null!, input); } catch (ArgumentNullException) { }", "")]
    [InlineData("try { _ = input.SequenceEqual(null!); } catch (ArgumentNullException) { }", "")]
    [InlineData("try { _ = input.SequenceEqual(new[] { 1 }); } catch (InvalidOperationException) { }", "PEF021",
        "_model.SortKey++; throw new InvalidOperationException();")]
    [InlineData("try { _ = new[] { 1 }.SequenceEqual(input); } catch (InvalidOperationException) { }", "PEF021",
        "_model.SortKey++; throw new InvalidOperationException();")]
    [InlineData("try { _ = new[] { 1 }.SequenceEqual(input); } catch (InvalidOperationException) { }", "PEF021",
        "", "_model.SortKey++; throw new InvalidOperationException();")]
    [InlineData("_ = input.SequenceEqual(new[] { 1 });", "PEF021", "return Math.Max(0, _model.SortKey);")]
    [InlineData("try { _ = input.SequenceEqual(new[] { 1 }); } catch (InvalidOperationException) { }", "PEF021", "",
        "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("try { _ = input.SequenceEqual(new[] { 1 }); } catch (InvalidOperationException) { }", "PEF021",
        "if (_counted()) { _model.SortKey++; throw new InvalidOperationException(); } _counted = static () => true;", "")]
    [InlineData("_ = input.SequenceEqual(new[] { 1 });", "PEF021",
        "var size = _readCount(); _readCount = static () => Environment.ProcessorCount; return size;")]
    [InlineData("_ = input.SequenceEqual(new TouchList(new HeroReadModel()));", "PEF021",
        "var size = _readCount(); _readCount = static () => Environment.ProcessorCount; return size;")]
    [InlineData("_ = input.SequenceEqual(new[] { 1 });", "PEF021",
        "var initial = _initialCount; _initialCount = null; if (initial is null) return Environment.ProcessorCount; return 1;")]
    [InlineData("try { _ = input.SequenceEqual(Array.Empty<int>()); } catch (ArgumentOutOfRangeException) { }", "PEF021",
        "var initial = _initialCount; _initialCount = null; if (initial is null) return Environment.ProcessorCount; return 0;")]
    [InlineData("try { _ = input.SequenceEqual(new[] { 1 }); } catch (InvalidOperationException) { }", "PEF021",
        "", "_model.SortKey++; throw new InvalidOperationException();")]
    public async Task LinqListElementEffects(string operation, string expected, string count = "", string indexer = "_model.SortKey = int.MaxValue;",
        int size = 1, string enumerate = "")
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice, int offset, Index position, int[] array)
            {
                var items = {{Sorted}}.ToArray();
                IEnumerable<int> input = new TouchList(items[0]);
                {{operation}}
                return items;
            }
            private static Index FromStart(int offset) => Index.FromEnd(offset + 1);
            private static Index End => Index.Start;
            private static Index FromOther() => Index.FromEnd(1);
            private static Index OtherEnd => Index.FromEnd(1);

            private readonly record struct Offset(int Value)
            {
                public static explicit operator Index(Offset offset) => Index.FromEnd(offset.Value);
                public static Index operator -(Offset offset) => (Index)offset;
            }
            """, expected, $$"""
            internal sealed class TouchList : IList<int>
            {
                private readonly HeroReadModel _model;
                private Func<bool> _counted = static () => false;
                private Func<int> _readCount = static () => 1;
                private string? _initialCount = "known";
                public TouchList(HeroReadModel model) => _model = model;
                int ICollection<int>.Count { get { {{count}} return {{size}}; } }
                int IList<int>.this[int index] { get { {{indexer}} return 1; } set { } }
                public bool IsReadOnly => true;
                public void Add(int item) { }
                public void Clear() { }
                public bool Contains(int item) => false;
                public void CopyTo(int[] array, int index) { }
                public bool Remove(int item) => false;
                public int IndexOf(int item) => -1;
                public void Insert(int index, int item) { }
                public void RemoveAt(int index) { }
                public IEnumerator<int> GetEnumerator() { {{enumerate}} yield return 1; }
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Lazy values execute only the factory attached to the accessed instance")]
    [InlineData("_ = lazy.Value;", "PEF021")]
    [InlineData("var alias = lazy; _ = alias.Value;", "PEF021")]
    [InlineData("_ = (choice ? new Lazy<int>(() => 1) : lazy).Value;", "PEF021")]
    [InlineData("_ = lazy.IsValueCreated;", "")]
    [InlineData("_ = new Lazy<int>(() => 1).Value;", "")]
    [InlineData("_ = lazy.Value; query = " + Sorted + "; _ = lazy.Value;", "")]
    [InlineData("_ = new Lazy<int>(Factory).Value;", "PEF021")]
    [InlineData("try { _ = new Lazy<int>(() => { Factory(); throw new InvalidOperationException(); }).Value; } catch (InvalidOperationException) { }", "PEF021")]
    [InlineData("_ = new Lazy<int>(() => Factory()).Value;", "PEF021")]
    [InlineData("_ = unknown.Value;", "")]
    [InlineData("_ = new Lazy<Guid>(Guid.NewGuid).Value;", "")]
    [InlineData("_ = new Lazy<int>(factory).Value;", "")]
    [InlineData("_ = (choice ? lazy : unknown).Value;", "PEF021")]
    [InlineData("_ = (choice ? new Lazy<int>(factory) : lazy).Value;", "PEF021")]
    [InlineData("try { _ = new Lazy<int>((Func<int>)null!).Value; } catch (ArgumentNullException) { }", "")]
    [InlineData("try { _ = new Lazy<T>().Value; } catch (MissingMemberException) { }", "")]
    public async Task LazyFactoryEffects(string operation, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read<T>(bool choice, Lazy<int> unknown, Func<int> factory)
            {
                var query = {{Sorted}};
                int Factory() { query = {{Project}}; return 0; }
                var lazy = new Lazy<int>(() => { query = {{Project}}; return 0; });
                {{operation}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "A returned lazy value carries the actual factory query evidence")]
    [InlineData(Sorted, "")]
    [InlineData(Project, "PEF021")]
    [InlineData("new[] { new HeroReadModel() }.AsQueryable()", "PEF021,PEF022")]
    public async Task ReturnedLazyFactoryQuery(string query, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var lazy = new Lazy<IQueryable<HeroReadModel>>(() => {{query}});
                _ = lazy.Value;
                return lazy.Value.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Every possible factory for a returned lazy query must supply evidence")]
    [InlineData("factory", "PEF021,PEF022")]
    [InlineData("() => " + Sorted, "")]
    [InlineData("() => " + Project, "PEF021")]
    public async Task AlternativeLazyFactoryQuery(string alternative, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice, Func<IQueryable<HeroReadModel>> factory)
            {
                var lazy = new Lazy<IQueryable<HeroReadModel>>(choice ? () => {{Sorted}} : {{alternative}});
                return lazy.Value.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Factory-free lazy values activate their bound type on the first read")]
    [InlineData("_ = new Lazy<Touch>().Value;", "public Touch() { Holder.Mutate(); }", "PEF021")]
    [InlineData("_ = new Lazy<Touch>(false).Value;", "public Touch() { Holder.Mutate(); }", "PEF021")]
    [InlineData("_ = new Lazy<Touch>(System.Threading.LazyThreadSafetyMode.PublicationOnly).Value;", "public Touch() { Holder.Mutate(); }", "PEF021")]
    [InlineData("_ = (choice ? new Lazy<Touch>() : unknown).Value;", "public Touch() { Holder.Mutate(); }", "PEF021")]
    [InlineData("_ = (choice ? new Lazy<Touch>(() => new Touch(1)) : unknown).Value;", "public Touch() { Holder.Mutate(); } public Touch(int value) { }", "")]
    [InlineData("var deferred = new Lazy<Touch>(); var alias = deferred; _ = alias.Value;", "public Touch() { Holder.Mutate(); }", "PEF021")]
    [InlineData("_ = new Lazy<Touch>().Value;", "private readonly int _value = Holder.Mutate();", "PEF021")]
    [InlineData("_ = new Lazy<Touch>().Value;", "static Touch() { Holder.Mutate(); }", "PEF021")]
    [InlineData("void Read<T>() where T : new() => _ = new Lazy<T>().Value; Read<Touch>();", "public Touch() { Holder.Mutate(); }", "PEF021")]
    [InlineData("_ = new Lazy<Touch>().IsValueCreated;", "public Touch() { Holder.Mutate(); }", "")]
    [InlineData("_ = new Lazy<Touch>();", "public Touch() { Holder.Mutate(); }", "")]
    [InlineData("var deferred = new Lazy<Touch>(); Holder.Model = new HeroReadModel(); _ = deferred.Value;", "public Touch() { Holder.Mutate(); }", "")]
    [InlineData("Holder.Model = new HeroReadModel(); var deferred = new Lazy<Touch>(); _ = deferred.Value; Holder.Model = items[0]; _ = deferred.Value;", "public Touch() { Holder.Mutate(); }", "")]
    [InlineData("_ = new Lazy<Touch>(() => new Touch(0)).Value;", "public Touch() { Holder.Mutate(); } public Touch(int value) { }", "")]
    [InlineData("try { _ = new Lazy<Touch>().Value; } catch (Exception) { }", "public Touch() { Holder.Mutate(); throw new InvalidOperationException(); }", "PEF021")]
    [InlineData("try { _ = new Lazy<Touch>().Value; } catch (Exception) { }", "private readonly int _value = Holder.Throw();", "PEF021")]
    [InlineData("try { _ = new Lazy<Touch>().Value; } catch (Exception) { }",
        "private readonly string _value = (string?)null ?? throw new InvalidOperationException();", "")]
    [InlineData("try { _ = new Lazy<Touch>().Value; } catch (MissingMemberException) { }", "private Touch() { Holder.Mutate(); }", "")]
    [InlineData("_ = new Lazy<Touch>().Value;", "public Touch() { Holder.Mutate(); }", "PEF021", "struct")]
    [InlineData("_ = new Lazy<Touch>().Value;", "static Touch() { Holder.Mutate(); }", "", "struct")]
    public async Task LazyDefaultConstructionEffects(string operation, string members, string expected, string kind = "sealed class")
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice, Lazy<Touch> unknown)
            {
                var items = {{Sorted}}.ToArray();
                Holder.Model = items[0];
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal {{kind}} Touch { {{members}} }
            internal static class Holder
            {
                internal static HeroReadModel Model = null!;
                internal static int Mutate() => Model.SortKey = int.MaxValue;
                internal static int Throw() { Mutate(); throw new InvalidOperationException(); }
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Fact(DisplayName = "An open generic lazy value cannot select a source constructor")]
    public async Task UnknownLazyDefaultConstructor()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read<T>()
            {
                var items = {{Sorted}}.ToArray();
                _ = new Lazy<T>().Value;
                return items;
            }
            """, "");
    }

    [Theory(DisplayName = "Field-like events invoke the handlers registered on their receiver")]
    [InlineData("signal.Changed += Change; signal.Raise();", "PEF021")]
    [InlineData("signal.Changed += () => query = " + Project + "; signal.Raise();", "PEF021")]
    [InlineData("Action handler = Change; signal.Changed += handler; signal.Changed -= handler; signal.Raise();", "")]
    [InlineData("signal.Changed += Change; var other = new Signal(); other.Changed -= Change; signal.Raise();", "PEF021")]
    [InlineData("signal.Changed += Change; var other = new Signal(); other.Raise();", "")]
    [InlineData("signal.Changed += Change;", "")]
    [InlineData("var alias = signal; signal.Changed += Change; alias.Raise();", "PEF021")]
    [InlineData("var other = new Signal(); var target = choice ? signal : other; target.Changed += Change; signal.Raise();", "PEF021")]
    [InlineData("var other = new Signal(); var target = choice ? signal : other; target.Changed += Change; new Signal().Raise();", "")]
    [InlineData("signal.Changed += Change; var other = new Signal(); var target = choice ? signal : other; target.Changed -= Change; signal.Raise();", "PEF021")]
    [InlineData("Signal.StaticChanged += Change; Signal.RaiseStatic();", "PEF021")]
    [InlineData("if (choice) signal.Changed += Change; signal.Raise();", "PEF021")]
    [InlineData("signal.Changed += Change; signal.Changed += Restore; signal.Raise();", "")]
    [InlineData("signal.Changed += Restore; signal.Changed += Change; signal.Raise();", "PEF021")]
    [InlineData("signal.Set(Change); signal.Raise();", "PEF021")]
    [InlineData("signal.Changed += Change; signal.Set(null); signal.Raise();", "")]
    [InlineData("var child = new DerivedSignal(); Signal parent = child; parent.Changed += Change; child.RaiseDerived();", "PEF021")]
    [InlineData("var child = new DerivedSignal(); Signal parent = child; parent.Changed += Change; child.Raise();", "")]
    [InlineData("var child = new DerivedSignal(); Signal parent = child; parent.Changed += Change; child.Set(null); child.RaiseDerived();", "PEF021")]
    [InlineData("var child = new DerivedSignal(); child.Set(Change); child.Raise();", "PEF021")]
    [InlineData("var child = new DerivedSignal(); child.Set(Change); child.RaiseDerived();", "")]
    [InlineData("var child = new DerivedSignal(); child.SubscribeBase(Change); child.Raise();", "PEF021")]
    [InlineData("var child = new DerivedSignal(); child.SubscribeBase(Change); child.RaiseDerived();", "")]
    [InlineData("external.Changed += Change; signal.Raise();", "")]
    [InlineData("external.Changed += Change; external.Raise();", "PEF021")]
    [InlineData("var alias = external; alias.Changed += Change; external.Raise();", "PEF021")]
    [InlineData("source.Changed += Change; signal.Raise();", "")]
    [InlineData("try { ((IEventSource)(object)new object()).Changed += Change; } catch (InvalidCastException) { } signal.Raise();", "")]
    public async Task FieldLikeEventEffects(string statement, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice, Signal external, IEventSource source)
            {
                var sorted = {{Sorted}};
                var query = sorted;
                var signal = new Signal();
                void Change() => query = {{Project}};
                void Restore() => query = sorted;
                {{statement}}
                return query.ToArray();
            }
            """, expected, """
            internal class Signal
            {
                public virtual event Action? Changed;
                public static event Action? StaticChanged;
                public void Raise() => Changed?.Invoke();
                public static void RaiseStatic() => StaticChanged?.Invoke();
                public void Set(Action? handler) => Changed = handler;
            }
            internal sealed class DerivedSignal : Signal
            {
                public override event Action? Changed;
                public void RaiseDerived() => Changed?.Invoke();
                public void SubscribeBase(Action handler) => base.Changed += handler;
            }
            internal interface IEventSource
            {
                event Action? Changed { add { } remove { } }
            }
            """);
    }

    [Fact(DisplayName = "A field-like event defined in another compilation does not imply source callback effects")]
    public async Task FieldLikeEventFromAnotherCompilation()
    {
        var source = PersistenceWorkspace.Create("Sample.External", [("Signal.cs", """
            using System;
            namespace Sample.External;
            public sealed class Signal
            {
                public event Action? Changed;
                public void Raise() => Changed?.Invoke();
            }
            """)]).ToMetadataReference();
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(Sample.External.Signal signal)
            {
                var query = {{Sorted}};
                signal.Changed += () => query = {{Project}};
                return query.ToArray();
            }
            """, "", references: source);
    }

    [Theory(DisplayName = "Creating an unused iterator does not apply its captured writes")]
    [InlineData("IEnumerable<int> Prepare() { query = " + Sorted + "; yield break; } _ = Prepare();")]
    [InlineData("IEnumerable<int> Prepare() { query = " + Sorted + "; yield return 1; } Func<IEnumerable<int>> create = Prepare; _ = create();")]
    [InlineData("async IAsyncEnumerable<int> Prepare() { await Task.Yield(); query = " + Sorted + "; yield break; } _ = Prepare();")]
    public async Task DeferredIteratorEffects(string code)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var query = {Project}; {code} return query.ToArray(); }}", "PEF021");
    }

    [Theory(DisplayName = "Enumerating a local iterator invalidates captured evidence it can change")]
    [InlineData("_ = Prepare().ToList();")]
    [InlineData("foreach (var item in Prepare().Take(1)) { if (item == 1) break; }")]
    [InlineData("_ = Prepare().First();")]
    public async Task ObservedIteratorEffects(string consume)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                IEnumerable<int> Prepare()
                {
                    query = {{Project}};
                    yield return 1;
                    query = {{Sorted}};
                }

                {{consume}}
                return query.ToArray();
            }
            """, "PEF021");
    }

    [Theory(DisplayName = "Linked-list construction enumerates the input before returning")]
    [InlineData("query = " + Project + "; yield return 1;", "_ = new LinkedList<int>(Prepare());", "PEF021")]
    [InlineData("query = new[] { new HeroReadModel() }.AsQueryable(); yield break;", "_ = new LinkedList<int>(collection: Prepare());", "PEF021,PEF022")]
    [InlineData("query = " + Project + "; if (choice) throw new InvalidOperationException(); yield break;",
        "try { _ = new LinkedList<int>(Prepare()); } catch (InvalidOperationException) { }", "PEF021")]
    [InlineData("query = " + Project + "; yield return 1;", "_ = Prepare(); _ = new LinkedList<int>();", "")]
    [InlineData("query = " + Sorted + "; yield return 1;", "_ = new LinkedList<int>(Prepare());", "")]
    public async Task LinkedListConstructorEnumeration(string iterator, string construct, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                IEnumerable<int> Prepare() { {{iterator}} }
                {{construct}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Linked lists preserve ordered projection until their elements change")]
    [InlineData("return new LinkedList<HeroReadModel>(" + Sorted + ");", "")]
    [InlineData("return new LinkedList<HeroReadModel>(" + Project + ");", "PEF021")]
    [InlineData("return new LinkedList<HeroReadModel>(new[] { new HeroReadModel() });", "PEF021,PEF022")]
    [InlineData("return new LinkedList<HeroReadModel>();", "")]
    [InlineData("var list = new LinkedList<HeroReadModel>(" + Sorted + "); list.RemoveFirst(); return list;", "")]
    [InlineData("var list = new LinkedList<HeroReadModel>(" + Sorted + "); list.AddLast(new HeroReadModel()); return list;", "PEF021,PEF022")]
    [InlineData("var list = new LinkedList<HeroReadModel>(" + Sorted + "); list.AddFirst(new LinkedListNode<HeroReadModel>(new())); return list;", "PEF021,PEF022")]
    [InlineData("var list = new LinkedList<HeroReadModel>(" + Sorted + "); list.AddAfter(list.First!, new HeroReadModel()); return list;", "PEF021,PEF022")]
    [InlineData("var list = new LinkedList<HeroReadModel>(" + Sorted + "); Action<HeroReadModel> add = ((ICollection<HeroReadModel>)list).Add; add(new()); return list;", "PEF021,PEF022")]
    [InlineData("var list = new LinkedList<HeroReadModel>(" + Sorted + "); list.First!.Value = new(); return list;", "PEF021,PEF022")]
    [InlineData("var list = new LinkedList<HeroReadModel>(" + Sorted + "); list.First!.Next!.Value = new(); return list;", "PEF021,PEF022")]
    [InlineData("var list = new LinkedList<HeroReadModel>(" + Sorted + "); var node = list.Last!; node.ValueRef = new(); return list;", "PEF021,PEF022")]
    [InlineData("var list = new LinkedList<HeroReadModel>(" + Sorted + "); ref var value = ref list.First!.ValueRef; value = new(); return list;", "PEF021,PEF022")]
    public async Task LinkedListConstructionEvidence(string statements, string expected)
    {
        await AnalyzeAsync($"public LinkedList<HeroReadModel> Read() {{ {statements} }}", expected);
    }

    [Theory(DisplayName = "Linked-list nodes preserve their elements' source aliases")]
    [InlineData("list.First!.Value.SortKey++;", "PEF021")]
    [InlineData("list.Last!.Previous!.Value.SortKey++;", "PEF021")]
    [InlineData("if (list.Find(items[0]) is { } found) found.Value.SortKey++;", "PEF021")]
    [InlineData("list.FindLast(items[0])!.Value.SortKey++;", "PEF021")]
    [InlineData("var other = new LinkedList<HeroReadModel>(new HeroReadModel[] { new() }); other.First!.Value.SortKey++;", "")]
    [InlineData("var other = new LinkedList<HeroReadModel>(new HeroReadModel[] { new() }); other.Find(other.First!.Value)!.Value.SortKey++;", "")]
    [InlineData("var copy = new LinkedList<HeroReadModel>(); copy.AddLast(new LinkedListNode<HeroReadModel>(items[0])); copy.First!.Value.SortKey++;", "PEF021")]
    [InlineData("var copy = new LinkedList<HeroReadModel>([new()]); copy.AddBefore(newNode: new LinkedListNode<HeroReadModel>(items[0]), node: copy.First!); copy.First!.Value.SortKey++;", "PEF021")]
    [InlineData("var copy = new LinkedList<HeroReadModel>([new()]); copy.AddAfter(value: items[0], node: copy.First!); copy.Last!.Value.SortKey++;", "PEF021")]
    [InlineData("var copy = new LinkedList<HeroReadModel>([new()]); copy.AddBefore(newNode: new LinkedListNode<HeroReadModel>(new()), node: copy.First!); copy.First!.Value.SortKey++;", "")]
    public async Task LinkedListElementAliases(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var items = {Sorted}.ToArray(); var list = new LinkedList<HeroReadModel>(items); {statements} return items; }}",
            expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Read-only collection wrappers preserve evidence from their source")]
    [InlineData("Array.AsReadOnly(" + Sorted + ".ToArray())")]
    [InlineData(Sorted + ".ToList().AsReadOnly()")]
    public async Task ReadOnlyCollectionWrapper(string expression)
    {
        await AnalyzeAsync($"public IReadOnlyList<HeroReadModel> Read(bool choice) => {expression};", "");
    }

    [Theory(DisplayName = "Iterator sorting must come from one ordered traversal")]
    [InlineData("yield return query.Last(); yield return query.First();", "PEF021")]
    [InlineData("foreach (var item in query) if (choice) yield return item;", "")]
    [InlineData("var items = query.ToArray(); foreach (var item in items) yield return item;", "")]
    [InlineData("var items = query.ToList().AsReadOnly(); foreach (var item in items) yield return item;", "")]
    [InlineData("var items = new ReadOnlyCollection<HeroReadModel>(query.ToList()); foreach (var item in items) yield return item;", "")]
    [InlineData("var items = new ArraySegment<HeroReadModel>(query.ToArray()); foreach (var item in items) yield return item;", "")]
    [InlineData("var list = query.ToList(); var items = list.AsReadOnly(); list.Reverse(); foreach (var item in items) yield return item;", "PEF021")]
    [InlineData("var items = query.ToArray(); foreach (var item in items) if (choice) yield return item;", "")]
    [InlineData("var items = query.ToArray(); Array.Reverse(items); foreach (var item in items) yield return item;", "PEF021")]
    [InlineData("var items = query.ToArray(); yield return items[1]; yield return items[0];", "PEF021")]
    [InlineData("foreach (var item in query) yield return item; foreach (var item in query) yield return item;", "PEF021")]
    [InlineData("for (var count = 0; count < 2; count++) foreach (var item in query) yield return item;", "PEF021")]
    public async Task IteratorOrder(string body, string expected)
    {
        await AnalyzeAsync($"public IEnumerable<HeroReadModel> Read(bool choice) {{ var query = {Sorted}; {body} }}", expected);
    }

    [Theory(DisplayName = "Iterator order accounts for later writes to yielded references")]
    [InlineData("foreach (var item in items) yield return item; items[0].SortKey = int.MaxValue;", "PEF021")]
    [InlineData("foreach (var item in items) yield return item; if (choice) items[0].SortKey++;", "PEF021")]
    [InlineData("try { foreach (var item in items) yield return item; } finally { items[0].SortKey++; }", "PEF021")]
    [InlineData("foreach (var item in items) { yield return item; item.SortKey++; }", "PEF021")]
    [InlineData("foreach (var item in items) yield return item; var alias = items[0]; alias.SortKey++;", "PEF021")]
    [InlineData("var copy = items.ToArray(); foreach (var item in items) yield return item; copy[0].SortKey++;", "PEF021")]
    [InlineData("foreach (var item in items) yield return item; var separate = new HeroReadModel(); separate.SortKey++;", "")]
    [InlineData("foreach (var item in items) yield return item; Array.Reverse(items);", "")]
    [InlineData("foreach (var item in items) yield return item; items[0] = new HeroReadModel();", "")]
    [InlineData("foreach (var item in items) yield return item; items[0].SortKey = int.MaxValue;", "", true)]
    public async Task IteratorYieldedReferenceEffects(string body, string expected, bool valueModel = false)
    {
        var model = valueModel ? "partial record struct" : "sealed partial record";
        await AnalyzeAsync($"public IEnumerable<HeroReadModel> Read(bool choice) {{ var items = {Sorted}.ToArray(); {body} }}", expected,
            $"internal {model} HeroReadModel {{ public int SortKey {{ get; set; }} }}", modelDeclaration: model);
    }

    [Theory(DisplayName = "A mapper with a different identifier, database model, or payload cannot satisfy projection")]
    [InlineData("long, LongDbModel, HeroReadModel", "LongDbModel", "HeroReadModel")]
    [InlineData("int, OtherDbModel, HeroReadModel", "OtherDbModel", "HeroReadModel")]
    [InlineData("int, HeroReadDbModel, OtherReadModel", "HeroReadDbModel", "OtherReadModel")]
    public async Task WrongMapper(string arguments, string input, string output)
    {
        var result = output == "HeroReadModel" ? "HeroReadModel" : "IReadModel";
        await AnalyzeAsync($$"""
            public {{result}}? Read(bool choice) => WrongMapper.ProjectTo(default!).FirstOrDefault();
            """, "PEF022", $$"""
            internal sealed class LongDbModel : ReadDbModel<long>;
            internal sealed class OtherDbModel : ReadDbModel<int>;
            internal sealed record OtherReadModel : IReadModel;
            internal sealed class WrongMapper : IReadModelMapper<{{arguments}}>
            {
                public static IQueryable<{{output}}> ProjectTo(IQueryable<{{input}}> input) => throw new Exception();
            }
            """);
    }

    private static async Task AnalyzeAsync(string method, string expected, string extra = "", bool modelAsStruct = false, bool modelAsSealed = true,
        string? modelDeclaration = null, string sourcePath = "Repository.cs", bool enableQuery = true, bool compile = true, bool checkOverflow = false,
        params MetadataReference[] references)
    {
        var model = modelDeclaration ?? (modelAsStruct ? "readonly record struct" : modelAsSealed ? "sealed partial record" : "partial record");
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [(sourcePath, $$"""
            using System;
            using System.Collections.Concurrent;
            using System.Collections.Generic;
            using System.Collections.ObjectModel;
            using System.Linq;
            using System.Runtime.InteropServices;
            using System.Threading.Tasks;
            using Microsoft.EntityFrameworkCore;
            using PANiXiDA.Core.Application.Persistence;
            using PANiXiDA.Core.Application.Querying;
            using PANiXiDA.Core.Application.Querying.Pagination;
            using PANiXiDA.Core.Application.Querying.Cursor;
            using PANiXiDA.Core.Application.Querying.Sorting;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.DbContexts;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
            using PANiXiDA.Core.ResultPattern;
            namespace Sample.Game.Infrastructure;
            internal sealed class HeroReadDbModel : ReadDbModel<int>;
            internal {{model}} HeroReadModel : IReadModel;
            internal sealed class GameReadDbContext(DbContextOptions<GameReadDbContext> options)
                : ReadDbContext<GameReadDbContext>(options);
            internal sealed class HeroMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>
            {
                public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> query) => query.Select(item => new HeroReadModel());
                public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> query, bool ignore) => throw new Exception();
            }
            internal sealed class HeroSorter : IReadModelSorting<HeroReadModel>
            {
                public static SortingParameters DefaultSorting => SortingParameters.None;
                public static IQueryable<HeroReadModel> ApplySorting(IQueryable<HeroReadModel> query, SortingParameters sorting) => query;
            }
            internal interface IExample : IReadRepository<int>
            {
                IAsyncEnumerable<HeroReadModel> Stream();
            }
            internal sealed partial class Adapter(GameReadDbContext context)
                : EfReadRepository<GameReadDbContext, int, HeroReadDbModel>(context){{(method.Contains("IExample.Stream", StringComparison.Ordinal) ? ", IExample" : "")}}
            {
                {{method}}
            }
            {{extra}}
            """)]).AddReferences(references);
        var options = new PersistenceWorkspace.Configuration(enableQuery ? ["query"] : []);
        var diagnostics = await PersistenceWorkspace.AnalyzeCompilationAsync(
            compilation.WithOptions(compilation.Options.WithOverflowChecks(checkOverflow)), options, compile);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }
}
