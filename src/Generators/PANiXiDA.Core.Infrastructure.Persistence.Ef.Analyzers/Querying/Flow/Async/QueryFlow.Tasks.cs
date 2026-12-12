using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void CompleteTasks(IOperation operation, QueryState state, QueryState? exceptional) =>
        CompleteTasks([.. evaluator.AwaitableOrigins(operation, state)], state, evaluator.MaySuppressTaskExceptions(operation, state), exceptional);

    private void CompleteTasks(ImmutableArray<IOperation> tasks, QueryState state, bool suppressThrowing, QueryState? exceptional)
    {
        if (tasks.Length == 1)
        {
            CompleteTask(tasks[0], state, suppressThrowing, exceptional);
        }
        else if (tasks.Length > 1)
        {
            state.ReplaceWith(Merge(tasks.Select(task =>
            {
                var path = state.Copy();
                CompleteTask(task, path, suppressThrowing, exceptional);
                return path;
            })));
        }
    }

    private void CompleteTask(IOperation task, QueryState state, bool suppressThrowing, QueryState? exceptional)
    {
        CompleteTaskGroup(task, state, suppressThrowing, exceptional);

        if (task is IInvocationOperation call && state.TakeAsyncCallbacks(task))
        {
            var callbackExceptions = suppressThrowing ? null : exceptional;
            var invocation = new QueryValue.InvocationTarget(call);
            if (evaluator.RunsCallbackAsTask(invocation.Method))
            {
                CompleteScheduledCallback(invocation, state, suppressThrowing, callbackExceptions);
            }
            else if (evaluator.IsAsyncSequenceTerminal(invocation.Method))
            {
                ApplyCallbackEffects(invocation, state, count: null, callbackExceptions);
            }
            else if (functions.DeferredMethods.TryGetValue(call, out var methods))
            {
                var paths = methods.Where(reference => evaluator.IsAsyncSequenceTerminal(reference.Method) || evaluator.RunsCallbackAsTask(reference.Method))
                    .Select(reference =>
                {
                    var path = state.Copy();
                    var bound = BindMethodGroup(call, reference);
                    if (evaluator.RunsCallbackAsTask(reference.Method))
                    {
                        CompleteScheduledCallback(bound, path, suppressThrowing, callbackExceptions);
                    }
                    else
                    {
                        ApplyCallbackEffects(bound, path, count: null, callbackExceptions);
                    }

                    return path;
                });
                state.ReplaceWith(Merge(paths));
            }
        }

        state.CompleteTask(task, suppressThrowing, exceptional);
    }

    private void CompleteTaskGroup(IOperation task, QueryState state, bool suppressThrowing, QueryState? exceptional)
    {
        var members = state.TakeTaskGroup(task);
        if (members.Length == 1)
        {
            CompleteTasks([.. members[0]], state, suppressThrowing, exceptional);
        }
        else if (members.Length > 1)
        {
            var completed = members.Select(member =>
            {
                var path = state.Copy();
                CompleteTasks([.. member], path, suppressThrowing, exceptional);
                return path;
            }).ToArray();
            state.ApplyConcurrentCompletions(completed);
        }
    }

    private void CompleteScheduledCallback(QueryValue.InvocationTarget call, QueryState state, bool suppressThrowing, QueryState? exceptional)
    {
        if (evaluator.IsTaskContinuation(call.Method) && call.Receiver is { } antecedent)
        {
            CompleteTasks([.. evaluator.AwaitableOrigins(antecedent, state)], state, suppressThrowing: true, exceptional: null);
        }

        if (suppressThrowing)
        {
            ApplyCallbackEffects(call, state, count: null);
            return;
        }

        var pending = state.Get(call.Operation);
        var origins = state.GetOrigins(call.Operation);
        ApplyCallbackEffects(call, state, count: 1, exceptional);
        if (evaluator.HasTaskCallbackResult(call.Method))
        {
            state.Assign(call.Operation, pending & state.Get(call.Operation), origins.Union(state.GetOrigins(call.Operation)));
        }
    }

    private IEnumerable<ImmutableHashSet<IOperation>> TaskMembers(IOperation operation, QueryState state)
    {
        switch (operation.Kind)
        {
            case OperationKind.Conversion:
                var conversion = (IConversionOperation)operation;
                if (evaluator.PreservesStorage(conversion))
                {
                    return TaskMembers(conversion.Operand, state);
                }

                break;
            case OperationKind.ArrayCreation:
                var initializer = ((IArrayCreationOperation)operation).Initializer;
                return initializer is null ? [] : initializer.ElementValues.SelectMany(element => TaskMembers(element, state));
            case OperationKind.CollectionExpression:
                var collection = (ICollectionExpressionOperation)operation;
                return collection.Elements.SelectMany(element => TaskMembers(element, state));
            case OperationKind.Spread:
                return state.GetTaskGroup(operation);
        }

        return evaluator.IsTaskExpression(operation)
            ? [evaluator.AwaitableOrigins(operation, state).ToImmutableHashSet()] : [];
    }

    private void CompleteInvocationTasks(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if (evaluator.TaskCompletionSource(call) is { } task)
        {
            CompleteTasks(task, state, exceptional);
        }

        var waitsForAll = evaluator.IsWaitAll(call.Method);
        if ((waitsForAll || evaluator.IsWhenAll(call.Method)) && call.Argument(0) is { } tasks)
        {
            var members = evaluator.Origins(tasks, state);
            if (members.Count == 1)
            {
                state.RecordTaskGroup(call.Operation, state.GetTaskGroup(members.Single()));
                if (waitsForAll)
                {
                    CompleteTask(call.Operation, state, suppressThrowing: false, exceptional);
                }
            }
        }
    }

    private void StartInvocationCallbackTask(QueryValue.InvocationTarget call, QueryState state)
    {
        var started = state.Copy();
        if (ApplyCallbackEffects(call, state, count: 1))
        {
            var result = state.Get(call.Operation);
            var origins = state.GetOrigins(call.Operation);
            state.Intersect(started);
            if (evaluator.HasTaskCallbackResult(call.Method))
            {
                state.Assign(call.Operation, result, origins);
            }

            state.RecordAsyncCallbacks(call.Operation);
        }
    }
}
