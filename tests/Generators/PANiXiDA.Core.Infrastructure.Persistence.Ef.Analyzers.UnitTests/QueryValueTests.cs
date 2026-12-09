using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed class QueryValueTests
{
    [Theory(DisplayName = "A callback from the original bound tree preserves evidence only when its writes allow it")]
    [InlineData("good = unrelated", false)]
    [InlineData("good = choice ? unrelated : good", false)]
    [InlineData("choice = choice && other", true)]
    [InlineData("choice = choice || other", true)]
    [InlineData("index = index + 1", true)]
    [InlineData("good = unrelated", false, "Parallel.Invoke(callback)")]
    [InlineData("choice = choice || other", true, "Parallel.Invoke(callback)")]
    public void UnloweredCallbackEffects(string expression, bool preservesEvidence, string invoke = "callback()")
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Callback.cs", $$"""
            using System;
            using System.Threading.Tasks;

            internal static class Callback
            {
                internal static object[] Read(Action callback, object[] good, object[] unrelated, bool choice, bool other, int index)
                {
                    Action source = () => {{expression}};
                    {{invoke}};
                    return good;
                }
            }
            """)]);
        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var tree = Assert.Single(compilation.SyntaxTrees);
        var root = tree.GetRoot(cancellation);
        var semantic = compilation.GetSemanticModel(tree);
        var declaration = Assert.Single(root.DescendantNodes().OfType<MethodDeclarationSyntax>());
        var body = Assert.IsType<IMethodBodyOperation>(semantic.GetOperation(declaration, cancellation), exactMatch: false);
        var method = Assert.IsType<IMethodSymbol>(semantic.GetDeclaredSymbol(declaration, cancellation), exactMatch: false);
        var lambda = Assert.Single(root.DescendantNodes().OfType<LambdaExpressionSyntax>());
        var original = Assert.IsType<IAnonymousFunctionOperation>(semantic.GetOperation(lambda, cancellation), exactMatch: false);
        var state = new QueryState();
        state.Assign(method.Parameters[0], QueryEvidenceFlags.None, [original]);
        state.Assign(method.Parameters[1], QueryEvidenceFlags.Both, []);

        var evidence = QueryFlow.Analyze(ControlFlowGraph.Create(body, cancellation), method, CreateEvaluator(compilation), cancellation, state);

        Assert.Equal(preservesEvidence ? QueryEvidenceFlags.Both : QueryEvidenceFlags.None, evidence);
    }

    [Theory(DisplayName = "A selector from a separate control-flow graph cannot establish returned query evidence")]
    [InlineData("return value => value;", true)]
    [InlineData("static object Identity(object value) => value; return Identity;", false)]
    public void SelectorFromAnotherGraph(string factoryBody, bool lambda)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Selectors.cs", $$"""
            using System;
            using System.Linq;

            internal static class Selectors
            {
                internal static Func<object, object> Create() { {{factoryBody}} }
                internal static object[] Read(Func<object, object> selector, object[] sorted) => sorted.Select(selector).ToArray();
            }
            """)]);
        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var tree = Assert.Single(compilation.SyntaxTrees);
        var semantic = compilation.GetSemanticModel(tree);
        var methods = tree.GetRoot(cancellation).DescendantNodes().OfType<MethodDeclarationSyntax>().ToArray();
        var factory = Assert.IsType<IMethodBodyOperation>(semantic.GetOperation(methods[0], cancellation), exactMatch: false);
        var factoryGraph = ControlFlowGraph.Create(factory, cancellation);
        var returned = Assert.Single(factoryGraph.Blocks.Select(block => block.BranchValue).OfType<IDelegateCreationOperation>());
        if (lambda)
        {
            Assert.IsType<IFlowAnonymousFunctionOperation>(returned.Target, exactMatch: false);
        }
        else
        {
            Assert.IsType<IMethodReferenceOperation>(returned.Target, exactMatch: false);
        }

        var reader = Assert.IsType<IMethodBodyOperation>(semantic.GetOperation(methods[1], cancellation), exactMatch: false);
        var method = Assert.IsType<IMethodSymbol>(semantic.GetDeclaredSymbol(methods[1], cancellation), exactMatch: false);
        var state = new QueryState();
        state.Assign(method.Parameters[0], QueryEvidenceFlags.None, [returned.Target]);
        state.Assign(method.Parameters[1], QueryEvidenceFlags.Both, []);

        var evidence = QueryFlow.Analyze(ControlFlowGraph.Create(reader, cancellation), method, CreateEvaluator(compilation), cancellation, state);

        Assert.Equal(QueryEvidenceFlags.None, evidence);
    }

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

    [Theory(DisplayName = "Synchronous callback counts distinguish loop bounds and seeded folds")]
    [InlineData("Parallel.For(0, 0, static _ => { })", 0)]
    [InlineData("Parallel.For(2, 1, static _ => { })", 0)]
    [InlineData("Parallel.For(2, 3, static _ => { })", 1)]
    [InlineData("Parallel.For(2L, 3L, static _ => { })", 1)]
    [InlineData("Parallel.For(2L, 4L, static _ => { })", null)]
    [InlineData("Parallel.For(0, length, static _ => { })", null)]
    [InlineData("Parallel.For(length, 3, static _ => { })", null)]
    [InlineData("Lookup.For(0, 1, static _ => { })", null)]
    [InlineData("new[] { 1, 2 }.Aggregate(static (left, right) => left + right)", 1)]
    [InlineData("new[] { 1, 2 }.Aggregate(0, static (left, right) => left + right)", 2)]
    [InlineData("Array.Empty<int>().Aggregate(0, static (left, right) => left + right)", 0)]
    [InlineData("Enumerable.Repeat(1, length).Aggregate(static (left, right) => left + right)", null)]
    [InlineData("new List<int> { 1, 2 }.ConvertAll(static item => item * 2)", 2)]
    [InlineData("Enumerable.Repeat(1, 2)", null)]
    public void SynchronousCallbackCounts(string expression, int? expected)
    {
        var (evaluator, operation) = BindExpression(expression);
        var invocation = Assert.IsType<IInvocationOperation>(operation, exactMatch: false);

        Assert.Equal(expected, evaluator.EagerCallbackCount(new QueryValue.InvocationTarget(invocation)));
    }

    [Theory(DisplayName = "Callback parameters receive evidence from their bound inputs")]
    [InlineData("values.Select(static value => value)", "selector", "Mapped")]
    [InlineData("values.Select(static (value, index) => value + index)", "selector", "Mapped,None")]
    [InlineData("values.Where(static (value, index) => value > index)", "predicate", "Mapped,None")]
    [InlineData("values.Zip(new[] { 4, 5 }, static (left, right) => left + right)", "resultSelector", "Mapped,None")]
    [InlineData("Enumerable.Select(values, static item => item)", "source", "")]
    [InlineData("values.SelectMany(static value => new[] { value }, static (outer, inner) => outer + inner)", "resultSelector", "Mapped,None")]
    [InlineData("values.GroupBy(static value => value, static (key, group) => group.Count())", "resultSelector", "None,None")]
    [InlineData("values.Aggregate(0, static (current, value) => current + value, static result => result)", "resultSelector", "None")]
    [InlineData("Array.Sort(values, static (left, right) => left.CompareTo(right))", "comparison", "Mapped,Mapped")]
    [InlineData("Parallel.ForEach(values, static _ => { })", "body", "Mapped")]
    [InlineData("Parallel.ForEach(values, static (_, _, _) => { })", "body", "Mapped,None,None")]
    [InlineData("Parallel.For(0, 1, static _ => { })", "body", "")]
    [InlineData("Task.CompletedTask.ContinueWith(static task => task.IsCompleted)", "continuationFunction", "Both")]
    [InlineData("Task.CompletedTask.ContinueWith(static (_, state) => state, null)", "continuationFunction", "Both,Both")]
    [InlineData("Task.Factory.StartNew(static state => state, null)", "function", "Both")]
    [InlineData("Task.Factory.StartNew(static () => 1)", "function", "")]
    [InlineData("Task.Factory.StartNew(static state => state, values)", "function", "None")]
    [InlineData("Task.CompletedTask.ContinueWith(static (_, state) => state, values)", "continuationFunction", "Both,None")]
    [InlineData("values.AsQueryable().Where(static (value, index) => value > index)", "predicate", "Mapped,None")]
    [InlineData("values.ToAsyncEnumerable().Where(static (value, cancellationToken) => new ValueTask<bool>(value > 0))", "predicate", "Mapped,None")]
    [InlineData("values.ToAsyncEnumerable().Select(static (value, index) => value + index)", "selector", "Mapped,None")]
    [InlineData("values.AsQueryable().ForEachAsync(static _ => { })", "action", "Mapped")]
    [InlineData("new List<int>().ConvertAll(static value => value)", "converter", "Mapped")]
    public void CallbackInputs(string expression, string argumentName, string expected)
    {
        var (evaluator, operation) = BindExpression(expression, discardResult: false);
        var call = new QueryValue.InvocationTarget(Assert.IsType<IInvocationOperation>(operation, exactMatch: false));
        var argument = Assert.IsType<IArgumentOperation>(call.Argument(argumentName), exactMatch: false);
        var state = new QueryState();
        if (call.Source is { } source)
        {
            state.StoreEvaluation(source, QueryEvidenceFlags.Both, [source]);
        }

        var bindings = evaluator.CallbackArguments(call, argument, state);

        Assert.Equal(expected, string.Join(",", bindings.Select(binding => binding.Evidence)));
    }

    [Theory(DisplayName = "A callable origin retains an invocation only when its returned delegate is still opaque")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void CallableInvocationEvidence(bool hasResult, bool hasOpaqueAlternative)
    {
        var (evaluator, operation) = BindExpression("Lookup.Identity<Action>(static () => { })");
        var call = Assert.IsType<IInvocationOperation>(operation, exactMatch: false);
        var state = new QueryState();
        var target = Assert.Single(evaluator.CallableOrigins(Assert.Single(call.Arguments).Value, state));
        if (hasResult)
        {
            state.Assign(call, QueryEvidenceFlags.None, hasOpaqueAlternative ? [target, call] : [target]);
        }

        var origins = evaluator.CallableOrigins(call, state);

        Assert.Equal(!hasResult || hasOpaqueAlternative, origins.Contains(call));
        Assert.Equal(hasResult, origins.Contains(target));
    }

    [Fact(DisplayName = "Varargs do not bind to a formal positional or named parameter")]
    public void BoundVarargParameters()
    {
        var (evaluator, operation) = BindExpression("Lookup.Vararg(values, __arglist(1, new Element()))", discardResult: false);
        var invocation = Assert.IsType<IInvocationOperation>(operation, exactMatch: false);
        var call = new QueryValue.InvocationTarget(invocation);
        var first = Assert.IsType<IArgumentOperation>(call.Argument("first"), exactMatch: false);
        var variadic = invocation.Arguments.Where(argument => argument.Parameter is null).ToArray();
        var state = new QueryState();

        Assert.NotEmpty(variadic);
        Assert.Same(first, call.Argument(0));
        Assert.Same(invocation.TargetMethod.Parameters[0], call.Parameter(first));
        var missing = call.Argument(1);
        Assert.Null(missing);
        Assert.Null(evaluator.KnownElementCount(missing));
        Assert.False(evaluator.IsTaskExpression(missing));
        var element = evaluator.ElementArgument(missing, state);
        Assert.Equal(QueryEvidenceFlags.None, element.Evidence);
        Assert.Empty(element.Origins);
        Assert.All(variadic, argument =>
        {
            Assert.Null(call.Parameter(argument));
            Assert.Empty(evaluator.CallbackArguments(call, argument, state));
            Assert.False(evaluator.IsCallbackParameter(call.Parameter(argument)));
            Assert.False(evaluator.IsEqualityComparer(call.Parameter(argument)));
            Assert.Null(evaluator.StringSequenceElement(call.Parameter(argument)?.Type));
        });
    }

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

    [Theory(DisplayName = "Selector and async-terminal effects follow the bound framework signatures")]
    [InlineData("values.Select(static value => value)", "selector", false)]
    [InlineData("values.AsQueryable().Select(static value => value)", "selector", false)]
    [InlineData("new List<int>(values).ConvertAll(static value => value)", "converter", false)]
    [InlineData("Array.ConvertAll(values, static value => value)", "converter", false)]
    [InlineData("Lookup.Select(values, static value => value)", null, false)]
    [InlineData("Lookup.ConvertAll(values, static value => value)", null, false)]
    [InlineData("values.ToAsyncEnumerable().Where(static value => value > 0)", null, false)]
    [InlineData("values.ToAsyncEnumerable().AnyAsync()", null, true)]
    [InlineData("values.AsQueryable().ForEachAsync(static _ => { })", null, true)]
    [InlineData("Lookup.ForEachAsync(values, static _ => { })", null, false)]
    public void QueryCallbackMethods(string expression, string? selector, bool asynchronousTerminal)
    {
        var (evaluator, operation) = BindExpression(expression);
        var call = new QueryValue.InvocationTarget(Assert.IsType<IInvocationOperation>(operation, exactMatch: false));

        Assert.Equal(selector, evaluator.Selector(call)?.Parameter?.Name);
        Assert.Equal(asynchronousTerminal, evaluator.IsAsyncSequenceTerminal(call.Method));
    }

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

    [Fact(DisplayName = "The implicit constructor of a source root type preserves an independent result")]
    public void SourceRootConstruction()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Root.cs", """
            namespace System
            {
                public class Object { }
                public struct Void { }
                public struct Boolean { }
                public struct Int32 { }
                public class ValueType { }
            }

            internal static class Reader
            {
                internal static object Read(object result)
                {
                    _ = new object();
                    return result;
                }
            }
            """)]).RemoveAllReferences();
        var tree = Assert.Single(compilation.SyntaxTrees);
        var declaration = Assert.Single(tree.GetRoot(cancellation).DescendantNodes().OfType<MethodDeclarationSyntax>());
        var model = compilation.GetSemanticModel(tree);
        var method = Assert.IsType<IMethodSymbol>(model.GetDeclaredSymbol(declaration, cancellation), exactMatch: false);
        var body = Assert.IsType<IMethodBodyOperation>(model.GetOperation(declaration, cancellation), exactMatch: false);
        var constructor = Assert.Single(body.Descendants().OfType<IObjectCreationOperation>()).Constructor;
        Assert.NotNull(constructor);
        Assert.True(constructor.IsImplicitlyDeclared);
        Assert.Null(constructor.ContainingType.BaseType);
        var state = new QueryState();
        state.Assign(Assert.Single(method.Parameters), QueryEvidenceFlags.Both, []);

        var evidence = QueryFlow.Analyze(ControlFlowGraph.Create(body, cancellation), method, CreateEvaluator(compilation), cancellation, state);

        Assert.Equal(QueryEvidenceFlags.Both, evidence);
    }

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
        state.Assign(Assert.Single(method.Parameters), QueryEvidenceFlags.Both, []);

        var evidence = QueryFlow.Analyze(ControlFlowGraph.Create(body, cancellation), method, CreateEvaluator(compilation), cancellation, state);

        Assert.Equal(QueryEvidenceFlags.Both, evidence);
    }

    [Theory(DisplayName = "Immediate string interpolation differs from a deferred formatting object")]
    [InlineData("$\"{values[0]}\"", true)]
    [InlineData("(object)$\"{values[0]}\"", true)]
    [InlineData("(IFormattable)$\"{values[0]}\"", false)]
    [InlineData("(FormattableString)$\"{values[0]}\"", false)]
    public void InterpolatedStringFormatting(string expression, bool expected)
    {
        var (evaluator, operation) = BindExpression(expression);
        var interpolation = Assert.Single(operation.DescendantsAndSelf().OfType<IInterpolationOperation>());

        Assert.Equal(expected, evaluator.FormatsInterpolation(interpolation));
    }

    [Theory(DisplayName = "Only the exact default culture implementations exclude a custom formatter")]
    [InlineData("(IFormatProvider?)null", false)]
    [InlineData("System.Globalization.CultureInfo.InvariantCulture", false)]
    [InlineData("new System.Globalization.CultureInfo(\"en-US\")", false)]
    [InlineData("Lookup.InvariantCulture", true)]
    [InlineData("new FormattingCulture()", true)]
    public void FormattingProviderBinding(string expression, bool custom)
    {
        var (evaluator, operation) = BindExpression(expression);

        Assert.Equal(custom, evaluator.MayUseCustomFormatter(operation, new QueryState()));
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
            var evidence = fullyMapped || index == 0 ? QueryEvidenceFlags.Mapped : QueryEvidenceFlags.None;
            state.Assign(((IOperation)tuple, 1), evidence, [tuple.Elements[1]]);
        }

        if (operation is IInvocationOperation invocation)
        {
            evaluator.RememberBufferedInput(new QueryValue.InvocationTarget(invocation), state);
        }

        var found = evaluator.TryTupleElement(operation, 1, state, out var result, out var origins);

        Assert.Equal(expected, found);
        Assert.Equal(fullyMapped ? QueryEvidenceFlags.Mapped : QueryEvidenceFlags.None, result);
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
        state.Assign(((IOperation)value, 0), QueryEvidenceFlags.Mapped, [value.Elements[0]]);

        var found = evaluator.TryTupleElement(copy, 0, state, out var evidence, out var origins);

        Assert.Equal(assigned, found);
        Assert.Equal(assigned ? QueryEvidenceFlags.Mapped : QueryEvidenceFlags.Both, evidence);
        Assert.Equal(assigned ? [value.Elements[0]] : [], origins);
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
        state.StoreEvaluation(next.Instance!, QueryEvidenceFlags.None, [previous, first]);
        state.StoreEvaluation(previous.Instance!, QueryEvidenceFlags.None, [next, first]);
        state.StoreEvaluation(first.Instance!, QueryEvidenceFlags.Both, [collection]);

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
        state.Assign(bound, QueryEvidenceFlags.Both, [receiver]);

        var origins = evaluator.ElementCollectionOrigins([staticMethod, bound], state);

        Assert.Same(receiver, Assert.Single(origins));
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
        state.Assign(((IOperation)tuple, 1), QueryEvidenceFlags.Mapped, [tuple.Elements[1]]);
        if (tracked)
        {
            state.Assign(field, QueryEvidenceFlags.None, [tuple]);
        }

        var found = evaluator.TryTupleElement(field, 1, state, out var evidence, out var origins);

        Assert.Equal(tracked, found);
        Assert.Equal(tracked ? QueryEvidenceFlags.Mapped : QueryEvidenceFlags.None, evidence);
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
        state.Assign(state.TupleStorage(input.Parameter, 1), QueryEvidenceFlags.Mapped, [input]);

        var found = CreateEvaluator(compilation).TryTupleElement(input, 1, state, out var evidence, out var origins);

        Assert.True(found);
        Assert.Equal(QueryEvidenceFlags.Mapped, evidence);
        Assert.Same(input, Assert.Single(origins));
    }

    [Theory(DisplayName = "Only a reduced extension method group has a separately evaluated receiver")]
    [InlineData("Func<IEnumerable<int>>", "values.Reverse", true)]
    [InlineData("Func<IEnumerable<int>, IEnumerable<int>>", "Enumerable.Reverse", false)]
    [InlineData("Func<IEnumerable<int>, IEnumerable<int>>", "Reverse", false)]
    [InlineData("Func<IEnumerator<int>>", "values.GetEnumerator", false)]
    public void ExtensionMethodGroupReceiver(string delegateType, string expression, bool reduced)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Values.cs", $$"""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            internal static class Values
            {
                internal static IEnumerable<T> Reverse<T>(this IEnumerable<T> values) => values;
                internal static {{delegateType}} Read(IEnumerable<int> values) => {{expression}};
            }
            """)]);
        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var tree = Assert.Single(compilation.SyntaxTrees);
        var method = Assert.Single(tree.GetRoot(cancellation).DescendantNodes().OfType<MethodDeclarationSyntax>(), declaration => declaration.Identifier.ValueText == "Read");
        var body = Assert.IsType<IMethodBodyOperation>(compilation.GetSemanticModel(tree).GetOperation(method, cancellation), exactMatch: false);
        var reference = Assert.Single(body.Descendants().OfType<IMethodReferenceOperation>());

        var receiver = CreateEvaluator(compilation).ReducedMethodReceiver(reference, cancellation);

        if (reduced)
        {
            Assert.Equal("values", Assert.IsType<IParameterReferenceOperation>(receiver, exactMatch: false).Parameter.Name);
        }
        else
        {
            Assert.Null(receiver);
        }
    }

    [Theory(DisplayName = "Dynamic member resolution follows public instance state and derived hiding")]
    [InlineData("PublicField", "ReceiverBase")]
    [InlineData("PublicProperty", "Receiver")]
    [InlineData("Hidden", null)]
    [InlineData("Static", null)]
    [InlineData("PrivateGetter", null)]
    [InlineData("WriteOnly", null)]
    [InlineData("Item", null)]
    [InlineData("Missing", null)]
    public void PublicDynamicMembers(string name, string? declaringType)
    {
        var (evaluator, receiver) = BindExpression("(dynamic)new Receiver()");

        var member = evaluator.DynamicInstanceMember(receiver, name, new QueryState());

        Assert.Equal(declaringType, member?.ContainingType.Name);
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

        var implementation = evaluator.CollectionContainsImplementation(call.Source!, call.Method, new QueryState());

        Assert.Equal(declaringType, implementation?.ContainingType.Name);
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

    [Theory(DisplayName = "Argument evaluation looks through implicit storage views and retains user-defined conversions")]
    [InlineData("Task.FromResult((object?)null)", OperationKind.Literal, true)]
    [InlineData("Task.FromResult((object)new Element())", OperationKind.ObjectCreation, false)]
    [InlineData("Task.FromResult((int)new ValueElement())", OperationKind.Conversion, false)]
    public void ArgumentValueOrigins(string expression, OperationKind kind, bool vacuous)
    {
        var (evaluator, operation) = BindExpression(expression);
        var argument = Assert.Single(Assert.IsType<IInvocationOperation>(operation, exactMatch: false).Arguments);
        var state = new QueryState();

        var origins = evaluator.Origins(argument, state);
        var evidence = evaluator.Evaluate(argument, state);

        Assert.Equal(kind, Assert.Single(origins).Kind);
        Assert.Equal(vacuous ? QueryEvidenceFlags.Both : QueryEvidenceFlags.None, evidence);
    }

    [Fact(DisplayName = "Roslyn distinguishes a typeless null from a nullable value type or a delegate")]
    public void TypelessNullDoesNotClassifyAsNullableOrDelegate()
    {
        var (_, expression) = BindExpression("(object?)null");
        var literal = Assert.IsType<IConversionOperation>(expression, exactMatch: false).Operand;
        Assert.Null(literal.Type);

        Assert.True(PersistenceOperations.IsNullConstant(literal));
        Assert.False(PersistenceSymbols.IsNullable(literal.Type));
        Assert.False(PersistenceSymbols.IsDelegate(literal.Type));
    }

    [Theory(DisplayName = "Only an untyped catch or the CLR exception type covers every exception")]
    [InlineData("", true)]
    [InlineData("(System.Exception)", true)]
    [InlineData("(System.InvalidOperationException)", false)]
    [InlineData("(LocalException)", false)]
    public void CatchType(string exceptionType, bool expected)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Exceptions.cs", $$"""
            internal sealed class LocalException : System.Exception;
            internal static class Handler
            {
                internal static void Read() { try { throw new System.Exception(); } catch {{exceptionType}} { } }
            }
            """)]);
        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var tree = Assert.Single(compilation.SyntaxTrees);
        var syntax = Assert.Single(tree.GetRoot(cancellation).DescendantNodes().OfType<CatchClauseSyntax>());
        var operation = Assert.IsType<ICatchClauseOperation>(compilation.GetSemanticModel(tree).GetOperation(syntax, cancellation), exactMatch: false);

        Assert.Equal(expected, CreateEvaluator(compilation).CatchesAllExceptions(operation.ExceptionType));
    }

    [Theory(DisplayName = "Enum conversions honor the checked context and the range of the underlying types")]
    [InlineData("(byte)code", false, false)]
    [InlineData("(byte)code", true, true)]
    [InlineData("checked((byte)code)", false, true)]
    [InlineData("unchecked((byte)code)", true, false)]
    [InlineData("(long)code", true, false)]
    [InlineData("(Code)length", true, false)]
    [InlineData("checked((Code)distance)", false, true)]
    public void EnumConversionContexts(string expression, bool defaultChecked, bool expected)
    {
        var (evaluator, operation) = BindExpression(expression, checkOverflow: defaultChecked);
        var actual = Assert.IsType<IConversionOperation>(operation, exactMatch: false);

        Assert.Equal(expected, evaluator.CanOverflowLiftedOrEnumConversion(actual, actual.Operand.Type, actual.Type));
    }

    [Theory(DisplayName = "Source helper resolution uses authored declarations and known dispatch")]
    [InlineData("SourceBase", "Run", false, true)]
    [InlineData("SourceBase", "Read", false, false)]
    [InlineData("SourceBase", "Read", true, true)]
    [InlineData("SourceBase", "Build", true, false)]
    [InlineData("SourceBase", "External", false, false)]
    [InlineData("SourceBase", ".ctor", false, true)]
    [InlineData("SourceDerived", "Read", false, true)]
    [InlineData("SourceDerived", "Build", false, true)]
    [InlineData("SourcePartial", "InSource", false, true)]
    [InlineData("SourcePartial", "InGeneratedSource", false, false)]
    public void SourceHelperResolution(string typeName, string member, bool dispatchResolved, bool expected)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure,
        [
            ("Sources.cs", """
                internal abstract class SourceBase
                {
                    internal static int Run() => 0;
                    internal virtual int Read() => 0;
                    internal abstract int Build();
                    [System.Runtime.InteropServices.DllImport("native")]
                    internal static extern int External();
                }
                internal class SourceDerived : SourceBase
                {
                    internal sealed override int Read() => 0;
                    internal sealed override int Build() => 0;
                }
                internal static partial class SourcePartial
                {
                    internal static partial int InSource();
                    internal static partial int InGeneratedSource();
                }
                """),
            ("Implementations.cs", """
                internal static partial class SourcePartial
                {
                    internal static partial int InSource() => 1;
                }
                """),
            ("Generated/Implementations.cs", """
                internal static partial class SourcePartial
                {
                    internal static partial int InGeneratedSource() => 2;
                }
                """)
        ]);
        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var type = compilation.GetTypeByMetadataName(typeName)!;
        var symbol = Assert.Single(type.GetMembers(member).OfType<IMethodSymbol>());
        var evaluator = CreateEvaluator(compilation);

        var helper = evaluator.SourceHelper(symbol, dispatchResolved);

        Assert.Equal(expected, helper is not null);
    }

    [Theory(DisplayName = "Method bodies and member initializers come from the owning compilation")]
    [InlineData(true)]
    [InlineData(false)]
    public void SourceGraphsStayInTheirCompilation(bool ownSource)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var declaration = ("Helper.cs", """
            namespace Sample.Helpers;
            public static class Helper
            {
                public static readonly int Count = 42;
                public static int Limit { get; } = 4;
                public static int Read() => Count;
            }
            """);
        var project = PersistenceWorkspace.Create("Sample.Helpers", [declaration]);
        var compilation = ownSource
            ? project
            : PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, []).AddReferences(project.ToMetadataReference());
        var evaluator = CreateEvaluator(compilation);
        var helper = compilation.GetTypeByMetadataName("Sample.Helpers.Helper")!;
        var read = Assert.Single(helper.GetMembers("Read").OfType<IMethodSymbol>());

        var body = evaluator.SourceHelperGraph(read, cancellation);
        var initializers = evaluator.MemberInitializers(helper, isStatic: true, cancellation).ToArray();

        Assert.Equal(ownSource, body is not null);
        Assert.Equal(ownSource ? 2 : 0, initializers.Length);
    }

    [Fact(DisplayName = "An unresolved field initializer retains its own control-flow graph")]
    public void IncompleteMemberInitializers()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Helper.cs", """
            internal static class Helper
            {
                internal static readonly int Count = Missing();
                internal static int Limit { get; } = 4;
            }
            """)]);
        Assert.Contains(compilation.GetDiagnostics(cancellation), diagnostic => diagnostic.Id == "CS0103");
        var evaluator = CreateEvaluator(compilation);
        var helper = compilation.GetTypeByMetadataName("Helper")!;

        var initializers = evaluator.MemberInitializers(helper, isStatic: true, cancellation).ToArray();

        Assert.Collection(initializers,
            field => Assert.IsType<IFieldInitializerOperation>(field.OriginalOperation, exactMatch: false),
            property => Assert.IsType<IPropertyInitializerOperation>(property.OriginalOperation, exactMatch: false));
    }

    [Theory(DisplayName = "Virtual methods resolve to the matching override or interface implementation")]
    [InlineData("Query", "Run", "UsesDefault", "Query")]
    [InlineData("Query", "Run", "Explicit", "Explicit")]
    [InlineData("Query", "Run", "Implicit", "Implicit")]
    [InlineData("Query", "Convert", "Explicit", "Explicit")]
    [InlineData("Base", "Run", "Replacement", "Replacement")]
    [InlineData("Base", "Run", "Hiding", "Base")]
    [InlineData("Base", "Run", "Unrelated", null)]
    [InlineData("Query", "Run", "Unrelated", null)]
    [InlineData("Query", "Missing", "Explicit", null)]
    public void VirtualMethodBinding(string contract, string member, string receiver, string? expected)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Consumers.cs", """
            internal interface Query
            {
                int Run() => 1;
                T Convert<T>() => default!;
            }
            internal sealed class UsesDefault : Query;
            internal sealed class Implicit : Query { public int Run() => 2; }
            internal sealed class Explicit : Query { int Query.Run() => 3; T Query.Convert<T>() => default!; }
            internal class Base { public virtual int Run() => 1; }
            internal sealed class Replacement : Base { public override int Run() => 2; }
            internal sealed class Hiding : Base { public new int Run() => 3; }
            internal sealed class Unrelated { public int Run() => 4; }
            """)]);
        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var type = compilation.GetTypeByMetadataName(receiver)!;
        var method = compilation.GetTypeByMetadataName(contract)!.GetMembers(member).OfType<IMethodSymbol>().SingleOrDefault();
        if (method is { IsGenericMethod: true })
        {
            method = method.Construct(compilation.GetSpecialType(SpecialType.System_Int32));
        }

        var resolved = QueryValue.VirtualImplementation(type, method);

        Assert.Equal(expected, resolved?.ContainingType.Name);
        if (resolved is { IsGenericMethod: true })
        {
            Assert.Equal(SpecialType.System_Int32, Assert.Single(resolved.TypeArguments).SpecialType);
        }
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

    [Theory(DisplayName = "Composite formatting tracks referenced slots, alignment, and invalid formats")]
    [InlineData("""string.Format("{2,8:X}{0,-3}", 1, 2, 3)""", "2:False,0:True", false)]
    [InlineData("""string.Format("{{0}}", 1)""", "", false)]
    [InlineData("""string.Format("{", 1)""", null, false)]
    [InlineData("""string.Format("}", 1)""", null, false)]
    [InlineData("""string.Format("{0", 1)""", null, false)]
    [InlineData("""string.Format("{0,", 1)""", null, false)]
    [InlineData("""string.Format("{0:", 1)""", null, false)]
    [InlineData("""string.Format("{0:{x}}", 1)""", null, false)]
    [InlineData("""string.Format("{0, -2147483648 }", 1)""", "0:True", false)]
    [InlineData("""string.Format("{2147483648}", 1)""", null, false)]
    [InlineData("""string.Format("{0,2147483648}", 1)""", null, false)]
    [InlineData("""string.Format((string)null!, 1)""", "", true)]
    [InlineData("string.Format(pattern, 1)", null, false)]
    [InlineData("string.Format(null, composite, 1)", null, false)]
    [InlineData("""string.Format(null, System.Text.CompositeFormat.Parse("{0,8:X}"), 1)""", "0:True", false)]
    [InlineData("""string.Format(null, Lookup.Parse("{0,8:X}"), 1)""", null, false)]
    [InlineData("""Console.WriteLine("plain text")""", null, false)]
    public void CompositeFormatItems(string expression, string? expected, bool missing)
    {
        var (evaluator, operation) = BindExpression(expression, discardResult: false);
        var invocation = new QueryValue.InvocationTarget(Assert.IsType<IInvocationOperation>(operation, exactMatch: false));

        var format = evaluator.FormatItems(invocation, new QueryState());

        Assert.Equal(missing, format.IsNull);
        Assert.Equal(expected, format.IsKnown ? string.Join(",", format.Items.Select(item => $"{item.Index}:{item.AllowsSpan}")) : null);
    }

    [Theory(DisplayName = "Text formatting uses the bound console or writer symbol")]
    [InlineData("Console.WriteLine(new Element())", true)]
    [InlineData("new System.IO.StringWriter().WriteLine(new Element())", true)]
    [InlineData("System.IO.TextWriter.Null.WriteLine(new Element())", false)]
    [InlineData("Lookup.Null.WriteLine(new Element())", true)]
    [InlineData("Lookup.WriteLine(new Element())", false)]
    [InlineData("new System.IO.BinaryWriter(System.IO.Stream.Null).Write(1)", false)]
    public void TextWriterBinding(string expression, bool expected)
    {
        var (evaluator, operation) = BindExpression(expression, discardResult: false);
        var call = new QueryValue.InvocationTarget(Assert.IsType<IInvocationOperation>(operation, exactMatch: false));

        Assert.Equal(expected, evaluator.WritesFormattedText(call, new QueryState()));
    }

    [Theory(DisplayName = "Object conversion formatting is bound only to the object overloads of System.Convert")]
    [InlineData("Convert.ToString((object)new Element())", true)]
    [InlineData("Convert.ToString((object)new Element(), null)", true)]
    [InlineData("Convert.ToString(1)", false)]
    [InlineData("Lookup.ToString()", false)]
    public void ObjectConversionFormatting(string expression, bool expected)
    {
        var (evaluator, operation) = BindExpression(expression);
        var call = Assert.IsType<IInvocationOperation>(operation, exactMatch: false);

        Assert.Equal(expected, evaluator.ConvertsObjectToString(call.TargetMethod));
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

    [Fact(DisplayName = "Generic callback bindings compare the original type parameter symbols and assigned types")]
    public void MethodBindingsCompareSymbolsAndArguments()
    {
        var (evaluator, operation) = BindExpression("Lookup.Identity(1)");
        var method = Assert.IsType<IInvocationOperation>(operation, exactMatch: false).TargetMethod;
        var original = method.OriginalDefinition;
        var otherMethod = Assert.Single(original.ContainingType.GetMembers("Empty").OfType<IMethodSymbol>());
        var secondType = original.ContainingAssembly.GetTypeByMetadataName("Receiver")!;
        var first = evaluator.WithMethodBinding(method);

        Assert.True(first.SameMethodBindings(evaluator.WithMethodBinding(original.Construct(method.TypeArguments[0]))));
        Assert.False(first.SameMethodBindings(evaluator.WithMethodBinding(original.Construct(secondType))));
        Assert.False(first.SameMethodBindings(evaluator.WithMethodBinding(otherMethod.Construct(method.TypeArguments[0]))));
        Assert.False(first.SameMethodBindings(evaluator));
    }

    [Theory(DisplayName = "Constructed methods substitute the enclosing and nested type arguments of their source symbols")]
    [InlineData("Envelope<T>", "Envelope<int>")]
    [InlineData("Envelope<T>.Plain", "Envelope<int>.Plain")]
    [InlineData("Envelope<long>.Item<T[]>", "Envelope<long>.Item<int[]>")]
    [InlineData("Envelope<T>.Item<T[,]>", "Envelope<int>.Item<int[,]>")]
    [InlineData("Envelope<T>.Item<long[]>", "Envelope<int>.Item<long[]>")]
    [InlineData("Envelope<long>.Item<byte>", "Envelope<long>.Item<byte>")]
    [InlineData("Envelope<>", "Envelope<>")]
    [InlineData("int", "int")]
    public void BoundGenericType(string source, string expected)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Envelope.cs", $$"""
            internal static class Program
            {
                internal static System.Type Read<T>() => typeof({{source}});
                internal static System.Type Expected() => typeof({{expected}});
            }
            internal class Envelope<T>
            {
                internal class Plain;
                internal class Item<TElement>;
            }
            """)]);
        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var tree = Assert.Single(compilation.SyntaxTrees);
        var root = tree.GetRoot(cancellation);
        var model = compilation.GetSemanticModel(tree);
        var declarations = root.DescendantNodes().OfType<MethodDeclarationSyntax>().ToDictionary(syntax => syntax.Identifier.ValueText);
        var method = Assert.IsType<IMethodSymbol>(model.GetDeclaredSymbol(declarations["Read"], cancellation), exactMatch: false);
        var type = DeclaredType(declarations["Read"]);
        var expectedType = DeclaredType(declarations["Expected"]);
        var evaluator = CreateEvaluator(compilation).WithMethodBinding(method.Construct(compilation.GetSpecialType(SpecialType.System_Int32)));

        Assert.True(SymbolEqualityComparer.Default.Equals(expectedType, evaluator.ResolveBoundNamedType(type)));

        INamedTypeSymbol DeclaredType(MethodDeclarationSyntax declaration)
        {
            var expression = Assert.IsType<TypeOfExpressionSyntax>(declaration.ExpressionBody!.Expression);
            return Assert.IsType<INamedTypeSymbol>(model.GetTypeInfo(expression.Type, cancellation).Type, exactMatch: false);
        }
    }

    [Fact(DisplayName = "Static members bind to the actual enclosing generic type")]
    public void BoundStaticMember()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Envelope.cs", """
            internal class Envelope<T>
            {
                internal static T Member = default!;
                internal static T Read() => Member;
            }
            """)]);
        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var type = compilation.GetTypeByMetadataName("Envelope`1")!;
        var constructed = type.Construct(compilation.GetSpecialType(SpecialType.System_Int32));
        var method = Assert.Single(constructed.GetMembers("Read").OfType<IMethodSymbol>());
        var member = Assert.Single(type.GetMembers("Member"));
        var evaluator = CreateEvaluator(compilation).WithMethodBinding(method);

        var bound = Assert.IsType<IFieldSymbol>(evaluator.ResolveStaticMember(member), exactMatch: false);

        Assert.Equal(SpecialType.System_Int32, bound.Type.SpecialType);
        Assert.True(SymbolEqualityComparer.Default.Equals(constructed, bound.ContainingType));
        Assert.Same(bound, evaluator.ResolveStaticMember(bound));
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

    private static (QueryValue Evaluator, IOperation Expression) BindExpression(string expression, bool discardResult = true, bool checkOverflow = false)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var statement = discardResult ? "_ = " + expression : expression;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Values.cs", $$"""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading.Tasks;

            using Microsoft.EntityFrameworkCore;

            internal static class Values
            {
                internal static void Read(int length, int[] values, LinkedList<int> linked, LinkedListNode<int> node, Code code, double distance,
                    string pattern, System.Text.CompositeFormat composite)
                {
                    {{statement}};
                }
            }
            internal enum Code : long { None }
            internal sealed class VariableArguments
            {
                internal VariableArguments(__arglist) { }
            }
            internal sealed class Element : IComparable, IComparable<Element>, IEquatable<Element>
            {
                public int CompareTo(object? other) => 0;
                public int CompareTo(Element? other) => 0;
                public bool Equals(Element? other) => false;
                public override int GetHashCode() => 0;
            }
            internal readonly struct ValueElement : IComparable<ValueElement>, IEquatable<ValueElement>
            {
                public static explicit operator int(ValueElement value) => 0;
                public int CompareTo(ValueElement other) => 0;
                public bool Equals(ValueElement other) => true;
                public override int GetHashCode() => 0;
            }
            internal class ShadowEqualityBase
            {
                public new virtual bool Equals(object? other) => false;
                public new virtual int GetHashCode() => 0;
            }
            internal sealed class ShadowEquality : ShadowEqualityBase
            {
                public override bool Equals(object? other) => true;
                public override int GetHashCode() => 1;
            }
            internal class ObjectEquality
            {
                public override bool Equals(object? other) => false;
                public override int GetHashCode() => 0;
            }
            internal sealed class InheritedEquality : ObjectEquality;
            internal sealed class FormattingCulture() : System.Globalization.CultureInfo("en-US");
            internal sealed record DefaultRecord(int Value);
            internal sealed record CustomRecord(int Value)
            {
                public bool Equals(CustomRecord? other) => other?.Value == Value;
                public override int GetHashCode() => Value;
            }
            internal sealed class Lookup
            {
                internal Lookup() { }
                internal Lookup(int number, string text) { }
                internal bool TryGetValue(int key, out string? value) { value = null; return false; }
                internal bool TryPeek(out string? value) => TryGetValue(0, out value);
                internal bool TryDequeue(out string? value) => TryGetValue(0, out value);
                internal bool TryPop(out string? value) => TryGetValue(0, out value);
                internal bool Remove(int key, out string? value) => TryGetValue(key, out value);
                internal bool Fetch(out string? value) => TryGetValue(0, out value);
                internal int Compare(Element first, Element second) => 0;
                internal static Comparer<Element> CaseComparer => Comparer<Element>.Create(static (_, _) => 0);
                internal static readonly System.Collections.IComparer Default = Comparer<Element>.Create(static (_, _) => 0);
                internal static readonly System.Collections.IComparer OtherComparer = Default;
                internal readonly System.Collections.IComparer DefaultInvariant = Default;
                internal static readonly System.IO.TextWriter Null = new System.IO.StringWriter();
                internal static IFormatProvider InvariantCulture => new FormattingCulture();
                internal static void WriteLine(object? value) { }
                internal static System.Text.CompositeFormat Parse(string value) => System.Text.CompositeFormat.Parse(value);
                internal static T[] Empty<T>() => [];
                internal static IEnumerable<T> Repeat<T>(T value, int count) => [];
                internal static Span<int> EmptySpan => [];
                internal static IEnumerable<int> AsEnumerable(int[] values) => values;
                internal static Span<int> AsSpan(int[] values) => values.AsSpan();
                internal static T Identity<T>(T value) => value;
                internal static T[] Select<T>(T[] source, Func<T, T> selector) => source;
                internal static T[] ConvertAll<T>(T[] source, Converter<T, T> converter) => source;
                internal static Task ForEachAsync<T>(T[] source, Action<T> action) => Task.CompletedTask;
                internal static void ForEach<T>(T[] source, Action<T> action) { }
                internal bool MoveNext() => false;
                internal ValueTask<bool> MoveNextAsync() => ValueTask.FromResult(false);
                internal static int For(int fromInclusive, int toExclusive, Action<int> body) => 0;
                internal static int Combine<T>(T first, T second) => 0;
                internal int Combine<T>(T value) => 0;
                internal void Add<T>(T value) { }
                internal void Add(int value) { }
                internal static int SequenceCompareTo(int[] source, int[] other, IComparer<int> comparer) => 0;
                internal static void Vararg(int[] first, __arglist) { }
                internal int[] ToArray() => [];
                internal int[] FindAll(Predicate<int> predicate) => [];
                internal void CopyTo(int[] array) { }
                internal bool TryCopyTo(int[] array) => false;
                internal static ref int GetReference(int[] values) => ref values[0];
                internal static ref TValue GetValueRefOrNullRef<TKey, TValue>(Dictionary<TKey, TValue> dictionary, TKey key) where TKey : notnull =>
                    ref System.Runtime.CompilerServices.Unsafe.NullRef<TValue>();
                internal static ref TValue GetValueRefOrThrow<TKey, TValue>(Dictionary<TKey, TValue> dictionary, TKey key) where TKey : notnull =>
                    throw new KeyNotFoundException();
                internal static ref TValue GetValueRefOrAddDefault<TValue>(Dictionary<int, TValue> dictionary, int key) =>
                    ref System.Runtime.CompilerServices.Unsafe.NullRef<TValue>();
                internal static TValue? GetValueRefOrAddDefault<TKey, TValue>(Dictionary<TKey, TValue> dictionary, TKey key, out bool exists)
                    where TKey : notnull
                {
                    exists = dictionary.TryGetValue(key, out var value);
                    return value;
                }
                internal static int[] GetSubArray(int[] source, Range range) => [];
                internal static T[] CreateRange<T>(T[] source) => [];
                internal static T[] CreateRange<T>(T[] source, int count) => [];
                internal static new string ToString() => "lookup";
                internal static T[] ToDictionary<T>(T[] source) => source;
                internal static T[] ToDictionary<T, TValue>(T[] source) => source;
                internal static KeyValuePair<int, string> Create(int key, string value) => new(key, value);
                internal int Count => 0;
                internal int this[int index] => index;
            }
            internal class ReceiverBase
            {
                public int PublicField = 0;
                public int Hidden => 0;
            }
            internal sealed class Receiver : ReceiverBase
            {
                public int PublicProperty => 0;
                private new int Hidden => 0;
                public static int Static => 0;
                public int PrivateGetter { private get; set; }
                public int WriteOnly { set { } }
                public int this[int index] => 0;
            }
            """)]).WithOptions(PersistenceWorkspace.CompilationOptions.WithOverflowChecks(checkOverflow));
        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var tree = Assert.Single(compilation.SyntaxTrees);
        var declaration = tree.GetRoot(cancellation).DescendantNodes().OfType<MethodDeclarationSyntax>().Single(method => method.Identifier.ValueText == "Read");
        var syntax = Assert.IsType<ExpressionStatementSyntax>(Assert.Single(declaration.Body!.Statements)).Expression;
        var value = syntax is AssignmentExpressionSyntax assignment ? assignment.Right : syntax;
        var target = value is CheckedExpressionSyntax checkedExpression ? checkedExpression.Expression : value;
        var operation = compilation.GetSemanticModel(tree).GetOperation(target, cancellation)!;
        return (CreateEvaluator(compilation), operation);
    }

    private static QueryValue CreateEvaluator(Compilation compilation)
    {
        var module = new PersistenceModule(compilation, new PersistenceOptions(new PersistenceWorkspace.Configuration([])));
        return new QueryValue(module, compilation.GetSpecialType(SpecialType.System_Object), sortModel: null, repository: null,
            QueryEvidenceFlags.None, QueryEvidenceFlags.None);
    }
}
