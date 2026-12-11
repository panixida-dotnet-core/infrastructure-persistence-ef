using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private const string FactoryArgumentParameter = "factoryArgument";

    private void ApplyConcurrentDictionaryFactories(QueryValue.InvocationTarget call,
        (IArgumentOperation? Add, IArgumentOperation? Update) factories, QueryState state, QueryState? exceptional)
    {
        var key = CallbackValue(call.Argument(QueryParameterNames.Key), state);
        var arguments = call.Argument(FactoryArgumentParameter) is { } input
            ? ImmutableArray.Create(key, CallbackValue(input, state)) : [key];
        var owners = evaluator.InputOrigins(call.Receiver, state).DefaultIfEmpty(call.Receiver!).ToImmutableHashSet();
        var stored = ReadConcurrentDictionaryValues(owners, state);
        var empty = stored.Origins.IsEmpty && stored.Evidence == QueryGuarantees.Both;
        var supplied = ConcurrentDictionaryAddValue(call, factories.Update, stored, empty, state);
        state.Assign(call.Operation, supplied.Evidence, supplied.Origins);

        var targets = FactoryTargets(factories.Add, arguments, state);
        if (empty)
        {
            ApplyCallbackTargets(call.Operation, state, targets, count: 1, exceptional);
        }
        else if (factories.Update is { } update)
        {
            ApplyCallbackTargets(call.Operation, state, FactoriesFor(stored), count: null, exceptional, maySkip: factories.Add is null,
                repeatTargets: inputState => FactoriesFor(ReadConcurrentDictionaryValues(owners, inputState)));

            IEnumerable<(IOperation? Target, Callback Callback)> FactoriesFor(QueryValue.CallbackArgument previous) =>
                targets.Concat(FactoryTargets(update, arguments.Insert(1, previous), state));
        }
        else
        {
            var skipped = state.Copy();
            ApplyCallbackTargets(call.Operation, state, targets, count: 1, exceptional);
            state.Intersect(skipped);
        }

        foreach (var owner in owners)
        {
            RecordConcurrentDictionaryValue(owner, new QueryValue.CallbackArgument(state.Get(call.Operation), state.GetOrigins(call.Operation)), state);
        }
    }

    private IEnumerable<(IOperation? Target, Callback Callback)> FactoryTargets(IArgumentOperation? factory,
        ImmutableArray<QueryValue.CallbackArgument> arguments, QueryState state)
    {
        var callback = new Callback(arguments, enumeratesResult: false, returnsResult: true);
        return factory is null ? []
            : evaluator.CallableOrigins(factory, state).DefaultIfEmpty().Select(target => (Target: (IOperation?)target, Callback: callback));
    }
}
