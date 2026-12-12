using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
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
}
