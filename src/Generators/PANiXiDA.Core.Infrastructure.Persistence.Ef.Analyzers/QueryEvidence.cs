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
    private readonly Dictionary<ILocalSymbol, QueryEvidence> _locals;
    private readonly Dictionary<CaptureId, QueryEvidence> _captures;

    internal QueryState()
    {
        _locals = new Dictionary<ILocalSymbol, QueryEvidence>(SymbolEqualityComparer.Default);
        _captures = new Dictionary<CaptureId, QueryEvidence>();
    }

    private QueryState(QueryState state)
    {
        _locals = new Dictionary<ILocalSymbol, QueryEvidence>(state._locals, SymbolEqualityComparer.Default);
        _captures = new Dictionary<CaptureId, QueryEvidence>(state._captures);
    }

    internal QueryState Copy() => new(this);
    internal QueryEvidence Get(ILocalSymbol local) => _locals.TryGetValue(local, out var evidence) ? evidence : QueryEvidence.None;
    internal QueryEvidence Get(CaptureId capture) => _captures.TryGetValue(capture, out var evidence) ? evidence : QueryEvidence.None;
    internal void Set(ILocalSymbol local, QueryEvidence value) => Set(_locals, local, value);
    internal void Set(CaptureId capture, QueryEvidence value) => Set(_captures, capture, value);

    internal void Intersect(QueryState other)
    {
        foreach (var local in _locals.Keys.ToArray())
        {
            Set(local, Get(local) & other.Get(local));
        }

        foreach (var capture in _captures.Keys.ToArray())
        {
            Set(capture, Get(capture) & other.Get(capture));
        }
    }

    internal bool SameAs(QueryState other) =>
        _locals.Count == other._locals.Count && _captures.Count == other._captures.Count
        && _locals.All(pair => other.Get(pair.Key) == pair.Value)
        && _captures.All(pair => other.Get(pair.Key) == pair.Value);

    private static void Set<TKey>(Dictionary<TKey, QueryEvidence> values, TKey key, QueryEvidence value) where TKey : notnull
    {
        if (value == QueryEvidence.None)
        {
            values.Remove(key);
        }
        else
        {
            values[key] = value;
        }
    }
}
