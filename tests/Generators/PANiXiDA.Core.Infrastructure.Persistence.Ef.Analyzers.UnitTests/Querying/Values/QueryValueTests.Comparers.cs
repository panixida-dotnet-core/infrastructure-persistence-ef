using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class QueryValueTests
{
    [Theory(DisplayName = "Stored collection comparers run only for key and set operations that use them")]
    [InlineData("new HashSet<int>().Add(0)", true)]
    [InlineData("new HashSet<int>().UnionWith(values)", true)]
    [InlineData("new HashSet<int>().EnsureCapacity(10)", false)]
    [InlineData("new Dictionary<int, string>().ContainsKey(0)", true)]
    [InlineData("new Dictionary<int, string>().ContainsValue(string.Empty)", false)]
    [InlineData("new List<int>().Contains(0)", false)]
    [InlineData("Enumerable.Contains(values, 0)", false)]
    public void StoredComparerMethods(string expression, bool expected)
    {
        var (evaluator, operation) = BindExpression(expression, discardResult: false);
        var invocation = Assert.IsType<IInvocationOperation>(operation, exactMatch: false);

        Assert.Equal(expected, evaluator.UsesStoredComparer(invocation.TargetMethod));
    }

    [Theory(DisplayName = "Comparer callbacks follow the bound comparer parameter and the input extent")]
    [InlineData("Array.BinarySearch(values, 0, Comparer<int>.Default)", true)]
    [InlineData("Array.BinarySearch(Array.Empty<int>(), 0, Comparer<int>.Default)", false)]
    [InlineData("MemoryExtensions.BinarySearch<int, Comparer<int>>(values.AsSpan(), 0, Comparer<int>.Default)", true)]
    [InlineData("MemoryExtensions.BinarySearch<int, Comparer<int>>(Span<int>.Empty, 0, Comparer<int>.Default)", false)]
    [InlineData("MemoryExtensions.SequenceCompareTo((ReadOnlySpan<int>)values, values, Comparer<int>.Default)", true)]
    [InlineData("Lookup.SequenceCompareTo(values, values, Comparer<int>.Default)", false)]
    [InlineData("Enumerable.SequenceEqual(values, values, EqualityComparer<int>.Default)", true)]
    [InlineData("Enumerable.Distinct(Array.Empty<int>(), EqualityComparer<int>.Default)", false)]
    public void ComparerParameterBinding(string expression, bool expected)
    {
        var (evaluator, operation) = BindExpression(expression);
        var call = new QueryValue.InvocationTarget(Assert.IsType<IInvocationOperation>(operation, exactMatch: false));
        var comparer = Assert.IsType<IArgumentOperation>(call.Argument("comparer"), exactMatch: false);

        Assert.Equal(expected, evaluator.UsesComparer(call, call.Parameter(comparer)));
        Assert.False(evaluator.UsesComparer(call, null));
    }

    [Fact(DisplayName = "Incomplete references do not establish framework collection or comparison callbacks")]
    public void MissingFrameworkCallbackContracts()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("References.cs", """
            internal sealed class Candidate
            {
                internal static Candidate Read(Candidate candidate) => Search<Candidate>(candidate, candidate);
                private static T Search<T>(T source, T comparable) => source;
            }
            """)]).RemoveAllReferences();
        Assert.Contains(compilation.GetDiagnostics(cancellation), diagnostic => diagnostic.Id == "CS0518");
        var tree = Assert.Single(compilation.SyntaxTrees);
        var syntax = Assert.Single(tree.GetRoot(cancellation).DescendantNodes().OfType<InvocationExpressionSyntax>());
        var invocation = Assert.IsType<IInvocationOperation>(compilation.GetSemanticModel(tree).GetOperation(syntax, cancellation), exactMatch: false);
        var call = new QueryValue.InvocationTarget(invocation);
        var evaluator = CreateEvaluator(compilation);
        var state = new QueryState();

        var access = evaluator.CollectionFastPath(call.Argument(0)!, call.Method, state);
        var comparers = evaluator.SpanComparableCallbacks(call, call.Argument("comparable")!, state);

        Assert.Equal(default, access);
        Assert.Empty(comparers);
    }

    [Theory(DisplayName = "Only a bound HashCode combination or accumulation hashes input elements")]
    [InlineData("HashCode.Combine(new Element(), new Element())", true)]
    [InlineData("new HashCode().Add(new Element())", true)]
    [InlineData("new HashCode().Add(new Element(), EqualityComparer<Element>.Default)", true)]
    [InlineData("new HashCode().ToHashCode()", false)]
    [InlineData("Lookup.Combine(new Element(), new Element())", false)]
    [InlineData("new Lookup().Combine(new Element())", false)]
    [InlineData("new Lookup().Add(new Element())", false)]
    [InlineData("new Lookup().Add(1)", false)]
    public void ArgumentHashingMethods(string expression, bool expected)
    {
        var (evaluator, operation) = BindExpression(expression, discardResult: false);
        var invocation = Assert.IsType<IInvocationOperation>(operation, exactMatch: false);

        Assert.Equal(expected, evaluator.HashesArguments(invocation.TargetMethod));
    }

    [Theory(DisplayName = "Enumerable Contains dispatches through the implemented generic collection contract")]
    [InlineData("Enumerable.Contains(new List<int>(), 0)", "List")]
    [InlineData("Enumerable.Contains(new LinkedList<int>(), 0)", "LinkedList")]
    [InlineData("Enumerable.Contains(new HashSet<int>(), 0)", "HashSet")]
    [InlineData("Enumerable.Contains(new Queue<int>(), 0)", null)]
    [InlineData("Enumerable.Contains(values, 0)", null)]
    public void CollectionContainsBinding(string expression, string? declaringType)
    {
        var (evaluator, operation) = BindExpression(expression);
        var call = new QueryValue.InvocationTarget(Assert.IsType<IInvocationOperation>(operation, exactMatch: false));

        var implementation = evaluator.CollectionSearchImplementation(call.Source!, call.Method, new QueryState());

        Assert.Equal(declaringType, implementation?.ContainingType.Name);
    }

    [Theory(DisplayName = "Default comparison callbacks reflect the operation, range and selected comparer")]
    [InlineData("Array.Empty<Element>().Contains(new Element())", "")]
    [InlineData("new Element[1].Contains(new Element())", "Equals")]
    [InlineData("new Element[1].Distinct()", "GetHashCode")]
    [InlineData("new Element[2].Distinct()", "GetHashCode,Equals")]
    [InlineData("new Element[2].Distinct(EqualityComparer<Element>.Default)", "GetHashCode,Equals")]
    [InlineData("new Element[2].Distinct(ReferenceEqualityComparer.Instance)", "")]
    [InlineData("new ShadowEquality[2].Distinct()", "")]
    [InlineData("new ShadowEquality[1].Contains(new ShadowEquality())", "")]
    [InlineData("new InheritedEquality[2].Distinct()", "GetHashCode,Equals")]
    [InlineData("new Element[2].Order()", "CompareTo")]
    [InlineData("new Element[2].Order(Comparer<Element>.Create(static (_, _) => 0))", "")]
    [InlineData("new int[2].Min()", "")]
    [InlineData("new Element[2].Min()", "CompareTo")]
    [InlineData("new Element[2].MaxBy(static item => item)", "CompareTo")]
    [InlineData("new Element[2].Max(static item => 0)", "")]
    [InlineData("new Element[2].Min(Comparer<Element>.Default)", "CompareTo")]
    [InlineData("new Element[2].ToAsyncEnumerable().MinAsync()", "CompareTo")]
    [InlineData("Array.Sort((Array)new Element[2])", "CompareTo")]
    [InlineData("Array.Sort((Array)new Element[2], System.Collections.Comparer.DefaultInvariant)", "CompareTo")]
    [InlineData("Array.Sort((Array)new Element[2], Lookup.Default)", "")]
    [InlineData("Array.Sort((Array)new Element[2], Lookup.OtherComparer)", "")]
    [InlineData("Array.Sort((Array)new Element[2], new Lookup().DefaultInvariant)", "")]
    [InlineData("Array.Sort((Array)new Element[1])", "")]
    [InlineData("Array.Sort((Array)new Element[2, 2])", "")]
    [InlineData("new List<Element> { new(), new() }.Sort()", "CompareTo")]
    [InlineData("new List<Element> { new(), new() }.Sort(static (_, _) => 0)", "")]
    [InlineData("new Element[2].AsSpan().Sort()", "CompareTo")]
    [InlineData("Array.BinarySearch((Array)new Element[2], new Element())", "CompareTo")]
    [InlineData("Array.BinarySearch((Array)new Element[2], 0, 0, new Element())", "")]
    [InlineData("Array.BinarySearch(new Element[2], new Element())", "CompareTo")]
    [InlineData("Array.Sort((Array)(length > 0 ? new Element[2] : new ValueElement[2]))", "")]
    [InlineData("Array.IndexOf(new Element[1], new Element())", "Equals")]
    [InlineData("Array.LastIndexOf(new Element?[1], null)", "")]
    [InlineData("new Element[2].Distinct(comparer: null)", "GetHashCode,Equals")]
    [InlineData("Array.Empty<Element>().Union(new[] { new Element() })", "GetHashCode,Equals")]
    [InlineData("new List<Element> { new() }.LastIndexOf(new Element(), 0, 0)", "")]
    [InlineData("new Queue<Element>().Contains(new Element())", "Equals")]
    [InlineData("new LinkedList<Element>().Find(new Element())", "Equals")]
    [InlineData("new LinkedList<Element>().FindLast(new Element())", "Equals")]
    [InlineData("new LinkedList<Element>().Remove(new Element())", "Equals")]
    [InlineData("((ReadOnlySpan<Element>)new Element[2]).IndexOf(new Element())", "Equals")]
    [InlineData("Array.Empty<Element>().ToDictionary(static value => value)", "")]
    public void DefaultComparisonContracts(string expression, string expected)
    {
        var (evaluator, operation) = BindExpression(expression, discardResult: false);
        var invocation = new QueryValue.InvocationTarget(Assert.IsType<IInvocationOperation>(operation, exactMatch: false));

        var methods = evaluator.DefaultComparerMethods(invocation, new QueryState()).Select(callback => callback.Method.Name.Split('.').Last());

        Assert.Equal(expected, string.Join(",", methods));
    }

    [Theory(DisplayName = "Direct comparison only applies callbacks from the bound default comparer")]
    [InlineData("Comparer<Element>.Default.Compare(new Element(), new Element())", "CompareTo")]
    [InlineData("((System.Collections.IComparer)Comparer<Element>.Default).Compare(new Element(), new Element())", "CompareTo")]
    [InlineData("EqualityComparer<Element>.Default.GetHashCode(new Element())", "GetHashCode")]
    [InlineData("EqualityComparer<Element>.Default.Equals(new Element(), new Element())", "Equals")]
    [InlineData("((System.Collections.IEqualityComparer)EqualityComparer<Element>.Default).Equals(new Element(), new Element())", "Equals")]
    [InlineData("Comparer<ValueElement?>.Default.Compare(new ValueElement(), new ValueElement())", "CompareTo")]
    [InlineData("EqualityComparer<ValueElement?>.Default.Equals(new ValueElement(), new ValueElement())", "Equals")]
    [InlineData("new Element().Equals(new Element())", "")]
    [InlineData("new Lookup().Compare(new Element(), new Element())", "")]
    [InlineData("Lookup.CaseComparer.Compare(new Element(), new Element())", "")]
    [InlineData("object.Equals(new Element(), new Element())", "")]
    [InlineData("((System.Collections.IEqualityComparer)EqualityComparer<Element>.Default).GetHashCode(new Element())", "GetHashCode")]
    [InlineData("EqualityComparer<(Element, int)>.Default.GetHashCode((new Element(), 0))", "GetHashCode")]
    public void DirectDefaultComparison(string expression, string expected)
    {
        var (evaluator, operation) = BindExpression(expression);
        var call = new QueryValue.InvocationTarget(Assert.IsType<IInvocationOperation>(operation, exactMatch: false));
        var first = call.Operation.Arguments[0];

        var methods = evaluator.DirectDefaultComparerMethods(call, first, new QueryState()).Select(callback => callback.Method.Name.Split('.').Last());

        Assert.Equal(expected, string.Join(",", methods));
    }

    [Theory(DisplayName = "Object equality on a record can dispatch to its explicitly implemented typed equality")]
    [InlineData("new DefaultRecord(1)", true, "Object")]
    [InlineData("new CustomRecord(1)", false, "CustomRecord")]
    public void RecordObjectEquality(string expression, bool compilerGenerated, string parameterType)
    {
        var (evaluator, operation) = BindExpression(expression);
        var type = Assert.IsType<INamedTypeSymbol>(operation.Type, exactMatch: false);

        var equality = Assert.IsType<IMethodSymbol>(evaluator.ObjectEquals(type), exactMatch: false);

        Assert.Equal(compilerGenerated, equality.IsImplicitlyDeclared);
        Assert.Equal(parameterType, Assert.Single(equality.Parameters).Type.Name);
    }
}
