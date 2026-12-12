namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "A synthesized record copy follows the base copy constructor chain")]
    [InlineData("_ = new Touch() with { };", "Holder.Model.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("_ = new Touch() with { };", "", "")]
    [InlineData("try { _ = new Touch() with { }; } catch (InvalidOperationException) { }",
        "Holder.Model.SortKey = int.MaxValue; throw new InvalidOperationException();", "PEF021")]
    public async Task BaseRecordCopyEffects(string operation, string constructor, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                Holder.Model = items[0];
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal static class Holder { internal static HeroReadModel Model = null!; }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal record BaseTouch
            {
                public BaseTouch() { }
                protected BaseTouch(BaseTouch other) { {{constructor}} }
            }
            internal record IntermediateTouch : BaseTouch;
            internal sealed record Touch : IntermediateTouch;
            """);
    }

    [Theory(DisplayName = "A generated derived copy retains nested shared members and respects the base copy constructor")]
    [InlineData("copy.Derived.Model.SortKey++;", "PEF021")]
    [InlineData("copy.BaseModel.SortKey++;", "")]
    public async Task BaseRecordCopyMemberOrigins(string operation, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var source = new DerivedHolder { BaseModel = items[0], Derived = (items[0], 0) };
                var copy = source with { };
                {{operation}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal record BaseHolder
            {
                public BaseHolder() { }
                protected BaseHolder(BaseHolder source) => BaseModel = new();
                public HeroReadModel BaseModel { get; init; } = new();
            }
            internal sealed record DerivedHolder : BaseHolder
            {
                public (HeroReadModel Model, int Tag) Derived { get; init; }
            }
            """);
    }

    [Theory(DisplayName = "Anonymous properties preserve each initializer's evidence and reference origins")]
    [InlineData("var holder = new { Model = items[0] }; holder.Model.SortKey++; return items;", "PEF021")]
    [InlineData("var holder = new { Inner = new { Model = items[0] } }; holder.Inner.Model.SortKey++; return items;", "PEF021")]
    [InlineData("var holder = choice ? new { Model = items[0] } : new { Model = new HeroReadModel() }; holder.Model.SortKey++; return items;", "PEF021")]
    [InlineData("var model = items[0]; var holder = new { Model = model, Other = (model = new HeroReadModel()) }; holder.Model.SortKey++; return items;", "PEF021")]
    [InlineData("var holder = new { Model = items[0], Other = new HeroReadModel() }; holder.Other.SortKey++; return items;", "")]
    [InlineData("var holder = choice ? new { Models = items } : new { Models = new List<HeroReadModel>(items) }; return holder.Models;", "")]
    [InlineData("return new { Models = items }.Models;", "")]
    public async Task AnonymousPropertyOrigins(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read(bool choice) { var items = {{Sorted}}.ToList(); {{statements}} }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Fields and auto-properties preserve the reference assigned to each instance")]
    [InlineData("var holder = new Holder { Model = items[0] }; holder.Model.SortKey++; return items;", "PEF021")]
    [InlineData("var holder = new Holder(items[0]); holder.Model.SortKey++; return items;", "PEF021")]
    [InlineData("var holder = new Holder { Model = items[0] }; var alias = holder; alias.Model.SortKey++; return items;", "PEF021")]
    [InlineData("var holder = new Holder { Model = items[0] }; holder.Model = new(); holder.Model.SortKey++; return items;", "")]
    [InlineData("var holder = new Holder { Model = items[0] }; var other = new Holder { Model = new() }; other.Model.SortKey++; return items;", "")]
    [InlineData("var holder = new Holder { ModelProperty = items[0] }; holder.ModelProperty.SortKey++; return items;", "PEF021")]
    [InlineData("var holder = new Holder { Models = items }; return holder.Models;", "")]
    [InlineData("var holder = new Holder { Model = items[0] }; holder.ReadModel.SortKey++; return items;", "PEF021")]
    public async Task NamedMemberOrigins(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read() { var items = {{Sorted}}.ToList(); {{statements}} }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed class Holder
            {
                public Holder() { }
                public Holder(HeroReadModel model) => Model = model;
                public HeroReadModel Model = new();
                public HeroReadModel ModelProperty { get; set; } = new();
                public List<HeroReadModel> Models = [];
                public HeroReadModel ReadModel => Model;
            }
            """);
    }

    [Theory(DisplayName = "Record with expressions preserve side effects of the copy constructor")]
    [InlineData("source.SortKey = int.MaxValue;", "", "PEF021")]
    [InlineData("source.Details.SortKey++;", "SortKey = 0", "PEF021")]
    [InlineData("SortKey = source.SortKey;", "", "")]
    [InlineData("SortKey = source.SortKey;", "SortKey = int.MaxValue", "")]
    [InlineData("source.SortKey++; throw new InvalidOperationException();", "", "PEF021", true)]
    [InlineData("throw new InvalidOperationException();", "", "", true)]
    public async Task RecordCopyConstructorEffects(string constructor, string initializer, string expected, bool catches = false)
    {
        var copy = $"_ = items[0] with {{ {initializer} }};";
        var statement = catches ? $"try {{ {copy} }} catch (InvalidOperationException) {{ }}" : copy;
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read()
            {
                var items = {{Sorted}}.ToList();
                {{statement}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public HeroReadModel() { }
                private HeroReadModel(HeroReadModel source) { {{constructor}} }
                public int SortKey { get; set; }
                public HeroDetails Details { get; } = new();
            }
            internal sealed class HeroDetails { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Generated record copies share references until an initializer replaces them")]
    [InlineData("", "PEF021")]
    [InlineData("Model = new()", "")]
    public async Task GeneratedRecordCopyReferences(string initializer, string expected)
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read()
            {
                var items = {{Sorted}}.ToList();
                var holder = new Holder { Model = items[0] };
                var copy = holder with { {{initializer}} };
                copy.Model.SortKey++;
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed record Holder { public HeroReadModel Model { get; init; } = new(); }
            """);
    }

    [Theory(DisplayName = "A record copy invokes the clone of the known receiver even through a base type")]
    [InlineData("Holder", "", "DerivedHolder", "items[0]", "PEF021")]
    [InlineData("Holder", "", "DerivedHolder", "new HeroReadModel()", "")]
    [InlineData("Holder", "abstract ", "DerivedHolder", "items[0]", "PEF021")]
    [InlineData("DerivedHolder", "", "DerivedHolder", "items[0]", "PEF021")]
    [InlineData("Holder", "", "Holder", "items[0]", "")]
    public async Task VirtualRecordCopyReceiver(string view, string modifier, string actualType, string payload, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{view}} owner = new {{actualType}}({{payload}});
                _ = owner with { };
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal {{modifier}}record Holder(HeroReadModel Model);
            internal sealed record DerivedHolder : Holder
            {
                internal DerivedHolder(HeroReadModel model) : base(model) { }
                private DerivedHolder(DerivedHolder source) : base(source) => source.Model.SortKey++;
            }
            """);
    }

    [Theory(DisplayName = "Tuple-valued members preserve independent copies and shared element references")]
    [InlineData("var box = new Box { Value = (items[0], 0) }; box.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Value = (items[0], 0) }; box.Value.Item1.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Property = (items[0], 0) }; box.Property.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Value = (items[0], 0) }; var copy = box.Value; copy.Model = new(); box.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Value = (items[0], 0) }; var copy = box.Value; box.Value.Model = new(); copy.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Value = (items[0], 0) }; box.Value.Model = new(); box.Value.Model.SortKey++;", "")]
    [InlineData("var box = new Box { Value = (items[0], 0) }; box.Value = (new HeroReadModel(), 1); box.Value.Model.SortKey++;", "")]
    [InlineData("var box = new Box { Nested = ((items[0], 0), 1) }; box.Nested.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Nested = ((items[0], 0), 1) }; var copy = box.Nested; copy.Value.Model = new(); box.Nested.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Value = (items[0], 0) }; static void Update((HeroReadModel Model, int Tag) value) => value.Model.SortKey++; Update(box.Value);", "PEF021")]
    public async Task TupleMemberCopies(string operation, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed class Box
            {
                public (HeroReadModel Model, int Tag) Value;
                public (HeroReadModel Model, int Tag) Property { get; set; }
                public ((HeroReadModel Model, int Tag) Value, int Count) Nested;
            }
            """);
    }

    [Theory(DisplayName = "Struct copies have independent member storage and share element references")]
    [InlineData("var copy = holder; copy.Model = new(); holder.Model.SortKey++;", "PEF021")]
    [InlineData("var copy = holder; copy.Model.SortKey++;", "PEF021")]
    [InlineData("var copy = holder; copy.Model = new(); copy.Model.SortKey++;", "")]
    [InlineData("Holder copy = default; copy = holder; holder.Model = new(); copy.Model.SortKey++;", "PEF021")]
    [InlineData("ref var alias = ref holder; alias.Model = new(); holder.Model.SortKey++;", "")]
    [InlineData("static void Clear(Holder value) => value.Model = new(); Clear(holder); holder.Model.SortKey++;", "PEF021")]
    [InlineData("static void Clear(ref Holder value) => value.Model = new(); Clear(ref holder); holder.Model.SortKey++;", "")]
    [InlineData("static void Replace(out Holder value) => value = new Holder { Model = new() }; Replace(out _); holder.Model.SortKey++;", "PEF021")]
    [InlineData("static void Replace(out Holder value) => value = new Holder { Model = new() }; Replace(out holder); holder.Model.SortKey++;", "")]
    public async Task StructMemberCopies(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var holder = new Holder { Model = items[0] };
                {{statements}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal struct Holder { public HeroReadModel Model; }
            """);
    }

    [Theory(DisplayName = "Value-type fields and properties preserve the references of nested members")]
    [InlineData("var box = new Box { Value = holder }; box.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Value = new Holder { Model = items[0] } }; box.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Property = holder }; box.Property.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Nested = new Outer { Value = holder } }; box.Nested.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Nested = new Outer { Value = holder } }; var copy = box.Nested; box.Nested.Value.Model = new(); copy.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Nested = new Outer { Value = holder } }; var copy = box.Nested; copy.Value.Model = new(); box.Nested.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Value = holder }; var copy = box.Value; copy.Model = new(); copy.Model.SortKey++;", "")]
    [InlineData("var box = new Box { Value = holder }; holder.Model = new(); box.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Value = holder }; box.Value = new Holder { Model = new() }; box.Value.Model.SortKey++;", "")]
    [InlineData("var box = new Box { Nested = new Outer { Value = holder } }; box.Nested = new Outer { Value = new Holder { Model = new() } }; box.Nested.Value.Model.SortKey++;", "")]
    [InlineData("var box = new Box { Value = holder }; var other = box; other.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Value = holder }; static void Edit(Holder value) => value.Model.SortKey++; Edit(box.Value);", "PEF021")]
    [InlineData("var box = new Box { Value = holder }; static void Clear(Holder value) => value.Model = new(); Clear(box.Value); box.Value.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Value = holder }; ref var alias = ref box.Value; alias.Model.SortKey++;", "PEF021")]
    [InlineData("var box = new Box { Value = holder }; ref var alias = ref box.Value; alias.Model = new(); box.Value.Model.SortKey++;", "")]
    [InlineData("var box = new Box { Value = holder }; static void Clear(ref Holder value) => value.Model = new(); Clear(ref box.Value); box.Value.Model.SortKey++;", "")]
    public async Task NestedStructMemberCopies(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var holder = new Holder { Model = items[0] };
                {{statements}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal struct Holder { public HeroReadModel Model; }
            internal struct Outer { public Holder Value; }
            internal sealed class Box
            {
                public Holder Value;
                public Holder Property { get; set; }
                public Outer Nested;
            }
            """);
    }

    [Theory(DisplayName = "Assignments through a conditional struct reference merge possible member values")]
    [InlineData(Sorted, "")]
    [InlineData(Project, "PEF021")]
    [InlineData("new[] { new HeroReadModel() }.AsQueryable()", "PEF021,PEF022")]
    [InlineData(Sorted, "", true)]
    [InlineData(Project, "PEF021", true)]
    [InlineData("new[] { new HeroReadModel() }.AsQueryable()", "PEF021,PEF022", true)]
    [InlineData(Sorted, "", false, true)]
    [InlineData(Project, "PEF021", false, true)]
    [InlineData("new[] { new HeroReadModel() }.AsQueryable()", "PEF021,PEF022", false, true)]
    public async Task ConditionalStructMemberCopies(string replacement, string expected, bool memberOnly = false, bool deconstruct = false)
    {
        var value = $"new Holder {{ Query = {replacement} }}";
        var assignment = memberOnly ? $"destination.Query = {replacement};"
            : deconstruct ? $"(destination, choice) = ({value}, false);" : $"destination = {value};";
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var first = new Holder { Query = {{Sorted}} };
                var second = new Holder { Query = {{Sorted}} };
                ref var destination = ref (choice ? ref first : ref second);
                {{assignment}}
                return first.Query.ToArray();
            }
            """, expected, "internal struct Holder { public IQueryable<HeroReadModel> Query; }");
    }

    [Theory(DisplayName = "Struct member assignments preserve the original value across possible receivers")]
    [InlineData("selected.Payload = first.Payload;", "")]
    [InlineData("selected.Payload = second.Payload;", "PEF021")]
    [InlineData("(selected.Payload, choice) = (first.Payload, false);", "")]
    [InlineData("(selected.Payload, choice) = (second.Payload, false);", "PEF021")]
    public async Task ConditionalStructFieldReceivers(string assignment, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var first = new Box { Payload = new Holder { Query = {{Sorted}} } };
                var second = new Box { Payload = new Holder { Query = {{Project}} } };
                var selected = choice ? first : second;
                {{assignment}}
                return first.Payload.Query.ToArray();
            }
            """, expected, """
            internal sealed class Box { public Holder Payload; }
            internal struct Holder { public IQueryable<HeroReadModel> Query; }
            """);
    }
}
