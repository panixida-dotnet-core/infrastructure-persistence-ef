using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private bool ApplyCancellationInvocation(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if (evaluator.IsCancellationRegistration(call.Method))
        {
            ApplyCancellationRegistration(call, state, exceptional);
            return true;
        }

        if (evaluator.IsSynchronousCancellation(call.Method))
        {
            ApplySynchronousCancellation(call, state, exceptional);
            return true;
        }

        if (evaluator.IsLinkedCancellationSource(call.Method))
        {
            RecordLinkedCancellationSource(call, state);
            return true;
        }

        if (evaluator.SchedulesCancellation(call.Method))
        {
            ApplyScheduledCancellation(call, state);
            return true;
        }

        if (evaluator.ReleasesCancellationRegistration(call.Method))
        {
            ReleaseCancellationRegistration(call.Receiver, state);
        }

        return false;
    }

    private void ApplyCancellationRegistration(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        var tokens = evaluator.InputOrigins(call.Receiver, state);
        var sources = evaluator.CancellationRegistrationSources(tokens, state);
        var optional = sources.Count != 1 || tokens.Count != 1;
        var requested = !optional && state.IsCancellationRequested(sources.Single())
            ? true : evaluator.CancellationRequested(tokens);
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
            if (optional || !state.IsKnownActive(sources.Single()))
            {
                ApplyConditionalCallbackTargets(call.Operation, state, targets, exceptional);
            }

            foreach (var source in sources.Where(source => !state.IsCancellationRequested(source)))
            {
                state.RetainCancellationRegistration(source, call.Operation, origins, arguments, optional);
            }
        }
    }

    private void ApplyScheduledCancellation(QueryValue.InvocationTarget call, QueryState state)
    {
        if (evaluator.DisablesCancellationTimer(call, state))
        {
            return;
        }

        var started = state.Copy();
        var completed = state.Copy();
        ApplySynchronousCancellation(call, completed, exceptional: null);
        state.Intersect(completed);
        if (!call.Method.ReturnsVoid)
        {
            state.RecordCompletion(call.Operation, started, completed, completed, faulted: null);
            foreach (var source in evaluator.InputOrigins(call.Receiver, started).Where(completed.IsCancellationRequested))
            {
                state.MarkCancellationRequested(source);
            }
        }
    }

    private void ApplySynchronousCancellation(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        var sources = evaluator.InputOrigins(call.Receiver, state);
        var result = Merge(sources.Select(source =>
        {
            var branch = state.Copy();
            ApplySourceCancellation(call.Operation, source, branch, exceptional);
            return branch;
        }).DefaultIfEmpty(state));
        state.ReplaceWith(result);
    }

    private void ApplySourceCancellation(IOperation call, IOperation source, QueryState state, QueryState? exceptional)
    {
        foreach (var registration in state.TakeCancellationRegistrations(source))
        {
            var withoutCallback = registration.Optional ? state.Copy() : null;
            if (registration.LinkedSource is { } linked)
            {
                ApplySourceCancellation(call, linked, state, exceptional);
            }
            else
            {
                var callback = new Callback(registration.Arguments, enumeratesResult: false, returnsResult: false);
                var targets = registration.Targets.DefaultIfEmpty().Select(target => (Target: (IOperation?)target, Callback: callback));
                ApplyCallbackTargets(call, state, targets, count: registration.Repeated ? null : 1, exceptional, maySkip: false);
            }

            if (withoutCallback is not null)
            {
                state.Intersect(withoutCallback);
            }
        }
    }

    private void ReleaseCancellationRegistration(IOperation? receiver, QueryState state)
    {
        if (!state.HasCancellationRegistrations)
        {
            return;
        }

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
