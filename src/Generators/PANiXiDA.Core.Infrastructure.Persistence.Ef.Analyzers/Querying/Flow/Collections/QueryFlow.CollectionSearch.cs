using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private QueryState AnalyzeCollectionSearch(QueryValue.InvocationTarget call, IOperation value, IOperation receiver,
        QueryState input, QueryState? exceptional, HashSet<IOperation> bufferedSources)
    {
        if (QueryValue.HasBufferedInput(receiver, input))
        {
            if (bufferedSources.Add(receiver))
            {
                var sources = QueryValue.GetBufferedInput(receiver, input);
                input.ReplaceWith(Merge(sources.Select(origin => AnalyzeCollectionSearch(call, value, origin, input.Copy(), exceptional, bufferedSources))));
                bufferedSources.Remove(receiver);
            }

            return input;
        }

        if (evaluator.IsSet(receiver.Type) && (receiver is IObjectCreationOperation
            || receiver is ICollectionExpressionOperation expression && evaluator.IsComparerCollectionExpression(expression)))
        {
            ApplyStoredComparers(call.Operation, [receiver], value, input, exceptional, bulk: false);
            return input;
        }

        var implementation = evaluator.CollectionSearchImplementation(receiver, call.Method, input);
        if (TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true))
        {
            return AnalyzeFunction(body, method, call.Operation, input,
                inputs: new FunctionInputs(receiver: receiver, constructedMethod: implementation, valueArguments: [value], bindArguments: false),
                effects: new FunctionEffects(exceptional: exceptional)) ?? input;
        }

        if (implementation is null && call.Method.IsStatic)
        {
            ApplyDeferredEffects([receiver], input, exceptional, call.Method.Parameters[0].Type);
        }

        if (call.Method.IsStatic || (evaluator.KnownElementCount(receiver) != 0 && !HasNullValue(value, input)))
        {
            ApplyComparers(call, input, exceptional, receiver);
        }
        return input;
    }
}
