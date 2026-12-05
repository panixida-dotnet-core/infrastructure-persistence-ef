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
    [InlineData("(a.Name != null || text.Length == 0) && (EF.Functions.ILike(matchExpression: a.Name, pattern: $\"%{text.Trim()}%\") || text.Length > 1)", "")]
    [InlineData("(EF.Functions.ILike(matchExpression: a.Name, pattern: $\"%{text.Trim()}%\") || text.Length > 1) && a.Name != null", "")]
    [InlineData("(text.Length > 0 && null != a.Name) && (EF.Functions.ILike(matchExpression: a.Name, pattern: $\"%{text.Trim()}%\"))", "PANEF147")]
    [InlineData("EF.Functions.ILike(a.Name, $\"%{text.Trim()}%\", \"\\\\\")", "PANEF146")]
    [InlineData("text != null && EF.Functions.ILike(matchExpression: text, pattern: $\"%{text.Trim()}%\")", "PANEF147")]
    [InlineData("value != null && EF.Functions.ILike(matchExpression: value, pattern: $\"%{text.Trim()}%\")", "PANEF147")]
    [InlineData("value != null && EF.Functions.ILike(matchExpression: a.Name, pattern: $\"%{text.Trim()}%\")", "")]
    [InlineData("a.Field != null && EF.Functions.ILike(matchExpression: a.Field, pattern: $\"%{text.Trim()}%\")", "PANEF147")]
    [InlineData("a.Field != null && EF.Functions.ILike(matchExpression: b.Field, pattern: $\"%{text.Trim()}%\")", "")]
    [InlineData("Item.StaticName != null && EF.Functions.ILike(matchExpression: Item.StaticName, pattern: $\"%{text.Trim()}%\")", "PANEF147")]
    [InlineData("a.Name != text && EF.Functions.ILike(matchExpression: a.Name, pattern: $\"%{text.Trim()}%\")", "")]
    [InlineData("a.Name == null && EF.Functions.ILike(matchExpression: a.Name, pattern: $\"%{text.Trim()}%\")", "")]
    [InlineData("a.Name is not \"ignored\" && EF.Functions.ILike(matchExpression: a.Name, pattern: $\"%{text.Trim()}%\")", "")]
    [InlineData("EF.Functions.ILike(matchExpression: a.Name, pattern: $\"!{text.Trim()}%\")", "PANEF146")]
    [InlineData("EF.Functions.ILike(matchExpression: a.Name, pattern: $\"%{text.Trim()}!\")", "PANEF146")]
    [InlineData("EF.Functions.ILike(matchExpression: a.Name, pattern: $\"%{text.Trim(),2}%\")", "PANEF146")]
    [InlineData("EF.Functions.ILike(matchExpression: a.Name, pattern: $\"%{text.Trim():s}%\")", "PANEF146")]
    [InlineData("EF.Functions.ILike(matchExpression: a.Name, pattern: $\"%{text.Trim('x')}%\")", "PANEF146")]
    [InlineData("EF.Functions.ILike(matchExpression: a.Name, pattern: $\"%{a.Trim()}%\")", "PANEF146")]
    [InlineData("Fake.ILike(a.Name, text)", "")]
    public async Task AnalyzesProviderCall(string expression, string expected)
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Endpoint.cs", $$"""
            using Microsoft.EntityFrameworkCore;
            namespace Sample.Game.Presentation;
            internal sealed record Item(string? Name)
            {
                public string? Field;
                public static string? StaticName { get; }
                public string Trim() => "";
            }
            internal static class Fake
            {
                public static bool ILike(string? value, string pattern) => false;
                public static bool Search(Item a, Item b, string text)
                {
                    var value = a.Name;
                    return {{expression}};
                }
            }
            """)], ["ilike"], "Sample.Game.Presentation");
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }
}
