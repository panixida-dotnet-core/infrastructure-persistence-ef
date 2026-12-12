using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void ApplyAwait(IAwaitOperation awaited, QueryState state, QueryState? exceptional)
    {
        if (evaluator.CustomAwait(awaited) is not { GetAwaiterMethod: { } acquisition } binding)
        {
            CompleteTasks(awaited.Operation, state, exceptional);
            return;
        }

        state.ForgetSourceResult(awaited);
        var implementation = acquisition.GetConstructedReducedFrom() ?? acquisition;
        var acquired = AnalyzeAwaiterMember(implementation, awaited, state, implementation.IsStatic ? null : awaited.Operation, exceptional,
            implementation.IsStatic ? [awaited.Operation] : []);
        if (acquired is null)
        {
            InvalidateExposedValue(awaited.Operation, state);
            state.StoreSourceResult(awaited, QueryGuarantees.None, []);
            return;
        }

        state.ReplaceWith(acquired);
        state.StoreSourceResult(awaited, state.Get(awaited), state.GetOrigins(awaited));
        if (binding.GetResultMethod is { } frameworkResult && evaluator.IsAwaiterAccess(frameworkResult))
        {
            CompleteTasks(awaited, state, exceptional);
            return;
        }

        var awaiterType = evaluator.ResolveTypeParameter(acquisition.ReturnType);
        var completed = AnalyzeAwaiterMember(binding.IsCompletedProperty?.GetMethod, awaited, state, awaited, exceptional);
        if (completed is null)
        {
            InvalidateExposedValue(awaited, state, awaiterType);
        }
        else
        {
            state.ReplaceWith(completed);
        }

        var isCompleted = KnownBooleanOutcome(completed?.GetOrigins(awaited) ?? []);
        if (isCompleted is not true)
        {
            var registered = AnalyzeAwaiterMember(evaluator.AwaitContinuation(awaiterType), awaited, state, awaited, exceptional, [null]);
            if (registered is null)
            {
                InvalidateExposedValue(awaited, state, awaiterType);
            }
            else if (isCompleted is false)
            {
                state.ReplaceWith(registered);
            }
            else
            {
                state.Intersect(registered);
            }
        }

        if (AnalyzeAwaiterMember(binding.GetResultMethod, awaited, state, awaited, exceptional) is { } result)
        {
            state.ReplaceWith(result);
            state.StoreSourceResult(awaited, state.Get(awaited), state.GetOrigins(awaited));
        }
        else
        {
            InvalidateExposedValue(awaited, state, awaiterType);
            state.StoreSourceResult(awaited, QueryGuarantees.None, []);
        }
    }

    private QueryState? AnalyzeAwaiterMember(IMethodSymbol? implementation, IAwaitOperation awaited, QueryState state, IOperation? receiver,
        QueryState? exceptional, ImmutableArray<IOperation?> arguments = default) =>
        TryGetSourceBody(implementation, out var method, out var body)
            ? AnalyzeFunction(body, method, awaited, state,
                inputs: new FunctionInputs(receiver: receiver, constructedMethod: implementation, valueArguments: arguments),
                effects: new FunctionEffects(exceptional: exceptional))
            : null;
}
