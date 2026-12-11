using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private const string ActionsParameter = "actions";

    private void ApplyParallelInvoke(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        var effects = evaluator.InputOrigins(call.Argument(ActionsParameter), state).Select(group =>
        {
            var input = state.Copy();
            var callbacks = input.DelegateElements(group).SelectMany(element => input.GetOrigins(element)).Distinct()
                .Select(target => (Target: (IOperation?)target, Callback: default(Callback)));
            var count = DelegateArrayLength(group) == 1 ? (int?)1 : null;
            ApplyCallbackTargets(call.Operation, input, callbacks, count, exceptional);
            return input;
        });
        if (Merge(effects) is { } merged)
        {
            state.ReplaceWith(merged);
        }
    }
}
