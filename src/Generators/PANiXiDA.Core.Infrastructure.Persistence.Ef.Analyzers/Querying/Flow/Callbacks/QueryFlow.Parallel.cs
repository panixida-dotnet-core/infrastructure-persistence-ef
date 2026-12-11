using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private const string ActionsParameter = "actions";

    private void ApplyParallelInvoke(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        var effects = evaluator.InputOrigins(call.Argument(ActionsParameter), state).Select(group =>
        {
            var input = state.Copy();
            var members = PersistenceOperations.LiteralCollectionElements(group)?.ToArray() ?? [];
            var callbacks = ActionElements(members, input).SelectMany(member => evaluator.CallableOrigins(member, input).DefaultIfEmpty()
                .Select(target => (Target: (IOperation?)target, Callback: default(Callback))));
            var count = members.Length == 1 && members[0] is not ISpreadOperation ? (int?)1 : null;
            ApplyCallbackTargets(call.Operation, input, callbacks, count, exceptional);
            return input;
        });
        if (Merge(effects) is { } merged)
        {
            state.ReplaceWith(merged);
        }
    }

    private IEnumerable<IOperation> ActionElements(IEnumerable<IOperation> members, QueryState state)
    {
        var pending = new Queue<IOperation>(members);
        var spreads = new HashSet<ISpreadOperation>();
        while (pending.Count > 0)
        {
            var element = pending.Dequeue();
            if (element is not ISpreadOperation spread)
            {
                yield return element;
                continue;
            }

            if (spreads.Add(spread))
            {
                foreach (var member in evaluator.InputOrigins(spread.Operand, state)
                    .SelectMany(origin => PersistenceOperations.LiteralCollectionElements(origin) ?? []))
                {
                    pending.Enqueue(member);
                }
            }
        }
    }
}
