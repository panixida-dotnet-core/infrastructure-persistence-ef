using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void ApplyCancellationRegistration(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        var sources = evaluator.CancellationRegistrationSources(call.Receiver!, state);
        var optional = sources.Count != 1 || evaluator.InputOrigins(call.Receiver, state).Count != 1;
        var requested = !optional && state.IsCancellationRequested(sources.Single())
            ? true : evaluator.CancellationRequested(call.Receiver!, state);
        if (requested == false)
        {
            return;
        }

        var argument = call.Argument(0)!;
        var arguments = evaluator.CallbackArguments(call, argument, state);
        var origins = evaluator.CallableOrigins(argument, state);
        var callback = new Callback(arguments, enumeratesResult: false, returnsResult: false);
        var targets = origins.DefaultIfEmpty().Select(target => (Target: (IOperation?)target, Callback: callback));
        if (requested == true)
        {
            ApplyCallbackTargets(call.Operation, state, targets, count: 1, exceptional);
        }
        else
        {
            ApplyConditionalCallbackTargets(call.Operation, state, targets, exceptional);
            foreach (var source in sources.Where(source => !state.IsCancellationRequested(source)))
            {
                state.RetainCancellationRegistration(source, call.Operation, origins, arguments, optional);
            }
        }
    }

    private void ApplySynchronousCancellation(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        var sources = evaluator.InputOrigins(call.Receiver, state);
        var result = Merge(sources.Select(source =>
        {
            var branch = state.Copy();
            foreach (var registration in branch.TakeCancellationRegistrations(source))
            {
                var callback = new Callback(registration.Arguments, enumeratesResult: false, returnsResult: false);
                var targets = registration.Targets.DefaultIfEmpty().Select(target => (Target: (IOperation?)target, Callback: callback));
                var withoutCallback = registration.Optional ? branch.Copy() : null;
                ApplyCallbackTargets(call.Operation, branch, targets, count: registration.Repeated ? null : 1, exceptional, maySkip: false);
                if (withoutCallback is not null)
                {
                    branch.Intersect(withoutCallback);
                }
            }

            return branch;
        }).DefaultIfEmpty(state));
        state.ReplaceWith(result);
    }

    private void ReleaseCancellationRegistration(IOperation? receiver, QueryState state)
    {
        var registrations = evaluator.InputOrigins(receiver, state);
        if (!registrations.Any(state.HasCancellationRegistration))
        {
            return;
        }

        var result = Merge(registrations.Select(operation =>
        {
            var branch = state.Copy();
            branch.ReleaseCancellationRegistration(operation);
            return branch;
        }));
        state.ReplaceWith(result);
    }
}
