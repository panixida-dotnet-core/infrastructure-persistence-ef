namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Explicit implementations and async iterator elements are verified")]
    [InlineData("await foreach (var item in " + Sorted + ".AsAsyncEnumerable()) yield return item;", "")]
    [InlineData("await foreach (var item in " + Sorted + ".AsAsyncEnumerable().WithCancellation(default).ConfigureAwait(false)) yield return item;", "")]
    [InlineData("await foreach (var item in " + Project + ".AsAsyncEnumerable().ConfigureAwait(false)) yield return item;", "PEF021")]
    [InlineData("await foreach (var item in " + Project + ".AsAsyncEnumerable()) yield return item;", "PEF021")]
    [InlineData("yield return new HeroReadModel();", "PEF021,PEF022")]
    public async Task AsyncSequence(string body, string expected)
    {
        await AnalyzeAsync($$"""
            async IAsyncEnumerable<HeroReadModel> IExample.Stream()
            {
                {{body}}
            }
            """, expected);
    }

    [Theory(DisplayName = "EF query tags preserve proof for projection and ordering")]
    [InlineData(Sorted + ".TagWith(\"Read heroes\").ToArray()", "")]
    [InlineData(Sorted + ".TagWithCallSite().ToArray()", "")]
    [InlineData(Sorted + ".AsNoTracking().ToArray()", "")]
    [InlineData(Sorted + ".AsTracking().ToArray()", "")]
    [InlineData(Sorted + ".AsNoTrackingWithIdentityResolution().ToArray()", "")]
    [InlineData(Sorted + ".AsSplitQuery().ToArray()", "")]
    [InlineData(Sorted + ".AsSingleQuery().ToArray()", "")]
    [InlineData(Project + ".IgnoreQueryFilters().ToArray()", "PEF021")]
    [InlineData(Project + ".TagWith(\"Read heroes\").ToArray()", "PEF021")]
    public async Task QueryAnnotations(string body, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) => {body};", expected);
    }
}
