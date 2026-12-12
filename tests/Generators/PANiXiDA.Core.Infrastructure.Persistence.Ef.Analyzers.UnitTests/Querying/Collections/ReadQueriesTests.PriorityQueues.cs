namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Priority queue operations observe stored ordering comparers when a heap comparison can run")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.Enqueue(0, 0);", "")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.Enqueue(0, 0); queue.Enqueue(1, 1);", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.Enqueue(0, 0); queue.Clear(); queue.Enqueue(1, 1);", "")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); _ = queue.EnqueueDequeue(0, 0);", "")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.Enqueue(0, 0); _ = queue.EnqueueDequeue(1, 1);", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.Enqueue(0, 0); _ = queue.DequeueEnqueue(1, 1);", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(new[] { (0, 0), (1, 1) }, comparer);", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(new[] { (0, 0) }, comparer); queue.EnqueueRange(new[] { (1, 1) });", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.EnqueueRange(new[] { 0 }, 1);", "")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.EnqueueRange(new[] { 0, 1 }, 1);", "")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.Enqueue(0, 0); queue.EnqueueRange(new[] { 1 }, 1);", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.Enqueue(0, 0); _ = queue.TryDequeue(out _, out _); queue.Enqueue(1, 1);", "")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.Enqueue(0, 0); _ = queue.TryPeek(out _, out _);", "")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.EnqueueRange(Array.Empty<(int, int)>());", "")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.Enqueue(0, 0); _ = queue.Remove(0, out _, out _);", "")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); _ = queue.Remove(0, out _, out _); _ = queue.TryDequeue(out _, out _);", "")]
    [InlineData("var queue = new PriorityQueue<int, int>(new[] { (0, 0), (1, 1), (2, 2) }, comparer); _ = queue.Dequeue();", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(new[] { (0, 0), (1, 1), (2, 2) }, comparer); _ = queue.DequeueEnqueue(4, 4);",
        "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); configure(queue); queue.Enqueue(0, 0);", "PEF021")]
    [InlineData("external.Enqueue(0, 0); _ = external.TryDequeue(out _, out _);", "")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.Enqueue(0, 0); queue.EnqueueRange(new[] { (1, 1), (2, 2) });",
        "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(externalItems, comparer); queue.Enqueue(0, 0);", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.EnqueueRange(new[] { (0, 0), (1, 1) });", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.EnqueueRange(externalItems);", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); configure(queue); _ = queue.TryDequeue(out _, out _);", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); configure(queue); _ = queue.EnqueueDequeue(0, 0);", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); configure(queue); _ = queue.Remove(0, out _, out _);", "PEF021")]
    [InlineData("var queue = new PriorityQueue<int, int>(comparer); queue.Enqueue(0, 0); queue.Enqueue(1, 1); items = "
        + Sorted + ".ToArray(); _ = queue.Remove(0, out _, out _);", "PEF021")]
    public async Task PriorityQueueComparers(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(Action<PriorityQueue<int, int>> configure, PriorityQueue<int, int> external, IEnumerable<(int, int)> externalItems)
            {
                var items = {{Sorted}}.ToArray();
                var comparer = Comparer<int>.Create((left, right) => { items[0].SortKey = int.MaxValue; return left.CompareTo(right); });
                {{statements}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Priority queue callbacks receive the new priority and the stored priority")]
    [InlineData("query = left;", "PEF021")]
    [InlineData("query = right;", "")]
    [InlineData("query = left; throw new InvalidOperationException();", "PEF021")]
    public async Task PriorityQueueComparerPriorities(string callback, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var query = {{Sorted}};
                var comparer = Comparer<IQueryable<HeroReadModel>>.Create((left, right) =>
                {
                    {{callback}}
                    return 0;
                });
                var queue = new PriorityQueue<IQueryable<HeroReadModel>, IQueryable<HeroReadModel>>(comparer);
                queue.Enqueue({{Project}}, query);
                try
                {
                    queue.Enqueue(query, {{Project}});
                }
                catch (InvalidOperationException)
                {
                    return query.ToArray();
                }
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Priority queues use the priority type's default comparer")]
    [InlineData("new Touch(items[0])", "new Touch(null)", "")]
    [InlineData("new Touch(null)", "new Touch(items[0])", "PEF021")]
    public async Task PriorityQueueDefaultComparer(string existing, string incoming, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var queue = new PriorityQueue<int, Touch>();
                queue.Enqueue(0, {{existing}});
                queue.Enqueue(1, {{incoming}});
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed record Touch(HeroReadModel? Model) : IComparable<Touch>
            {
                public int CompareTo(Touch? other)
                {
                    if (Model is { } model) model.SortKey++;
                    return 0;
                }
            }
            """);
    }

    [Fact(DisplayName = "Priority queues support explicit comparers on array priorities")]
    public async Task PriorityQueueArrayPriority()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var comparer = Comparer<int[]>.Create((_, _) => { items[0].SortKey++; return 0; });
                var queue = new PriorityQueue<int, int[]>(comparer);
                queue.Enqueue(0, new int[1]);
                queue.Enqueue(1, new int[1]);
                return items;
            }
            """, "PEF021", "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Fact(DisplayName = "Priority queues invoke only the comparer for their priority type")]
    public async Task PriorityQueueComparerContract()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var queue = new PriorityQueue<int, int>(new DualComparer(items[0]));
                queue.Enqueue(0, 0);
                queue.Enqueue(1, 1);
                return items;
            }
            """, "", """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed class DualComparer(HeroReadModel model) : IComparer<int>, IComparer<string>
            {
                int IComparer<int>.Compare(int left, int right) => left.CompareTo(right);
                int IComparer<string>.Compare(string? left, string? right) { model.SortKey++; return 0; }
            }
            """);
    }

    [Theory(DisplayName = "Priority queue removal uses equality on the searched and stored elements")]
    [InlineData("queue.Enqueue(new Touch(), 0); _ = queue.Remove(new Touch(), out _, out _);", "Holder.Model.SortKey++;", "PEF021")]
    [InlineData("_ = queue.Remove(new Touch(), out _, out _);", "Holder.Model.SortKey++;", "")]
    [InlineData("queue.Enqueue(new Touch(), 0); _ = queue.Remove(new Touch { Model = items[0] }, out _, out _);",
        "if (Model is { } item) item.SortKey++;", "PEF021")]
    [InlineData("queue.Enqueue(new Touch { Model = items[0] }, 0); _ = queue.Remove(new Touch(), out _, out _);",
        "if (other?.Model is { } item) item.SortKey++;", "PEF021")]
    [InlineData("queue.Enqueue(new Touch { Model = items[0] }, 0); _ = queue.Remove(new Touch(), out _, out _);",
        "if (Model is { } item) item.SortKey++;", "")]
    [InlineData("queue.EnqueueRange(new[] { (new Touch { Model = items[0] }, 0) }); _ = queue.Remove(new Touch(), out _, out _);",
        "if (other?.Model is { } item) item.SortKey++;", "PEF021")]
    [InlineData("queue.EnqueueRange(new[] { new Touch { Model = items[0] } }, 0); _ = queue.Remove(new Touch(), out _, out _);",
        "if (other?.Model is { } item) item.SortKey++;", "PEF021")]
    [InlineData("queue = new(new[] { (new Touch { Model = items[0] }, 0) }); _ = queue.Remove(new Touch(), out _, out _);",
        "if (other?.Model is { } item) item.SortKey++;", "PEF021")]
    [InlineData("queue.Enqueue(new Touch { Model = items[0] }, 0); _ = queue.Remove(null!, out _, out _, EqualityComparer<Touch>.Create((left, right) =>"
        + " { if (right?.Model is { } item) item.SortKey++; return false; }));", "", "PEF021")]
    [InlineData("queue.Enqueue(new Touch(), 0); _ = queue.Remove(null!, out _, out _);", "Holder.Model.SortKey++;", "")]
    [InlineData("queue.Enqueue(null!, 0); _ = queue.Remove(new Touch(), out _, out _);", "Holder.Model.SortKey++;", "")]
    [InlineData("queue.Enqueue(null!, 0); populate(queue); _ = queue.Remove(new Touch(), out _, out _);", "Holder.Model.SortKey++;", "PEF021")]
    [InlineData("queue.Enqueue(new Touch(), 0); queue.Clear(); _ = queue.Remove(new Touch(), out _, out _);",
        "Holder.Model.SortKey++;", "")]
    [InlineData("queue.Enqueue(new Touch(), 0); try { _ = queue.Remove(new Touch(), out _, out _); } catch (InvalidOperationException) { return items; }"
        + " return " + Sorted + ".ToArray();",
        "if (Holder.Model.SortKey >= 0) { Holder.Model.SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    public async Task PriorityQueueRemovalEquality(string statements, string equality, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(Action<PriorityQueue<Touch, int>> populate)
            {
                var items = {{Sorted}}.ToArray();
                Holder.Model = items[0];
                var queue = new PriorityQueue<Touch, int>();
                {{statements}}
                return items;
            }
            """, expected, $$"""
            internal static class Holder { internal static HeroReadModel Model = null!; }
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed class Touch : IEquatable<Touch>
            {
                public HeroReadModel? Model { get; init; }
                public bool Equals(Touch? other) { {{equality}} return false; }
            }
            """);
    }

    [Fact(DisplayName = "Priority queue removal uses an explicit comparer for array elements")]
    public async Task PriorityQueueRemovalEqualityArray()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var queue = new PriorityQueue<int[], int>();
                queue.Enqueue([0], 0);
                _ = queue.Remove([0], out _, out _, EqualityComparer<int[]>.Create((_, _) => { items[0].SortKey++; return false; }));
                return items;
            }
            """, "PEF021", "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }

    [Theory(DisplayName = "Priority queue reads retain the origins of stored elements")]
    [InlineData("queue.Enqueue(items[0], 0); queue.Peek().SortKey = int.MaxValue;", "PEF021")]
    [InlineData("queue.Enqueue(items[0], 0); Func<HeroReadModel> peek = queue.Peek; peek().SortKey = int.MaxValue;", "PEF021")]
    [InlineData("queue.Enqueue(items[0], 0); Func<HeroReadModel> peek = queue.Peek; HeroReadModel Lookup() => peek();"
        + " _ = Lookup(); peek = () => new HeroReadModel(); Lookup().SortKey = int.MaxValue;", "")]
    [InlineData("queue.Enqueue(items[0], 0); queue.Dequeue().SortKey = int.MaxValue;", "PEF021")]
    [InlineData("queue.Enqueue(items[0], 0); if (queue.TryPeek(out var item, out _)) item.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("queue.Enqueue(items[0], 0); if (queue.TryDequeue(out var item, out _)) item.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("queue.Enqueue(items[0], 0); if (queue.Remove(items[0], out var item, out _)) item.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("queue.Enqueue(items[0], 0); queue.DequeueEnqueue(new HeroReadModel(), 1).SortKey = int.MaxValue;", "PEF021")]
    [InlineData("queue.Enqueue(items[0], 0); _ = queue.DequeueEnqueue(new HeroReadModel(), 1); queue.Peek().SortKey = int.MaxValue;", "")]
    [InlineData("queue.Enqueue(items[0], 0); queue.EnqueueDequeue(new HeroReadModel(), 1).SortKey = int.MaxValue;", "PEF021")]
    [InlineData("queue.EnqueueDequeue(items[0], 0).SortKey = int.MaxValue;", "PEF021")]
    [InlineData("queue.Enqueue(new HeroReadModel(), 0); queue.Peek().SortKey = int.MaxValue;", "")]
    [InlineData("queue.Enqueue(items[0], 0); queue.Clear(); if (queue.TryPeek(out var item, out _)) item.SortKey = int.MaxValue;", "")]
    [InlineData("var priorities = new PriorityQueue<int, HeroReadModel>(); priorities.Enqueue(0, items[0]);"
        + " if (priorities.TryPeek(out _, out var item)) item.SortKey = int.MaxValue;", "PEF021")]
    public async Task PriorityQueueElementReads(string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                var queue = new PriorityQueue<HeroReadModel, int>();
                {{statements}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }
}
