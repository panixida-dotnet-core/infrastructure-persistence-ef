using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private const string LocalInitParameter = "localInit";
    private const string LocalFinallyParameter = "localFinally";

    private bool ApplyThreadLocalParallelLoop(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if (!evaluator.IsSynchronousParallel(call.Method) || call.Argument(LocalInitParameter) is not { } initializer)
        {
            return false;
        }

        var count = evaluator.EagerCallbackCount(call);
        if (count == 0)
        {
            return true;
        }

        var operation = call.Operation;
        var body = call.Argument(QueryParameterNames.Body)!;
        var finalizer = call.Argument(LocalFinallyParameter)!;
        var signature = ((INamedTypeSymbol)call.Parameter(body)!.Type).DelegateInvokeMethod!;
        var input = state.Copy();
        input.Forget(operation);
        ApplyCallbackTargets(operation, input, Targets(initializer, new Callback([], enumeratesResult: false, returnsResult: true)),
            count: 1, exceptional);

        var element = evaluator.ElementArgument(call.Argument(QueryParameterNames.Source), input);
        ImmutableArray<QueryValue.CallbackArgument> arguments =
            [.. Enumerable.Repeat(new QueryValue.CallbackArgument(QueryGuarantees.None, []), signature.Parameters.Length)];
        arguments = arguments.SetItem(0, element);
        ApplyCallbackTargets(operation, input, BodyTargets(input), count, exceptional, maySkip: false, repeatTargets: BodyTargets);
        ApplyCallbackTargets(operation, input, Targets(finalizer, new Callback([LocalValue(input)], enumeratesResult: false, returnsResult: false)),
            count: 1, exceptional);
        input.Forget(operation);

        if (count is null)
        {
            input.Intersect(state);
        }

        state.ReplaceWith(input);
        return true;

        QueryValue.CallbackArgument LocalValue(QueryState current) => new(current.Get(operation), current.GetOrigins(operation));

        IEnumerable<(IOperation? Target, Callback Callback)> BodyTargets(QueryState current) =>
            Targets(body, new Callback(arguments.SetItem(arguments.Length - 1, LocalValue(current)), enumeratesResult: false, returnsResult: true));

        IEnumerable<(IOperation? Target, Callback Callback)> Targets(IArgumentOperation argument, Callback callback) =>
            evaluator.CallableOrigins(argument, state).DefaultIfEmpty().Select(target => (Target: (IOperation?)target, Callback: callback));
    }
}
