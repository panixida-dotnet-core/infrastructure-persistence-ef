namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Synchronous cancellation propagates through linked token sources")]
    [InlineData("using var linked = CancellationTokenSource.CreateLinkedTokenSource(source.Token);"
        + " _ = linked.Token.Register(() => query = " + Project + ");", "source.Cancel();", "PEF021")]
    [InlineData("using var linked = CancellationTokenSource.CreateLinkedTokenSource(other.Token, source.Token);"
        + " _ = linked.Token.Register(() => query = " + Project + ");", "source.Cancel();", "PEF021")]
    [InlineData("var tokens = new[] { other.Token, CancellationToken.None }; tokens[0] = source.Token;"
        + " using var linked = CancellationTokenSource.CreateLinkedTokenSource(tokens);"
        + " _ = linked.Token.Register(() => query = " + Project + ");", "source.Cancel();", "PEF021")]
    [InlineData("CancellationToken[] tokens = [source.Token]; List<CancellationToken> replacement = [other.Token];"
        + " using var linked = CancellationTokenSource.CreateLinkedTokenSource(tokens); tokens[0] = replacement[0];"
        + " _ = linked.Token.Register(() => query = " + Project + ");", "source.Cancel();", "PEF021")]
    [InlineData("var tokens = new[] { other.Token, source.Token };"
        + " using var linked = CancellationTokenSource.CreateLinkedTokenSource(tokens[1]);"
        + " _ = linked.Token.Register(() => query = " + Project + ");", "source.Cancel();", "PEF021")]
    [InlineData("ReadOnlySpan<CancellationToken> tokens = [other.Token, source.Token];"
        + " using var linked = CancellationTokenSource.CreateLinkedTokenSource(tokens);"
        + " _ = linked.Token.Register(() => query = " + Project + ");", "source.Cancel();", "PEF021")]
    [InlineData("var tokens = condition ? new[] { source.Token } : new[] { other.Token };"
        + " using var linked = CancellationTokenSource.CreateLinkedTokenSource(tokens);"
        + " _ = linked.Token.Register(() => query = " + Project + ");", "source.Cancel();", "PEF021")]
    [InlineData("using var first = CancellationTokenSource.CreateLinkedTokenSource(source.Token);"
        + " using var linked = CancellationTokenSource.CreateLinkedTokenSource(first.Token);"
        + " _ = linked.Token.Register(() => query = " + Project + ");", "source.Cancel();", "PEF021")]
    [InlineData("_ = source.Token.Register(() => query = " + Sorted + ");"
        + " using var linked = CancellationTokenSource.CreateLinkedTokenSource(source.Token);"
        + " _ = linked.Token.Register(() => query = " + Project + ");", "source.Cancel();", "")]
    [InlineData("using var linked = CancellationTokenSource.CreateLinkedTokenSource(source.Token);"
        + " _ = linked.Token.Register(() => query = " + Project + ");", "other.Cancel();", "")]
    [InlineData("var linked = CancellationTokenSource.CreateLinkedTokenSource(source.Token);"
        + " _ = linked.Token.Register(() => query = " + Project + "); linked.Dispose();", "source.Cancel();", "")]
    [InlineData("source.Cancel(); using var linked = CancellationTokenSource.CreateLinkedTokenSource(other.Token, source.Token);"
        + " _ = linked.Token.Register(() => query = " + Sorted + ");", "query = " + Project + "; other.Cancel();", "PEF021")]
    [InlineData("using var linked = CancellationTokenSource.CreateLinkedTokenSource(source.Token, new CancellationToken(true));"
        + " _ = linked.Token.Register(() => query = " + Sorted + ");", "query = " + Project + "; source.Cancel();", "PEF021")]
    [InlineData("using var linked = CancellationTokenSource.CreateLinkedTokenSource(condition ? source.Token : other.Token);"
        + " _ = linked.Token.Register(() => query = " + Project + ");", "source.Cancel();", "PEF021")]
    [InlineData("using var linked = CancellationTokenSource.CreateLinkedTokenSource(source.Token);"
        + " _ = linked.Token.Register(() => { query = " + Project + "; throw new InvalidOperationException(); });",
        "try { source.Cancel(); } catch (AggregateException) { return query.ToArray(); } query = " + Sorted + ";", "PEF021")]
    public Task CancellationSource_PropagatesToLinkedSource(string registration, string cancellation, string expected)
    {
        return AnalyzeCancellationSourceAsync(registration, cancellation, expected);
    }
}
