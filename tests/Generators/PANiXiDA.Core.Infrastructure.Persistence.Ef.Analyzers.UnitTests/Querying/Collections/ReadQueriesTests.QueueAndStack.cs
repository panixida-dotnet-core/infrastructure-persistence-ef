namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Queue and stack retrieval operations retain the stored reference origins")]
    [InlineData("var copy = new Queue<HeroReadModel>(items); copy.Peek().SortKey++;", "PEF021")]
    [InlineData("var copy = new Queue<HeroReadModel>(items); var item = copy.Dequeue(); item.SortKey++;", "PEF021")]
    [InlineData("var copy = new Stack<HeroReadModel>(items); copy.Peek().SortKey++;", "PEF021")]
    [InlineData("var copy = new Stack<HeroReadModel>(items); copy.Pop().SortKey++;", "PEF021")]
    [InlineData("var copy = new Queue<HeroReadModel>(items); if (copy.TryPeek(out var item)) item.SortKey++;", "PEF021")]
    [InlineData("var copy = new Queue<HeroReadModel>(items); if (copy.TryDequeue(out var item)) item.SortKey++;", "PEF021")]
    [InlineData("var copy = new Stack<HeroReadModel>(items); if (copy.TryPeek(out var item)) item.SortKey++;", "PEF021")]
    [InlineData("var copy = new Stack<HeroReadModel>(items); if (copy.TryPop(out var item)) item.SortKey++;", "PEF021")]
    [InlineData("var copy = new Queue<HeroReadModel>(); copy.Enqueue(items[0]); copy.Dequeue().SortKey++;", "PEF021")]
    [InlineData("var copy = new Stack<HeroReadModel>(); copy.Push(items[0]); copy.Peek().SortKey++;", "PEF021")]
    [InlineData("var copy = new Stack<HeroReadModel>(items); Func<HeroReadModel> pop = copy.Pop; pop().SortKey++;", "PEF021")]
    [InlineData("var copy = new Queue<HeroReadModel>(items); copy.ToArray()[0].SortKey++;", "PEF021")]
    [InlineData("var copy = new Stack<HeroReadModel>(items); copy.Pop();", "")]
    [InlineData("var copy = new Queue<HeroReadModel>(); copy.Enqueue(new()); copy.Dequeue().SortKey++;", "")]
    public async Task QueueStackElementOrigins(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read() {{ var items = {Sorted}.ToArray(); {statements} return items; }}", expected,
            "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Queue and stack retrieval preserve mapping evidence from their actual contents")]
    [InlineData("return new Queue<HeroReadModel>(" + Project + ").Peek();", "")]
    [InlineData("return new Stack<HeroReadModel>(" + Project + ").Pop();", "")]
    [InlineData("var copy = new Stack<HeroReadModel>(" + Project + "); return copy.TryPop(out var value) ? value : " + Project + ".FirstOrDefault();", "")]
    [InlineData("var copy = new Queue<HeroReadModel>(" + Project + "); copy.Enqueue(new()); return copy.Peek();", "PEF022")]
    [InlineData("var copy = new Stack<HeroReadModel>(new[] { new HeroReadModel() }); return copy.Peek();", "PEF022")]
    public async Task QueueStackElementMapping(string statements, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel? Read() {{ {statements} }}", expected);
    }

    [Theory(DisplayName = "Queue, stack and linked-list searches apply equality to the stored and searched elements")]
    [InlineData("var collection = new Queue<HeroReadModel>(); collection.Enqueue(items[0]); _ = collection.Contains(items[1]);", "SortKey++;", "PEF021")]
    [InlineData("var collection = new Stack<HeroReadModel>(); collection.Push(items[0]); _ = collection.Contains(items[1]);", "SortKey++;", "PEF021")]
    [InlineData("var collection = new Queue<HeroReadModel>(items); _ = collection.Contains(new HeroReadModel());", "SortKey++;", "PEF021")]
    [InlineData("var collection = new Stack<HeroReadModel>(); collection.Push(new()); _ = collection.Contains(item: items[0]);", "other!.SortKey++;", "PEF021")]
    [InlineData("var collection = new Queue<HeroReadModel>(); collection.Enqueue(new()); _ = collection.Contains(items[0]);", "SortKey++;", "")]
    [InlineData("var collection = new Queue<HeroReadModel>(); _ = collection.Contains(items[0]);", "other!.SortKey++;", "")]
    [InlineData("var collection = new Stack<HeroReadModel>(); collection.Push(items[0]); collection.Clear(); collection.Push(new()); _ = collection.Contains(items[1]);", "SortKey++;", "")]
    [InlineData("var collection = new Queue<HeroReadModel?>(); collection.Enqueue(items[0]); _ = collection.Contains(null);", "SortKey++;", "")]
    [InlineData("var collection = new LinkedList<HeroReadModel>(items); _ = collection.Contains(new HeroReadModel());", "SortKey++;", "PEF021")]
    [InlineData("var collection = new LinkedList<HeroReadModel>(); collection.AddLast(new HeroReadModel()); _ = collection.FindLast(items[0]);", "other!.SortKey++;", "PEF021")]
    [InlineData("var collection = new LinkedList<HeroReadModel>(); _ = collection.Find(items[0]);", "other!.SortKey++;", "")]
    [InlineData("var collection = new LinkedList<HeroReadModel>(new[] { items[0] }); _ = collection.Remove(items[1]);", "SortKey++;", "PEF021")]
    [InlineData("var collection = new LinkedList<HeroReadModel>(new[] { new HeroReadModel() }); _ = collection.Remove(value: items[0]);", "other!.SortKey++;", "PEF021")]
    [InlineData("var collection = new LinkedList<HeroReadModel>(items); collection.Remove(collection.First!);", "SortKey++;", "")]
    [InlineData("var collection = new LinkedList<HeroReadModel>(); _ = collection.Remove(items[0]);", "other!.SortKey++;", "")]
    [InlineData("var collection = new LinkedList<HeroReadModel?>(items); _ = collection.Remove(value: null);", "SortKey++;", "")]
    [InlineData("var collection = new LinkedList<HeroReadModel>(items); try { _ = collection.Remove(new HeroReadModel()); } catch (InvalidOperationException) { }",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    [InlineData("var collection = new Stack<HeroReadModel>(); collection.Push(items[0]); try { _ = collection.Contains(new()); } catch (InvalidOperationException) { }",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    public async Task QueueStackComparerEffects(string operation, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public bool Equals(HeroReadModel? other) { {{effect}} return ReferenceEquals(this, other); }
                public override int GetHashCode() => 0;
            }
            """);
    }
}
