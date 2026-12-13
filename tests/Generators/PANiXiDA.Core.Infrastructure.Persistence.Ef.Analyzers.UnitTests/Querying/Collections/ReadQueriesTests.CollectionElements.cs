namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "User-defined range and index members do not establish repository query evidence")]
    [InlineData("HeroReadModel[]", "new Buffer()[..]", "PEF021,PEF022")]
    [InlineData("HeroReadModel[]", "new Buffer()[1..]", "PEF021,PEF022")]
    [InlineData("HeroReadModel", "new Buffer()[^1]", "PEF022")]
    [InlineData("HeroReadModel", "new Buffer()[Index.Start]", "PEF022")]
    public async Task UserDefinedIndexers(string resultType, string expression, string expected)
    {
        await AnalyzeAsync($"public {resultType} Read() => {expression};", expected, """
            internal sealed class Buffer
            {
                public int Length => 2;
                public HeroReadModel this[int index] => new();
                public HeroReadModel[] Slice(int start, int length) => [new()];
            }
            """);
    }

    [Fact(DisplayName = "Replacing an array element preserves mapping of a previously read reference")]
    public async Task CapturedElementMapping()
    {
        await AnalyzeAsync($"public HeroReadModel Read(bool choice) {{ var items = {Sorted}.ToArray(); var element = items[0]; items[0] = new(); return element; }}", "");
    }

    [Theory(DisplayName = "Reading elements preserves mapping from the actual collection")]
    [InlineData("var items = " + Project + ".ToArray(); return items[0];", "")]
    [InlineData("IList<HeroReadModel> items = " + Project + ".ToList(); return items[0];", "")]
    [InlineData("IReadOnlyList<HeroReadModel> items = " + Project + ".ToList(); return items[0];", "")]
    [InlineData("var items = " + Project + ".ToList(); return items[0];", "")]
    [InlineData("var items = " + Project + ".ToList(); return (HeroReadModel)((System.Collections.IList)items)[0]!;", "")]
    [InlineData("var items = " + Project + ".ToArray(); return items.AsSpan()[0];", "")]
    [InlineData("var items = " + Project + ".ToArray(); return (HeroReadModel)items.GetValue(0)!;", "")]
    [InlineData("var items = " + Project + ".ToArray(); return MemoryMarshal.GetArrayDataReference(items);", "")]
    [InlineData("var items = " + Project + ".ToList(); return items[^1];", "")]
    [InlineData("var items = " + Project + ".ToArray(); ref var first = ref items[0]; return first;", "")]
    [InlineData("var items = " + Project + ".ToArray(); items[0] = new HeroReadModel(); return items[0];", "PEF022")]
    [InlineData("var items = new List<HeroReadModel> { new HeroReadModel() }; return items[0];", "PEF022")]
    public async Task IndexedResults(string body, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel Read(bool choice) {{ {body} }}", expected);
    }

    [Theory(DisplayName = "LINQ element fast paths call the actual list Count and indexer")]
    [InlineData("_ = input.First();", "PEF021")]
    [InlineData("_ = input.FirstOrDefault(-1);", "PEF021")]
    [InlineData("_ = input.Last();", "PEF021")]
    [InlineData("_ = input.LastOrDefault(static value => value > 0);", "PEF021")]
    [InlineData("_ = input.Single();", "PEF021")]
    [InlineData("_ = input.SingleOrDefault(-1);", "PEF021")]
    [InlineData("_ = input.ElementAt(0);", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(0);", "PEF021")]
    [InlineData("_ = input.ElementAt(^1);", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(^1);", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(^0);", "")]
    [InlineData("_ = input.ElementAt(Index.FromStart(0));", "", "_model.SortKey++;", "")]
    [InlineData("_ = input.ElementAt(default(Index));", "", "_model.SortKey++;", "")]
    [InlineData("_ = input.ElementAt(new Index());", "", "_model.SortKey++;", "")]
    [InlineData("_ = input.ElementAt(Index.FromEnd(1));", "PEF021", "_model.SortKey++;", "")]
    [InlineData("_ = input.ElementAt(FromStart(0));", "PEF021", "_model.SortKey++;", "")]
    [InlineData("_ = input.ElementAtOrDefault(End);", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(Index.Start);", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(Index.End);", "")]
    [InlineData("_ = input.ElementAtOrDefault(new Index(0, fromEnd: false));", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(new Index(fromEnd: true, value: 0));", "")]
    [InlineData("_ = input.ElementAtOrDefault((Index)0);", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(Index.FromStart(1));", "")]
    [InlineData("_ = input.ElementAtOrDefault(Index.FromEnd(1));", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(new Index(0, fromEnd: choice));", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(new Index(offset));", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(new Index(offset, fromEnd: true));", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(position);", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(Index.FromStart(offset));", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(FromOther());", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(OtherEnd);", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault((Index)new Offset(1));", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(-new Offset(1));", "PEF021")]
    [InlineData("_ = input.ElementAtOrDefault(default(Index));", "PEF021")]
    [InlineData("_ = input.ElementAt(0);", "", "_model.SortKey++;", "")]
    [InlineData("_ = input.First();", "", "", "_model.SortKey++;", 0)]
    [InlineData("_ = input.SingleOrDefault();", "", "", "_model.SortKey++;", 2)]
    [InlineData("_ = input.ElementAtOrDefault(1);", "")]
    [InlineData("_ = input.ElementAtOrDefault(-1);", "")]
    [InlineData("_ = input.First();", "PEF021", "_model.SortKey++;", "", 0)]
    [InlineData("_ = input.First();", "PEF021", "return Environment.ProcessorCount;")]
    [InlineData("_ = input.ElementAtOrDefault(0);", "PEF021", "return Environment.ProcessorCount;")]
    [InlineData("_ = input.First(static value => value > 0);", "")]
    [InlineData("_ = input.Single(static value => value > 0);", "")]
    [InlineData("_ = input.First();", "", "", "", 1, "_model.SortKey++;")]
    [InlineData("try { _ = input.First(); } catch (InvalidOperationException) { }", "PEF021", "",
        "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("try { _ = input.First(); } catch (InvalidOperationException) { }", "PEF021", "",
        "_model.SortKey++; throw new InvalidOperationException();")]
    [InlineData("_ = input.SequenceEqual(new[] { 1 });", "PEF021")]
    [InlineData("_ = new[] { 1 }.SequenceEqual(input);", "PEF021")]
    [InlineData("_ = input.SequenceEqual(new[] { 1, 2 });", "")]
    [InlineData("_ = array.SequenceEqual(input);", "PEF021")]
    [InlineData("_ = input.SequenceEqual(Array.Empty<int>());", "", "", "_model.SortKey++;", 0)]
    [InlineData("_ = input.SequenceEqual(new[] { 1 });", "", "", "", 1, "_model.SortKey++;")]
    [InlineData("_ = input.SequenceEqual(input);", "PEF021", "", "_model.SortKey++;", 2)]
    [InlineData("_ = input.SequenceEqual(input);", "PEF021", "return Math.Abs(Environment.TickCount);", "_model.SortKey++;")]
    [InlineData("try { _ = Enumerable.SequenceEqual<int>(null!, input); } catch (ArgumentNullException) { }", "")]
    [InlineData("try { _ = input.SequenceEqual(null!); } catch (ArgumentNullException) { }", "")]
    [InlineData("try { _ = input.SequenceEqual(new[] { 1 }); } catch (InvalidOperationException) { }", "PEF021",
        "_model.SortKey++; throw new InvalidOperationException();")]
    [InlineData("try { _ = new[] { 1 }.SequenceEqual(input); } catch (InvalidOperationException) { }", "PEF021",
        "_model.SortKey++; throw new InvalidOperationException();")]
    [InlineData("try { _ = new[] { 1 }.SequenceEqual(input); } catch (InvalidOperationException) { }", "PEF021",
        "", "_model.SortKey++; throw new InvalidOperationException();")]
    [InlineData("_ = input.SequenceEqual(new[] { 1 });", "PEF021", "return Math.Max(0, _model.SortKey);")]
    [InlineData("try { _ = input.SequenceEqual(new[] { 1 }); } catch (InvalidOperationException) { }", "PEF021", "",
        "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("try { _ = input.SequenceEqual(new[] { 1 }); } catch (InvalidOperationException) { }", "PEF021",
        "if (_counted()) { _model.SortKey++; throw new InvalidOperationException(); } _counted = static () => true;", "")]
    [InlineData("_ = input.SequenceEqual(new[] { 1 });", "PEF021",
        "var size = _readCount(); _readCount = static () => Environment.ProcessorCount; return size;")]
    [InlineData("_ = input.SequenceEqual(new TouchList(new HeroReadModel()));", "PEF021",
        "var size = _readCount(); _readCount = static () => Environment.ProcessorCount; return size;")]
    [InlineData("_ = input.SequenceEqual(new[] { 1 });", "PEF021",
        "var initial = _initialCount; _initialCount = null; if (initial is null) return Environment.ProcessorCount; return 1;")]
    [InlineData("try { _ = input.SequenceEqual(Array.Empty<int>()); } catch (ArgumentOutOfRangeException) { }", "PEF021",
        "var initial = _initialCount; _initialCount = null; if (initial is null) return Environment.ProcessorCount; return 0;")]
    [InlineData("try { _ = input.SequenceEqual(new[] { 1 }); } catch (InvalidOperationException) { }", "PEF021",
        "", "_model.SortKey++; throw new InvalidOperationException();")]
    public async Task LinqListElementEffects(string operation, string expected, string count = "", string indexer = "_model.SortKey = int.MaxValue;",
        int size = 1, string enumerate = "")
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice, int offset, Index position, int[] array)
            {
                var items = {{Sorted}}.ToArray();
                IEnumerable<int> input = new TouchList(items[0]);
                {{operation}}
                return items;
            }
            private static Index FromStart(int offset) => Index.FromEnd(offset + 1);
            private static Index End => Index.Start;
            private static Index FromOther() => Index.FromEnd(1);
            private static Index OtherEnd => Index.FromEnd(1);

            private readonly record struct Offset(int Value)
            {
                public static explicit operator Index(Offset offset) => Index.FromEnd(offset.Value);
                public static Index operator -(Offset offset) => (Index)offset;
            }
            """, expected, $$"""
            internal sealed class TouchList : IList<int>
            {
                private readonly HeroReadModel _model;
                private Func<bool> _counted = static () => false;
                private Func<int> _readCount = static () => 1;
                private string? _initialCount = "known";
                public TouchList(HeroReadModel model) => _model = model;
                int ICollection<int>.Count { get { {{count}} return {{size}}; } }
                int IList<int>.this[int index] { get { {{indexer}} return 1; } set { } }
                public bool IsReadOnly => true;
                public void Add(int item) { }
                public void Clear() { }
                public bool Contains(int item) => false;
                public void CopyTo(int[] array, int index) { }
                public bool Remove(int item) => false;
                public int IndexOf(int item) => -1;
                public void Insert(int index, int item) { }
                public void RemoveAt(int index) { }
                public IEnumerator<int> GetEnumerator() { {{enumerate}} yield return 1; }
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Linked-list construction enumerates the input before returning")]
    [InlineData("query = " + Project + "; yield return 1;", "_ = new LinkedList<int>(Prepare());", "PEF021")]
    [InlineData("query = new[] { new HeroReadModel() }.AsQueryable(); yield break;", "_ = new LinkedList<int>(collection: Prepare());", "PEF021,PEF022")]
    [InlineData("query = " + Project + "; if (choice) throw new InvalidOperationException(); yield break;",
        "try { _ = new LinkedList<int>(Prepare()); } catch (InvalidOperationException) { }", "PEF021")]
    [InlineData("query = " + Project + "; yield return 1;", "_ = Prepare(); _ = new LinkedList<int>();", "")]
    [InlineData("query = " + Sorted + "; yield return 1;", "_ = new LinkedList<int>(Prepare());", "")]
    public async Task LinkedListConstructorEnumeration(string iterator, string construct, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var query = {{Sorted}};
                IEnumerable<int> Prepare() { {{iterator}} }
                {{construct}}
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Linked lists preserve ordered projection until their elements change")]
    [InlineData("return new LinkedList<HeroReadModel>(" + Sorted + ");", "")]
    [InlineData("return new LinkedList<HeroReadModel>(" + Project + ");", "PEF021")]
    [InlineData("return new LinkedList<HeroReadModel>(new[] { new HeroReadModel() });", "PEF021,PEF022")]
    [InlineData("return new LinkedList<HeroReadModel>();", "PEF021,PEF022")]
    [InlineData("var list = new LinkedList<HeroReadModel>(" + Sorted + "); list.RemoveFirst(); return list;", "")]
    [InlineData("var list = new LinkedList<HeroReadModel>(" + Sorted + "); list.AddLast(new HeroReadModel()); return list;", "PEF021,PEF022")]
    [InlineData("var list = new LinkedList<HeroReadModel>(" + Sorted + "); list.AddFirst(new LinkedListNode<HeroReadModel>(new())); return list;", "PEF021,PEF022")]
    [InlineData("var list = new LinkedList<HeroReadModel>(" + Sorted + "); list.AddAfter(list.First!, new HeroReadModel()); return list;", "PEF021,PEF022")]
    [InlineData("var list = new LinkedList<HeroReadModel>(" + Sorted + "); Action<HeroReadModel> add = ((ICollection<HeroReadModel>)list).Add; add(new()); return list;", "PEF021,PEF022")]
    [InlineData("var list = new LinkedList<HeroReadModel>(" + Sorted + "); list.First!.Value = new(); return list;", "PEF021,PEF022")]
    [InlineData("var list = new LinkedList<HeroReadModel>(" + Sorted + "); list.First!.Next!.Value = new(); return list;", "PEF021,PEF022")]
    [InlineData("var list = new LinkedList<HeroReadModel>(" + Sorted + "); var node = list.Last!; node.ValueRef = new(); return list;", "PEF021,PEF022")]
    [InlineData("var list = new LinkedList<HeroReadModel>(" + Sorted + "); ref var value = ref list.First!.ValueRef; value = new(); return list;", "PEF021,PEF022")]
    public async Task LinkedListConstructionEvidence(string statements, string expected)
    {
        await AnalyzeAsync($"public LinkedList<HeroReadModel> Read() {{ {statements} }}", expected);
    }

    [Theory(DisplayName = "Linked-list nodes preserve their elements' source aliases")]
    [InlineData("list.First!.Value.SortKey++;", "PEF021")]
    [InlineData("list.Last!.Previous!.Value.SortKey++;", "PEF021")]
    [InlineData("if (list.Find(items[0]) is { } found) found.Value.SortKey++;", "PEF021")]
    [InlineData("list.FindLast(items[0])!.Value.SortKey++;", "PEF021")]
    [InlineData("var other = new LinkedList<HeroReadModel>(new HeroReadModel[] { new() }); other.First!.Value.SortKey++;", "")]
    [InlineData("var other = new LinkedList<HeroReadModel>(new HeroReadModel[] { new() }); other.Find(other.First!.Value)!.Value.SortKey++;", "")]
    [InlineData("var copy = new LinkedList<HeroReadModel>(); copy.AddLast(new LinkedListNode<HeroReadModel>(items[0])); copy.First!.Value.SortKey++;", "PEF021")]
    [InlineData("var copy = new LinkedList<HeroReadModel>([new()]); copy.AddBefore(newNode: new LinkedListNode<HeroReadModel>(items[0]), node: copy.First!); copy.First!.Value.SortKey++;", "PEF021")]
    [InlineData("var copy = new LinkedList<HeroReadModel>([new()]); copy.AddAfter(value: items[0], node: copy.First!); copy.Last!.Value.SortKey++;", "PEF021")]
    [InlineData("var copy = new LinkedList<HeroReadModel>([new()]); copy.AddBefore(newNode: new LinkedListNode<HeroReadModel>(new()), node: copy.First!); copy.First!.Value.SortKey++;", "")]
    public async Task LinkedListElementAliases(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var items = {Sorted}.ToArray(); var list = new LinkedList<HeroReadModel>(items); {statements} return items; }}",
            expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }
}
