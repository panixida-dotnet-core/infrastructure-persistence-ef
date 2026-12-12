using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private QueryState? AnalyzeLocalFunction(IMethodSymbol method, IOperation call, QueryState state, bool bindArguments = true,
        Callback callback = default, QueryState? exceptional = null, Action<QueryState>? onEscape = null)
    {
        var definition = method.OriginalDefinition;
        var function = LocalFunctionGraph(definition);
        return function is null ? null : AnalyzeFunction(function, definition, call, state,
            inputs: new FunctionInputs(constructedMethod: method, callback: callback, bindArguments: bindArguments),
            effects: new FunctionEffects(exceptional: exceptional, onEscape: onEscape));
    }

    private ControlFlowGraph? LocalFunctionGraph(IMethodSymbol method)
    {
        return functions.LocalFunctionOwners.TryGetValue(method, out var owner)
            ? owner.GetLocalFunctionControlFlowGraph(method, cancellationToken) : null;
    }

    private QueryState? AnalyzeSourceHelper(IMethodSymbol method, IOperation call, QueryState state, FunctionInputs inputs,
        QueryState? exceptional = null, bool includeEscapedEffects = true)
    {
        var helper = SourceHelperGraph(method);
        if (helper is not null)
        {
            return includeEscapedEffects ? AnalyzeMethodEffects(helper, method, call, state, inputs, exceptional)
                : AnalyzeFunction(helper, method, call, state, inputs, new FunctionEffects(exceptional: exceptional));
        }

        return method.MethodKind == MethodKind.Constructor && inputs.Receiver is { } receiver
            ? AnalyzeConstructorWithoutBody(method, inputs.ConstructedMethod!, call, receiver, state, exceptional) : null;
    }

    private bool TryGetSourceBody(IMethodSymbol? implementation, out IMethodSymbol method, out ControlFlowGraph body,
        bool dispatchResolved = false)
    {
        if (evaluator.SourceHelper(implementation, dispatchResolved) is { } declaration && SourceHelperGraph(declaration) is { } sourceGraph)
        {
            method = declaration;
            body = sourceGraph;
            return true;
        }

        method = null!;
        body = null!;
        return false;
    }

    private ControlFlowGraph? SourceHelperGraph(IMethodSymbol method)
    {
        if (!functions.SourceHelpers.TryGetValue(method, out var helper))
        {
            helper = evaluator.SourceHelperGraph(method, cancellationToken);
            functions.SourceHelpers.Add(method, helper);
        }

        return helper;
    }
}
