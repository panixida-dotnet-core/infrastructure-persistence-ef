using Microsoft.CodeAnalysis.CSharp.Syntax;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Querying.State;

public sealed class QueryStateCancellationTests
{
    [Fact(DisplayName = "Cancellation state distinguishes callbacks registered with different captured origins")]
    public void CancellationRegistrationStateMergesCapturedOrigins()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create("CancellationRegistrations", [("Registrations.cs", """
            using System.Threading;

            internal static class Registrations
            {
                internal static void Register()
                {
                    using var source = new CancellationTokenSource();
                    var first = 1;
                    var second = 2;
                    _ = source.Token.Register(_ => { }, first);
                }
            }
            """)]);
        var tree = Assert.Single(compilation.SyntaxTrees);
        var nodes = tree.GetRoot(cancellation).DescendantNodes().ToArray();
        var model = compilation.GetSemanticModel(tree);
        var source = model.GetOperation(Assert.Single(nodes.OfType<ObjectCreationExpressionSyntax>()), cancellation)!;
        var registration = model.GetOperation(Assert.Single(nodes.OfType<InvocationExpressionSyntax>()), cancellation)!;
        var callback = model.GetOperation(Assert.Single(nodes.OfType<LambdaExpressionSyntax>()), cancellation)!;
        var values = nodes.OfType<LiteralExpressionSyntax>().Select(node => model.GetOperation(node, cancellation)!).ToArray();
        var first = new QueryState();
        var second = new QueryState();
        first.RetainCancellationRegistration(source, registration, [callback], [new(QueryGuarantees.Mapped, [values[0]])], optional: false);
        second.RetainCancellationRegistration(source, registration, [callback], [new(QueryGuarantees.Mapped, [values[1]])], optional: false);

        Assert.False(first.SameAs(second));

        first.Intersect(second);

        var argument = Assert.Single(Assert.Single(first.TakeCancellationRegistrations(source)).Arguments);
        Assert.Equal(QueryGuarantees.Mapped, argument.Evidence);
        Assert.True(argument.Origins.SetEquals(values));
    }
}
