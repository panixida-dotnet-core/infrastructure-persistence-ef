using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class QueryValueTests
{
    [Theory(DisplayName = "Known sequence sizes follow bound overloads and constant arguments")]
    [InlineData("new int[3]", 3)]
    [InlineData("new int[length]", null)]
    [InlineData("new int[2, 3]", null)]
    [InlineData("new[] { 1, 2 }", 2)]
    [InlineData("Span<int>.Empty", 0)]
    [InlineData("ReadOnlySpan<int>.Empty", 0)]
    [InlineData("Lookup.EmptySpan", null)]
    [InlineData("string.Empty", null)]
    [InlineData("default(Span<int>)", 0)]
    [InlineData("default(ReadOnlySpan<int>)", 0)]
    [InlineData("default(int[])", null)]
    [InlineData("Array.Empty<int>()", 0)]
    [InlineData("Enumerable.Empty<int>()", 0)]
    [InlineData("Enumerable.Empty<int>().AsQueryable().AsEnumerable()", 0)]
    [InlineData("Enumerable.Empty<int>().ToAsyncEnumerable()", 0)]
    [InlineData("Enumerable.Repeat(42, 3)", 3)]
    [InlineData("Enumerable.Repeat(42, length)", null)]
    [InlineData("AsyncEnumerable.Repeat(count: 3, element: 42)", 3)]
    [InlineData("Lookup.Repeat(42, 3)", null)]
    [InlineData("values.AsSpan(0, 1)", 1)]
    [InlineData("MemoryExtensions.AsSpan(length: 0, array: values, start: 0)", 0)]
    [InlineData("values.AsSpan(0, length)", null)]
    [InlineData("values.AsSpan(0)", null)]
    [InlineData("(ReadOnlySpan<int>)new int[4]", 4)]
    [InlineData("new int[2].AsSpan()", 2)]
    [InlineData("new List<int>(4)", 0)]
    [InlineData("new List<int>(capacity: length) { 1, 2 }", 2)]
    [InlineData("new List<int>(values)", null)]
    [InlineData("new List<int> { 1, 2 }", 2)]
    [InlineData("new HashSet<int> { 1 }", 1)]
    [InlineData("new HashSet<int> { 1, 1 }", null)]
    [InlineData("new SortedSet<int> { 1, 2 }", null)]
    [InlineData("new HashSet<int>(values)", null)]
    [InlineData("new LinkedList<int>()", null)]
    [InlineData("new VariableArguments(__arglist(1))", null)]
    [InlineData("Lookup.Empty<int>()", null)]
    [InlineData("Lookup.AsEnumerable(values)", null)]
    [InlineData("Lookup.AsSpan(values)", null)]
    [InlineData("Array.Empty<int>().Where(_ => true)", null)]
    public void KnownSequenceSize(string expression, int? expected)
    {
        var (evaluator, operation) = BindExpression(expression);

        Assert.Equal(expected, evaluator.KnownElementCount(operation));
    }

    [Fact(DisplayName = "An implicitly created interpolated string handler has no collection length")]
    public void HandlerConstructionDoesNotHaveASequenceSize()
    {
        var (evaluator, operation) = BindExpression("new System.Text.StringBuilder().Append($\"{values[0]}\")");
        var handler = Assert.Single(operation.DescendantsAndSelf().OfType<IInterpolatedStringHandlerCreationOperation>());
        var creation = Assert.IsType<IObjectCreationOperation>(handler.HandlerCreation, exactMatch: false);

        Assert.Null(evaluator.KnownElementCount(creation));
    }

    [Theory(DisplayName = "Capture of an object initializer preserves its count when prior elements are known")]
    [InlineData("new List<int> { 1, 2 }", 2)]
    [InlineData("new HashSet<int> { 1 }", 1)]
    [InlineData("new HashSet<int> { 1, 1 }", null)]
    [InlineData("new List<int>(other) { 1 }", null)]
    [InlineData("new LinkedList<int> { }", null)]
    public void CapturedSequenceSize(string expression, int? expected)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Values.cs", $$"""
            using System.Collections.Generic;
            internal static class Values
            {
                internal static IEnumerable<int> Read(int[] other) => {{expression}};
            }
            """)]);
        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var tree = Assert.Single(compilation.SyntaxTrees);
        var method = Assert.Single(tree.GetRoot(cancellation).DescendantNodes().OfType<MethodDeclarationSyntax>());
        var body = Assert.IsType<IMethodBodyOperation>(compilation.GetSemanticModel(tree).GetOperation(method, cancellation), exactMatch: false);
        var graph = ControlFlowGraph.Create(body, cancellation);
        var value = Assert.IsType<IOperation>(graph.Blocks.Single(block => block.BranchValue is not null).BranchValue, exactMatch: false);

        Assert.Equal(expected, CreateEvaluator(compilation).KnownElementCount(value));
    }

    [Theory(DisplayName = "Collection fast paths resolve accessors on the actual concrete receiver")]
    [InlineData("new List<int>().First()", "get_Count", "get_Item")]
    [InlineData("new List<int>().First(static item => item > 0)", "get_Count", null)]
    [InlineData("new Queue<int>().First()", null, null)]
    [InlineData("new Queue<int>().Count()", "get_Count", null)]
    [InlineData("new HashSet<int>().ToArray()", "get_Count", "CopyTo")]
    [InlineData("new List<int>().SequenceEqual(values)", "get_Count", "get_Item")]
    [InlineData("new List<KeyValuePair<int, string>>().ToDictionary()", "get_Count", null)]
    [InlineData("new List<int>().ToDictionary(static item => item)", "get_Count", null)]
    [InlineData("((IEnumerable<int>)values).First()", null, null)]
    [InlineData("new List<int>(new List<int>())", "get_Count", "CopyTo")]
    [InlineData("new List<int>(new Queue<int>())", null, null)]
    [InlineData("new Queue<int>(new List<int>())", "get_Count", "CopyTo")]
    [InlineData("new Stack<int>(new List<int>())", "get_Count", "CopyTo")]
    [InlineData("new HashSet<int>(new List<int>())", "get_Count", null)]
    [InlineData("new Dictionary<int, string>(new List<KeyValuePair<int, string>>())", "get_Count", null)]
    [InlineData("new Dictionary<int, string>(new Dictionary<int, string>())", "get_Count", null)]
    public void CollectionAccessors(string expression, string? count, string? access)
    {
        var (evaluator, operation) = BindExpression(expression);
        var (source, method) = operation is IObjectCreationOperation creation
            ? (evaluator.CollectionConstructorSource(creation), creation.Constructor!)
            : BoundCall(Assert.IsType<IInvocationOperation>(operation, exactMatch: false));

        var (Count, Access) = evaluator.CollectionFastPath(source!, method, new QueryState());

        Assert.Equal(count, Count?.Name);
        Assert.Equal(access, Access?.Name);

        static (IOperation? Source, IMethodSymbol Method) BoundCall(IInvocationOperation call)
        {
            var invocation = new QueryValue.InvocationTarget(call);
            return (invocation.Source, invocation.Method);
        }
    }

    [Theory(DisplayName = "Enumeration sources follow the bound overload and retain the semantic argument order")]
    [InlineData("Enumerable.SequenceEqual(second: values, first: values)", "first,second")]
    [InlineData("MemoryExtensions.SequenceEqual((ReadOnlySpan<int>)values, values)", "span,other")]
    [InlineData("new List<int>().AddRange(values)", "collection")]
    [InlineData("new List<int>().InsertRange(collection: values, index: 0)", "collection")]
    [InlineData("new HashSet<int>().UnionWith(values)", "other")]
    [InlineData("new SortedSet<int>().IntersectWith(values)", "other")]
    [InlineData("Parallel.ForEach(values, static _ => { })", "source")]
    [InlineData("Lookup.ForEach(values, static _ => { })", "")]
    [InlineData("Task.WaitAll((IEnumerable<Task>)new[] { Task.CompletedTask }, default)", "tasks")]
    [InlineData("Task.WhenAll((IEnumerable<Task>)new[] { Task.CompletedTask })", "tasks")]
    [InlineData("Task.WhenAll(new[] { Task.CompletedTask })", "")]
    [InlineData("Task.WhenAny((IEnumerable<Task>)new[] { Task.CompletedTask })", "tasks")]
    [InlineData("Task.WaitAll(new[] { Task.CompletedTask })", "")]
    [InlineData("values.ToAsyncEnumerable().AnyAsync()", "source")]
    [InlineData("values.ToAsyncEnumerable().AnyAsync(static value => value > 0)", "source")]
    [InlineData("values.ToAsyncEnumerable().GetAsyncEnumerator().MoveNextAsync()", "receiver")]
    [InlineData("values.Min()", "source")]
    [InlineData("values.AsSpan().GetEnumerator().MoveNext()", "receiver")]
    [InlineData("((System.Collections.IEnumerator)values.GetEnumerator()).MoveNext()", "receiver")]
    [InlineData("new Lookup().MoveNext()", "")]
    [InlineData("new Lookup().MoveNextAsync()", "")]
    public void EnumerationInputs(string expression, string expected)
    {
        var (evaluator, operation) = BindExpression(expression, discardResult: false);
        var invocation = new QueryValue.InvocationTarget(Assert.IsType<IInvocationOperation>(operation, exactMatch: false));

        var names = evaluator.EnumerationSources(invocation)
            .Select(source => source is IArgumentOperation argument ? argument.Parameter!.Name : "receiver");

        Assert.Equal(expected, string.Join(",", names));
    }

    [Theory(DisplayName = "Enumeration binds the interface exposed by the static source view")]
    [InlineData("System.Collections.Generic.IEnumerable`1", false, "System.Collections.Generic.IEnumerable<T>")]
    [InlineData("System.Collections.IEnumerable", false, "System.Collections.IEnumerable")]
    [InlineData("System.Collections.Generic.IAsyncEnumerable`1", false, "System.Collections.Generic.IAsyncEnumerable<T>")]
    [InlineData("System.Collections.Generic.IEnumerable`1", true, null)]
    [InlineData("System.Collections.Generic.IAsyncEnumerable`1", true, null)]
    [InlineData(null, false, "System.Collections.Generic.IEnumerable<T>")]
    [InlineData(null, false, "System.Collections.Generic.IAsyncEnumerable<T>", "AsyncOnly")]
    [InlineData(null, false, "System.Collections.IEnumerable", "UntypedOnly")]
    [InlineData(null, false, null, "Unrelated")]
    public void EnumeratorBinding(string? metadataName, bool differentElement, string? expected, string sourceType = "Sequence")
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Sequence.cs", """
            using System;
            using System.Collections;
            using System.Collections.Generic;
            using System.Threading;
            internal sealed class Unrelated;
            internal sealed class AsyncOnly : IAsyncEnumerable<int>
            {
                IAsyncEnumerator<int> IAsyncEnumerable<int>.GetAsyncEnumerator(CancellationToken cancellationToken) =>
                    throw new NotImplementedException();
            }
            internal sealed class UntypedOnly : IEnumerable
            {
                IEnumerator IEnumerable.GetEnumerator() => throw new NotImplementedException();
            }
            internal sealed class Sequence : IEnumerable<int>, IAsyncEnumerable<int>
            {
                IEnumerator<int> IEnumerable<int>.GetEnumerator() => throw new NotImplementedException();
                IEnumerator IEnumerable.GetEnumerator() => throw new NotImplementedException();
                IAsyncEnumerator<int> IAsyncEnumerable<int>.GetAsyncEnumerator(CancellationToken cancellationToken) =>
                    throw new NotImplementedException();
            }
            """)]);
        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var source = compilation.GetTypeByMetadataName(sourceType)!;
        var type = metadataName is null ? null : compilation.GetTypeByMetadataName(metadataName);
        if (type is { Arity: 1 })
        {
            type = type.Construct(compilation.GetSpecialType(differentElement ? SpecialType.System_String : SpecialType.System_Int32));
        }

        var target = CreateEvaluator(compilation).EnumerationImplementation(source, type);

        var contract = target?.ExplicitInterfaceImplementations.SingleOrDefault()?.ContainingType.OriginalDefinition;
        Assert.Equal(expected, contract?.ToDisplayString());
    }

    [Theory(DisplayName = "Enumeration accessors bind to the implemented synchronous or asynchronous contracts")]
    [InlineData("Synchronous", "System.Collections.Generic.IEnumerator`1", "MoveNext", "Dispose", "get_Current")]
    [InlineData("Synchronous", "System.Collections.IEnumerator", "MoveNext", "Dispose", "get_Current")]
    [InlineData("Synchronous", "System.Collections.Generic.IAsyncEnumerator`1", "MoveNext", "Dispose", null)]
    [InlineData("Asynchronous", "System.Collections.Generic.IAsyncEnumerator`1", "MoveNextAsync", "DisposeAsync", "get_Current")]
    [InlineData("Plain", "System.Collections.IEnumerator", null, null, null)]
    [InlineData("Synchronous", null, "MoveNext", "Dispose", null)]
    [InlineData("Synchronous", "System.IDisposable", "MoveNext", "Dispose", null)]
    public void EnumeratorAccessors(string receiver, string? contract, string? expectedAdvance, string? expectedDispose, string? expectedCurrent)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Cursors.cs", """
            using System;
            using System.Collections;
            using System.Collections.Generic;
            using System.Threading.Tasks;
            internal sealed class Synchronous : IEnumerator<int>
            {
                int IEnumerator<int>.Current => 0;
                object IEnumerator.Current => 0;
                bool IEnumerator.MoveNext() => false;
                void IEnumerator.Reset() { }
                void IDisposable.Dispose() { }
            }
            internal sealed class Asynchronous : IAsyncEnumerator<int>
            {
                int IAsyncEnumerator<int>.Current => 0;
                ValueTask<bool> IAsyncEnumerator<int>.MoveNextAsync() => new(false);
                ValueTask IAsyncDisposable.DisposeAsync() => ValueTask.CompletedTask;
            }
            internal sealed class Plain;
            """)]);
        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var cursor = compilation.GetTypeByMetadataName(receiver)!;
        var cursorContract = contract is null ? null : compilation.GetTypeByMetadataName(contract);
        if (cursorContract is { Arity: 1 })
        {
            cursorContract = cursorContract.Construct(compilation.GetSpecialType(SpecialType.System_Int32));
        }
        var evaluator = CreateEvaluator(compilation);

        var advance = evaluator.EnumeratorAdvance(cursor);
        var dispose = advance is null ? null : evaluator.EnumeratorDisposal(cursor, advance);
        var current = QueryValue.EnumeratorCurrent(cursor, cursorContract);

        Assert.Equal(expectedAdvance, ContractMember(advance));
        Assert.Equal(expectedDispose, ContractMember(dispose));
        Assert.Equal(expectedCurrent, ContractMember(current));

        static string? ContractMember(IMethodSymbol? method) => method?.ExplicitInterfaceImplementations.Single().Name;
    }
}
