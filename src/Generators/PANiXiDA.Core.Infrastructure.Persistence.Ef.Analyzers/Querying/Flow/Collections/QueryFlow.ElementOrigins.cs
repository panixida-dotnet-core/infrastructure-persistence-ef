using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void StoreElement(IOperation element, IOperation collection, QueryState state) =>
        state.StoreElement(element, evaluator.Evaluate(element, state), evaluator.Origins(collection, state));

    private void RecordCopiedElements(IOperation copy, IEnumerable<IOperation> sources, QueryState state, IEnumerable<IOperation>? elements = null)
    {
        if (evaluator.HasReferenceElements)
        {
            var origins = MaterializedOrigins(sources, state);
            if (elements is not null)
            {
                origins = origins.Concat(elements.SelectMany(element => evaluator.ElementCollectionOrigins(element, state)));
            }

            state.RecordCopiedElements(copy, origins);
        }
    }

    private IEnumerable<IOperation> MaterializedOrigins(IEnumerable<IOperation> sources, QueryState state) =>
        evaluator.CollectionElementSources(sources.SelectMany(source => evaluator.InputOrigins(source, state)), state)
            .Where(origin => evaluator.IsMaterializedCollection(origin.Type) || state.HasCopiedElements(origin) || evaluator.ProducesTupleElements(origin, state));

    private void AddKey(IOperation dictionary, IOperation key, QueryState state)
    {
        var evidence = evaluator.Evaluate(key, state) & QueryGuarantees.Mapped;
        var keyOrigins = CapturedKeyOrigins(key, state);
        foreach (var origin in evaluator.InputOrigins(dictionary, state))
        {
            var storage = new KeyedCollectionKeys(origin);
            state.Assign(storage, state.Get(storage) & evidence, state.GetOrigins(storage).Union(keyOrigins));
        }
    }

    private ImmutableHashSet<IOperation> CapturedKeyOrigins(IOperation key, QueryState state) => evaluator.HasReferenceElements
        ? evaluator.ElementCollectionOrigins(key, state).Union(evaluator.InputOrigins(key, state)) : [];

    private ImmutableHashSet<IOperation> DictionaryKeyOrigins(IEnumerable<IOperation> sources, QueryState state)
    {
        var pending = new Queue<IOperation>(sources);
        var visited = new HashSet<IOperation>();
        var keys = ImmutableHashSet.CreateBuilder<IOperation>();
        while (pending.Count > 0)
        {
            var source = pending.Dequeue();
            if (!visited.Add(source))
            {
                continue;
            }

            if (evaluator.PairKey(source) is { } key)
            {
                keys.UnionWith(CapturedKeyOrigins(key, state));
                continue;
            }

            keys.UnionWith(QueryValue.KeyOrigins([source], state));
            var entries = PersistenceOperations.LiteralCollectionElements(source) ?? evaluator.InputOrigins(source, state);
            foreach (var entry in entries)
            {
                pending.Enqueue(entry);
            }
        }

        return keys.ToImmutable();
    }

    private void RecordTransferredElements(IOperation destination, IOperation? element, IOperation? sequence, QueryState state)
    {
        var sources = sequence is not null ? [.. MaterializedOrigins([sequence], state)] : ImmutableHashSet<IOperation>.Empty;
        if (element is not null)
        {
            sources = sources.Union(evaluator.ElementCollectionOrigins(element, state));
        }

        if (!sources.IsEmpty)
        {
            state.AddCopiedElements(evaluator.InputOrigins(destination, state), sources);
        }
    }

    private bool CountCanGrow(IArgumentOperation list, IOperation value, QueryState state)
    {
        if (PersistenceOperations.IntConstant(value) is <= 0)
        {
            return false;
        }

        var bound = value is IBinaryOperation { OperatorMethod: null, RightOperand.ConstantValue: { HasValue: true, Value: int amount } } arithmetic
            && ((arithmetic.OperatorKind == BinaryOperatorKind.Subtract && amount >= 0)
                || (arithmetic.OperatorKind == BinaryOperatorKind.Add && amount <= 0)) ? arithmetic.LeftOperand : value;
        if (Storage(list.Value) is not ISymbol listVariable
            || bound is not IPropertyReferenceOperation { Instance: { } source } property || !evaluator.IsListCount(property.Property))
        {
            return true;
        }

        if (PersistenceSymbols.Equal(listVariable, Storage(source) as ISymbol))
        {
            return false;
        }

        var targets = evaluator.Origins(list, state);
        return targets.Count != 1 || !targets.SetEquals(evaluator.Origins(source, state));
    }

    private bool CapturesTupleInputs(QueryValue.InvocationTarget call, QueryState state) => evaluator.IsTupleIndex(call.Method)
        || evaluator.ProducesTupleElements(call.Method) && evaluator.ExecutesCallbacksLocally(call, state);

    private bool IsIndexedSequence(IOperation source, QueryState state)
    {
        var origins = evaluator.InputOrigins(source, state);
        return origins.Count > 0 && origins.All(origin => origin is IInvocationOperation call
            && (evaluator.IsTupleIndex(call.TargetMethod) || (functions.DeferredMethods.TryGetValue(call, out var methods)
                && methods.All(method => evaluator.IsTupleIndex(method.Method)))));
    }
}
