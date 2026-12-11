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
    [Fact(DisplayName = "An extra storage field on a source tuple does not replace its declared components")]
    public void ExtraTupleFieldPreservesComponentEvidence()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Tuple.cs", """
            namespace System
            {
                public struct ValueTuple<T1, T2>
                {
                    public T1 Item1;
                    public T2 Item2;
                    public int Extra;
                    public ValueTuple(T1 item1, T2 item2) { Item1 = item1; Item2 = item2; Extra = 0; }
                }
            }

            internal static class Reader
            {
                internal static object[] Read(object[] result)
                {
                    var pair = (Items: result, Flag: 1);
                    pair.Extra = 2;
                    return pair.Items;
                }
            }
            """)]);
        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var tree = Assert.Single(compilation.SyntaxTrees);
        var declaration = Assert.Single(tree.GetRoot(cancellation).DescendantNodes().OfType<MethodDeclarationSyntax>());
        var semantic = compilation.GetSemanticModel(tree);
        var method = Assert.IsType<IMethodSymbol>(semantic.GetDeclaredSymbol(declaration, cancellation), exactMatch: false);
        var body = Assert.IsType<IMethodBodyOperation>(semantic.GetOperation(declaration, cancellation), exactMatch: false);
        var field = Assert.Single(body.Descendants().OfType<IFieldReferenceOperation>(), reference => reference.Field.Name == "Extra");
        Assert.True(field.Field.ContainingType.IsTupleType);
        var state = new QueryState();
        state.Assign(Assert.Single(method.Parameters), QueryGuarantees.Both, []);

        var evidence = QueryFlow.Analyze(ControlFlowGraph.Create(body, cancellation), method, CreateEvaluator(compilation), cancellation, state);

        Assert.Equal(QueryGuarantees.Both, evidence);
    }

    [Theory(DisplayName = "A dictionary key is bound to the framework key-value pair constructor or factory")]
    [InlineData("new KeyValuePair<int, string>(key: 1, value: string.Empty)", 1)]
    [InlineData("new KeyValuePair<int, string>(value: string.Empty, key: 4)", 4)]
    [InlineData("new KeyValuePair<int, string>()", null)]
    [InlineData("new Lookup()", null)]
    [InlineData("KeyValuePair.Create(value: string.Empty, key: 2)", 2)]
    [InlineData("Lookup.Create(key: 3, value: string.Empty)", null)]
    [InlineData("new Lookup(3, string.Empty)", null)]
    public void BoundPairKey(string expression, int? expected)
    {
        var (evaluator, operation) = BindExpression(expression);

        var key = evaluator.PairKey(operation);

        Assert.Equal(expected, key?.Value.ConstantValue.Value as int?);
    }

    [Theory(DisplayName = "Tuple element evidence follows each actual element in array and collection initializers")]
    [InlineData("(1, 2)", true, true)]
    [InlineData("new[] { (1, 2), (3, 4) }", true, true)]
    [InlineData("((int, int)[])[(1, 2), (3, 4)]", true, true)]
    [InlineData("((int, int)[])[.. new[] { (1, 2), (3, 4) }]", true, true)]
    [InlineData("new[] { (1, 2), (3, 4) }.First()", true, true)]
    [InlineData("new[] { (1, 2), (3, 4) }.OrderBy(static item => item.Item1)", true, true)]
    [InlineData("new[] { (1, 2), (3, 4) }.Reverse()", false, true)]
    [InlineData("new[] { (1, 2), (3, 4) }", false, true)]
    [InlineData("new int[1]", false, false)]
    public void TupleElementEvidence(string expression, bool fullyMapped, bool expected)
    {
        var (evaluator, operation) = BindExpression(expression);
        var tuples = operation.DescendantsAndSelf().OfType<ITupleOperation>().ToArray();
        var state = new QueryState();
        for (var index = 0; index < tuples.Length; index++)
        {
            var tuple = tuples[index];
            var evidence = fullyMapped || index == 0 ? QueryGuarantees.Mapped : QueryGuarantees.None;
            state.Assign(((IOperation)tuple, 1), evidence, [tuple.Elements[1]]);
        }

        if (operation is IInvocationOperation invocation)
        {
            evaluator.RememberBufferedInput(new QueryValue.InvocationTarget(invocation), state);
        }

        var found = evaluator.TryTupleElement(operation, 1, state, out var result, out var origins);

        Assert.Equal(expected, found);
        Assert.Equal(fullyMapped ? QueryGuarantees.Mapped : QueryGuarantees.None, result);
        Assert.True(origins.SetEquals(tuples.Select(tuple => tuple.Elements[1])));
    }

    [Theory(DisplayName = "Tuple aliases remain finite when collections copy elements between each other")]
    [InlineData(true)]
    [InlineData(false)]
    public void TupleElementCopies(bool assigned)
    {
        var (evaluator, operation) = BindExpression("(new (int, int)[1], new (int, int)[1], (1, 2))");
        var tuple = Assert.IsType<ITupleOperation>(operation, exactMatch: false);
        var array = Assert.IsType<IArrayCreationOperation>(tuple.Elements[0], exactMatch: false);
        var copy = Assert.IsType<IArrayCreationOperation>(tuple.Elements[1], exactMatch: false);
        var value = Assert.IsType<ITupleOperation>(tuple.Elements[2], exactMatch: false);
        var state = new QueryState();
        state.RecordCopiedElements(array, [copy]);
        state.RecordCopiedElements(copy, assigned ? [array, value] : [array]);
        state.Assign(((IOperation)value, 0), QueryGuarantees.Mapped, [value.Elements[0]]);

        var found = evaluator.TryTupleElement(copy, 0, state, out var evidence, out var origins);

        Assert.Equal(assigned, found);
        Assert.Equal(assigned ? QueryGuarantees.Mapped : QueryGuarantees.Both, evidence);
        Assert.Equal(assigned ? [value.Elements[0]] : [], origins);
    }

    [Theory(DisplayName = "A nested tuple field uses its tracked value and independent mapping evidence")]
    [InlineData(true)]
    [InlineData(false)]
    public void NestedTupleFieldEvidence(bool tracked)
    {
        var (evaluator, operation) = BindExpression("(Pair: (1, 2), Flag: 0).Pair");
        var field = Assert.IsType<IFieldReferenceOperation>(operation, exactMatch: false);
        var outer = Assert.IsType<ITupleOperation>(field.Instance, exactMatch: false);
        var tuple = Assert.IsType<ITupleOperation>(outer.Elements[0], exactMatch: false);
        var state = new QueryState();
        state.Assign(((IOperation)tuple, 1), QueryGuarantees.Mapped, [tuple.Elements[1]]);
        if (tracked)
        {
            state.Assign(field, QueryGuarantees.None, [tuple]);
        }

        var found = evaluator.TryTupleElement(field, 1, state, out var evidence, out var origins);

        Assert.Equal(tracked, found);
        Assert.Equal(tracked ? QueryGuarantees.Mapped : QueryGuarantees.None, evidence);
        Assert.True(origins.SetEquals(tracked ? [tuple.Elements[1]] : []));
    }

    [Theory(DisplayName = "Long tuple symbols distinguish flattened elements from their backing Rest field")]
    [InlineData("(1, 2, 3, 4, 5, 6, 7, Eighth: 8).Eighth", 7)]
    [InlineData("(1, 2, 3, 4, 5, 6, 7, Eighth: 8).Item8", 7)]
    [InlineData("(1, 2, 3, 4, 5, 6, 7, 8).Rest", -1)]
    public void LongTupleElementIndex(string expression, int expected)
    {
        var (_, operation) = BindExpression(expression);
        var field = Assert.IsType<IFieldReferenceOperation>(operation, exactMatch: false);

        Assert.Equal(expected, QueryValue.TupleElementIndex(field.Field));
    }

    [Fact(DisplayName = "An evaluated tuple parameter reads its captured component evidence")]
    public void CapturedTupleParameter()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Values.cs", """
            internal static class Values
            {
                internal static (int First, int Second) Read((int First, int Second) input) => input;
            }
            """)]);
        var tree = Assert.Single(compilation.SyntaxTrees);
        var method = Assert.Single(tree.GetRoot(cancellation).DescendantNodes().OfType<MethodDeclarationSyntax>());
        var input = Assert.IsType<IParameterReferenceOperation>(compilation.GetSemanticModel(tree).GetOperation(method.ExpressionBody!.Expression, cancellation), exactMatch: false);
        var state = new QueryState();
        state.Assign(state.TupleStorage(input.Parameter, 1), QueryGuarantees.Mapped, [input]);

        var found = CreateEvaluator(compilation).TryTupleElement(input, 1, state, out var evidence, out var origins);

        Assert.True(found);
        Assert.Equal(QueryGuarantees.Mapped, evidence);
        Assert.Same(input, Assert.Single(origins));
    }
}
