using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Values.Callbacks;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Querying.Values;

public sealed class IdentitySelectorTests
{
    [Theory(DisplayName = "The selector recognizes every return of the original parameter or its requested tuple component")]
    [InlineData("int Select() => 0;", null, false)]
    [InlineData("int Select(int item) => item;", 0, false)]
    [InlineData("int Select((int First, int Second) item) => item.First;", 2, false)]
    [InlineData("int Select((int First, int Second) item) => item.First;", 1, false)]
    [InlineData("int Select((int First, int Second) item) => item.Second;", 1, true)]
    [InlineData("int Select((int First, int Second) item) => item.Second;", null, false)]
    [InlineData("int Select(int item, (int First, int Second) other) => other.First;", null, false)]
    [InlineData("int Select((int First, int Second) item, int other) => other;", 1, false)]
    [InlineData("object Select(string item) => item;", null, false)]
    [InlineData("int Select(int item) => throw new System.Exception();", null, false)]
    [InlineData("int Select(int item, bool choice) => choice ? item : 0;", null, false)]
    [InlineData("int Select(int item, bool choice) => choice ? item : item;", null, true)]
    [InlineData("int Select(int item, bool choice) { int copy = item; if (choice) copy = copy; return copy; }", null, false)]
    [InlineData("int Select(int item, bool choice) { int copy = item; if (choice) copy = item; return copy; }", null, true)]
    [InlineData("int Select(int item) => (int)item;", null, true)]
    [InlineData("int Select(int item) => (int)(uint)item;", null, false)]
    [InlineData("int Select((int First, int Second) item) => _other;", 0, false)]
    [InlineData("int Select(int item) { object unused = item; return item; }", null, true)]
    [InlineData("int Select(int item, (int Value, int Offset) condition) { if (condition.Offset == 0) return item; return item; }", null, true)]
    [InlineData("int Select(int item, int condition) { if (~condition != 0) return item; return item; }", null, true)]
    [InlineData("int Select(int item) { if (System.Environment.ExitCode != 0) return item; return item; }", null, false)]
    [InlineData("int Select(int item) { var unused = System.Math.Abs(item); return item; }", null, false)]
    [InlineData("int Select(int item, System.Numerics.BigInteger value) { var unused = -value; return item; }", null, false)]
    [InlineData("int Select(int item, System.Numerics.BigInteger value) { var unused = value + value; return item; }", null, false)]
    public void ReturnPaths(string selector, int? component, bool expected)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create("Selectors", [("Selectors.cs", $"internal class Selectors {{ private int _other; {selector} }}")]);
        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var tree = Assert.Single(compilation.SyntaxTrees);
        var syntax = Assert.Single(tree.GetRoot(cancellation).DescendantNodes().OfType<MethodDeclarationSyntax>());
        var model = compilation.GetSemanticModel(tree);
        var method = model.GetDeclaredSymbol(syntax, cancellation)!;
        var body = Assert.IsType<IMethodBodyOperation>(model.GetOperation(syntax, cancellation), exactMatch: false);

        var matches = IdentitySelector.ReturnsElement(ControlFlowGraph.Create(body, cancellation), method, component);

        Assert.Equal(expected, matches);
    }

    [Fact(DisplayName = "A captured value does not prove identity of a local function's argument")]
    public void CapturedLocalIsNotTheSelectorArgument()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create("Selectors", [("Selectors.cs", """
            internal static class Selectors
            {
                internal static int Read(int captured)
                {
                    var copy = captured;
                    int Select(int item) => copy;
                    return Select(0);
                }
            }
            """)]);
        var tree = Assert.Single(compilation.SyntaxTrees);
        var root = tree.GetRoot(cancellation);
        var declaration = Assert.Single(root.DescendantNodes().OfType<MethodDeclarationSyntax>());
        var model = compilation.GetSemanticModel(tree);
        var body = Assert.IsType<IMethodBodyOperation>(model.GetOperation(declaration, cancellation), exactMatch: false);
        var graph = ControlFlowGraph.Create(body, cancellation);
        var local = Assert.Single(graph.LocalFunctions);

        Assert.False(IdentitySelector.ReturnsElement(graph.GetLocalFunctionControlFlowGraph(local, cancellation), local));
    }
}
