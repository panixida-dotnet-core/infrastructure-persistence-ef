using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.VisualBasic;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.CodeFixes.UnitTests;

public sealed partial class PersistenceCodeFixTests
{
    [Fact(DisplayName = "A single ILIKE fix preserves the receiver and argument order")]
    public async Task NamesStaticArguments()
    {
        using var workspace = new AdhocWorkspace();
        var source = ILike.Replace("EF.Functions.ILike(value,", "NpgsqlDbFunctionsExtensions.ILike(EF.Functions, value,", StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, "Sample.Search.Infrastructure", "Search.cs", source);
        var action = Assert.Single(await GetActionsAsync(document, "PEF023"));
        var solution = await ApplyAsync(action);
        var updated = await solution.GetDocument(document.Id)!.GetTextAsync(TestContext.Current.CancellationToken);
        Assert.Contains("ILike(EF.Functions, matchExpression: value, pattern:", updated.ToString());
        Assert.DoesNotContain(await DiagnosticsAsync(solution.GetProject(document.Project.Id)!), diagnostic => diagnostic.Id == "PEF023");
    }

    [Fact(DisplayName = "An ILIKE fix preserves an extern alias and the selected provider overload")]
    public async Task NamesArgumentsWithExternAlias()
    {
        using var workspace = new AdhocWorkspace();
        var source = "extern alias Pg;\n" + ILike.Replace("EF.Functions.ILike(value,",
            "Pg::Microsoft.EntityFrameworkCore.NpgsqlDbFunctionsExtensions.ILike(EF.Functions, value,", StringComparison.Ordinal);
        var original = AddProject(workspace.CurrentSolution, "Sample.Search.Infrastructure", "Search.cs", source);
        var provider = Assert.Single(original.Project.MetadataReferences, reference =>
            Path.GetFileName(reference.Display) == "Npgsql.EntityFrameworkCore.PostgreSQL.dll");
        var document = original.Project.RemoveMetadataReference(provider)
            .AddMetadataReference(provider.WithProperties(provider.Properties.WithAliases(["Pg"]))).GetDocument(original.Id)!;

        var solution = await ApplyAsync(Assert.Single(await GetActionsAsync(document, "PEF023")));

        var updated = await solution.GetDocument(document.Id)!.GetTextAsync(TestContext.Current.CancellationToken);
        Assert.Contains("Pg::Microsoft.EntityFrameworkCore.NpgsqlDbFunctionsExtensions.ILike(EF.Functions, matchExpression: value, pattern:", updated.ToString());
        Assert.DoesNotContain(await DiagnosticsAsync(solution.GetProject(document.Project.Id)!), diagnostic => diagnostic.Id == "PEF023");
    }

    [Theory(DisplayName = "Naming ILIKE arguments retains existing names, receiver and evaluation order")]
    [InlineData("""EF.Functions.ILike(matchExpression: value, $"%{value.Trim()}%")""")]
    [InlineData("""EF.Functions.ILike(value, pattern: $"%{value.Trim()}%")""")]
    [InlineData("""NpgsqlDbFunctionsExtensions.ILike(GetFunctions(), value, pattern: $"%{value.Trim()}%")""")]
    public async Task NamesOnlyPositionalArguments(string expression)
    {
        using var workspace = new AdhocWorkspace();
        var source = ILike.Replace("""EF.Functions.ILike(value, $"%{value.Trim()}%")""", expression, StringComparison.Ordinal);
        source = source.Replace("    internal static bool Matches", """
                private static DbFunctions GetFunctions() => EF.Functions;
                internal static bool Matches
            """, StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, "Sample.Search.Infrastructure", "Search.cs", source);
        var action = Assert.Single(await GetActionsAsync(document, "PEF023"));

        var solution = await ApplyAsync(action);
        var updated = await solution.GetDocument(document.Id)!.GetTextAsync(TestContext.Current.CancellationToken);

        var prefix = expression.Contains("NpgsqlDbFunctionsExtensions", StringComparison.Ordinal) ? "GetFunctions(), " : "";
        Assert.Contains($"ILike({prefix}matchExpression: value, pattern:", updated.ToString());
        Assert.DoesNotContain(await DiagnosticsAsync(solution.GetProject(document.Project.Id)!), diagnostic => diagnostic.Id == "PEF023");
    }

