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
        state.Assign(method.Parameters[0], QueryGuarantees.None, [original]);
        state.Assign(method.Parameters[1], QueryGuarantees.Both, []);

        var evidence = QueryFlow.Analyze(ControlFlowGraph.Create(body, cancellation), method, CreateEvaluator(compilation), cancellation, state);

        Assert.Equal(preservesEvidence ? QueryGuarantees.Both : QueryGuarantees.None, evidence);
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
        state.Assign(method.Parameters[0], QueryGuarantees.None, [returned.Target]);
        state.Assign(method.Parameters[1], QueryGuarantees.Both, []);

        var evidence = QueryFlow.Analyze(ControlFlowGraph.Create(reader, cancellation), method, CreateEvaluator(compilation), cancellation, state);

        Assert.Equal(QueryGuarantees.None, evidence);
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
            state.StoreEvaluation(source, QueryGuarantees.Both, [source]);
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
            state.Assign(call, QueryGuarantees.None, hasOpaqueAlternative ? [target, call] : [target]);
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
        Assert.Equal(QueryGuarantees.None, element.Evidence);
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
}
