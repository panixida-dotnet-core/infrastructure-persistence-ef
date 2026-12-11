using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class QueryValueTests
{
    [Theory(DisplayName = "List ranges copy elements while storage view slices and ordinary list calls do not")]
    [InlineData("new List<int>(values).GetRange(0, 1)", true)]
    [InlineData("new List<int>(values).Slice(0, 1)", true)]
    [InlineData("new Memory<int>(values).Slice(0, 1)", false)]
    [InlineData("new List<int>(values).FindAll(static value => value > 0)", false)]
    public void ListRangeMethods(string expression, bool expected)
    {
        var (evaluator, operation) = BindExpression(expression);
        var invocation = Assert.IsType<IInvocationOperation>(operation, exactMatch: false);

        Assert.Equal(expected, evaluator.IsListSlice(invocation.TargetMethod));
    }

    [Theory(DisplayName = "List count recognition follows the declaring symbol")]
    [InlineData("new List<int>(values).Count", true)]
    [InlineData("new Queue<int>(values).Count", false)]
    [InlineData("new Memory<int>(values).Length", false)]
    public void ListCountProperties(string expression, bool expected)
    {
        var (evaluator, operation) = BindExpression(expression);
        var property = Assert.IsType<IPropertyReferenceOperation>(operation, exactMatch: false);

        Assert.Equal(expected, evaluator.IsListCount(property.Property));
    }

    [Theory(DisplayName = "Dictionary materialization follows the bound Enumerable overload")]
    [InlineData("values.ToDictionary(static value => value)", true)]
    [InlineData("values.ToDictionary(static value => value, static value => value.ToString())", true)]
    [InlineData("Lookup.ToDictionary<int>(values)", false)]
    [InlineData("Lookup.ToDictionary<int, string>(values)", false)]
    public void DictionaryMaterializerOverloads(string expression, bool expected)
    {
        var (evaluator, operation) = BindExpression(expression);
        var invocation = Assert.IsType<IInvocationOperation>(operation, exactMatch: false);

        Assert.Equal(expected, evaluator.IsEnumerableToDictionary(invocation.TargetMethod));
    }

    [Theory(DisplayName = "Collection writes identify the bound element or input sequence")]
    [InlineData("new Dictionary<int, string>().TryAdd(0, string.Empty)", "value", null)]
    [InlineData("new Queue<int>().Enqueue(1)", "item", null)]
    [InlineData("new Stack<int>().Push(1)", "item", null)]
    [InlineData("linked.AddAfter(node, 1)", "value", null)]
    [InlineData("linked.AddAfter(node, new LinkedListNode<int>(1))", "newNode", null)]
    [InlineData("linked.AddFirst(new LinkedListNode<int>(1))", "node", null)]
    [InlineData("((ICollection<int>)new List<int>()).Add(1)", "item", null)]
    [InlineData("((System.Collections.IList)new List<int>()).Insert(0, 1)", "value", null)]
    [InlineData("new List<int>().InsertRange(collection: values, index: 0)", null, "collection")]
    [InlineData("new HashSet<int>().UnionWith(values)", null, "other")]
    [InlineData("new HashSet<int>().SymmetricExceptWith(values)", null, "other")]
    [InlineData("new HashSet<int>().IntersectWith(values)", null, null)]
    [InlineData("values.SetValue(value: 1, index: 0)", "value", null)]
    [InlineData("values.AsSpan().Fill(value: 1)", "value", null)]
    public void CollectionWrites(string expression, string? element, string? sequence)
    {
        var (evaluator, operation) = BindExpression(expression, discardResult: false);
        var invocation = new QueryValue.InvocationTarget(Assert.IsType<IInvocationOperation>(operation, exactMatch: false));

        var (Element, Sequence) = evaluator.WrittenElements(invocation);

        Assert.Equal(element, Element is { } item ? invocation.Parameter(item)?.Name : null);
        Assert.Equal(sequence, Sequence is { } items ? invocation.Parameter(items)?.Name : null);
    }

    [Theory(DisplayName = "Collection copies preserve aliases through the actual materializer")]
    [InlineData("values.ToArray()", true)]
    [InlineData("values.AsQueryable().ToArrayAsync()", true)]
    [InlineData("values.ToAsyncEnumerable().ToListAsync()", true)]
    [InlineData("values.ToHashSet()", true)]
    [InlineData("new List<int>(values).GetRange(0, 1)", true)]
    [InlineData("new List<int>(values).Slice(0, 1)", true)]
    [InlineData("new List<int>(values).FindAll(static value => value != 0)", true)]
    [InlineData("new Queue<int>(values).ToArray()", true)]
    [InlineData("new Stack<int>(values).ToArray()", true)]
    [InlineData("new ArraySegment<int>(values).ToArray()", true)]
    [InlineData("values.Clone()", true)]
    [InlineData("System.Runtime.CompilerServices.RuntimeHelpers.GetSubArray(values, 0..1)", true)]
    [InlineData("System.Collections.Immutable.ImmutableArray.CreateRange(values)", true)]
    [InlineData("System.Collections.Immutable.ImmutableArray.ToImmutableArray((ReadOnlySpan<int>)values)", true)]
    [InlineData("System.Collections.Immutable.ImmutableArray.CreateRange(System.Collections.Immutable.ImmutableArray.Create(1), static value => value.ToString())", false)]
    [InlineData("values.ToDictionary(static value => value)", true)]
    [InlineData("values.ToLookup(static value => value, static value => value + 1)", false)]
    [InlineData("new Lookup().ToArray()", false)]
    [InlineData("new Lookup().FindAll(static value => value != 0)", false)]
    [InlineData("Lookup.GetSubArray(values, 0..1)", false)]
    [InlineData("Lookup.CreateRange(values)", false)]
    [InlineData("Lookup.CreateRange(values, 1)", false)]
    public void CollectionCopyInputs(string expression, bool copiesInput)
    {
        var (evaluator, operation) = BindExpression(expression);
        var call = new QueryValue.InvocationTarget(Assert.IsType<IInvocationOperation>(operation, exactMatch: false));

        Assert.Same(copiesInput ? call.Source : null, evaluator.CopiedCollectionSource(call));
    }

    [Theory(DisplayName = "Copy operations identify only writable destination arguments")]
    [InlineData("values.CopyTo(values, 0)", "array")]
    [InlineData("new List<int>(values).CopyTo(array: values)", "array")]
    [InlineData("((System.Collections.ICollection)new List<int>(values)).CopyTo(values, 0)", "array")]
    [InlineData("((ICollection<int>)new List<int>(values)).CopyTo(values, 0)", "array")]
    [InlineData("values.AsSpan().CopyTo(values)", "destination")]
    [InlineData("System.MemoryExtensions.CopyTo(values, values.AsSpan())", "destination")]
    [InlineData("new ReadOnlyMemory<int>(values).TryCopyTo(values.AsMemory())", "destination")]
    [InlineData("((ReadOnlySpan<int>)values).TryCopyTo(values)", "destination")]
    [InlineData("new ArraySegment<int>(values).CopyTo(values)", "destination")]
    [InlineData("System.Collections.Immutable.ImmutableArray.Create(1).CopyTo(values, 0)", "destination")]
    [InlineData("new Lookup().CopyTo(values)", null)]
    [InlineData("new Lookup().TryCopyTo(values)", null)]
    public void CollectionCopyOutputs(string expression, string? expected)
    {
        var (evaluator, operation) = BindExpression(expression, discardResult: false);
        var call = Assert.IsType<IInvocationOperation>(operation, exactMatch: false);
        var destination = evaluator.CopiesToCollection(call.TargetMethod)
            ? Assert.Single(call.Arguments, argument => evaluator.IsCopyDestination(call.TargetMethod, argument.Parameter)) : null;

        Assert.Equal(expected, destination?.Parameter?.Name);
        Assert.False(evaluator.IsCopyDestination(call.TargetMethod, null));
    }

    [Theory(DisplayName = "Collection Add resolves from actual elements and bound spread element types")]
    [InlineData("Numbers", "1", "int")]
    [InlineData("Numbers", "1.0", "double")]
    [InlineData("Numbers", ".. new[] { 1.0 }", "double")]
    [InlineData("Numbers", ".. missing", null, true)]
    [InlineData("Numbers", "missing", null, true)]
    [InlineData("int[]", "1", null)]
    [InlineData("int[]", ".. new[] { 1 }", null)]
    public void CollectionAddBinding(string target, string element, string? expected, bool incomplete = false)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Collections.cs", $$"""
            using System.Collections;
            using System.Collections.Generic;
            using System.Linq;
            internal sealed class Numbers : IEnumerable<double>
            {
                public void Add(int value) { }
                public void Add(double value) { }
                public IEnumerator<double> GetEnumerator() => Enumerable.Empty<double>().GetEnumerator();
                IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
            }
            internal static class Values
            {
                internal static {{target}} Read() => [{{element}}];
            }
            """)]);
        var errors = compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        if (incomplete)
        {
            Assert.Contains(errors, diagnostic => diagnostic.Id == "CS0103");
        }
        else
        {
            Assert.Empty(errors);
        }

        var tree = Assert.Single(compilation.SyntaxTrees);
        var syntax = Assert.Single(tree.GetRoot(cancellation).DescendantNodes().OfType<CollectionExpressionSyntax>());
        var collection = Assert.IsType<ICollectionExpressionOperation>(compilation.GetSemanticModel(tree).GetOperation(syntax, cancellation), exactMatch: false);

        var insertion = CreateEvaluator(compilation).CollectionInsertionMethod(collection, Assert.Single(collection.Elements), cancellation);

        Assert.Equal(expected, insertion?.Parameters.Single().Type.ToDisplayString());
    }
}
