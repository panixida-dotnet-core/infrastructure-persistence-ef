using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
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
}
