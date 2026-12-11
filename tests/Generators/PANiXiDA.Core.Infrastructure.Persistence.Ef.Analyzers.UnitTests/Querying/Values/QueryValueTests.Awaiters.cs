using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class QueryValueTests
{
    [Theory(DisplayName = "Direct awaiting follows task wrappers and their exception flags")]
    [InlineData("await Work();", true)]
    [InlineData("await (Task)Work();", true)]
    [InlineData("await Work().ConfigureAwait(false);", true)]
    [InlineData("await Work().ConfigureAwait(ConfigureAwaitOptions.None);", true)]
    [InlineData("await Work().ConfigureAwait(ConfigureAwaitOptions.ForceYielding);", true)]
    [InlineData("await Work().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);", false)]
    [InlineData("await Work().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ForceYielding);", false)]
    [InlineData("await Work().ConfigureAwait(options);", false)]
    [InlineData("var pending = Work(); await pending;", false)]
    [InlineData("await Forward(Work());", false)]
    [InlineData("await WorkValue().AsTask();", true)]
    [InlineData("await WorkValue().ConfigureAwait(false);", true)]
    [InlineData("Work().Wait();", false)]
    public void DirectAwaiting(string statement, bool expected)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Tasks.cs", $$"""
            using System.Threading.Tasks;
            internal static class Values
            {
                internal static async Task Read(ConfigureAwaitOptions options) { {{statement}} }
                private static Task Work() => Task.CompletedTask;
                private static ValueTask WorkValue() => ValueTask.CompletedTask;
                private static Task Forward(Task task) => task;
            }
            """)]);
        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var tree = Assert.Single(compilation.SyntaxTrees);
        var syntax = Assert.Single(tree.GetRoot(cancellation).DescendantNodes().OfType<InvocationExpressionSyntax>(),
            invocation => invocation.Expression is IdentifierNameSyntax { Identifier.ValueText: "Work" or "WorkValue" });
        var work = Assert.IsType<IInvocationOperation>(compilation.GetSemanticModel(tree).GetOperation(syntax, cancellation), exactMatch: false);

        Assert.Equal(expected, CreateEvaluator(compilation).IsAwaited(work));
    }
}
