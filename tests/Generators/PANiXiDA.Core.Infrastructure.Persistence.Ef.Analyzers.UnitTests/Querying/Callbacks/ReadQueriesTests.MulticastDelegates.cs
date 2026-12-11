using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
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
}
