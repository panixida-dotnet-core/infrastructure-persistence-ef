using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void ApplyEnumerationCursor(IOperation receiver, INamedTypeSymbol type, IMethodSymbol advance, IMethodSymbol? current, QueryState state,
        QueryState? exceptional, bool atMostOne)
    {
        QueryState? failed = null;
        QueryState? completed = null;
        Action<QueryState>? capture = exceptional is null ? null : CaptureFailure;

        var entry = state;
        while (RunCursorMethod(receiver, advance, entry, capture, returnsResult: true, out var outcomes) is { } advanced)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hasItem = KnownBooleanOutcome(outcomes);
            if (hasItem is not true)
            {
                completed = Merge(new[] { completed, advanced }.OfType<QueryState>());
            }

            if (hasItem is false)
            {
                break;
            }

            if (RunCursorMethod(receiver, current, advanced, capture, returnsResult: false, out _) is not { } next)
            {
                break;
            }

            completed = Merge(new[] { completed, next }.OfType<QueryState>());
            if (atMostOne)
            {
                break;
            }

            next.Intersect(entry);
            if (next.SameAs(entry))
            {
                break;
            }

            entry = next;
        }

        CompleteEnumerationCursor(receiver, type, advance, state, completed, failed, ReportFailure);

        void CaptureFailure(QueryState escaped) => failed = Merge(new[] { failed, escaped }.OfType<QueryState>());
        void ReportFailure(QueryState escaped) => exceptional?.Intersect(escaped);
    }

    private void CompleteEnumerationCursor(IOperation receiver, INamedTypeSymbol type, IMethodSymbol advance, QueryState state,
        QueryState? completed, QueryState? failed, Action<QueryState> reportFailure)
    {
        var dispose = evaluator.EnumeratorDisposal(type, advance);
        if (completed is not null && RunCursorMethod(receiver, dispose, completed, reportFailure, returnsResult: false, out _) is { } cleaned)
        {
            state.ReplaceWith(cleaned);
        }

        if (failed is not null && RunCursorMethod(receiver, dispose, failed, reportFailure, returnsResult: false, out _) is { } unwound)
        {
            reportFailure(unwound);
        }
    }

    private QueryState? RunCursorMethod(IOperation receiver, IMethodSymbol? implementation, QueryState input, Action<QueryState>? escaped, bool returnsResult,
        out ImmutableHashSet<IOperation> resultOrigins)
    {
        resultOrigins = [];
        if (!TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true))
        {
            return input.Copy();
        }

        var token = body.OriginalOperation;
        var callback = new Callback([], enumeratesResult: false, returnsResult: returnsResult);
        var result = AnalyzeFunction(body, method, token, input,
            inputs: new FunctionInputs(receiver: receiver, constructedMethod: implementation, callback: callback, bindArguments: false),
            effects: new FunctionEffects(onEscape: escaped));
        if (returnsResult && result is not null)
        {
            resultOrigins = result.GetOrigins(token);
            result.Forget(token);
        }

        return result;
    }

    private void ApplyIteratorEvidence(IInvocationOperation call, QueryState state, QueryState? exceptional)
    {
        if (!functions.Iterators.TryGetValue(call, out var targets))
        {
            return;
        }

        var evidence = QueryGuarantees.Both;
        foreach (var (Body, Method, Evaluator) in targets)
        {
            var effects = new QueryFlow(graph, Evaluator, functions, cancellationToken)
                .AnalyzeFunction(Body, Method, call, state,
                    effects: new FunctionEffects(exceptional: exceptional, enumerate: true));
            evidence &= effects?.Get(call) ?? QueryGuarantees.None;
            state.Intersect(effects ?? new QueryState());
        }

        state.InvalidateContents([call], QueryGuarantees.Both & ~evidence);
    }
}
