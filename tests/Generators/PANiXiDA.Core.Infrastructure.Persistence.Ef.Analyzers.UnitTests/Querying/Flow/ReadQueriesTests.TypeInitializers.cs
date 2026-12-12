namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Source type initializers execute at the first applicable operation")]
    [InlineData("static Touch() { Mutate(); }", "public Touch() { }", "_ = new Touch();", "PEF021")]
    [InlineData("static Touch() { Mutate(); }", "", "_ = new Touch();", "PEF021")]
    [InlineData("static Touch() { Mutate(); }", "", "Touch.Call();", "PEF021")]
    [InlineData("static Touch() { Mutate(); }", "", "Action action = Touch.Call; action();", "PEF021")]
    [InlineData("static Touch() { Mutate(); }", "", "_ = (Action)Touch.Call;", "")]
    [InlineData("static Touch() { Mutate(); }", "", "Parallel.Invoke(Touch.Call);", "PEF021")]
    [InlineData("static Touch() { Mutate(); throw new InvalidOperationException(); }", "",
        "Action action = Touch.Call; try { action(); } catch (TypeInitializationException) { }", "PEF021")]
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
}
