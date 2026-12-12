namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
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
}