    [Theory(DisplayName = "Named ILIKE arguments are declined when they would select or ambiguously bind a nearer extension")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NamingArgumentsDoesNotRebindExtension(bool ambiguous)
    {
        using var workspace = new AdhocWorkspace();
        var source = ILike.Replace("ILike(value,", "ILike(matchExpression: value,", StringComparison.Ordinal) + """

            internal static class LocalExtensions
            {
                internal static bool ILike(this DbFunctions functions, string pattern, string matchExpression) => false;
            }
            """;
        if (ambiguous)
        {
            source = source.Replace("string matchExpression) => false;", """
                string matchExpression, int first = 0) => false;
                internal static bool ILike(this DbFunctions functions, string pattern, string matchExpression, long second = 0) => false;
                """, StringComparison.Ordinal);
        }
        var document = AddProject(workspace.CurrentSolution, "Sample.Search.Infrastructure", "Search.cs", source);
        var named = document.WithText(SourceText.From(source.Replace("$\"%{value.Trim()}%\"", "pattern: $\"%{value.Trim()}%\"",
            StringComparison.Ordinal)));
        var token = TestContext.Current.CancellationToken;
        var model = (await named.GetSemanticModelAsync(token))!;
        var root = (await named.GetSyntaxRootAsync(token))!;
        var invocation = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>()
            .First(node => node.Expression.ToString() == "EF.Functions.ILike");
        var target = model.GetSymbolInfo(invocation, token);

        if (ambiguous)
        {
            Assert.Equal(CandidateReason.OverloadResolutionFailure, target.CandidateReason);
            Assert.Equal(2, target.CandidateSymbols.Length);
        }
        else
        {
            Assert.Equal("LocalExtensions", Assert.IsType<IMethodSymbol>(target.Symbol, exactMatch: false).ContainingType.Name);
        }
        Assert.Empty(await GetActionsAsync(document, "PEF023"));
    }

    [Theory(DisplayName = "A stale ILIKE diagnostic does not edit a changed invocation")]
    [InlineData("""EF.Functions.ILike(matchExpression: value, pattern: $"%{value.Trim()}%")""")]
    [InlineData("""EF.Functions.ILike(value, $"%{value.Trim()}%", "!")""")]
    [InlineData("string.Equals(value, value)")]
    [InlineData("Unknown(value)")]
    public async Task StaleInvocation(string expression)
    {
        using var workspace = new AdhocWorkspace();
        var source = ILike.Replace("""EF.Functions.ILike(value, $"%{value.Trim()}%")""", expression, StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, "Sample.Search.Infrastructure", "Search.cs", source);
        var root = await document.GetSyntaxRootAsync(TestContext.Current.CancellationToken);
        var target = root!.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>().First();
        Assert.Empty(await GetActionsForStaleDiagnosticAsync(document, target.GetLocation(), "PEF023", "NameArguments", "true"));
    }

    [Fact(DisplayName = "A stale ILIKE diagnostic cannot edit a provider lookalike with a different signing identity")]
    public async Task DeclinesLookalikeProvider()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, "Npgsql.EntityFrameworkCore.PostgreSQL", "Search.cs", """
            namespace Microsoft.EntityFrameworkCore;
            internal static class NpgsqlDbFunctionsExtensions
            {
                internal static bool ILike(DbFunctions functions, string matchExpression, string pattern) => false;
            }
            internal static class Search
            {
                internal static bool Match(string value) => NpgsqlDbFunctionsExtensions.ILike(EF.Functions, value, "%");
            }
            """);
        var root = (await document.GetSyntaxRootAsync(TestContext.Current.CancellationToken))!;
        var target = Assert.Single(root.DescendantNodes().OfType<InvocationExpressionSyntax>());

        Assert.Empty(await GetActionsForStaleDiagnosticAsync(document, target.GetLocation(), "PEF023", "NameArguments", "true"));
    }

    [Fact(DisplayName = "A stale ILIKE diagnostic cannot rename a type in place of a missing invocation")]
    public async Task StaleInvocationAfterReplacement()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, "Sample.Search.Infrastructure", "Search.cs", """
            internal sealed class Search
            {
                public bool Matches => true;
            }
            """);
        var root = await document.GetSyntaxRootAsync(TestContext.Current.CancellationToken);
        var condition = root!.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.LiteralExpressionSyntax>().Single();

        Assert.Empty(await GetActionsForStaleDiagnosticAsync(document, condition.GetLocation(), "PEF023", "NameArguments", "true"));
    }

    [Fact(DisplayName = "Reversed ILIKE arguments and a trailing guard have no automatic SQL or evaluation order fix")]
    public async Task PreservesArgumentOrderAndGuard()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, "Sample.Search.Infrastructure", "Search.cs", """
            using Microsoft.EntityFrameworkCore;
            internal static class Search
            {
                internal static bool Matches(string value, System.Func<string> read) =>
                    EF.Functions.ILike(pattern: $"%{read().Trim()}%", matchExpression: value) && value != null;
            }
            """);

        Assert.Empty(await GetActionsAsync(document, "PEF023"));
        Assert.Empty(await GetActionsAsync(document, "PEF024"));
    }

    [Fact(DisplayName = "A substring violation with named arguments and a SQL null guard has no safe fix")]
    public async Task LeavesSqlBehaviorToTheAuthor()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, "Sample.Search.Infrastructure", "Search.cs",
            ILike.Replace("EF.Functions.ILike(value, $\"%{value.Trim()}%\")",
                "value != null && EF.Functions.ILike(matchExpression: value, pattern: value)", StringComparison.Ordinal));
        Assert.Empty(await GetActionsAsync(document, "PEF023"));
        Assert.Empty(await GetActionsAsync(document, "PEF024"));
    }
}
