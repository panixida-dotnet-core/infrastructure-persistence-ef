using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void ApplyPackedStringValues(IOperation packed, QueryState state, Action<PackedStringArguments, QueryState> apply)
    {
        var paths = evaluator.InputOrigins(packed, state).Select(origin =>
        {
            var path = state.Copy();
            var slots = path.ArrayElements(origin).Select(slot => (slot.Index, path.GetOrigins(slot)));
            switch (origin)
            {
                case IArrayCreationOperation array when array.Initializer is not null || IsPackedObjectArray(array.Type):
                    apply(new PackedStringArguments(array.Initializer?.ElementValues ?? [], slots, evaluator.KnownElementCount(array)), path);
                    break;
                case ICollectionExpressionOperation collection when collection.Elements.All(element => element is not ISpreadOperation):
                    apply(new PackedStringArguments(collection.Elements, slots, collection.Elements.Length), path);
                    break;
                default:
                    path.InvalidateElementOrdering(evaluator.ElementCollectionOrigins([origin], path));
                    break;
            }

            return path;
        });
        if (Merge(paths) is { } merged)
        {
            state.ReplaceWith(merged);
        }
    }

    private static void ApplyFormattingAlternatives(ImmutableHashSet<IOperation> alternatives, QueryState state, Action<IOperation, QueryState> apply)
    {
        var paths = alternatives.Select(argument =>
        {
            var path = state.Copy();
            apply(argument, path);
            return path;
        });
        if (Merge(paths) is { } result)
        {
            state.ReplaceWith(result);
        }
    }

    private sealed class PackedStringArguments
    {
        private readonly SortedDictionary<int, ImmutableHashSet<IOperation>> _indexed = [];
        private readonly ImmutableHashSet<IOperation> _unindexed;
        private readonly int? _length;

        internal PackedStringArguments(ImmutableArray<IOperation> initial) : this(initial, [], initial.Length)
        {
        }

        internal PackedStringArguments(ImmutableArray<IOperation> initial,
            IEnumerable<(int? Index, ImmutableHashSet<IOperation> Origins)> slots, int? length)
        {
            _length = length;
            for (var index = 0; index < initial.Length; index++)
            {
                _indexed.Add(index, [initial[index]]);
            }

            _unindexed = [];
            foreach (var (index, origins) in slots)
            {
                if (index is null)
                {
                    _unindexed = _unindexed.Union(origins);
                }
                else if (index >= 0 && (length is null || index < length))
                {
                    _indexed[index.Value] = origins;
                }
            }
        }

        internal IEnumerable<ImmutableHashSet<IOperation>> Values =>
            _indexed.Values.Select(origins => origins.Union(_unindexed)).Append(_unindexed);

        internal ImmutableHashSet<IOperation> At(int index)
        {
            if (index >= _length)
            {
                return [];
            }

            return _indexed.TryGetValue(index, out var origins) ? origins.Union(_unindexed) : _unindexed;
        }
    }
}
