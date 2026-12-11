namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Parallel loop callbacks pass the local result from initialization through the body to the finalizer")]
    [InlineData("Parallel.For(0, 1, () => items[0], (_, _, local) => local, local => local.SortKey = int.MaxValue);", "PEF021")]
    [InlineData("Parallel.For(0L, 1L, () => items[0], (_, _, local) => local, local => local.SortKey = int.MaxValue);", "PEF021")]
    [InlineData("Parallel.For(0, 1, () => items[0], (_, _, _) => new HeroReadModel(), local => local.SortKey = int.MaxValue);", "")]
    [InlineData("Parallel.For(0, 2, () => new HeroReadModel(), (index, _, local) => index == 0 ? items[0] : local, local => local.SortKey++);", "PEF021")]
    [InlineData("Parallel.For(0, length, () => items[0], (_, _, local) => local, local => local.SortKey++);", "PEF021")]
    [InlineData("Parallel.For(0, 0, () => items[0], (_, _, local) => local, local => local.SortKey++);", "")]
    [InlineData("Parallel.ForEach(items, () => new HeroReadModel(), (item, _, _) => item, local => local.SortKey++);", "PEF021")]
    [InlineData("Parallel.ForEach(items, () => new HeroReadModel(), (item, _, _, _) => item, local => local.SortKey++);", "PEF021")]
    [InlineData("Parallel.ForEach(Array.Empty<int>(), () => items[0], (_, _, local) => local, local => local.SortKey++);", "")]
    [InlineData("try { Parallel.For(0, 1, () => items[0], (_, _, _) => throw new InvalidOperationException(), local => local.SortKey++); } catch (AggregateException) { }", "PEF021")]
    public async Task ThreadLocalParallelCallbacks(string statement, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(int length)
            {
                var items = {{Sorted}}.ToArray();
                {{statement}}
                return items;
            }
            """, expected, "internal sealed partial record HeroReadModel { public int SortKey { get; set; } }");
    }
}
