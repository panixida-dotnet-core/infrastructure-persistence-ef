using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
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
}
