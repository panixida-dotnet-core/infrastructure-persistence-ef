using PANiXiDA.Core.Infrastructure.Persistence.Ef.Tests;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed class ILikeTests
{
    [Theory(DisplayName = "Generated and disabled source files do not run the ILIKE convention")]
    [InlineData("Generated/Search.cs", true)]
    [InlineData("Persistence/Core/Migrations/Search.cs", true)]
    [InlineData("Search.g.cs", true)]
    [InlineData("Search.cs", false)]
    public async Task GeneratedOrDisabled(string file, bool enabled)
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([(file, """
            using Microsoft.EntityFrameworkCore;
            internal static class Search
            {
                internal static bool Match(string value) => EF.Functions.ILike(value, "literal");
            }
            """)], enabled ? ["ilike"] : [], "Sample.Game.Presentation");
        Assert.Empty(diagnostics);
    }

    [Theory(DisplayName = "Argument labels are validated independently of alternate PostgreSQL overloads")]
    [InlineData("""EF.Functions.ILike(matchExpression: a, $"%{a.Trim()}%")""")]
    [InlineData("""EF.Functions.ILike(matchExpression: a, pattern: $"%{a.Trim()}%", escapeCharacter: "!")""")]
    [InlineData("""EF.Functions.ILike(a, pattern: $"%{a.Trim(),1:d}%")""")]
    public async Task DifferentOverloads(string expression)
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Search.cs", $$"""
            using Microsoft.EntityFrameworkCore;
            internal static class Search
            {
                internal static bool Match(string a) => {{expression}};
            }
            """)], ["ilike"], "Sample.Game.Presentation");
        Assert.Equal(["PANEF146"], diagnostics.Select(diagnostic => diagnostic.Id));
    }

    [Fact(DisplayName = "An implicit receiver matches the same explicit instance member")]
    public async Task ImplicitAndExplicitReceiver()
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Search.cs", """
            using Microsoft.EntityFrameworkCore;
            internal sealed class Query
            {
                private string? Field;
                public bool Search(string text) =>
                    Field != null && EF.Functions.ILike(matchExpression: this.Field, pattern: $"%{text.Trim()}%");
            }
            """)], ["ilike"], "Sample.Game.Presentation");
        Assert.Equal(["PANEF147"], diagnostics.Select(diagnostic => diagnostic.Id));
    }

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
