using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Fact(DisplayName = "Adding an unprojected item to a hash set invalidates mapping")]
    public async Task HashSetMutation()
    {
        await AnalyzeAsync($"public HeroReadModel Read(bool choice) {{ var set = {Project}.ToHashSet(); set.UnionWith([new()]); return set.First(); }}", "PEF022");
    }

    [Theory(DisplayName = "Third-party methods with array mutation names do not inherit framework effects")]
    [InlineData("ExternalArrays.Copy(new HeroReadModel[1], items, 1);")]
    [InlineData("ExternalArrays.ConstrainedCopy(new HeroReadModel[1], 0, items, 0, 1);")]
    [InlineData("_ = ExternalArrays.TryCopyTo(new HeroReadModel[1], items);")]
    [InlineData("ExternalArrays.Replace(items.AsSpan(), new HeroReadModel(), new HeroReadModel());")]
    [InlineData("ExternalArrays.Write(items.AsSpan());")]
    [InlineData("ExternalArrays.Shuffle(items.AsSpan());")]
    [InlineData("ExternalArrays.GetItems<HeroReadModel>(new HeroReadModel[1], items.AsSpan());")]
    [InlineData("ExternalArrays.Fill(items, new HeroReadModel());")]
    [InlineData("ExternalArrays.Clear(items);")]
    [InlineData("ExternalArrays.Sort(items);")]
    public async Task ArrayMutationLookalikes(string statement)
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            using System;
            public static class ExternalArrays
            {
                public static void Copy<T>(T[] sourceArray, T[] destinationArray, int length) { }
                public static void ConstrainedCopy<T>(T[] sourceArray, int sourceIndex, T[] destinationArray, int destinationIndex, int length) { }
                public static bool TryCopyTo<T>(T[] source, T[] destination) => false;
                public static void Replace<T>(Span<T> span, T oldValue, T newValue) { }
                public static void Write<T>(Span<T> destination) { }
                public static void Shuffle<T>(Span<T> values) { }
                public static void GetItems<T>(ReadOnlySpan<T> choices, Span<T> destination) { }
                public static void Fill<T>(T[] array, T value) { }
                public static void Clear<T>(T[] array) { }
                public static void Sort<T>(T[] array) { }
            }
            """);
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{statement}}
                return items;
            }
            """, "", references: reference);
    }

    [Theory(DisplayName = "Inserted items invalidate evidence from the original query")]
    [InlineData("return new List<HeroReadModel>(" + Sorted + ");", "")]
    [InlineData("return new List<HeroReadModel>();", "PEF021,PEF022")]
    [InlineData("return new List<HeroReadModel>(4);", "PEF021,PEF022")]
    [InlineData("return new List<HeroReadModel> { new HeroReadModel() };", "PEF021,PEF022")]
    [InlineData("return new List<HeroReadModel>(" + Sorted + ") { new HeroReadModel() };", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); list.Add(new HeroReadModel()); return list;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); list[0] = new HeroReadModel(); return list;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); ICollection<HeroReadModel> alias = list; alias.Add(new HeroReadModel()); return list;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); var alias = choice ? list : new List<HeroReadModel>(); alias.Add(new HeroReadModel()); return list;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Reverse(array); return array;", "PEF021")]
    [InlineData("var array = " + Sorted + ".ToArray(); Random.Shared.Shuffle(array); return array;", "PEF021")]
    [InlineData("var array = " + Sorted + ".ToArray(); var alias = array; Random.Shared.Shuffle(alias.AsSpan()); return array;", "PEF021")]
    [InlineData("var array = " + Sorted + ".ToArray(); Action<HeroReadModel[]> shuffle = Random.Shared.Shuffle; shuffle(array); return array;", "PEF021")]
    [InlineData("var array = " + Sorted + ".ToArray(); Random.Shared.Shuffle(new HeroReadModel[2]); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); Random.Shared.GetItems(new HeroReadModel[1], array.AsSpan()); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); _ = Random.Shared.GetItems(array.AsSpan(), 1); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); try { Random.Shared.GetItems(Array.Empty<HeroReadModel>(), array.AsSpan()); } catch (ArgumentException) { } return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); Random.Shared.GetItems(new HeroReadModel[1], array.AsSpan(0, 0)); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Fill(array, new HeroReadModel()); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Copy(destinationArray: array, sourceArray: new HeroReadModel[1], length: 1); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); var alias = array; Array.ConstrainedCopy(new HeroReadModel[1], 0, alias, 0, 1); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); new HeroReadModel[1].CopyTo(array, 0); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Clear(array); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Clear(array, 0, 0); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Fill(array, new HeroReadModel(), 0, 0); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Copy(new HeroReadModel[1], array, 0L); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Copy(new HeroReadModel[1], array, 1L); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.ConstrainedCopy(new HeroReadModel[1], 0, array, 0, 0); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Reverse(array, 0, 0); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Sort(array, 0, 0); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Sort(new int[array.Length], array); return array;", "PEF021")]
    [InlineData("var array = " + Sorted + ".ToArray(); new int[array.Length].AsSpan().Sort(array.AsSpan()); return array;", "PEF021")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Sort(array, items: (HeroReadModel[]?)null, Comparer<HeroReadModel>.Create((x, y) => 0)); return array;", "PEF021")]
    [InlineData("var array = " + Sorted + ".ToArray(); new List<HeroReadModel> { new() }.CopyTo(0, array, 0, 0); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Clear(array, 0, choice ? 0 : 1); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); array.SetValue(new HeroReadModel(), 0); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array alias = array; alias.SetValue(index: 0L, value: new HeroReadModel()); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); Action<object?, int> set = array.SetValue; set(new HeroReadModel(), 0); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); var other = new HeroReadModel[1]; Action<object?, int> set = other.SetValue; set(new HeroReadModel(), 0); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); new HeroReadModel[1].SetValue(new HeroReadModel(), 0); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); Array.Copy(array, new HeroReadModel[1], 1); return array;", "")]
    [InlineData("var array = " + Sorted + ".ToArray(); var alias = array; new List<HeroReadModel> { new() }.CopyTo(array); return alias;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); ICollection<HeroReadModel> values = new List<HeroReadModel> { new() }; values.CopyTo(array, 0); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); Action<HeroReadModel[]> copy = new List<HeroReadModel> { new() }.CopyTo; copy(array); return array;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); list.CopyTo(new HeroReadModel[10]); return list.ToArray();", "")]
    [InlineData("var list = " + Sorted + ".ToList(); list.Reverse(); return list;", "PEF021")]
    [InlineData("var array = " + Sorted + ".ToArray(); array[0] = new HeroReadModel(); return array;", "PEF021,PEF022")]
    [InlineData("var array = " + Sorted + ".ToArray(); (array[0], choice) = (new HeroReadModel(), false); return array;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); (list[0], choice) = (new HeroReadModel(), false); return list;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); try { GC.KeepAlive(choice); } finally { list.Insert(0, new HeroReadModel()); } return list;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); try { return list; } finally { list.Add(new HeroReadModel()); }", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); try { return list; } finally { list = new List<HeroReadModel>(); }", "")]
    [InlineData("var list = " + Sorted + ".ToList(); var unused = new List<HeroReadModel>(); unused.Add(new HeroReadModel()); return list;", "")]
    [InlineData("var list = " + Sorted + ".ToList(); ((System.Collections.IList)list).Add(new HeroReadModel()); return list;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); System.Collections.IList view = list; view.Insert(0, new HeroReadModel()); return list;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); System.Collections.IList view = list; Func<object?, int> add = view.Add; _ = add(new HeroReadModel()); return list;", "PEF021,PEF022")]
    [InlineData("var list = " + Sorted + ".ToList(); ((System.Collections.IList)list).RemoveAt(0); return list;", "")]
    [InlineData("List<HeroReadModel> items; var alias = items = " + Sorted + ".ToList(); alias.Add(new()); return items;", "PEF021,PEF022")]
    [InlineData("List<HeroReadModel> items; var alias = items = " + Sorted + ".ToList(); items.Reverse(); return alias;", "PEF021")]
    [InlineData("List<HeroReadModel> items; var alias = items = " + Sorted + ".ToList(); alias = []; alias.Add(new()); return items;", "")]
    [InlineData("return [.." + Sorted + "];", "")]
    public async Task Mutations(string statements, string expected)
    {
        await AnalyzeAsync($"public IReadOnlyList<HeroReadModel> Read(bool choice) {{ {statements} }}", expected);
    }

    [Theory(DisplayName = "Collection additions share reference elements with their source")]
    [InlineData("var copy = new List<HeroReadModel>(); copy.Add(items[0]); copy[0].SortKey++;", "PEF021")]
    [InlineData("ICollection<HeroReadModel> copy = new List<HeroReadModel>(); copy.Add(items[0]); copy.First().SortKey++;", "PEF021")]
    [InlineData("var copy = new List<HeroReadModel>(); Action<HeroReadModel> add = copy.Add; add(items[0]); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new List<HeroReadModel>(); copy.Insert(item: items[0], index: 0); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new List<HeroReadModel>(); copy.AddRange(items); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new List<HeroReadModel>(); copy.InsertRange(collection: new[] { items[0] }, index: 0); copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new HashSet<HeroReadModel>(); copy.Add(items[0]); copy.First().SortKey++;", "PEF021")]
    [InlineData("var copy = new HashSet<HeroReadModel>(); copy.UnionWith(items); copy.First().SortKey++;", "PEF021")]
    [InlineData("var copy = new List<HeroReadModel>(); copy.Add(items[0]); copy[0] = new();", "")]
    [InlineData("var copy = new List<HeroReadModel>(); copy.Add(new()); copy[0].SortKey++;", "")]
    public async Task CollectionAdditionOrigins(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Assigning a reference element shares it between the original and destination storage")]
    [InlineData("var copy = new List<HeroReadModel> { new() }; copy[0] = items[0]; copy[0].SortKey++;", "PEF021")]
    [InlineData("IList<HeroReadModel> copy = new List<HeroReadModel> { new() }; copy[0] = items[0]; copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new HeroReadModel[1]; copy[0] = items[0]; copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new HeroReadModel[1]; ref var destination = ref copy[0]; destination = items[0]; copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new HeroReadModel[1]; copy.AsSpan()[0] = items[0]; copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new HeroReadModel[1]; ref var destination = ref MemoryMarshal.GetArrayDataReference(copy); destination = items[0]; copy[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new HeroReadModel[2]; (copy[0], copy[1]) = (items[0], items[1]); copy[1].SortKey++;", "PEF021")]
    [InlineData("var copy = new List<HeroReadModel> { new() }; copy[^1] = items[0]; copy[^1].SortKey++;", "PEF021")]
    [InlineData("var copy = new List<HeroReadModel> { new() }; copy[0] = items[0]; copy[0] = new();", "")]
    [InlineData("var copy = new HeroReadModel[1]; copy[0] = new(); copy[0].SortKey++;", "")]
    public async Task CollectionAssignmentOrigins(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Bulk writes share reference elements without sharing collection storage")]
    [InlineData("Array.Copy(items, copy, items.Length); copy[0].SortKey++;", "PEF021")]
    [InlineData("Array.ConstrainedCopy(destinationArray: copy, destinationIndex: 0, sourceArray: items, sourceIndex: 0, length: items.Length); copy[0].SortKey++;", "PEF021")]
    [InlineData("items.CopyTo(copy, 0); copy[0].SortKey++;", "PEF021")]
    [InlineData("Action<Array, int> write = items.CopyTo; write(copy, 0); copy[0].SortKey++;", "PEF021")]
    [InlineData("items.AsSpan().CopyTo(copy); copy[0].SortKey++;", "PEF021")]
    [InlineData("_ = ((ReadOnlySpan<HeroReadModel>)items).TryCopyTo(copy); copy[0].SortKey++;", "PEF021")]
    [InlineData("items.AsMemory().CopyTo(copy); copy[0].SortKey++;", "PEF021")]
    [InlineData("items.ToList().CopyTo(copy); copy[0].SortKey++;", "PEF021")]
    [InlineData("Array.Fill(copy, items[0]); copy[0].SortKey++;", "PEF021")]
    [InlineData("copy.AsSpan().Fill(items[0]); copy[0].SortKey++;", "PEF021")]
    [InlineData("copy.SetValue(items[0], 0); copy[0].SortKey++;", "PEF021")]
    [InlineData("((ReadOnlySpan<HeroReadModel>)items).Replace(copy, items[0], new()); copy[1].SortKey++;", "PEF021")]
    [InlineData("Array.Copy(items, copy, items.Length); copy[0] = new();", "")]
    [InlineData("Array.Copy(items, copy, 0); Array.Fill(copy, new HeroReadModel()); copy[0].SortKey++;", "")]
    public async Task BulkCollectionTransferOrigins(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var items = {Sorted}.ToArray(); var copy = new HeroReadModel[items.Length]; {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Set lookups return the stored projection")]
    [InlineData("var set = " + Project + ".ToHashSet(); return set.TryGetValue(candidate, out var found) ? found : " + Project + ".FirstOrDefault();", "")]
    [InlineData("var set = new SortedSet<HeroReadModel>(" + Project + "); return set.TryGetValue(actualValue: out var found, equalValue: candidate) ? found : " + Project + ".FirstOrDefault();", "")]
    [InlineData("var set = " + Project + ".ToHashSet(); set.Add(new()); return set.TryGetValue(candidate, out var found) ? found : " + Project + ".FirstOrDefault();", "PEF022")]
    [InlineData("var set = " + Project + ".ToHashSet(); return set.TryGetValue(candidate, out _) ? candidate : " + Project + ".FirstOrDefault();", "PEF022")]
    public async Task SetLookupElements(string body, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel? Read(HeroReadModel candidate) {{ {body} }}", expected);
    }

    [Theory(DisplayName = "Set lookup writes projection evidence to a field or a reference property")]
    [InlineData(Project, "_matched", "")]
    [InlineData(Project, "Matched", "")]
    [InlineData("new[] { candidate }.AsQueryable()", "_matched", "PEF022")]
    [InlineData("new[] { candidate }.AsQueryable()", "Matched", "PEF022")]
    public async Task SetLookupMemberOutput(string source, string output, string expected)
    {
        await AnalyzeAsync($$"""
            private HeroReadModel _matched = null!;
            private ref HeroReadModel Matched => ref _matched;

            public HeroReadModel? Read(HeroReadModel candidate)
            {
                var set = {{source}}.ToHashSet();
                return set.TryGetValue(candidate, out {{output}}) ? _matched : {{Project}}.FirstOrDefault();
            }
            """, expected);
    }

    [Theory(DisplayName = "A bound set lookup invoked through a delegate preserves its projected output")]
    [InlineData(Project, "")]
    [InlineData("new[] { candidate }.AsQueryable()", "PEF022")]
    public async Task SetLookupThroughDelegate(string source, string expected)
    {
        await AnalyzeAsync($$"""
            private delegate bool Lookup(HeroReadModel equalValue, out HeroReadModel match);

            public HeroReadModel? Read(HeroReadModel candidate)
            {
                var set = {{source}}.ToHashSet();
                Lookup find = set.TryGetValue;
                return find(candidate, out var matched) ? matched : {{Project}}.FirstOrDefault();
            }
            """, expected);
    }

    [Theory(DisplayName = "CollectionsMarshal.SetCount invalidates the list when its length can grow")]
    [InlineData("CollectionsMarshal.SetCount(items, items.Count + 1);", "PEF021,PEF022")]
    [InlineData("CollectionsMarshal.SetCount(count: items.Count + 1, list: alias);", "PEF021,PEF022")]
    [InlineData("Action<List<HeroReadModel>, int> resize = CollectionsMarshal.SetCount; resize(alias, items.Count + 1);", "PEF021,PEF022")]
    [InlineData("var prior = items.Count; items.RemoveAt(0); CollectionsMarshal.SetCount(items, prior);", "PEF021,PEF022")]
    [InlineData("CollectionsMarshal.SetCount(items, items.Count - 1);", "")]
    [InlineData("CollectionsMarshal.SetCount(items, items.Count + -1);", "")]
    [InlineData("CollectionsMarshal.SetCount(items, items.Count - -1);", "PEF021,PEF022")]
    [InlineData("CollectionsMarshal.SetCount(items, alias.Count);", "")]
    [InlineData("var selected = choice ? items : new List<HeroReadModel>(); CollectionsMarshal.SetCount(selected, selected.Count);", "")]
    [InlineData("var selected = choice ? items : new List<HeroReadModel>(); CollectionsMarshal.SetCount(count: selected.Count - 1, list: selected);", "")]
    [InlineData("var selected = choice ? items : new List<HeroReadModel>(); CollectionsMarshal.SetCount(selected, selected.Count + 1);", "PEF021,PEF022")]
    [InlineData("var selected = choice ? items : new List<HeroReadModel>(); CollectionsMarshal.SetCount(selected, alias.Count);", "PEF021,PEF022")]
    [InlineData("var other = new List<HeroReadModel> { new(), new() }; CollectionsMarshal.SetCount(items, other.Count);", "PEF021,PEF022")]
    [InlineData("CollectionsMarshal.SetCount(items, 0);", "")]
    [InlineData("var other = new List<HeroReadModel>(); CollectionsMarshal.SetCount(other, 1);", "")]
    public async Task ListCountChanges(string statements, string expected)
    {
        await AnalyzeAsync($"public List<HeroReadModel> Read(bool choice) {{ var items = {Sorted}.ToList(); var alias = items; {statements} return alias; }}",
            expected, modelAsStruct: true);
    }

    [Theory(DisplayName = "Replacing a collection element through a ref invalidates the backing array")]
    [InlineData("ref var first = ref items[0]; first = new();", "PEF021,PEF022")]
    [InlineData("ref var first = ref items.AsSpan()[0]; first = new();", "PEF021,PEF022")]
    [InlineData("var iterator = items.AsSpan().GetEnumerator(); if (iterator.MoveNext()) { ref var first = ref iterator.Current; first = new(); }", "PEF021,PEF022")]
    [InlineData("ref var first = ref MemoryMarshal.GetArrayDataReference(items); first = new();", "PEF021,PEF022")]
    [InlineData("ref var first = ref MemoryMarshal.GetReference(items.AsSpan()); first = new();", "PEF021,PEF022")]
    [InlineData("static void Replace(ref HeroReadModel value) => value = new(); Replace(ref MemoryMarshal.GetArrayDataReference(items));", "PEF021,PEF022")]
    [InlineData("ArrayReference get = MemoryMarshal.GetArrayDataReference; ref var first = ref get(items); first = new();", "PEF021,PEF022")]
    [InlineData("var other = new HeroReadModel[1]; ref var first = ref MemoryMarshal.GetArrayDataReference(other); first = new();", "")]
    [InlineData("static void Replace(ref HeroReadModel value) => value = new(); Replace(ref items[0]);", "PEF021,PEF022")]
    [InlineData("static ref HeroReadModel Element(HeroReadModel[] values) => ref values[0]; ref var first = ref Element(items); first = new();", "PEF021,PEF022")]
    [InlineData("var other = new HeroReadModel[1]; ref var first = ref other[0]; first = new();", "")]
    public async Task RefElements(string body, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) {{ var items = {Sorted}.ToArray(); var alias = items; {body} return alias; }}",
            expected, "internal delegate ref HeroReadModel ArrayReference(HeroReadModel[] items);");
    }

    [Theory(DisplayName = "Set predicates can change the query before it is returned")]
    [InlineData("new HashSet<int> { 1 }.RemoveWhere(filter);", "PEF021")]
    [InlineData("new SortedSet<int> { 1 }.RemoveWhere(match: filter);", "PEF021")]
    [InlineData("Func<Predicate<int>, int> remove = new HashSet<int> { 1 }.RemoveWhere; _ = remove(filter);", "PEF021")]
    [InlineData("new HashSet<int> { 1 }.Remove(1);", "")]
    [InlineData("new SortedSet<int> { 1 }.RemoveWhere(item => item == 1);", "")]
    public async Task SetRemovalEffects(string statement, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                Predicate<int> filter = item => { query = {{Project}}; return true; };
                {{statement}}
                return query.ToArray();
            }
            """, expected);
    }
}
