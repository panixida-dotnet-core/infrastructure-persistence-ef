using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private const string PredicateParameter = "predicate";

    private void ApplyDeferredEffects(IOperation source, QueryState state, QueryState? exceptional, bool readsElements = true, bool atMostOne = false) =>
        ApplyDeferredEffects(evaluator.InputOrigins(source, state), state, exceptional,
            source is IArgumentOperation argument ? argument.Parameter!.Type : source.Type, readsElements, atMostOne);

    private void ApplyDeferredEffects(IEnumerable<IOperation> origins, QueryState state, QueryState? exceptional = null, ITypeSymbol? inputType = null,
        bool readsElements = true, bool atMostOne = false, IMethodSymbol? terminal = null) =>
        new DeferredEvaluation(this, evaluator, functions, state, exceptional, origins).Run(inputType, readsElements, atMostOne, terminal);

    private void ApplyBufferedSource(QueryValue.InvocationTarget call, IOperation source, IMethodSymbol? terminal, QueryState state, QueryState? exceptional)
    {
        if (!functions.ActiveBuffers.Add(call.Operation))
        {
            return;
        }

        try
        {
            ConsumeBufferedSource(call, source, terminal, state, exceptional);
        }
        finally
        {
            functions.ActiveBuffers.Remove(call.Operation);
        }
    }

    private void ConsumeBufferedSource(QueryValue.InvocationTarget call, IOperation source, IMethodSymbol? terminal, QueryState state,
        QueryState? exceptional)
    {
        var reverse = call.Method.Name == nameof(Enumerable.Reverse);
        var name = terminal?.Name;
        var countOnly = name is QueryMemberNames.TryGetNonEnumeratedCount or nameof(System.Collections.ICollection.Count);
        var canCount = name == nameof(Enumerable.Any) && CanCountBufferedSource(source, terminal!, state);
        EnumerateBufferedSource(call, source, terminal, state, exceptional, (reverse, countOnly));

        if (!reverse && !countOnly && !canCount)
        {
            var count = name is nameof(Enumerable.ToArray) or nameof(Enumerable.ToList) && evaluator.KnownElementCount(source) is < 2 ? 0 : (int?)null;
            ApplyCallbackEffects(call, state, count, exceptional);
        }
    }

    private void EnumerateBufferedSource(QueryValue.InvocationTarget call, IOperation source, IMethodSymbol? terminal, QueryState state,
        QueryState? exceptional, (bool Reverse, bool CountOnly) flags)
    {
        var name = terminal?.Name;
        var (reverse, countOnly) = flags;
        var firstOrLast = name is nameof(Enumerable.First) or nameof(Enumerable.FirstOrDefault) or nameof(Enumerable.Last) or nameof(Enumerable.LastOrDefault);
        if (call.Method.Name is nameof(Queryable.ThenBy) or nameof(Queryable.ThenByDescending))
        {
            ApplyDeferredEffects(evaluator.InputOrigins(source, state), state, exceptional, terminal: terminal);
        }
        else if (countOnly || name == nameof(Enumerable.Any))
        {
            ApplyCollectionFastPath(terminal!, source, state, exceptional, readsElements: !countOnly, atMostOne: false);
        }
        else if (firstOrLast && !reverse)
        {
            ApplyDeferredEffects(source, state, exceptional);
        }
        else if (firstOrLast && terminal!.Parameters.All(parameter => parameter.Name != PredicateParameter))
        {
            ApplyCollectionFastPath(terminal, source, state, exceptional, readsElements: true,
                atMostOne: name is nameof(Enumerable.Last) or nameof(Enumerable.LastOrDefault));
        }
        else
        {
            ApplyCollectionFastPath(call.Method, source, state, exceptional, readsElements: true, atMostOne: false, new FastPathAccess(buffersSource: true));
        }
    }

    private bool CanCountBufferedSource(IOperation source, IMethodSymbol terminal, QueryState state)
    {
        var pending = new Queue<IOperation>(evaluator.InputOrigins(source, state).DefaultIfEmpty(source));
        var visited = new HashSet<IOperation>();
        while (pending.Count > 0)
        {
            var origin = pending.Dequeue();
            if (!visited.Add(origin))
            {
                continue;
            }

            var buffered = QueryValue.GetBufferedInput(origin, state);
            if (!buffered.IsEmpty)
            {
                foreach (var input in buffered)
                {
                    pending.Enqueue(input);
                }
            }
            else if (evaluator.KnownElementCount(origin) is null && evaluator.CollectionFastPath(origin, terminal, state).Count is null)
            {
                return false;
            }
        }

        return true;
    }
}
