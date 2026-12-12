namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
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
}
