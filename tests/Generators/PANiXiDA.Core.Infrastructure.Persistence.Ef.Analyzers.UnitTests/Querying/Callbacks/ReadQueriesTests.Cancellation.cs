using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Cancellation registration observes callbacks that can run synchronously")]
    [InlineData(Sorted, "_ = new CancellationToken(true).Register(() => query = " + Project + ");", "PEF021")]
    [InlineData(Project, "_ = new CancellationToken(true).Register(() => query = " + Sorted + ");", "")]
    [InlineData(Sorted, "_ = new CancellationToken(false).Register(() => query = " + Project + ");", "")]
    [InlineData(Sorted, "_ = new CancellationToken().Register(() => query = " + Project + ");", "")]
    [InlineData(Sorted, "_ = CancellationToken.None.Register(() => query = " + Project + ");", "")]
    [InlineData(Sorted, "_ = default(CancellationToken).Register(() => query = " + Project + ");", "")]
    [InlineData(Sorted, "_ = token.Register(() => query = " + Project + ");", "PEF021")]
    [InlineData(Sorted, "_ = ((CancellationToken)boxed).Register(() => query = " + Project + ");", "PEF021")]
    [InlineData(Sorted, "_ = new CancellationTokenSource().Token.Register(() => query = " + Project + ");", "")]
    [InlineData(Sorted, "_ = new CancellationTokenSource(1).Token.Register(() => query = " + Project + ");", "PEF021")]
    [InlineData(Sorted, "using var source = new CancellationTokenSource(); source.CancelAfter(1);"
        + " _ = source.Token.Register(() => query = " + Project + ");", "PEF021")]
    [InlineData(Sorted, "using var source = new CancellationTokenSource(); _ = source.CancelAsync();"
        + " _ = source.Token.Register(() => query = " + Project + ");", "PEF021")]
    [InlineData(Sorted, "using var source = new CancellationTokenSource(); if (canceled) source.Cancel();"
        + " _ = source.Token.Register(() => query = " + Project + ");", "PEF021")]
    [InlineData(Sorted, "_ = Sample.External.TokenFactory.None.Register(() => query = " + Project + ");", "PEF021")]
    [InlineData(Sorted, "_ = new Sample.External.TokenFactory().Instance.None.Register(() => query = " + Project + ");", "PEF021")]
    [InlineData(Sorted, "var tokenValue = new CancellationToken(true); Func<Action, CancellationTokenRegistration> register = tokenValue.Register;"
        + " _ = register(() => query = " + Project + ");", "PEF021")]
    [InlineData(Project, "_ = token.Register(() => query = " + Sorted + ");", "PEF021")]
    [InlineData(Sorted, "_ = new CancellationToken(canceled).Register(() => query = " + Project + ");", "PEF021")]
    [InlineData(Sorted, "var choice = canceled ? new CancellationToken(true) : CancellationToken.None;"
        + " _ = choice.Register(() => query = " + Project + ");", "PEF021")]
    [InlineData(Project, "_ = new CancellationToken(true).UnsafeRegister(state => query = (IQueryable<HeroReadModel>)state!, " + Sorted + ");", "")]
    [InlineData(Project, "_ = new CancellationToken(true).Register((state, _) => query = (IQueryable<HeroReadModel>)state!, " + Sorted + ");", "")]
    [InlineData(Sorted, "try { _ = new CancellationToken(true).Register(() => { query = " + Project
        + "; throw new InvalidOperationException(); }); } catch (InvalidOperationException) { return query.ToArray(); } query = " + Sorted + ";", "PEF021")]
    public Task CancellationRegistration(string initial, string statement, string expected)
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            using System.Threading;
            namespace Sample.External;
            public sealed class TokenFactory
            {
                public TokenValue Instance { get; } = new();
                public static CancellationToken None => new(true);
            }
            public sealed class TokenValue
            {
                public CancellationToken None => new(true);
            }
            """);
        return AnalyzeAsync($$"""
            public HeroReadModel[] Read(CancellationToken token, bool canceled, object boxed)
            {
                var query = {{initial}};
                {{statement}}
                return query.ToArray();
            }
            """, expected, references: reference);
    }

    [Theory(DisplayName = "Synchronous source cancellation observes retained registrations on the returned query")]
    [InlineData("_ = source.Token.Register(() => query = " + Project + ");", "source.Cancel();", "PEF021")]
    [InlineData("var token = source.Token; _ = token.UnsafeRegister(state => query = (IQueryable<HeroReadModel>)state!, "
        + Project + ");", "var alias = source; alias.Cancel(throwOnFirstException: true);", "PEF021")]
    [InlineData("_ = source.Token.Register(() => query = " + Project + ");", "other.Cancel();", "")]
    [InlineData("_ = source.Token.Register(() => query = " + Project + ");", "external.Cancel();", "")]
    [InlineData("_ = source.Token.Register(() => query = " + Project + ");",
        "source.Cancel(); query = " + Sorted + "; source.Cancel();", "")]
    [InlineData("source.Cancel(); _ = source.Token.Register(() => query = " + Project + ");", "source.Cancel();", "")]
    [InlineData("source.Cancel(); _ = source.Token.Register(() => query = " + Sorted + ");",
        "query = " + Project + "; source.Cancel();", "PEF021")]
    [InlineData("_ = source.Token.Register(() => query = " + Project + "); _ = source.Token.Register(() => query = "
        + Sorted + ");", "source.Cancel();", "PEF021")]
    [InlineData("_ = source.Token.Register(() => query = " + Sorted + "); _ = source.Token.Register(() => query = "
        + Project + ");", "source.Cancel();", "")]
    [InlineData("if (condition) _ = source.Token.Register(() => query = " + Project + ");", "source.Cancel();", "PEF021")]
    [InlineData("if (condition) { } else _ = source.Token.Register(() => query = " + Project + ");", "source.Cancel();", "PEF021")]
    [InlineData("var token = condition ? source.Token : CancellationToken.None; _ = token.Register(() => query = "
        + Project + ");", "source.Cancel();", "PEF021")]
    [InlineData("for (var i = 0; i < 2; i++) _ = source.Token.Register(() => query = " + Project + ");", "source.Cancel();", "PEF021")]
    [InlineData("CancellationTokenRegistration last = default; for (var i = 0; i < 2; i++) last = source.Token.Register(() => query = "
        + Project + "); last.Dispose();", "source.Cancel();", "PEF021")]
    [InlineData("var argument = " + Sorted + "; for (var i = 0; i < 2; i++) {"
        + " _ = source.Token.UnsafeRegister(state => query = (IQueryable<HeroReadModel>)state!, argument); argument = "
        + Project + "; }", "source.Cancel();", "PEF021")]
    [InlineData("void Subscribe(IQueryable<HeroReadModel> input) => _ = source.Token.UnsafeRegister("
        + "state => query = (IQueryable<HeroReadModel>)state!, input);"
        + " if (condition) Subscribe(" + Project + "); else Subscribe(" + Sorted + ");", "source.Cancel();", "PEF021")]
    [InlineData("var registration = source.Token.Register(() => query = " + Project + "); registration.Dispose();", "source.Cancel();", "")]
    [InlineData("var registration = source.Token.Register(() => query = " + Sorted + "); _ = source.Token.Register(() => query = "
        + Project + "); registration.Dispose();", "source.Cancel();", "PEF021")]
    [InlineData("using (source.Token.Register(() => query = " + Project + ")) { }", "source.Cancel();", "")]
    [InlineData("var registration = source.Token.Register(() => query = " + Project + "); _ = registration.Unregister();", "source.Cancel();", "")]
    [InlineData("var registration = source.Token.Register(() => query = " + Project + "); _ = registration.DisposeAsync();", "source.Cancel();", "")]
    [InlineData("_ = source.Token.Register(() => { query = " + Project + "; throw new InvalidOperationException(); });",
        "try { source.Cancel(); } catch (AggregateException) { return query.ToArray(); } query = " + Sorted + ";", "PEF021")]
    [InlineData("_ = source.Token.Register(() => query = " + Project + ");",
        "var chosen = condition ? source : other; chosen.Cancel();", "PEF021")]
    public Task CancellationSource_ReplaysRegistration(string registration, string cancellation, string expected)
    {
        return AnalyzeCancellationSourceAsync(registration, cancellation, expected);
    }

    private static Task AnalyzeCancellationSourceAsync(string registration, string cancellation, string expected)
    {
        return AnalyzeAsync($$"""
            public HeroReadModel[] Read(bool condition, CancellationTokenSource external)
            {
                using var source = new CancellationTokenSource();
                using var other = new CancellationTokenSource();
                var query = {{Sorted}};
                {{registration}}
                query = {{Sorted}};
                {{cancellation}}
                return query.ToArray();
            }
            """, expected);
    }
}
