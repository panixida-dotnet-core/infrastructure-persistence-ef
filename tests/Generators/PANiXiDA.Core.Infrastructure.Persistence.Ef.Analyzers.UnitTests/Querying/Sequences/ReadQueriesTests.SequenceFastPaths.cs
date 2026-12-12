namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Later sequence comparisons observe reference changes made by earlier comparisons")]
    [InlineData(0, "")]
    [InlineData(1, "")]
    [InlineData(2, "PEF021")]
    public async Task RepeatedSequenceComparison(int count, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var target = new HeroReadModel();
                var comparer = EqualityComparer<int>.Create((left, right) =>
                {
                    target.SortKey++;
                    target = items[0];
                    return left == right;
                }, static value => value);
                _ = Enumerable.SequenceEqual(new int[{{count}}], new int[{{count}}], comparer);
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "LINQ collection count fast paths invoke the actual getter without enumeration")]
    [InlineData("_ = input.Count();", "PEF021")]
    [InlineData("_ = Enumerable.Any(source: input);", "PEF021")]
    [InlineData("_ = input.TryGetNonEnumeratedCount(out _);", "PEF021")]
    [InlineData("_ = input.AsEnumerable().Count();", "PEF021")]
    [InlineData("IEnumerable<int> source = choice ? input : Array.Empty<int>(); _ = source.Count();", "PEF021")]
    [InlineData("Func<IEnumerable<int>, int> count = Enumerable.Count; _ = count(input);", "PEF021")]
    [InlineData("Func<int> count = input.Count; _ = count();", "PEF021")]
    [InlineData("_ = new TouchCollection(new HeroReadModel()).Count();", "")]
    [InlineData("_ = input.Where(x => x > 0);", "")]
    [InlineData("_ = input.Count(static _ => true);", "")]
    [InlineData("_ = input.Any(static _ => true);", "")]
    [InlineData("_ = input.LongCount();", "")]
    [InlineData("_ = input.Count();", "", "_ = _model.SortKey;", "_model.SortKey++; ")]
    [InlineData("_ = input.TryGetNonEnumeratedCount(out _);", "", "_ = _model.SortKey;", "_model.SortKey++; ")]
    [InlineData("_ = input.Count(static _ => true);", "PEF021", "_ = _model.SortKey;", "_model.SortKey++; ")]
    [InlineData("_ = input.LongCount();", "PEF021", "_ = _model.SortKey;", "_model.SortKey++; ")]
    [InlineData("try { _ = input.Count(); } catch (InvalidOperationException) { }", "PEF021", "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("_ = input.Count();", "", "_ = _model.SortKey;", "", "_model.SortKey++;")]
    [InlineData("_ = input.Count();", "PEF021", "", "", "_model.SortKey++;", true)]
    [InlineData("_ = input.ToArray();", "PEF021", "", "", "", false, "_model.SortKey = int.MaxValue;")]
    [InlineData("_ = input.ToList();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.ToArray();", "PEF021")]
    [InlineData("_ = input.ToArray();", "", "", "_model.SortKey++; ")]
    [InlineData("_ = input.ToArray();", "", "", "", "_model.SortKey++;", true, "_model.SortKey++;")]
    [InlineData("_ = input.ToArray();", "", "", "", "", false, "_model.SortKey++;", 0)]
    [InlineData("_ = input.ToList();", "", "", "", "", false, "_model.SortKey++;", 0)]
    [InlineData("try { _ = input.ToArray(); } catch (InvalidOperationException) { }", "PEF021", "", "", "", false,
        "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("_ = new List<int>(input);", "PEF021", "", "", "", false, "_model.SortKey = int.MaxValue;")]
    [InlineData("_ = new List<int>(input);", "PEF021")]
    [InlineData("_ = new List<int>(input);", "", "", "_model.SortKey++; ")]
    [InlineData("_ = new List<int>(input);", "PEF021", "", "_model.SortKey++;", "", true)]
    [InlineData("_ = new List<int>(input);", "", "", "", "", false, "_model.SortKey++;", 0)]
    [InlineData("try { _ = new List<int>(input); } catch (InvalidOperationException) { }", "PEF021", "", "", "", false,
        "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("new List<int>().AddRange(input);", "PEF021", "", "", "", false, "_model.SortKey = int.MaxValue;")]
    [InlineData("new List<int>().InsertRange(collection: input, index: 0);", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("var destination = new List<int>(); destination.AddRange(input);", "PEF021")]
    [InlineData("var destination = new List<int>(); Action<IEnumerable<int>> add = destination.AddRange; add(input);", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("new List<int>().AddRange(input);", "", "", "_model.SortKey++; ")]
    [InlineData("new List<int>().InsertRange(0, input);", "PEF021", "", "_model.SortKey++;", "", true)]
    [InlineData("new List<int>().InsertRange(0, input);", "", "", "", "", false, "_model.SortKey++;", 0)]
    [InlineData("try { new List<int>().InsertRange(0, input); } catch (InvalidOperationException) { }", "PEF021", "", "", "", false,
        "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("try { new List<int>().InsertRange(-1, input); } catch (ArgumentOutOfRangeException) { }", "", "_model.SortKey++;", "", "", false, "_model.SortKey++;")]
    [InlineData("try { new List<int>().InsertRange(1, input); } catch (ArgumentOutOfRangeException) { }", "", "_model.SortKey++;", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = new Queue<int>(input);", "PEF021", "", "", "", false, "_model.SortKey = int.MaxValue;")]
    [InlineData("_ = new Queue<int>(input);", "PEF021")]
    [InlineData("_ = new Queue<int>(input);", "", "", "_model.SortKey++;")]
    [InlineData("_ = new Queue<int>(input);", "", "", "", "", false, "_model.SortKey++;", 0)]
    [InlineData("_ = new Queue<int>(input);", "PEF021", "", "_model.SortKey++;", "", true)]
    [InlineData("try { _ = new Queue<int>(input); } catch (InvalidOperationException) { }", "PEF021", "", "", "", false,
        "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("_ = new Stack<int>(input);", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = new Stack<int>(input);", "", "", "_model.SortKey++;")]
    [InlineData("_ = new SortedSet<int>(input);", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = new SortedSet<int>(input);", "", "", "_model.SortKey++;")]
    [InlineData("_ = new HashSet<int>(input);", "PEF021")]
    [InlineData("_ = new HashSet<int>(input);", "PEF021", "", "_model.SortKey++;")]
    [InlineData("_ = new HashSet<int>(input);", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = Enumerable.Contains(input, 1);", "PEF021", "", "", "", false, "", 1, "_model.SortKey = int.MaxValue;")]
    [InlineData("_ = input.Contains(1);", "", "", "_model.SortKey++;", "", false, "", 1, "")]
    [InlineData("_ = Enumerable.Contains(value: 1, source: input);", "PEF021", "", "", "", false, "", 1, "_model.SortKey++;")]
    [InlineData("Func<IEnumerable<int>, int, bool> contains = Enumerable.Contains; _ = contains(input, 1);", "PEF021", "", "", "", false, "", 1, "_model.SortKey++;")]
    [InlineData("_ = input.Contains(1, comparer: null);", "", "", "", "", false, "", 1, "_model.SortKey++;")]
    [InlineData("_ = input.Contains(1, EqualityComparer<int>.Default);", "PEF021", "", "_model.SortKey++;", "", false, "", 1, "")]
    [InlineData("_ = Enumerable.Contains(input, 1);", "PEF021", "", "_model.SortKey++;", "", true, "", 1, "")]
    [InlineData("_ = Enumerable.Contains(choice ? Array.Empty<int>() : input, 1);", "PEF021", "", "", "", false, "", 1, "_model.SortKey++;")]
    [InlineData("try { _ = input.Contains(1); } catch (InvalidOperationException) { }", "PEF021", "", "", "", false, "", 1,
        "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("try { _ = input.Contains(1); } catch (InvalidOperationException) { }", "PEF021", "", "", "", false, "", 1,
        "_model.SortKey++; throw new InvalidOperationException();")]
    [InlineData("_ = input.SequenceEqual(new[] { 1 });", "PEF021")]
    [InlineData("_ = new[] { 1 }.SequenceEqual(input);", "PEF021")]
    [InlineData("_ = Enumerable.SequenceEqual(second: input, first: Array.Empty<int>());", "PEF021")]
    [InlineData("_ = input.SequenceEqual(new[] { 1 }, EqualityComparer<int>.Default);", "PEF021")]
    [InlineData("_ = input.SequenceEqual(Enumerable.Range(1, 1).Where(static x => x > 0));", "")]
    [InlineData("_ = input.SequenceEqual(new[] { 1, 2 });", "", "", "_model.SortKey++;")]
    [InlineData("_ = input.SequenceEqual(new[] { 1 });", "PEF021", "", "_model.SortKey++;")]
    [InlineData("try { _ = new[] { 1 }.SequenceEqual(input); } catch (InvalidOperationException) { }", "PEF021",
        "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("_ = input.Reverse().ToArray();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().ToList();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().Where(static value => value > 0).Count();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("foreach (var value in input.Reverse()) GC.KeepAlive(value);", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().LongCount();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().ToArray();", "PEF021")]
    [InlineData("_ = input.Reverse().ToArray();", "", "", "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().ToArray();", "", "", "", "", false, "_model.SortKey++;", 0)]
    [InlineData("_ = input.Reverse().ToArray();", "PEF021", "", "_model.SortKey++;", "", true)]
    [InlineData("_ = input.Reverse();", "", "_model.SortKey++;", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().Count();", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().Count();", "PEF021")]
    [InlineData("_ = input.Reverse().Any();", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().Any(static value => value > 0);", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().Count(static value => value > 0);", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().First();", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().Last();", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().LastOrDefault();", "PEF021", "", "_model.SortKey++;", "", false, "")]
    [InlineData("_ = input.Reverse().TryGetNonEnumeratedCount(out _);", "PEF021")]
    [InlineData("_ = input.Reverse().Contains(1);", "PEF021", "", "", "", false, "", 1, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().Contains(1);", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Reverse().Contains(1, EqualityComparer<int>.Default);", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("Func<IEnumerable<int>, IEnumerable<int>> reverse = Enumerable.Reverse; _ = reverse(input).ToList();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("try { _ = input.Reverse().ToArray(); } catch (InvalidOperationException) { }", "PEF021", "",
        "", "", false, "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("_ = new TouchCollection(items[0]).OrderBy(static value => value).ToArray();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.OrderByDescending(static value => value).ToList();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.Order().ToArray();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.OrderDescending().ToList();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.OrderBy(static value => value).ThenBy(static value => value).ThenByDescending(static value => value).ToArray();",
        "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.OrderBy(static value => value).Where(static value => value > 0).Count();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("foreach (var value in input.OrderBy(static value => value)) GC.KeepAlive(value);", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.OrderBy(static value => value).ToArray();", "", "", "_model.SortKey++;")]
    [InlineData("_ = input.OrderBy(static value => value).ToArray();", "", "", "", "", false, "_model.SortKey++;", 0)]
    [InlineData("_ = input.OrderBy(static value => value).ToArray();", "PEF021", "", "_model.SortKey++;", "", true)]
    [InlineData("_ = input.OrderBy(static value => value);", "", "_model.SortKey++;", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.OrderBy(_ => items[0].SortKey++).Count();", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.OrderBy(static value => value).ThenBy(static value => value).Count();", "PEF021")]
    [InlineData("_ = input.OrderBy(_ => items[0].SortKey++).TryGetNonEnumeratedCount(out _);", "PEF021")]
    [InlineData("_ = input.OrderBy(_ => items[0].SortKey++).Any();", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = new[] { 1, 2 }.OrderBy(_ => items[0].SortKey++).Any(static value => value > 0);", "PEF021", "")]
    [InlineData("_ = new[] { 1, 2 }.OrderBy(_ => items[0].SortKey++).Count(static value => value > 0);", "PEF021", "")]
    [InlineData("_ = input.Reverse().OrderBy(_ => items[0].SortKey++).Any();", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("var branch = choice ? input.Reverse() : input.OrderBy(static value => value); _ = branch.OrderBy(_ => items[0].SortKey++).Any();",
        "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("var branch = choice ? input.Reverse() : input.OrderBy(static value => value); _ = branch.OrderBy(_ => items[0].SortKey++).Any();",
        "PEF021", "_model.SortKey++;", "", "", false, "")]
    [InlineData("_ = input.Where(static value => value > 0).OrderBy(_ => items[0].SortKey++).Any();", "PEF021", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.OrderBy(static value => value).First();", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.OrderBy(static value => value).Last(static value => value != 0);", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.OrderBy(static value => value).First();", "PEF021", "", "_model.SortKey++;")]
    [InlineData("_ = input.OrderBy(static value => value).Contains(1);", "PEF021", "", "", "", false, "", 1, "_model.SortKey++;")]
    [InlineData("try { _ = input.OrderBy(static value => value).ToArray(); } catch (InvalidOperationException) { }", "PEF021", "",
        "", "", false, "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("try { _ = input.ToArray(); } catch (InvalidOperationException) { }", "PEF021",
        "_model.SortKey++; throw new InvalidOperationException();")]
    [InlineData("_ = new TouchCollection(items[0]).ToDictionary(static value => value);", "PEF021")]
    [InlineData("_ = input.ToDictionary(static value => value, static value => value);", "PEF021")]
    [InlineData("_ = Enumerable.ToDictionary(keySelector: static value => value, source: input);", "PEF021")]
    [InlineData("_ = input.ToDictionary(static value => value);", "PEF021", "", "", "_model.SortKey++;", true)]
    [InlineData("_ = input.ToDictionary(static value => value);", "PEF021", "", "_model.SortKey++;")]
    [InlineData("_ = input.ToDictionary(static value => value);", "", "", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = input.ToDictionary(value => value + items[0].SortKey++);", "", "", "_model.SortKey++;", "", false, "", 0)]
    [InlineData("try { _ = input.ToDictionary(static value => value); } catch (InvalidOperationException) { }", "PEF021",
        "if (_model.SortKey >= 0) { _model.SortKey++; throw new InvalidOperationException(); }")]
    [InlineData("_ = new LinkedList<int>(input);", "", "_model.SortKey++;", "", "", false, "_model.SortKey++;")]
    [InlineData("_ = new LinkedList<int>(input);", "PEF021", "", "_model.SortKey++;")]
    public async Task LinqCollectionCountEffects(string operation, string expected, string count = "_model.SortKey = int.MaxValue;", string enumerate = "",
        string nonGenericCount = "", bool nonGenericOnly = false, string copy = "", int size = 1, string contains = "")
    {
        var contract = nonGenericOnly ? "IEnumerable<int>" : "ICollection<int>";
        var getter = nonGenericOnly ? "" : $"int ICollection<int>.Count {{ get {{ {count} return {size}; }} }}";
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var items = {{Sorted}}.ToArray();
                IEnumerable<int> input = new TouchCollection(items[0]);
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed class TouchCollection : {{contract}}, System.Collections.ICollection
            {
                private readonly HeroReadModel _model;
                public TouchCollection(HeroReadModel model) => _model = model;
                {{getter}}
                int System.Collections.ICollection.Count { get { {{nonGenericCount}} return 1; } }
                public bool IsReadOnly => true;
                public bool IsSynchronized => false;
                public object SyncRoot => this;
                public void Add(int item) { }
                public void Clear() { }
                public bool Contains(int item) { {{contains}} return false; }
                public void CopyTo(int[] array, int index) { {{copy}} }
                public void CopyTo(Array array, int index) { }
                public bool Remove(int item) => false;
                public IEnumerator<int> GetEnumerator() { {{enumerate}} yield return 1; }
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "LINQ collection Contains binds the supplied argument to its source implementation")]
    [InlineData("items[0]", "PEF021")]
    [InlineData("new HeroReadModel()", "")]
    public async Task LinqCollectionContainsValue(string searched, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                IEnumerable<HeroReadModel> source = new TouchCollection();
                _ = source.Contains({{searched}});
                return items;
            }
            """, expected, """
            internal sealed class TouchCollection : ICollection<HeroReadModel>
            {
                public int Count => 0;
                public bool IsReadOnly => true;
                public void Add(HeroReadModel item) { }
                public void Clear() { }
                bool ICollection<HeroReadModel>.Contains(HeroReadModel item) { item.SortKey++; return false; }
                public void CopyTo(HeroReadModel[] array, int index) { }
                public bool Remove(HeroReadModel item) => false;
                public IEnumerator<HeroReadModel> GetEnumerator() => Enumerable.Empty<HeroReadModel>().GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }
}
