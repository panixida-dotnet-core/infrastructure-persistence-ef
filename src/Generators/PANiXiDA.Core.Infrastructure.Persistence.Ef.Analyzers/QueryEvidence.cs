using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

[Flags]
internal enum QueryEvidence
{
    None = 0,
    Sorted = 1,
    Mapped = 2,
    Both = Sorted | Mapped
}

internal sealed class QueryState
{
    private readonly Dictionary<object, QueryValueState> _values;
    private ControlFlowGraph? _scope;

    internal QueryState()
    {
        _values = [];
    }

    private QueryState(QueryState state)
    {
        _values = new Dictionary<object, QueryValueState>(state._values);
        _scope = state._scope;
    }

    internal QueryState Copy() => new(this);
    internal void UseScope(ControlFlowGraph scope) => _scope = scope;
    internal QueryEvidence Get(object storage) => Read(Key(storage)).Evidence;

    internal ImmutableHashSet<IOperation> GetOrigins(object storage) => Read(Key(storage)).Origins;

    internal QueryEvidence? GetEvaluation(IOperation operation) =>
        _values.TryGetValue(ValueTuple.Create(operation), out var evaluated) ? evaluated.Evidence : null;

    internal ImmutableHashSet<IOperation>? GetEvaluationOrigins(IOperation operation) =>
        _values.TryGetValue(ValueTuple.Create(operation), out var evaluated) ? evaluated.Origins : null;

    internal void StoreEvaluation(IOperation operation, QueryEvidence evidence, ImmutableHashSet<IOperation> origins) =>
        Assign(ValueTuple.Create(operation), evidence, origins);

    internal void Assign(object target, QueryEvidence evidence, ImmutableHashSet<IOperation> origins)
    {
        _values[Key(target)] = new QueryValueState(evidence, origins);
    }

    internal void ReplaceWith(QueryState? state)
    {
        _values.Clear();
        if (state is not null)
        {
            foreach (var pair in state._values)
            {
                _values.Add(pair.Key, pair.Value);
            }
        }
    }

    internal void Forget(object target)
    {
        _values.Remove(Key(target));
    }

    internal void InvalidateContents(ImmutableHashSet<IOperation> origins, QueryEvidence invalidated)
    {
        foreach (var storage in _values.Keys.ToArray())
        {
            var value = _values[storage];
            if (value.Origins.Overlaps(origins))
            {
                _values[storage] = new QueryValueState(value.Evidence & ~invalidated, value.Origins);
            }
        }
    }

    internal void Intersect(QueryState other)
    {
        foreach (var storage in _values.Keys.Union(other._values.Keys).ToArray())
        {
            var first = Read(storage);
            var second = other.Read(storage);
            _values[storage] = new QueryValueState(first.Evidence & second.Evidence, first.Origins.Union(second.Origins));
        }
    }

    internal bool SameAs(QueryState other) => _values.Count == other._values.Count
        && _values.All(pair => other._values.TryGetValue(pair.Key, out var value)
            && value.Evidence == pair.Value.Evidence && value.Origins.SetEquals(pair.Value.Origins));

    private object Key(object storage) => storage is CaptureId capture ? (_scope, capture) : storage;

    private QueryValueState Read(object storage) =>
        _values.TryGetValue(storage, out var value) ? value : QueryValueState.Unknown;

    private readonly struct QueryValueState(QueryEvidence evidence, ImmutableHashSet<IOperation> origins)
    {
        internal static QueryValueState Unknown { get; } = new(QueryEvidence.None, ImmutableHashSet<IOperation>.Empty);
        internal QueryEvidence Evidence { get; } = evidence;
        internal ImmutableHashSet<IOperation> Origins { get; } = origins;
    }
}
