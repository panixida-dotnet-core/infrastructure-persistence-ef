using Microsoft.CodeAnalysis.Operations;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class QueryValueTests
{
    [Theory(DisplayName = "Marshal storage views are recognized by their bound owner and overload")]
    [InlineData("System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(values)", "array", null)]
    [InlineData("System.Runtime.InteropServices.MemoryMarshal.GetReference(values.AsSpan())", "span", null)]
    [InlineData("System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrNullRef(new Dictionary<int, int>(), 0)", null, "dictionary")]
    [InlineData("System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(new Dictionary<int, string>(), 0, out _)", null, "dictionary")]
    [InlineData("Lookup.GetReference(values)", null, null)]
    [InlineData("Lookup.GetValueRefOrNullRef(new Dictionary<int, int>(), 0)", null, null)]
    [InlineData("Lookup.GetValueRefOrAddDefault(new Dictionary<int, int>(), 0)", null, null)]
    [InlineData("Lookup.GetValueRefOrAddDefault(new Dictionary<int, int>(), 0, out _)", null, null)]
    [InlineData("Lookup.GetValueRefOrThrow(new Dictionary<int, int>(), 0)", null, null)]
    public void MarshalStorageViews(string expression, string? collection, string? dictionary)
    {
        var (evaluator, operation) = BindExpression(expression);
        var call = new QueryValue.InvocationTarget(Assert.IsType<IInvocationOperation>(operation, exactMatch: false));

        var collectionSource = evaluator.ReferencedCollection(call) as IArgumentOperation;
        var dictionarySource = evaluator.ReferencedDictionary(call);

        Assert.Equal(collection, collectionSource?.Parameter?.Name);
        Assert.Equal(dictionary, dictionarySource?.Parameter?.Name);
    }

    [Theory(DisplayName = "Storage view conversions are bound to framework operators instead of identity casts or user code")]
    [InlineData("(ReadOnlySpan<int>)default(ReadOnlySpan<int>)", false)]
    [InlineData("(ReadOnlyMemory<int>)new Memory<int>(values)", true)]
    [InlineData("(Memory<int>)values", true)]
    [InlineData("(int)new ValueElement()", false)]
    public void StorageViewConversionOperators(string expression, bool expected)
    {
        var (evaluator, operation) = BindExpression(expression);
        var conversion = Assert.IsType<IConversionOperation>(operation, exactMatch: false);

        Assert.Equal(expected, evaluator.IsStorageViewConversion(conversion));
    }

    [Theory(DisplayName = "Collection lookup output is tracked only for the bound supported collection and result type")]
    [InlineData("new Dictionary<int, string>().TryGetValue(0, out _)", "value")]
    [InlineData("new Dictionary<int, int>().TryGetValue(0, out _)", null)]
    [InlineData("new Dictionary<int, int?>().TryGetValue(0, out _)", "value")]
    [InlineData("new Dictionary<int, string>().Remove(0)", null)]
    [InlineData("new Dictionary<int, string>().Remove(0, out _)", "value")]
    [InlineData("((IDictionary<int, string>)new Dictionary<int, string>()).Remove(0, out _)", "value")]
    [InlineData("new HashSet<string>().TryGetValue(string.Empty, out _)", "actualValue")]
    [InlineData("new Queue<string>().TryPeek(out _)", "result")]
    [InlineData("new Queue<string>().TryDequeue(out _)", "result")]
    [InlineData("new Stack<string>().TryPeek(out _)", "result")]
    [InlineData("new Stack<string>().TryPop(out _)", "result")]
    [InlineData("new Lookup().TryGetValue(0, out _)", null)]
    [InlineData("new Lookup().TryPeek(out _)", null)]
    [InlineData("new Lookup().TryDequeue(out _)", null)]
    [InlineData("new Lookup().TryPop(out _)", null)]
    [InlineData("new Lookup().Remove(0, out _)", null)]
    [InlineData("new Lookup().Fetch(out _)", null)]
    public void CollectionLookupOutput(string expression, string? expected)
    {
        var (evaluator, operation) = BindExpression(expression);
        var invocation = new QueryValue.InvocationTarget(Assert.IsType<IInvocationOperation>(operation, exactMatch: false));

        var output = evaluator.CollectionLookupOutput(invocation);

        Assert.Equal(expected, output is null ? null : invocation.Parameter(output)?.Name);
    }

    [Theory(DisplayName = "Element evidence uses bound indexers and does not treat a range as an element")]
    [InlineData("new List<int>()[^1]", true)]
    [InlineData("new List<int>()[..1]", false)]
    [InlineData("new Lookup()[^1]", false)]
    public void ImplicitCollectionIndexers(string expression, bool fromCollection)
    {
        var (evaluator, operation) = BindExpression(expression);
        var indexer = Assert.IsType<IImplicitIndexerReferenceOperation>(operation, exactMatch: false);

        Assert.Same(fromCollection ? indexer.Instance : null, evaluator.ElementSource(indexer));
    }

    [Fact(DisplayName = "Cyclic aliases retain an independently reachable linked-list origin")]
    public void CyclicLinkedListAliases()
    {
        var (evaluator, operation) = BindExpression("(new LinkedList<int>(), node.Next, node.Previous, linked.First)");
        var tuple = Assert.IsType<ITupleOperation>(operation, exactMatch: false);
        var collection = tuple.Elements[0];
        var next = Assert.IsType<IPropertyReferenceOperation>(tuple.Elements[1], exactMatch: false);
        var previous = Assert.IsType<IPropertyReferenceOperation>(tuple.Elements[2], exactMatch: false);
        var first = Assert.IsType<IPropertyReferenceOperation>(tuple.Elements[3], exactMatch: false);
        var state = new QueryState();
        state.StoreEvaluation(next.Instance!, QueryGuarantees.None, [previous, first]);
        state.StoreEvaluation(previous.Instance!, QueryGuarantees.None, [next, first]);
        state.StoreEvaluation(first.Instance!, QueryGuarantees.Both, [collection]);

        var origins = evaluator.ElementCollectionOrigins([next], state);

        Assert.Same(collection, Assert.Single(origins));
    }

    [Fact(DisplayName = "Element origins ignore scalar arguments alongside a collection argument")]
    public void BoundCollectionArgumentOrigins()
    {
        var (evaluator, operation) = BindExpression("Array.Copy(new[] { 1 }, new int[1], 1)", discardResult: false);
        var call = Assert.IsType<IInvocationOperation>(operation, exactMatch: false);
        var collection = call.Arguments[0];
        var scalar = call.Arguments[2];
        var state = new QueryState();

        var origins = evaluator.ElementCollectionOrigins([collection, scalar], state);

        Assert.Same(Assert.Single(evaluator.InputOrigins(collection, state)), Assert.Single(origins));
    }

    [Fact(DisplayName = "Only a bound collection receiver contributes a method group's element origins")]
    public void BoundCollectionReceiverOrigins()
    {
        var (evaluator, operation) = BindExpression("(new Action(new List<int>().Reverse), new Action(GC.Collect))");
        var tuple = Assert.IsType<ITupleOperation>(operation, exactMatch: false);
        var bound = Assert.IsType<IMethodReferenceOperation>(Assert.IsType<IDelegateCreationOperation>(tuple.Elements[0], exactMatch: false).Target, exactMatch: false);
        var staticMethod = Assert.IsType<IMethodReferenceOperation>(Assert.IsType<IDelegateCreationOperation>(tuple.Elements[1], exactMatch: false).Target, exactMatch: false);
        var receiver = Assert.IsType<IObjectCreationOperation>(bound.Instance, exactMatch: false);
        var state = new QueryState();
        state.Assign(bound, QueryGuarantees.Both, [receiver]);

        var origins = evaluator.ElementCollectionOrigins([staticMethod, bound], state);

        Assert.Same(receiver, Assert.Single(origins));
    }
}
