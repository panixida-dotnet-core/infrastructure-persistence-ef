using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private bool ApplyKeyedAccumulatorCallbacks(QueryValue.InvocationTarget call, QueryState state, int? count, QueryState? exceptional)
    {
        count ??= evaluator.KnownElementCount(call.Source);
        if (count == 0)
        {
            return false;
        }

        var pipeline = DescribeCallbackPipeline(call);
        var sorting = PrepareCallbackResult(call, state, count, pipeline);
        var key = pipeline.KeySelector!;
        var invoked = ApplyCallbacks(call, state, [key], count, exceptional, new CallbackOutputs(ReturnsResult: false, Key: key));
        invoked |= ApplyComparers(call, state, exceptional);

        if (call.Argument(QueryParameterNames.SeedSelector) is { } selector)
        {
            invoked |= ApplyCallbacks(call, state, [selector], count, exceptional, new CallbackOutputs(ReturnsResult: true));
        }
        else
        {
            evaluator.StoreAggregateSeed(call, state);
        }

        invoked |= ApplyCallbacks(call, state, [call.Argument(QueryParameterNames.Func)!], count, exceptional,
            new CallbackOutputs(ReturnsResult: true, Aggregates: true));
        CompleteCallbackResult(call, state, pipeline, sorting);
        return invoked;
    }
}
