using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private readonly struct FunctionInputs(IOperation? receiver = null, IMethodSymbol? constructedMethod = null,
        ImmutableArray<IOperation?> valueArguments = default, Callback callback = default, bool bindArguments = true)
    {
        private readonly bool _skipBoundArguments = !bindArguments;
        internal IOperation? Receiver { get; } = receiver;
        internal IMethodSymbol? ConstructedMethod { get; } = constructedMethod;
        internal ImmutableArray<IOperation?> ValueArguments { get; } = valueArguments;
        internal Callback Callback { get; } = callback;
        internal bool BindArguments => !_skipBoundArguments;
    }

    private readonly struct FunctionEffects(QueryState? exceptional = null, Action<QueryState>? onEscape = null, bool enumerate = false)
    {
        internal QueryState? Exceptional { get; } = exceptional;
        internal Action<QueryState>? OnEscape { get; } = onEscape;
        internal bool Enumerate { get; } = enumerate;
    }

    private readonly struct FunctionExecution(ControlFlowGraph graph, IMethodSymbol method, IOperation call, FunctionInputs inputs,
        FunctionEffects effects, bool enumerate)
    {
        internal ControlFlowGraph Graph { get; } = graph;
        internal IMethodSymbol Method { get; } = method;
        internal IOperation Call { get; } = call;
        internal FunctionInputs Inputs { get; } = inputs;
        internal FunctionEffects Effects { get; } = effects;
        internal bool Enumerate { get; } = enumerate;
        internal (IOperation, InstanceReferenceKind) ReceiverSlot => (Call, InstanceReferenceKind.ContainingTypeInstance);
    }

    private QueryState? AnalyzeMethodEffects(ControlFlowGraph function, IMethodSymbol method, IOperation call, QueryState state,
        FunctionInputs inputs, QueryState? exceptional)
    {
        QueryState? escaped = null;
        return AnalyzeFunction(function, method, call, state, inputs, new FunctionEffects(exceptional: exceptional, onEscape: exit => escaped = exit))
            ?? escaped;
    }

    private QueryState? AnalyzeFunction(ControlFlowGraph function, IMethodSymbol method, IOperation call, QueryState state,
        FunctionInputs inputs = default, FunctionEffects effects = default)
    {
        var boundEvaluator = evaluator.WithMethodBinding(inputs.ConstructedMethod);
        var invocation = call as IInvocationOperation;
        var deferred = invocation is not null && IsIteratorBody(function.OriginalOperation.Syntax);
        var enumerate = effects.Enumerate || (deferred && inputs.Callback.EnumeratesResult);
        var execution = new FunctionExecution(function, method, call, inputs, effects, enumerate);
        var arguments = inputs.BindArguments ? BoundArguments(method, call) : [];
        state = BindFunctionReceiver(execution, state);
        if (deferred && !enumerate)
        {
            return CaptureDeferredFunction(execution, invocation!, state, boundEvaluator, arguments);
        }

        if (!functions.Active.Add(method))
        {
            return null;
        }

        try
        {
            var entry = PrepareFunctionEntry(execution, state, boundEvaluator, arguments);
            return entry is null ? null : CompleteFunctionExecution(execution, state, entry, boundEvaluator);
        }
        finally
        {
            functions.Active.Remove(method);
        }
    }

    private QueryState BindFunctionReceiver(FunctionExecution execution, QueryState state)
    {
        if (execution.Inputs.Callback.BoundReceiver is { } boundReceiver)
        {
            state = state.Copy();
            state.Assign(execution.ReceiverSlot, boundReceiver.Evidence, boundReceiver.Origins);
        }
        else if (execution.Inputs.Receiver is { } receiver)
        {
            state = state.Copy();
            state.Assign(execution.ReceiverSlot, evaluator.InputEvidence(receiver, state), evaluator.InputOrigins(receiver, state));
        }

        return state;
    }

    private QueryState CaptureDeferredFunction(FunctionExecution execution, IInvocationOperation invocation, QueryState state,
        QueryValue boundEvaluator, IEnumerable<(IParameterSymbol Parameter, IArgumentOperation Argument)> arguments)
    {
        var captured = state.Copy();
        if (!execution.Inputs.BindArguments)
        {
            return captured;
        }

        functions.RegisterIterator(invocation, execution.Graph, execution.Method, boundEvaluator);
        captured.Assign(execution.Call, QueryGuarantees.Both, [execution.Call]);
        foreach (var (parameter, argument) in arguments)
        {
            Assign(captured, (execution.Call, parameter), argument);
        }

        return captured;
    }

    private QueryState? PrepareFunctionEntry(FunctionExecution execution, QueryState state, QueryValue boundEvaluator,
        IEnumerable<(IParameterSymbol Parameter, IArgumentOperation Argument)> arguments)
    {
        var method = execution.Method;
        var entry = state.Copy();
        if (state.HasValue(execution.ReceiverSlot))
        {
            entry.AssignReceiver(execution.Graph, state.Get(execution.ReceiverSlot), state.GetOrigins(execution.ReceiverSlot));
        }

        if (method.MethodKind == MethodKind.UserDefinedOperator && execution.Inputs.Receiver is { Type.IsValueType: true } receiver)
        {
            entry.BindStorageTargets((execution.Graph, InstanceReferenceKind.ContainingTypeInstance), StorageLocations(receiver, state));
        }

        if (!execution.Inputs.BindArguments)
        {
            BindCallbackParameters(execution, state, entry);
        }

        foreach (var (parameter, argument) in arguments)
        {
            BindFunctionParameter(execution, parameter, argument, state, entry);
        }

        BindValueParameters(method, execution.Inputs.ValueArguments, state, entry);
        if (RequiresInstanceInitializers(execution, state))
        {
            var instance = new QueryValue.CallbackArgument(state.Get(execution.ReceiverSlot), state.GetOrigins(execution.ReceiverSlot));
            return AnalyzeInstanceInitializers(method.ContainingType, boundEvaluator, entry, instance, execution.Effects.Exceptional);
        }

        return entry;
    }

    private static bool RequiresInstanceInitializers(FunctionExecution execution, QueryState state)
    {
        var method = execution.Method;
        return method.MethodKind == MethodKind.Constructor && state.HasValue(execution.ReceiverSlot)
            && execution.Graph.OriginalOperation.Syntax is not ConstructorDeclarationSyntax
            { Initializer.RawKind: (int)SyntaxKind.ThisConstructorInitializer }
            && !(method.ContainingType.IsRecord && method.Parameters.Length == 1
                && SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, method.ContainingType));
    }
}
