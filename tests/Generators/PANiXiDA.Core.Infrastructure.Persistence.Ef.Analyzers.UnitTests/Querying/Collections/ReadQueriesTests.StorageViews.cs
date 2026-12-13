namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Writes through span and memory views invalidate aliases of the backing array")]
    [InlineData("items.AsSpan()[0] = new HeroReadModel();", "PEF021,PEF022")]
    [InlineData("var view = items.AsSpan().Slice(0, 1); view[0] = new HeroReadModel();", "PEF021,PEF022")]
    [InlineData("items.AsMemory().Slice(0, 1).Span[0] = new HeroReadModel();", "PEF021,PEF022")]
    [InlineData("ReadOnlyMemory<HeroReadModel> view = items; MemoryMarshal.AsMemory(view).Span[0] = new();", "PEF021,PEF022")]
    [InlineData("ReadOnlyMemory<HeroReadModel> view = items; var writable = MemoryMarshal.AsMemory(view).Slice(0, 1); writable.Span[0] = new();", "PEF021,PEF022")]
    [InlineData("ReadOnlyMemory<HeroReadModel> view = new HeroReadModel[1]; MemoryMarshal.AsMemory(view).Span[0] = new();", "")]
    [InlineData("new Span<HeroReadModel>(items)[0] = new HeroReadModel();", "PEF021,PEF022")]
    [InlineData("new Memory<HeroReadModel>(length: 1, array: items, start: 0).Span[0] = new HeroReadModel();", "PEF021,PEF022")]
    [InlineData("new Memory<HeroReadModel>(length: 1, array: new HeroReadModel[1], start: 0).Span[0] = new HeroReadModel();", "")]
    [InlineData("Span<HeroReadModel> view = items; view[0] = new HeroReadModel();", "PEF021,PEF022")]
    [InlineData("items.AsSpan().Fill(new HeroReadModel());", "PEF021,PEF022")]
    [InlineData("items.AsSpan().Replace(items[0], new HeroReadModel());", "PEF021,PEF022")]
    [InlineData("MemoryExtensions.Replace(newValue: new HeroReadModel(), oldValue: items[0], span: alias.AsSpan());", "PEF021,PEF022")]
    [InlineData("ReadOnlySpan<HeroReadModel> source = new HeroReadModel[items.Length]; source.Replace(items.AsSpan(), new(), new());", "PEF021,PEF022")]
    [InlineData("ReadOnlySpan<HeroReadModel> source = items; source.Replace(new HeroReadModel[items.Length], items[0], new());", "")]
    [InlineData("new HeroReadModel[] { new() }.AsSpan().CopyTo(items);", "PEF021,PEF022")]
    [InlineData("new HeroReadModel[] { new() }.CopyTo(items.AsSpan());", "PEF021,PEF022")]
    [InlineData("new HeroReadModel[] { new() }.CopyTo(items.AsMemory());", "PEF021,PEF022")]
    [InlineData("MemoryExtensions.CopyTo(destination: items.AsSpan(), source: new HeroReadModel[] { new() });", "PEF021,PEF022")]
    [InlineData("var source = new HeroReadModel[1]; Action<Span<HeroReadModel>> copy = source.CopyTo; copy(items.AsSpan());", "PEF021,PEF022")]
    [InlineData("items.CopyTo(new HeroReadModel[items.Length].AsSpan());", "")]
    [InlineData("items.CopyTo(new HeroReadModel[items.Length].AsMemory());", "")]
    [InlineData("Action<Span<HeroReadModel>> copy = items.CopyTo; copy(new HeroReadModel[items.Length].AsSpan());", "")]
    [InlineData("new HeroReadModel[items.Length].AsMemory().CopyTo(items.AsMemory());", "PEF021,PEF022")]
    [InlineData("ReadOnlyMemory<HeroReadModel> source = new HeroReadModel[items.Length]; _ = source.TryCopyTo(items.AsMemory());", "PEF021,PEF022")]
    [InlineData("items.AsMemory().CopyTo(new HeroReadModel[items.Length]);", "")]
    [InlineData("items.AsSpan().Reverse();", "PEF021")]
    [InlineData("new HeroReadModel[1].AsSpan()[0] = new HeroReadModel();", "")]
    [InlineData("Random.Shared.GetItems<HeroReadModel>(new HeroReadModel[] { new() }, items.AsSpan());", "PEF021,PEF022")]
    [InlineData("Random.Shared.GetItems<HeroReadModel>(destination: alias.AsSpan(), choices: new HeroReadModel[] { new() });", "PEF021,PEF022")]
    [InlineData("Random.Shared.GetItems<HeroReadModel>(items, new HeroReadModel[1].AsSpan());", "")]
    [InlineData("_ = Random.Shared.GetItems<HeroReadModel>(items, length: 1);", "")]
    [InlineData("Random.Shared.GetItems<HeroReadModel>(new HeroReadModel[] { new() }, items.AsSpan(0, 0));", "")]
    [InlineData("try { Random.Shared.GetItems<HeroReadModel>(Array.Empty<HeroReadModel>(), items.AsSpan()); } catch (ArgumentException) { }", "")]
    public async Task SpanViews(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var items = {Sorted}.ToArray(); var alias = items; {statements} return alias; }}", expected);
    }

    [Theory(DisplayName = "Writing a projected element can change the order of its collection")]
    [InlineData("items[0].SortKey = int.MaxValue;", "PEF021")]
    [InlineData("var element = items[0]; element.SortKey++;", "PEF021")]
    [InlineData("var element = items.First(); element.SortKey += 1;", "PEF021")]
    [InlineData("var element = items.AsQueryable().First(); element.SortKey += 1;", "PEF021")]
    [InlineData("var element = items.AsQueryable().SingleOrDefault(); element!.SortKey++;", "PEF021")]
    [InlineData("var query = " + Sorted + "; var element = query.First(); element.SortKey++; items = query.ToArray();", "")]
    [InlineData("var alias = items.AsSpan(); alias[0].SortKey = int.MaxValue;", "PEF021")]
    [InlineData("var list = items.ToList(); list[0].SortKey = int.MaxValue; items = list.ToArray();", "PEF021")]
    [InlineData("var list = items.ToList(); list.ForEach(item => item.SortKey = -item.SortKey); items = list.ToArray();", "PEF021")]
    [InlineData("Array.ForEach(items, item => { var alias = item; alias.SortKey++; });", "PEF021")]
    [InlineData("_ = items.Any(item => { item.SortKey++; return true; });", "PEF021")]
    [InlineData("_ = items.Aggregate((accumulator, item) => { accumulator.SortKey++; return accumulator; });", "PEF021")]
    [InlineData("_ = items.Aggregate(new HeroReadModel(), (accumulator, item) => { accumulator.SortKey++; return accumulator; });", "")]
    [InlineData("_ = items.Aggregate(seed: items[0], func: (accumulator, item) => { accumulator.SortKey++; return accumulator; });", "PEF021")]
    [InlineData("var list = items.ToList(); list.ForEach(item => { var copy = item with { SortKey = 0 }; copy.SortKey++; }); items = list.ToArray();", "")]
    [InlineData("var element = items[0] with { SortKey = 0 }; element.SortKey++;", "")]
    [InlineData("new HeroReadModel().SortKey = int.MaxValue;", "")]
    [InlineData("var sampled = new HeroReadModel[1]; Random.Shared.GetItems<HeroReadModel>(items, sampled.AsSpan()); sampled[0].SortKey++;", "PEF021")]
    [InlineData("var sampled = new HeroReadModel[1]; Random.Shared.GetItems<HeroReadModel>(new HeroReadModel[] { new() }, sampled.AsSpan()); sampled[0].SortKey++;", "")]
    [InlineData("var copy = Enumerable.Reverse(items).ToArray(); copy[0].SortKey++;", "PEF021")]
    public async Task ElementMemberWrites(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Reference aliases can change the order of their original collection")]
    [InlineData("ISortKey element = items[0]; element.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("SortableReadModel element = items[0]; element.SortKey++;", "PEF021")]
    [InlineData("((ISortKey)items.First()).SortKey++;", "PEF021")]
    [InlineData("ISortKey element = items.ToList()[0]; update(element);", "PEF021")]
    [InlineData("ISortKey element = choice ? items[0] : new HeroReadModel(); element.SortKey++;", "PEF021")]
    [InlineData("ISortKey element = new HeroReadModel(); element.SortKey++; update(element);", "")]
    [InlineData("var list = items.ToList(); list.Capacity++;", "")]
    public async Task ElementReferenceAliases(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice, Action<ISortKey> update) {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            """
            internal interface ISortKey { int SortKey { get; set; } }
            internal abstract record SortableReadModel : ISortKey { public int SortKey { get; set; } }
            internal sealed partial record HeroReadModel : SortableReadModel;
            """);
    }

    [Theory(DisplayName = "Nested reference members can change ordering through their owning elements")]
    [InlineData("var details = items[0].Details; details.SortKey++;", "PEF021")]
    [InlineData("var details = items[0].DetailField; details.SortKey++;", "PEF021")]
    [InlineData("var detail = items[0].Details.Inner; detail.SortKey++;", "PEF021")]
    [InlineData("var item = items[0]; var details = item.Details; item = new(); details.SortKey++;", "PEF021")]
    [InlineData("var details = choice ? items[0].Details : new HeroDetails(); details.SortKey++;", "PEF021")]
    [InlineData("var details = items.ToList()[0].Details; update(details);", "PEF021")]
    [InlineData("var details = new HeroReadModel().Details; details.SortKey++; update(details);", "")]
    [InlineData("var other = " + Sorted + ".ToArray(); var details = other[0].Details; details.SortKey++;", "")]
    [InlineData("var list = items.ToList(); list.Capacity++;", "")]
    public async Task NestedElementReferenceAliases(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice, Action<HeroDetails> update) {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            """
            internal sealed class HeroDetailKey { public int SortKey { get; set; } }
            internal sealed class HeroDetails
            {
                public int SortKey { get; set; }
                public HeroDetailKey Inner { get; } = new();
            }
            internal sealed partial record HeroReadModel
            {
                public HeroDetails Details { get; } = new();
                public HeroDetails DetailField = new();
            }
            """);
    }

    [Theory(DisplayName = "MemoryMarshal.TryGetArray preserves the origins of its output segment")]
    [InlineData("if (MemoryMarshal.TryGetArray<HeroReadModel>(items.AsMemory(), out var segment)) segment.Array![0] = new(); return items;", "PEF021,PEF022")]
    [InlineData("ReadOnlyMemory<HeroReadModel> view = items.AsMemory(0, 1); if (MemoryMarshal.TryGetArray(segment: out var segment, memory: view)) segment[0] = new(); return items;", "PEF021,PEF022")]
    [InlineData("GetArray get = MemoryMarshal.TryGetArray; if (get(items, out var segment)) segment[0] = new(); return items;", "PEF021,PEF022")]
    [InlineData("ReadOnlyMemory<HeroReadModel> view = new HeroReadModel[1]; if (MemoryMarshal.TryGetArray(view, out var segment)) segment[0] = new(); return items;", "")]
    [InlineData("ReadOnlyMemory<HeroReadModel> view = items; return MemoryMarshal.TryGetArray(view, out var segment) ? segment.ToArray() : items;", "")]
    public async Task RecoveredArraySegments(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var items = {Sorted}.ToArray(); {statements} }}", expected, """
            internal delegate bool GetArray(ReadOnlyMemory<HeroReadModel> memory, out ArraySegment<HeroReadModel> segment);
            """);
    }

    [Theory(DisplayName = "An array recovered into an instance field still has its original aliases")]
    [InlineData("items", "_segment", "PEF021,PEF022")]
    [InlineData("new HeroReadModel[1]", "_segment", "")]
    [InlineData("items", "holder.Segment", "PEF021,PEF022")]
    [InlineData("new HeroReadModel[1]", "holder.Segment", "")]
    public async Task RecoveredArraySegmentField(string backing, string storage, string expected)
    {
        await AnalyzeAsync($$"""
            private ArraySegment<HeroReadModel> _segment;

            public HeroReadModel[] Read(Holder holder)
            {
                var items = {{Sorted}}.ToArray();
                if (MemoryMarshal.TryGetArray<HeroReadModel>({{backing}}, out {{storage}}))
                {
                    {{storage}}.Array![0] = new();
                }

                return items;
            }
            """, expected, """
            internal sealed class Holder
            {
                internal ArraySegment<HeroReadModel> Segment;
            }
            """);
    }

    [Theory(DisplayName = "Reinterpreted spans retain the identity of their backing array")]
    [InlineData("MemoryMarshal.AsBytes(items.AsSpan())[0] = 42; return items;", "PEF021,PEF022")]
    [InlineData("MemoryMarshal.Cast<HeroReadModel, byte>(items.AsSpan())[0] = 42; return items;", "PEF021,PEF022")]
    [InlineData("var value = new HeroReadModel(); MemoryMarshal.Write(MemoryMarshal.AsBytes(items.AsSpan()), in value); return items;", "PEF021,PEF022")]
    [InlineData("var value = new HeroReadModel(); _ = MemoryMarshal.TryWrite(MemoryMarshal.AsBytes(items.AsSpan()), in value); return items;", "PEF021,PEF022")]
    [InlineData("var value = new HeroReadModel(); MemoryMarshal.Write(MemoryMarshal.AsBytes(new HeroReadModel[1].AsSpan()), in value); return items;", "")]
    [InlineData("MemoryMarshal.AsBytes(items.AsSpan()).ReplaceAny(System.Buffers.SearchValues.Create(new byte[] { 0 }), (byte)42); return items;", "PEF021,PEF022")]
    [InlineData("MemoryMarshal.AsBytes(items.AsSpan()).ReplaceAnyExcept(System.Buffers.SearchValues.Create(new byte[] { 0 }), (byte)42); return items;", "PEF021,PEF022")]
    [InlineData("MemoryExtensions.ReplaceAny((ReadOnlySpan<byte>)new byte[] { 0 }, MemoryMarshal.AsBytes(items.AsSpan()), System.Buffers.SearchValues.Create(new byte[] { 0 }), (byte)42); return items;", "PEF021,PEF022")]
    [InlineData("ReadOnlySpan<byte> source = MemoryMarshal.AsBytes(items.AsSpan()); source.ReplaceAnyExcept(new byte[source.Length], System.Buffers.SearchValues.Create(new byte[] { 0 }), (byte)42); return items;", "")]
    [InlineData("return MemoryMarshal.Cast<HeroReadModel, HeroReadModel>(items.AsSpan()).ToArray();", "")]
    public async Task ReinterpretedSpans(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var items = {Sorted}.ToArray(); {statements} }}", expected, modelAsStruct: true);
    }

    [Theory(DisplayName = "Array segments share the backing array and preserve evidence when copied")]
    [InlineData("var segment = new ArraySegment<HeroReadModel>(items); segment[0] = new(); return items;", "PEF021,PEF022")]
    [InlineData("var segment = new ArraySegment<HeroReadModel>(items, 0, 1).Slice(0, 1); segment[0] = new(); return items;", "PEF021,PEF022")]
    [InlineData("ArraySegment<HeroReadModel> segment = items; segment.Array![0] = new(); return items;", "PEF021,PEF022")]
    [InlineData("var segment = new ArraySegment<HeroReadModel>(items); new ArraySegment<HeroReadModel>(new HeroReadModel[1]).CopyTo(segment); return items;", "PEF021,PEF022")]
    [InlineData("var segment = new ArraySegment<HeroReadModel>(items); items[0] = new(); return segment.ToArray();", "PEF021,PEF022")]
    [InlineData("var segment = new ArraySegment<HeroReadModel>(items).Slice(0, 1); return segment.ToArray();", "")]
    [InlineData("var segment = new ArraySegment<HeroReadModel>(items); var copy = segment.ToArray(); segment[0] = new(); return copy;", "")]
    [InlineData("var segment = new ArraySegment<HeroReadModel>(new HeroReadModel[1]); segment[0] = new(); return items;", "")]
    public async Task ArraySegmentViews(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var items = {Sorted}.ToArray(); {statements} }}", expected);
    }

    [Theory(DisplayName = "CollectionsMarshal span writes invalidate the backing list")]
    [InlineData("System.Runtime.InteropServices.CollectionsMarshal.AsSpan(items)[0] = new HeroReadModel();", "PEF021,PEF022")]
    [InlineData("var view = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(items).Slice(0, 1); view[0] = new HeroReadModel();", "PEF021,PEF022")]
    [InlineData("System.Runtime.InteropServices.CollectionsMarshal.AsSpan(new List<HeroReadModel> { new() })[0] = new HeroReadModel();", "")]
    public async Task ListSpanViews(string statements, string expected)
    {
        await AnalyzeAsync($"public List<HeroReadModel> Read(bool choice) {{ var items = {Sorted}.ToList(); var alias = items; {statements} return alias; }}", expected);
    }

    [Theory(DisplayName = "CollectionsMarshal dictionary references distinguish the slot and its stored value")]
    [InlineData("CollectionsMarshal.GetValueRefOrNullRef(map, 0).SortKey++;", "PEF021")]
    [InlineData("ref var value = ref CollectionsMarshal.GetValueRefOrNullRef(key: 0, dictionary: map); value.SortKey++;", "PEF021")]
    [InlineData("ref var value = ref CollectionsMarshal.GetValueRefOrAddDefault(map, 0, out var exists); if (exists) value!.SortKey++;", "PEF021")]
    [InlineData("ref var value = ref CollectionsMarshal.GetValueRefOrNullRef(map, 0); value = new(); value.SortKey++;", "")]
    [InlineData("ref var value = ref CollectionsMarshal.GetValueRefOrNullRef(map, 0); value = items[1]; value.SortKey++;", "PEF021")]
    [InlineData("var other = new Dictionary<int, HeroReadModel> { [0] = new() }; CollectionsMarshal.GetValueRefOrNullRef(other, 0).SortKey++;", "")]
    [InlineData("static void Touch(ref HeroReadModel value) => value.SortKey++; Touch(ref CollectionsMarshal.GetValueRefOrNullRef(map, 0));", "PEF021")]
    [InlineData("ref var value = ref CollectionsMarshal.GetValueRefOrAddDefault(map, 1, out _); value = new();", "")]
    [InlineData("var comparer = new MutatingDictionaryComparer(); var compared = new Dictionary<int, HeroReadModel>(comparer) { [0] = new() }; comparer.Model = items[0]; _ = CollectionsMarshal.GetValueRefOrNullRef(compared, 0);", "PEF021")]
    public async Task DictionaryMarshalReferences(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var map = new Dictionary<int, HeroReadModel> { [0] = items[0] };
                {{statements}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed class MutatingDictionaryComparer : IEqualityComparer<int>
            {
                public HeroReadModel? Model;
                public bool Equals(int left, int right) => left == right;
                public int GetHashCode(int key)
                {
                    if (Model is { } model) model.SortKey++;
                    return key;
                }
            }
            """);
    }

    [Theory(DisplayName = "Dictionary marshal projection distinguishes mapped stored values and synthesized value defaults")]
    [InlineData("GetValueRefOrNullRef(map, 0)", false, "")]
    [InlineData("GetValueRefOrNullRef(map, 0)", true, "")]
    [InlineData("GetValueRefOrAddDefault(map, 1, out _)", false, "")]
    [InlineData("GetValueRefOrAddDefault(map, 1, out _)", true, "PEF022")]
    public async Task DictionaryMarshalProjection(string lookup, bool valueModel, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel Read()
            {
                var map = new Dictionary<int, HeroReadModel> { [0] = {{Project}}.First() };
                return CollectionsMarshal.{{lookup}};
            }
            """, expected, modelAsStruct: valueModel);
    }

    [Theory(DisplayName = "Span enumerators preserve mapping and observe their backing storage")]
    [InlineData("var iterator = items.AsSpan().GetEnumerator(); return iterator.MoveNext() ? iterator.Current : " + Project + ".FirstOrDefault();", "")]
    [InlineData("ReadOnlySpan<HeroReadModel> span = items; var iterator = span.GetEnumerator(); return iterator.MoveNext() ? iterator.Current : " + Project + ".FirstOrDefault();", "")]
    [InlineData("var iterator = items.AsSpan().GetEnumerator(); items[0] = new(); return iterator.MoveNext() ? iterator.Current : " + Project + ".FirstOrDefault();", "PEF022")]
    [InlineData("var iterator = new Span<HeroReadModel>(new HeroReadModel[] { new() }).GetEnumerator(); return iterator.MoveNext() ? iterator.Current : " + Project + ".FirstOrDefault();", "PEF022")]
    public async Task SpanEnumeration(string body, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel? Read(bool choice) {{ var items = {Project}.ToArray(); {body} }}", expected);
    }
}
