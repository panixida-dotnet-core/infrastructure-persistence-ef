using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    internal ImmutableHashSet<IOperation> ElementCollectionOrigins(IOperation element, QueryState state, bool requiresMember = false) =>
        ElementCollectionOrigins(Origins(element, state), state, requiresMember);

    internal ImmutableHashSet<IOperation> ElementCollectionOrigins(IEnumerable<IOperation> origins, QueryState state, bool requiresMember = false)
    {
        var pending = new Queue<(IOperation Origin, bool RequiresMember)>(origins.Select(origin => (origin, requiresMember)));
        var visited = new HashSet<(IOperation Origin, bool RequiresMember)>();
        var collections = ImmutableHashSet.CreateBuilder<IOperation>();
        while (pending.Count > 0)
        {
            var entry = pending.Dequeue();
            if (!visited.Add(entry))
            {
                continue;
            }

            TrackElementOrigin(entry.Origin, entry.RequiresMember, state, pending, collections);
        }

        return collections.ToImmutable();
    }

    private void TrackElementOrigin(IOperation origin, bool requiresMember, QueryState state,
        Queue<(IOperation Origin, bool RequiresMember)> pending, ImmutableHashSet<IOperation>.Builder collections)
    {
        if (origin is IFieldReferenceOperation tupleField && tupleField.Field.ContainingType.IsTupleType && state.HasValue(tupleField))
        {
            if (!requiresMember)
            {
                EnqueueElementOrigins(state.GetOrigins(tupleField), pending);
            }

            return;
        }

        if (origin is IPropertyReferenceOperation key && IsKeyProjection(key.Property))
        {
            if (!requiresMember)
            {
                collections.UnionWith(KeyOrigins(state.GetOrigins(key), state));
            }

            return;
        }

        var owner = origin switch
        {
            IFieldReferenceOperation { Type.IsReferenceType: true } field => field.Instance,
            IPropertyReferenceOperation { Type.IsReferenceType: true, Property.IsIndexer: false } property => property.Instance,
            _ => null
        };
        if (owner is not null)
        {
            EnqueueElementOrigins(Origins(owner, state), pending);
        }
        else if (!requiresMember)
        {
            AddElementSourceCollections(origin, state, collections);
        }
    }

    private static void EnqueueElementOrigins(ImmutableHashSet<IOperation> origins, Queue<(IOperation Origin, bool RequiresMember)> pending)
    {
        foreach (var origin in origins)
        {
            pending.Enqueue((origin, false));
        }
    }

    private void AddElementSourceCollections(IOperation origin, QueryState state, ImmutableHashSet<IOperation>.Builder collections)
    {
        var collection = ElementSource(origin);
        if (collection is null)
        {
            var type = origin is IMethodReferenceOperation reference ? reference.Instance?.Type : PersistenceOperations.ArgumentValue(origin).Type;
            if (!IsCollectionType(type))
            {
                return;
            }

            collection = origin;
        }

        var inputs = InputOrigins(collection, state).SelectMany(input =>
            input is IArgumentOperation argument ? InputOrigins(argument, state) : [input]);
        var sources = CollectionElementSources(inputs, state);
        collections.UnionWith(origin is IInvocationOperation invocation && IsQueryable(invocation.TargetMethod.ContainingType)
            ? sources.Where(source => IsMaterializedCollection(source.Type) || state.HasCopiedElements(source)) : sources);
    }

    internal IOperation? ElementSource(IOperation operation)
    {
        switch (operation.Kind)
        {
            case OperationKind.ArrayElementReference:
                return ((IArrayElementReferenceOperation)operation).ArrayReference;
            case OperationKind.DynamicIndexerAccess:
                return ((IDynamicIndexerAccessOperation)operation).Operation;
            case OperationKind.PropertyReference:
                var property = (IPropertyReferenceOperation)operation;
                return IsCollectionIndexer(property.Property) || IsLinkedListNodeValue(property.Property) ? property.Instance : null;
            case OperationKind.ImplicitIndexerReference:
                var indexer = (IImplicitIndexerReferenceOperation)operation;
                return indexer.IndexerSymbol is IPropertySymbol symbol && IsCollectionIndexer(symbol) ? indexer.Instance : null;
            case OperationKind.Invocation:
                var call = (IInvocationOperation)operation;
                return IsCollectionElementOperator(call.TargetMethod) || IsCollectionLookup(call.TargetMethod) ? new InvocationTarget(call).Source : null;
            default:
                return null;
        }
    }

    internal IEnumerable<IOperation> CollectionElementSources(IEnumerable<IOperation> origins, QueryState state)
    {
        var pending = new Queue<IOperation>(origins);
        var visited = new HashSet<IOperation>();
        while (pending.Count > 0)
        {
            var origin = pending.Dequeue();
            if (!visited.Add(origin))
            {
                continue;
            }

            var buffered = GetBufferedInput(origin, state);
            if (!buffered.IsEmpty)
            {
                foreach (var input in buffered)
                {
                    pending.Enqueue(input);
                }
            }
            else if (origin is IPropertyReferenceOperation property && IsKeyProjection(property.Property))
            {
                foreach (var key in KeyOrigins(state.GetOrigins(property), state))
                {
                    yield return key;
                }
            }
            else
            {
                yield return origin;
            }
        }
    }
}
