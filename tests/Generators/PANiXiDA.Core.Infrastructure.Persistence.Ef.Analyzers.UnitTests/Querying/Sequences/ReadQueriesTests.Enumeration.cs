namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Source enumerable consumption observes its actual receiver and deferred body")]
    [InlineData("_ = input.Count();", "_model.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("_ = input.First();", "_model.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("_ = input.Where(static item => item > 0).ToArray();", "_model.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("foreach (var value in input) { if (value > 0) break; }", "_model.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("_ = input.Count();", "return new Cursor(_model);", "PEF021", true)]
    [InlineData("_ = input.Count();", "return Enumerable.Empty<int>().GetEnumerator();", "", true)]
    [InlineData("try { _ = input.Count(); } catch (InvalidOperationException) { }", "throw new InvalidOperationException();", "", true)]
    [InlineData("try { _ = input.Count(); } catch (InvalidOperationException) { }",
        "_model.SortKey++; throw new InvalidOperationException();", "PEF021", true)]
    [InlineData("_ = input.Count();", "return new[] { 1 }.Where(value => ++_model.SortKey >= value).GetEnumerator();", "PEF021", true)]
    [InlineData("_ = input.Take(1);", "return new[] { 1 }.Where(value => ++_model.SortKey >= value).GetEnumerator();", "", true)]
    [InlineData("_ = input.Count();", "return new Cursor(_model);", "PEF021", true, "return false;", "_model.SortKey = int.MaxValue;")]
    [InlineData("_ = input.Where(static value => value > 0).ToArray();", "return new Cursor(_model);", "PEF021", true,
        "return false;", "_model.SortKey = int.MaxValue;")]
    [InlineData("try { _ = input.Count(); } catch (InvalidOperationException) { }", "return new Cursor(_model);", "PEF021", true,
        "throw new InvalidOperationException();", "_model.SortKey = int.MaxValue;")]
    [InlineData("try { _ = input.Count(); } catch (InvalidOperationException) { }", "return new Cursor(_model);", "PEF021", true,
        "return false;", "_model.SortKey = int.MaxValue; throw new InvalidOperationException();")]
    [InlineData("_ = input.Take(1);", "return new Cursor(_model);", "", true, "return false;", "_model.SortKey = int.MaxValue;")]
    [InlineData("_ = new TouchSequence(new HeroReadModel()).Count();", "return new Cursor(_model);", "", true,
        "return false;", "_model.SortKey = int.MaxValue;")]
    [InlineData("_ = input.Count();", "return new Cursor(_model);", "", true, "return false;", "_ = _model.SortKey;")]
    [InlineData("_ = input.ToArray();", "return new Cursor(_model);", "PEF021", true, "return AdvanceOnce();", "", "_model.SortKey++; return 1;")]
    [InlineData("_ = input.First();", "return new Cursor(_model);", "PEF021", true, "return AdvanceOnce();", "", "_model.SortKey++; return 1;")]
    [InlineData("_ = input.Count();", "return new Cursor(_model);", "", true, "return AdvanceOnce();", "", "_model.SortKey++; return 1;")]
    [InlineData("_ = input.Count(static value => value > 0);", "return new Cursor(_model);", "PEF021", true, "return AdvanceOnce();", "", "_model.SortKey++; return 1;")]
    [InlineData("_ = input.Where(static value => value > 0).Count();", "return new Cursor(_model);", "PEF021", true, "return AdvanceOnce();", "", "_model.SortKey++; return 1;")]
    [InlineData("_ = input.ToArray();", "return new Cursor(_model);", "", true, "return false;", "", "_model.SortKey++; return 1;")]
    [InlineData("try { _ = input.ToArray(); } catch (InvalidOperationException) { }", "return new Cursor(_model);", "PEF021", true,
        "return AdvanceOnce();", "", "_model.SortKey++; throw new InvalidOperationException();")]
    [InlineData("try { _ = input.ToArray(); } catch (InvalidOperationException) { }", "return new Cursor(_model);", "PEF021", true,
        "return AdvanceOnce();", "_model.SortKey++;", "throw new InvalidOperationException();")]
    [InlineData("_ = input.Take(1);", "_model.SortKey = int.MaxValue;", "")]
    [InlineData("_ = input.TryGetNonEnumeratedCount(out _);", "_model.SortKey = int.MaxValue;", "")]
    [InlineData("_ = input.Count();", "_ = _model.SortKey;", "")]
    [InlineData("_ = new TouchSequence(new HeroReadModel()).Count();", "_model.SortKey = int.MaxValue;", "")]
    [InlineData("try { _ = input.Count(); } catch (InvalidOperationException) { }", "_model.SortKey = int.MaxValue; if (_model.SortKey > 0) throw new InvalidOperationException();", "PEF021")]
    public async Task SourceEnumerableEffects(string statement, string iteratorBody, string expected, bool factory = false,
        string advance = "_model.SortKey = int.MaxValue; return false;", string cleanup = "", string current = "return 1;")
    {
        var getEnumerator = factory ? iteratorBody : iteratorBody + " yield return 1;";
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool choice)
            {
                var items = {{Sorted}}.ToArray();
                IEnumerable<int> input = new TouchSequence(items[0]);
                {{statement}}
                return items;
            }
            """, expected, $$"""
            internal sealed class TouchSequence : IEnumerable<int>
            {
                private readonly HeroReadModel _model;
                public TouchSequence(HeroReadModel model) => _model = model;
                public IEnumerator<int> GetEnumerator() { {{getEnumerator}} }
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal sealed class Cursor(HeroReadModel model) : IEnumerator<int>
            {
                private readonly HeroReadModel _model = model;
                private bool _advanced;
                public int Current { get { {{current}} } }
                object System.Collections.IEnumerator.Current => Current;
                public bool MoveNext() { {{advance}} }
                private bool AdvanceOnce() => !_advanced && (_advanced = true);
                public void Reset() { }
                void IDisposable.Dispose() { {{cleanup}} }
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }

    [Theory(DisplayName = "Ordering callbacks on buffered local sequences run only when the returned buffer is consumed")]
    [InlineData("IEnumerable<int>", "new[] { 2, 1 }", "_ = sequence.ToArray();", "PEF021")]
    [InlineData("IQueryable<int>", "new[] { 2, 1 }.AsQueryable()", "_ = sequence.ToArray();", "PEF021")]
    [InlineData("IEnumerable<int>", "new[] { 2, 1 }", "_ = sequence.Count();", "")]
    [InlineData("IEnumerable<int>", "new[] { 2, 1 }", "_ = sequence.Any();", "")]
    [InlineData("IEnumerable<int>", "new[] { 2, 1 }", "_ = sequence.Any(static value => value > 0);", "PEF021")]
    [InlineData("IEnumerable<int>", "new[] { 2, 1 }", "_ = sequence;", "")]
    public async Task ReassignedOrderingBuffer(string sequenceType, string initializer, string consume, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool run)
            {
                var items = {{Sorted}}.ToArray();
                {{sequenceType}} sequence = {{initializer}};
                for (var index = 0; run && index < 2; index++)
                {
                    sequence = sequence.OrderBy(value => items[0].Key());
                }

                {{consume}}
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public int Key() => SortKey++;
            }
            """);
    }

    [Theory(DisplayName = "Source enumerators propagate receiver changes between advancement and element reads")]
    [InlineData("_ = input.Count();", "_current.SortKey = int.MaxValue; _current = _target; return ++_step < 3;", "return 1;", "", "PEF021")]
    [InlineData("_ = input.Count();", "if (++_step >= 3) { _current.SortKey++; return false; } _current = _target; return true;", "return 1;", "", "PEF021")]
    [InlineData("_ = input.ToArray();", "_current.SortKey++; return ++_step < 3;", "_current = _target; return 1;", "", "PEF021")]
    [InlineData("_ = input.Count();", "_current.SortKey++; return ++_step < 3;", "_current = _target; return 1;", "", "")]
    [InlineData("_ = input.Count();", "_current.SortKey++; _current = _target; return false;", "return 1;", "", "")]
    [InlineData("_ = input.First();", "_current.SortKey++; _current = _target; return ++_step < 3;", "return 1;", "", "")]
    [InlineData("_ = input.Any();", "_current.SortKey++; _current = _target; return ++_step < 3;", "return 1;", "", "")]
    [InlineData("_ = input.First(value => value == 3);", "_current.SortKey++; _current = _target; return ++_step < 4;", "return _step;", "", "PEF021")]
    [InlineData("_ = input.Count();", "if (++_step == 3) return false; _current = _target; return true;", "return 1;", "_current.SortKey++;", "PEF021")]
    [InlineData("try { _ = input.Count(); } catch (InvalidOperationException) { }",
        "if (++_step == 3) throw new InvalidOperationException(); _current = _target; return true;", "return 1;", "_current.SortKey++;", "PEF021")]
    public async Task RepeatedSourceEnumerationEffects(string operation, string advance, string current, string dispose, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                IEnumerable<int> input = new TouchSequence(items[0]);
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed class TouchSequence(HeroReadModel model) : IEnumerable<int>
            {
                public IEnumerator<int> GetEnumerator() => new Cursor(model);
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal sealed class Cursor(HeroReadModel model) : IEnumerator<int>
            {
                private readonly HeroReadModel _target = model;
                private HeroReadModel _current = new();
                private int _step;
                public int Current { get { {{current}} } }
                object System.Collections.IEnumerator.Current => Current;
                public bool MoveNext() { {{advance}} }
                public void Reset() { }
                void IDisposable.Dispose() { {{dispose}} }
            }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            """);
    }
}
