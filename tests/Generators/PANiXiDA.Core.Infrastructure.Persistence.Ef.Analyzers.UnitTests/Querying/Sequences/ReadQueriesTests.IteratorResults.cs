namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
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
}
