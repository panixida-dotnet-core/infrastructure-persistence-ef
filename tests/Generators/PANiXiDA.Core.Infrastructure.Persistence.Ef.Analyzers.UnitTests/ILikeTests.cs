using PANiXiDA.Core.Infrastructure.Persistence.Ef.Tests;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed class ILikeTests
{
    [Theory(DisplayName = "ILIKE checks the provider symbol, substring shape and the guarded expression")]
    [InlineData("EF.Functions.ILike(matchExpression: a.Name, pattern: $\"%{text.Trim()}%\")", "")]
    [InlineData("EF.Functions.ILike(a.Name, $\"%{text.Trim()}%\")", "PANEF146")]
    [InlineData("NpgsqlDbFunctionsExtensions.ILike(EF.Functions, pattern: $\"%{text.Trim()}%\", matchExpression: a.Name)", "")]
    [InlineData("a.Name is not null && EF.Functions.ILike(matchExpression: a.Name, pattern: $\"%{text.Trim()}%\")", "PANEF147")]
    [InlineData("b.Name != null && EF.Functions.ILike(matchExpression: a.Name, pattern: text)", "PANEF146")]
    [InlineData("Fake.ILike(a.Name, text)", "")]
    public async Task AnalyzesProviderCall(string expression, string expected)
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Endpoint.cs", $$"""
            using Microsoft.EntityFrameworkCore;
            namespace Sample.Game.Presentation;
            internal sealed record Item(string? Name);
            internal static class Fake
            {
                public static bool ILike(string? value, string pattern) => false;
                public static bool Search(Item a, Item b, string text) => {{expression}};
            }
            """)], ["ilike"], "Sample.Game.Presentation");
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }
}
