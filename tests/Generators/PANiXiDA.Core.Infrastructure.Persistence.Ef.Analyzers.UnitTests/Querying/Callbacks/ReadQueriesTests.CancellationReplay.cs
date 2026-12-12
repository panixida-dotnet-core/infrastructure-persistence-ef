namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Cancellation callbacks can remove pending registrations before they execute")]
    [InlineData("registration.Dispose();", "")]
    [InlineData("registration.Unregister();", "")]
    [InlineData("if (condition) registration.Dispose();", "PEF021")]
    [InlineData("source.Cancel(); registration.Dispose();", "")]
    [InlineData("other.Token.Register(() => registration.Dispose()); other.Cancel();", "")]
    public Task CancellationCallbackRelease(string action, string expected)
    {
        var registration = "var registration = source.Token.Register(() => query = " + Project
            + "); _ = source.Token.Register(() => { " + action + " });";
        return AnalyzeCancellationSourceAsync(registration, "source.Cancel();", expected);
    }

    [Fact(DisplayName = "A canceled registration cannot establish sorting during cancellation")]
    public Task CancellationCallbackSkipsSorter()
    {
        var registration = "var registration = source.Token.Register(() => query = " + Sorted
            + "); _ = source.Token.Register(() => registration.Unregister());";
        return AnalyzeCancellationSourceAsync(registration, "query = " + Project + "; source.Cancel();", "PEF021");
    }

    [Fact(DisplayName = "Nested source cancellation can unregister a pending outer callback")]
    public Task CancellationCallbackNestedSource()
    {
        var registration = "var registration = source.Token.Register(() => query = " + Project
            + "); _ = other.Token.Register(() => registration.Dispose()); _ = source.Token.Register(() => other.Cancel());";
        return AnalyzeCancellationSourceAsync(registration, "source.Cancel();", "");
    }

    [Theory(DisplayName = "Scheduled cancellation observes pending callbacks and awaits asynchronous completion")]
    [InlineData(Sorted, Project, "source.CancelAfter(delay);", "PEF021")]
    [InlineData(Sorted, Project, "source.CancelAfter(-1);", "")]
    [InlineData(Sorted, Project, "source.CancelAfter(millisecondsDelay: Timeout.Infinite);", "")]
    [InlineData(Sorted, Project, "source.CancelAfter(delay: Timeout.InfiniteTimeSpan);", "")]
    [InlineData(Sorted, Project, "var infinite = Timeout.InfiniteTimeSpan; source.CancelAfter(infinite);", "")]
    [InlineData(Sorted, Project, "source.CancelAfter(Timeout.InfiniteTimeSpan); source.Cancel();", "PEF021")]
    [InlineData(Sorted, Project, "source.CancelAfter(-1); source.CancelAfter(1);", "PEF021")]
    [InlineData(Sorted, Project, "source.CancelAfter(TimeSpan.Zero);", "PEF021")]
    [InlineData(Sorted, Project, "source.CancelAfter(TimeSpan.FromSeconds(1));", "PEF021")]
    [InlineData(Sorted, Project, "source.CancelAfter(1);", "PEF021")]
    [InlineData(Sorted, Project, "_ = source.CancelAsync();", "PEF021")]
    [InlineData(Project, Sorted, "_ = source.CancelAsync();", "PEF021")]
    [InlineData(Project, Sorted, "await source.CancelAsync();", "")]
    [InlineData(Sorted, Project, "await source.CancelAsync();", "PEF021")]
    [InlineData(Project, Sorted, "source.CancelAfter(1);", "PEF021")]
    public Task CancellationScheduledCallbacks(string initial, string replacement, string cancel, string expected)
    {
        return AnalyzeAsync($$"""
            public async Task<HeroReadModel[]> Read(int delay)
            {
                using var source = new CancellationTokenSource();
                var query = {{initial}};
                _ = source.Token.Register(() => query = {{replacement}});
                {{cancel}}
                return query.ToArray();
            }
            """, expected);
    }
}
