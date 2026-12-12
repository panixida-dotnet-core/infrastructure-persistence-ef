using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Querying.State;

public sealed class QueryStateTests
{
    [Fact(DisplayName = "Concurrent completions intersect evidence and retain both possible origins")]
    public void ConcurrentCompletionsMergeChangesToTheSameStorage()
    {
        var (first, second) = TaskExpressions();
        var storage = new object();
        var before = new QueryState();
        before.Assign(storage, QueryGuarantees.Both, []);
        var firstCompletion = before.Copy();
        firstCompletion.Assign(storage, QueryGuarantees.Sorted, [first]);
        var secondCompletion = before.Copy();
        secondCompletion.Assign(storage, QueryGuarantees.Mapped, [second]);

        before.ApplyConcurrentCompletions([firstCompletion, secondCompletion]);

        Assert.Equal(QueryGuarantees.None, before.Get(storage));
        Assert.True(before.GetOrigins(storage).SetEquals([first, second]));
    }

    [Fact(DisplayName = "An unresolved reference carries no evidence from its storage")]
    public void ReferenceWithoutTargetsIsUnknown()
    {
        var (first, _) = TaskExpressions();
        var reference = new object();
        var state = new QueryState();
        state.Assign(reference, QueryGuarantees.Both, [first]);

        state.BindStorageTargets(reference, []);

        Assert.False(state.HasStorageTargets(reference));
        Assert.Equal(QueryGuarantees.None, state.Get(reference));
        Assert.Empty(state.GetOrigins(reference));
    }

    [Theory(DisplayName = "A local function inherits the nearest bound receiver or keeps an unbound receiver unknown")]
    [InlineData(null)]
    [InlineData("outer")]
    [InlineData("local")]
    public void ReceiverBindingInNestedScopes(string? scope)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create("QueryReceivers", [("Receiver.cs", """
            internal sealed class Receiver
            {
                internal Receiver Read()
                {
                    Receiver Current() => this;
                    return Current();
                }
            }
            """)]);
        var tree = Assert.Single(compilation.SyntaxTrees);
        var method = Assert.Single(tree.GetRoot(cancellation).DescendantNodes().OfType<MethodDeclarationSyntax>());
        var outer = ControlFlowGraph.Create(method, compilation.GetSemanticModel(tree), cancellation)!;
        var nested = outer.GetLocalFunctionControlFlowGraph(Assert.Single(outer.LocalFunctions), cancellation);
        var instance = Assert.Single(nested.Blocks.Where(block => block.BranchValue is not null)).BranchValue!;
        var state = new QueryState();
        state.UseScope(nested);
        if (scope is not null)
        {
            state.AssignReceiver(outer, QueryGuarantees.Mapped, [outer.OriginalOperation]);
            if (scope == "local")
            {
                state.AssignReceiver(nested, QueryGuarantees.Sorted, [nested.OriginalOperation]);
            }
        }

        var expected = scope switch
        {
            "outer" => (QueryGuarantees.Mapped, outer.OriginalOperation),
            "local" => (QueryGuarantees.Sorted, nested.OriginalOperation),
            _ => (QueryGuarantees.None, instance)
        };
        Assert.Equal(expected.Item1, state.ReceiverEvidence());
        Assert.Same(expected.Item2, Assert.Single(state.ReceiverOrigins(instance)));
    }

    [Theory(DisplayName = "Fixed-point equality includes pending completion effects and ordered task groups")]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void TaskStateEquality(bool differentCompletion, bool differentGroup, bool expected)
    {
        var (first, second) = TaskExpressions();
        var storage = new object();
        var started = new QueryState();
        started.Assign(storage, QueryGuarantees.None, []);
        var one = started.Copy();
        var two = started.Copy();
        var completedOne = started.Copy();
        var completedTwo = started.Copy();
        completedOne.Assign(storage, QueryGuarantees.Both, [first]);
        completedTwo.Assign(storage, differentCompletion ? QueryGuarantees.Mapped : QueryGuarantees.Both, [first]);
        one.RecordCompletion(first, started, completedOne, observed: null, faulted: null);
        two.RecordCompletion(first, started, completedTwo, observed: null, faulted: null);
        one.RecordTaskGroup(second, [[first], [second]]);
        two.RecordTaskGroup(second, differentGroup ? [[first]] : [[first], [second]]);

        Assert.Equal(expected, one.SameAs(two));
    }

    [Theory(DisplayName = "State equality distinguishes task faults, suppressed completions and snapshots of pending values")]
    [InlineData("fault")]
    [InlineData("suppressed")]
    [InlineData("pending")]
    public void TaskCompletionPhasesAffectStateEquality(string phase)
    {
        var (task, value) = TaskExpressions();
        var storage = new object();
        var started = new QueryState();
        started.Assign(storage, QueryGuarantees.None, []);
        var mapped = started.Copy();
        mapped.Assign(storage, QueryGuarantees.Mapped, [value]);
        var sorted = started.Copy();
        sorted.Assign(storage, QueryGuarantees.Sorted, [value]);
        var first = started.Copy();
        var second = phase == "pending" ? mapped.Copy() : started.Copy();
        first.RecordCompletion(task, started, mapped, observed: mapped, faulted: mapped);
        second.RecordCompletion(task, started, mapped, observed: phase == "suppressed" ? sorted : mapped,
            faulted: phase == "fault" ? sorted : mapped);
        second.Assign(storage, QueryGuarantees.None, []);

        Assert.False(first.SameAs(second));
    }

    [Fact(DisplayName = "Task-group equality retains the order of its member origins")]
    public void TaskGroupMemberOrderAffectsStateEquality()
    {
        var (firstTask, secondTask) = TaskExpressions();
        var first = new QueryState();
        var second = new QueryState();
        first.RecordTaskGroup(firstTask, [[firstTask], [secondTask]]);
        second.RecordTaskGroup(firstTask, [[secondTask], [firstTask]]);

        Assert.False(first.SameAs(second));
    }

    [Theory(DisplayName = "A copied member retains evidence only when every possible owner provides it")]
    [InlineData(false)]
    [InlineData(true)]
    public void CopyMemberFromAlternativeOwners(bool bothTracked)
    {
        var (first, second) = TaskExpressions();
        var member = Assert.Single(first.Type!.GetMembers("Result"));
        var destination = new object();
        var state = new QueryState();
        state.Assign(new ObjectMember(first, member), QueryGuarantees.Both, [first]);
        if (bothTracked)
        {
            state.Assign(new ObjectMember(second, member), QueryGuarantees.Mapped, [second]);
        }

        state.CopyMemberValues([first, second], destination);

        var copied = new ObjectMember(destination, member);
        Assert.Equal(bothTracked ? QueryGuarantees.Mapped : QueryGuarantees.None, state.Get(copied));
        Assert.True(state.GetOrigins(copied).SetEquals(bothTracked ? [first, second] : [first]));
    }

    private static (IOperation First, IOperation Second) TaskExpressions()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create("QueryTasks", [("QueryTasks.cs", """
            using System.Threading.Tasks;
            internal static class QueryTasks
            {
                public static Task<int>[] Create() => [Task.FromResult(0), Task.FromResult(1)];
            }
            """)]);
        var tree = Assert.Single(compilation.SyntaxTrees);
        var syntax = tree.GetRoot(cancellation).DescendantNodes().OfType<InvocationExpressionSyntax>().ToArray();
        var semantic = compilation.GetSemanticModel(tree);
        return (semantic.GetOperation(syntax[0], cancellation)!, semantic.GetOperation(syntax[1], cancellation)!);
    }
}
