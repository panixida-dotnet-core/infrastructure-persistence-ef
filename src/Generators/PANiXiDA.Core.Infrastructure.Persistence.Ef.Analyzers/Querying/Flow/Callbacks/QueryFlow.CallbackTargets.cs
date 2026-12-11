using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void ApplyConditionalCallbackTargets(IOperation call, QueryState state,
        IEnumerable<(IOperation? Target, Callback Callback)> targets, QueryState? exceptional)
    {
        var withoutCallback = state.Copy();
        ApplyCallbackTargets(call, state, targets, count: 1, exceptional);
        state.Intersect(withoutCallback);
    }

    private bool ApplyCallbackTargets(IOperation call, QueryState state,
        IEnumerable<(IOperation? Target, Callback Callback)> callbacks, int? count, QueryState? exceptional, bool maySkip = true,
        Func<QueryState, IEnumerable<(IOperation? Target, Callback Callback)>>? repeatTargets = null)
    {
        var targets = callbacks.ToArray();
        if (targets.Length == 0)
        {
            return false;
        }

        var possible = Invoke(state, initial: true);
        if (count is null && maySkip)
        {
            possible.Intersect(state);
        }

        if (count != 1)
        {
            while (true)
            {
                var next = Invoke(possible, initial: false);
                cancellationToken.ThrowIfCancellationRequested();
                next.Intersect(possible);
                if (next.SameAs(possible))
                {
                    break;
                }

                possible = next;
            }
        }

        state.ReplaceWith(possible);
        return true;

        QueryState Invoke(QueryState input, bool initial)
        {
            var applicable = !initial && repeatTargets is not null ? repeatTargets(input) : targets;
            return Merge(applicable.Select(target =>
            {
                var callback = target.Callback.ForInvocation(initial);
                return (target.Target is { } operation ? AnalyzeCallbackTarget(operation, call, input, callback, exceptional) : null)
                    ?? UnknownCallback(call, input, callback);
            }))!;
        }
    }

    private QueryState? AnalyzeCallbackTarget(IOperation operation, IOperation call, QueryState state, Callback callback, QueryState? exceptional)
    {
        if (callback.SourceMethod is not { } implementation)
        {
            return AnalyzeDelegateTarget(operation, call, state, bindArguments: false, callback: callback, exceptional: exceptional);
        }

        var receiver = callback.BoundReceiver is null ? operation : null;
        return TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true)
            ? AnalyzeFunction(body, method, call, state,
                inputs: new FunctionInputs(receiver: receiver, constructedMethod: implementation, callback: callback, bindArguments: false),
                effects: new FunctionEffects(exceptional: exceptional))
            : null;
    }

    private QueryState UnknownCallback(IOperation call, QueryState input, Callback callback)
    {
        var unknown = input.Copy();
        if (evaluator.HasReferenceElements && !callback.Arguments.IsDefaultOrEmpty)
        {
            var origins = callback.Arguments.SelectMany(argument => argument.Origins);
            unknown.InvalidateElementOrdering(evaluator.ElementCollectionOrigins(origins, unknown));
        }

        if (callback.Aggregates || callback.ReturnsResult)
        {
            unknown.Assign(call, QueryGuarantees.None, unknown.GetOrigins(call));
        }

        if (callback.ReturnsKey)
        {
            var storage = new KeyedCollectionKeys(call);
            unknown.Assign(storage, QueryGuarantees.None, unknown.GetOrigins(storage));
        }

        return unknown;
    }

    private static bool IsIteratorBody(SyntaxNode declaration) => declaration.DescendantNodes(node => node == declaration
        || node is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)).OfType<YieldStatementSyntax>().Any();

    private readonly struct Callback(ImmutableArray<QueryValue.CallbackArgument> arguments, bool enumeratesResult, bool returnsResult,
        bool aggregates = false, bool returnsKey = false, bool preservesTaskResult = false,
        (IMethodSymbol? Method, QueryValue.CallbackArgument? Receiver) binding = default)
    {
        internal ImmutableArray<QueryValue.CallbackArgument> Arguments { get; } = arguments;
        internal bool EnumeratesResult { get; } = enumeratesResult;
        internal bool ReturnsResult { get; } = returnsResult;
        internal bool IsInitialInvocation { get; }
        internal bool Aggregates { get; } = aggregates;
        internal bool ReturnsKey { get; } = returnsKey;
        internal bool PreservesTaskResult { get; } = preservesTaskResult;
        internal IMethodSymbol? SourceMethod { get; } = binding.Method;
        internal QueryValue.CallbackArgument? BoundReceiver { get; } = binding.Receiver;

        private Callback(Callback original, bool initial, IMethodSymbol? method)
            : this(original.Arguments, original.EnumeratesResult, original.ReturnsResult, original.Aggregates, original.ReturnsKey,
                original.PreservesTaskResult, (method, original.BoundReceiver))
        {
            IsInitialInvocation = initial;
        }

        internal Callback ForInvocation(bool initial) => new(this, initial, SourceMethod);

        internal Callback ForComparer(IMethodSymbol? method) => new(this, IsInitialInvocation, method);
    }

    internal sealed class Functions
    {
        internal HashSet<IMethodSymbol> Active { get; } = new(SymbolEqualityComparer.Default);
        internal Dictionary<IMethodSymbol, ControlFlowGraph?> SourceHelpers { get; } = new(SymbolEqualityComparer.Default);
        internal Dictionary<INamedTypeSymbol, ImmutableArray<ControlFlowGraph>> Initializers { get; } = new(SymbolEqualityComparer.Default);
        internal Dictionary<INamedTypeSymbol, (bool Explicit, bool MayThrow, ImmutableArray<ControlFlowGraph> Graphs)> TypeInitializers { get; } =
            new(SymbolEqualityComparer.Default);
        internal HashSet<IOperation> ActiveCombinations { get; } = [];
        internal HashSet<IOperation> ActivePrintedRecords { get; } = [];
        internal HashSet<IOperation> ActiveBuffers { get; } = [];
        internal Dictionary<IOperation, IMethodSymbol?> CollectionInsertions { get; } = [];
        internal Dictionary<IFlowAnonymousFunctionOperation, ControlFlowGraph> AnonymousOwners { get; } = [];
        internal Dictionary<IMethodSymbol, ControlFlowGraph> LocalFunctionOwners { get; } = new(SymbolEqualityComparer.Default);
        internal Dictionary<IInvocationOperation, List<(ControlFlowGraph Body, IMethodSymbol Method, QueryValue Evaluator)>> Iterators { get; } = [];
        internal Dictionary<IInvocationOperation, HashSet<IMethodReferenceOperation>> DeferredMethods { get; } = [];
        internal Dictionary<IMethodReferenceOperation, IOperation?> ReducedReceivers { get; } = [];

        internal void RegisterIterator(IInvocationOperation call, ControlFlowGraph body, IMethodSymbol method, QueryValue evaluator)
        {
            if (!Iterators.TryGetValue(call, out var targets))
            {
                targets = [];
                Iterators.Add(call, targets);
            }

            if (!targets.Any(target => SymbolEqualityComparer.Default.Equals(target.Method, method) && target.Evaluator.SameMethodBindings(evaluator)))
            {
                targets.Add((body, method, evaluator));
            }
        }
    }
}
