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
    [InlineData(Sorted, "_ = new CancellationTokenSource().Token.Register(() => query = " + Project + ");", "PEF021")]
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
}
