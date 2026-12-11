using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void ApplyCancellationRegistration(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        var requested = evaluator.CancellationRequested(call.Receiver!, state);
        if (requested == false)
        {
            return;
        }

        var argument = call.Argument(0)!;
        var callback = new Callback(evaluator.CallbackArguments(call, argument, state), enumeratesResult: false, returnsResult: false);
        var targets = evaluator.CallableOrigins(argument, state).DefaultIfEmpty().Select(target => (Target: (IOperation?)target, Callback: callback));
        if (requested == true)
        {
            ApplyCallbackTargets(call.Operation, state, targets, count: 1, exceptional);
        }
        else
        {
            ApplyConditionalCallbackTargets(call.Operation, state, targets, exceptional);
        }
    }
}
