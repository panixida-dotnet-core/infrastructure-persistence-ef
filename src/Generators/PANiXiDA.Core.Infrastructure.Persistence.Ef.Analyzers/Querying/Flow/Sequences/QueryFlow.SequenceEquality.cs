using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void ApplySequenceEqual(QueryValue.InvocationTarget call, IOperation first, IOperation second, QueryState state, QueryState? exceptional)
    {
        var firstOrigins = evaluator.InputOrigins(first, state).DefaultIfEmpty(first);
        var secondOrigins = evaluator.InputOrigins(second, state).DefaultIfEmpty(second);
        var paths = firstOrigins.SelectMany(left => secondOrigins.Select(right => CompareSequencePair(call, left, right, state, exceptional)));
        state.ReplaceWith(Merge(paths));
    }

    private readonly struct SequenceOperand(IOperation value, IMethodSymbol? count, IMethodSymbol? index)
    {
        internal IOperation Value { get; } = value;
        internal IMethodSymbol? Count { get; } = count;
        internal IMethodSymbol? Index { get; } = index;
        internal bool IsArray => Value.Type is IArrayTypeSymbol { IsSZArray: true };
        internal bool HasCount => Count is not null || IsArray;
        internal bool HasIndex => Index is not null || IsArray;
    }

    private QueryState CompareSequencePair(QueryValue.InvocationTarget call, IOperation left, IOperation right, QueryState state, QueryState? exceptional)
    {
        var input = state.Copy();
        if (PersistenceOperations.IsNullConstant(left) || PersistenceOperations.IsNullConstant(right))
        {
            return input;
        }

        var (leftCount, leftIndex) = evaluator.CollectionFastPath(left, call.Method, input);
        var (rightCount, rightIndex) = evaluator.CollectionFastPath(right, call.Method, input);
        var first = new SequenceOperand(left, leftCount, leftIndex);
        var second = new SequenceOperand(right, rightCount, rightIndex);
        if (first.HasCount && second.HasCount)
        {
            var measured = ReadSequenceCount(first, input, exceptional, out var leftSize);
            if (measured is null || ReadSequenceCount(second, measured, exceptional, out var rightSize) is not { } counted)
            {
                return input;
            }

            if (leftSize is not null && rightSize is not null && leftSize != rightSize)
            {
                return counted;
            }

            if (first.HasIndex && second.HasIndex)
            {
                return CompareMeasuredSequences(call, first, second, counted, exceptional, rightSize);
            }

            input = counted;
        }

        ApplyDeferredEffects([left], input, exceptional, call.Method.Parameters[0].Type);
        ApplyDeferredEffects([right], input, exceptional, call.Method.Parameters[1].Type);
        ApplyComparers(call, input, exceptional, left, right);
        return input;
    }

    private QueryState CompareMeasuredSequences(QueryValue.InvocationTarget call, SequenceOperand left, SequenceOperand right, QueryState counted,
        QueryState? exceptional, int? rightSize)
    {
        var indexed = ReadSequenceCount(left, counted, exceptional, out var indexedSize);
        var size = left.IsArray ? indexedSize ?? rightSize : indexedSize;
        return indexed is null ? counted : CompareSequenceIndices(call, left, right, indexed, exceptional, size);
    }

    private QueryState? ReadSequenceCount(SequenceOperand operand, QueryState input, QueryState? exceptional, out int? size)
    {
        size = evaluator.KnownElementCount(operand.Value);
        if (operand.Count is not { } getter)
        {
            return input;
        }

        var measured = ReadCollectionAccessor(getter, operand.Value, input, exceptional, returnsResult: true, out var sizes);
        var constant = PersistenceOperations.IntConstant(sizes.FirstOrDefault());
        if (constant is { } known && sizes.All(origin => PersistenceOperations.IntConstant(origin) == known))
        {
            size = known;
        }

        return measured;
    }

    private QueryState CompareSequenceIndices(QueryValue.InvocationTarget call, SequenceOperand left, SequenceOperand right, QueryState input,
        QueryState? exceptional, int? size)
    {
        if (size is <= 0 || CompareSequenceItems(call, left, right, input, exceptional) is not { } compared)
        {
            return input;
        }

        if (size is null)
        {
            compared.Intersect(input);
        }

        for (var index = 1; (size is null || index < size) && CompareSequenceItems(call, left, right, compared, exceptional) is { } next; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            next.Intersect(compared);
            if (next.SameAs(compared))
            {
                break;
            }

            compared = next;
        }

        return compared;
    }

    private QueryState? CompareSequenceItems(QueryValue.InvocationTarget call, SequenceOperand left, SequenceOperand right, QueryState input,
        QueryState? exceptional)
    {
        var path = ReadSequenceItem(left, input.Copy(), exceptional, out var leftValue);
        if (path is null || ReadSequenceItem(right, path, exceptional, out var rightValue) is not { } pair)
        {
            return null;
        }

        ApplyComparers(call, pair, exceptional, left.Value, right.Value, [leftValue, rightValue], count: 1);
        return pair;
    }

    private QueryState? ReadSequenceItem(SequenceOperand operand, QueryState input, QueryState? exceptional, out QueryValue.CallbackArgument value)
    {
        ImmutableHashSet<IOperation> origins = [];
        var read = operand.Index is { } getter
            ? ReadCollectionAccessor(getter, operand.Value, input, exceptional, returnsResult: true, out origins) : input;
        value = new QueryValue.CallbackArgument(evaluator.InputEvidence(operand.Value, input) & QueryGuarantees.Mapped,
            origins.IsEmpty ? [operand.Value] : origins);
        return read;
    }

    private readonly struct FastPathAccess(IArgumentOperation? index = null, bool buffersSource = false)
    {
        internal IArgumentOperation? Index { get; } = index;
        internal bool BuffersSource { get; } = buffersSource;
    }
}
