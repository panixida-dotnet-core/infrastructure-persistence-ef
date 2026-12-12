using System.Collections.Immutable;

using Microsoft.CodeAnalysis;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

internal sealed partial class QueryState
{
    internal void RecordDelegateCombination(IOperation operation, ImmutableHashSet<IOperation> first, ImmutableHashSet<IOperation> second, bool removes) =>
        _delegateCombinations[operation] = new DelegateCombination(first, second, removes);

    internal DelegateCombination? GetDelegateCombination(IOperation operation) =>
        _delegateCombinations.TryGetValue(operation, out var combination) ? combination : null;

    private void MergeDelegateCombinations(QueryState other)
    {
        foreach (var pair in other._delegateCombinations)
        {
            _delegateCombinations[pair.Key] = _delegateCombinations.TryGetValue(pair.Key, out var existing) ? existing.Merge(pair.Value) : pair.Value;
        }
    }

    internal readonly struct DelegateCombination(ImmutableHashSet<IOperation> first, ImmutableHashSet<IOperation> second, bool removes)
    {
        internal ImmutableHashSet<IOperation> First { get; } = first;
        internal ImmutableHashSet<IOperation> Second { get; } = second;
        internal bool Removes { get; } = removes;

        internal DelegateCombination Merge(DelegateCombination other) => new(First.Union(other.First), Second.Union(other.Second), Removes);

        internal bool SameAs(DelegateCombination other) => Removes == other.Removes && First.SetEquals(other.First) && Second.SetEquals(other.Second);
    }
}
