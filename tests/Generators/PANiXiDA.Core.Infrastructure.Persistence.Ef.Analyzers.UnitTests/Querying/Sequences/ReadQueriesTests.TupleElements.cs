using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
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
}
