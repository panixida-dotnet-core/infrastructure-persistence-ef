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

    internal QueryState()
    {
        _values = [];
    }

    private QueryState(QueryState state)
    {
        _values = new Dictionary<object, QueryValueState>(state._values);
    }

    internal QueryState Copy() => new(this);
    internal QueryEvidence Get(ILocalSymbol local) => Read(local).Evidence;
    internal QueryEvidence Get(CaptureId capture) => Read(capture).Evidence;
    internal QueryEvidence Get(ControlFlowBranch branch) => Read(branch).Evidence;

    internal ImmutableHashSet<IOperation> GetOrigins(object storage) => Read(storage).Origins;

    internal void Assign(object target, QueryEvidence evidence, ImmutableHashSet<IOperation> origins)
    {
        _values[target] = new QueryValueState(evidence, origins);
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
        _values.Remove(target);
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

    private QueryValueState Read(object storage) =>
        _values.TryGetValue(storage, out var value) ? value : QueryValueState.Unknown;

    private readonly struct QueryValueState(QueryEvidence evidence, ImmutableHashSet<IOperation> origins)
    {
        internal static QueryValueState Unknown { get; } = new(QueryEvidence.None, ImmutableHashSet<IOperation>.Empty);
        internal QueryEvidence Evidence { get; } = evidence;
        internal ImmutableHashSet<IOperation> Origins { get; } = origins;
    }
}
