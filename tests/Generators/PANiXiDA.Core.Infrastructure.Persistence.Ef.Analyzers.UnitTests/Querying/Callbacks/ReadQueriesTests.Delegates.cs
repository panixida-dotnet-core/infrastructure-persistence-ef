namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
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
}
