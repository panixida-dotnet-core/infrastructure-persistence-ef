using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private QueryState? CompleteFunctionExecution(FunctionExecution execution, QueryState state, QueryState entry, QueryValue boundEvaluator)
    {
        var method = execution.Method;
        var call = execution.Call;
        var callback = execution.Inputs.Callback;
        var observed = execution.Enumerate ? state.Copy() : null;
        var deferredCompletion = method.IsAsync && call is IInvocationOperation asyncCall
            && (callback.PreservesTaskResult || !evaluator.IsAwaited(asyncCall));
        var trackTaskFault = method.IsAsync && !method.ReturnsVoid && call is IInvocationOperation && !execution.Enumerate && !callback.PreservesTaskResult;
        var possibleCompletion = deferredCompletion && !execution.Enumerate ? state.Copy() : null;
        var returnsReference = method.ReturnsByRef || method.ReturnsByRefReadonly;
        var options = new RegionOptions(returnsReference: returnsReference, consumeReturnedSequences: callback.EnumeratesResult,
            captureExceptions: trackTaskFault || execution.Effects.OnEscape is not null || (execution.Effects.Exceptional is not null && !method.IsAsync),
            returnsBoolean: method.ReturnType.SpecialType == SpecialType.System_Boolean);
        var result = new QueryFlow(execution.Graph, boundEvaluator, functions, cancellationToken)
            .AnalyzeRegion(execution.Graph.Root, entry, observed ?? possibleCompletion, options);
        if (result.Returns is { } evidence && boundEvaluator.IsMapperProjection(method))
        {
            result = result with { Returns = evidence | QueryGuarantees.Mapped };
        }

        RecordEscapedException(execution, result);
        if (observed is not null)
        {
            return RecordObservedIterator(execution, result, observed);
        }

        var completion = FunctionCompletionState(execution, result, state, possibleCompletion, deferredCompletion, trackTaskFault);
        RecordFunctionResult(execution, result, completion, returnsReference);
        return completion;
    }

    private static void RecordEscapedException(FunctionExecution execution, RegionResult result)
    {
        if (result.EscapedException is not { } escaped)
        {
            return;
        }

        if (!execution.Method.IsAsync)
        {
            execution.Effects.Exceptional?.Intersect(escaped);
        }

        execution.Effects.OnEscape?.Invoke(escaped);
    }

    private QueryState RecordObservedIterator(FunctionExecution execution, RegionResult result, QueryState observed)
    {
        var evidence = result.Returns ?? QueryGuarantees.Both;
        if (!ReadQueries.PreservesIteratorOrder(execution.Graph.OriginalOperation, cancellationToken))
        {
            evidence &= QueryGuarantees.Mapped;
        }

        observed.Assign(execution.Call, evidence, [execution.Call]);
        observed.RecordCopiedElements(execution.Call, result.Origins);
        return observed;
    }

    private static QueryState? FunctionCompletionState(FunctionExecution execution, RegionResult result, QueryState state,
        QueryState? possibleCompletion, bool deferredCompletion, bool trackTaskFault)
    {
        var completion = result.Completed;
        if (deferredCompletion)
        {
            var possible = state.Copy();
            possible.Intersect(completion ?? possibleCompletion!);
            if (!execution.Inputs.Callback.PreservesTaskResult)
            {
                possible.RecordCompletion(execution.Call, state, completion, possibleCompletion, trackTaskFault ? result.EscapedException : null);
            }

            return possible;
        }

        if (trackTaskFault && result.EscapedException is { } faulted)
        {
            completion ??= state.Copy();
            completion.RecordCompletion(execution.Call, state, completed: null, observed: null, faulted);
        }

        return completion;
    }

    private void RecordFunctionResult(FunctionExecution execution, RegionResult result, QueryState? completion, bool returnsReference)
    {
        var callback = execution.Inputs.Callback;
        var call = execution.Call;
        if (callback.ReturnsKey && completion is not null)
        {
            completion.Assign(new KeyedCollectionKeys(call), result.Returns ?? QueryGuarantees.None, result.Origins);
        }

        var bindArguments = execution.Inputs.BindArguments;
        if (!(bindArguments || callback.ReturnsResult || callback.Aggregates) || completion is null)
        {
            return;
        }

        completion.Assign(call, result.Returns ?? QueryGuarantees.None, result.Origins);
        if (bindArguments && PersistenceSymbols.IsSpecialType(call.Type, SpecialType.System_Boolean))
        {
            var boolean = result.ConstantBoolean switch
            {
                true => QueryGuarantees.Sorted,
                false => QueryGuarantees.Mapped,
                null => QueryGuarantees.None
            };
            completion.Assign(new ReturnedBoolean(call), boolean, []);
        }

        if (bindArguments && !execution.Method.IsAsync && evaluator.IsTaskExpression(call) && result.Origins.Any(evaluator.IsTaskExpression))
        {
            completion.RecordForwardedTask(call);
        }

        if (returnsReference)
        {
            completion.BindStorageTargets(call, result.Storage);
        }
    }
}
