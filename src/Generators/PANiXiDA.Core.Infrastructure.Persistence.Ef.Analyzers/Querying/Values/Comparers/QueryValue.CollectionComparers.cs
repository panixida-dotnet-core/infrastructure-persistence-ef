using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    internal IEnumerable<ComparerCallback> CollectionConstructorComparers(IObjectCreationOperation creation, IOperation source, QueryState state)
    {
        var count = KnownElementCount(source);
        if (count == 0)
        {
            return [];
        }

        return creation.Arguments.Where(argument => IsEqualityComparer(argument.Parameter)
                || count is not 1 && IsOrderingComparer(argument.Parameter))
            .SelectMany(argument => ComparerCallbacks(InputOrigins(argument, state), state, IsEqualityComparer(argument.Parameter),
                hashesOnly: count == 1, comparerContract: argument.Parameter!.Type));
    }

    internal IEnumerable<DefaultComparerCallback> DefaultConstructorComparerMethods(IObjectCreationOperation creation, IOperation source, QueryState state)
    {
        var count = KnownElementCount(source);
        return count == 0 ? [] : DefaultCollectionComparerMethods(creation, state, compare: count != 1);
    }

    internal IEnumerable<IArgumentOperation> CollectionComparerArguments(IObjectCreationOperation creation) => IsComparerCollection(creation.Type)
        ? creation.Arguments.Where(argument => IsOrderingComparer(argument.Parameter) || IsEqualityComparer(argument.Parameter)) : [];

    internal bool IsComparerCollection(ITypeSymbol? type) => IsSet(type) || IsDictionary(type);

    internal bool IsPriorityQueue(ITypeSymbol? type) =>
        PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.PriorityQueue));

    internal IEnumerable<ComparerCallback> StoredPriorityQueueComparers(IOperation owner, QueryState state)
    {
        var origins = state.GetOrigins(new CollectionComparer(owner, equality: false));
        return origins.IsEmpty ? [] : ComparerCallbacks(origins, state, equality: false, comparesOnly: true,
            comparerContract: ConstructContract(ComparerContract, ((INamedTypeSymbol)owner.Type!).TypeArguments[1]));
    }

    internal IEnumerable<DefaultComparerCallback> DefaultPriorityQueueComparers(IOperation owner, QueryState state)
    {
        if (owner is not IObjectCreationOperation { Type: INamedTypeSymbol queue } creation
            || ResolveTypeParameter(queue.TypeArguments[1]) is not INamedTypeSymbol priority)
        {
            return [];
        }

        var comparer = creation.Arguments.FirstOrDefault(argument => IsOrderingComparer(argument.Parameter));
        return UsesDefaultComparer(comparer, state, equality: false)
            ? DefaultComponentComparers(priority, hashes: false, compares: true, ordered: true) : [];
    }

    internal IEnumerable<DefaultComparerCallback> DefaultPriorityQueueElementComparers(InvocationTarget call,
        IArgumentOperation? comparer, QueryState state) =>
        UsesDefaultComparer(comparer, state, equality: true) ? DefaultValueEqualityComparers(call.Method.ContainingType.TypeArguments[0]) : [];

    internal IEnumerable<DefaultComparerCallback> DefaultValueEqualityComparers(ITypeSymbol type) =>
        ResolveTypeParameter(type) is INamedTypeSymbol value ? DefaultComponentComparers(value, hashes: false, compares: true, ordered: false) : [];

    internal IEnumerable<DefaultComparerCallback> DefaultCollectionComparerMethods(IOperation owner, QueryState state, bool compare)
    {
        if (owner.Type is not INamedTypeSymbol collection || !IsComparerCollection(collection) || collection.TypeArguments.FirstOrDefault() is not { } key
            || ResolveTypeParameter(key) is not INamedTypeSymbol element
            || (owner is not IObjectCreationOperation && (owner is not ICollectionExpressionOperation expression || !IsComparerCollectionExpression(expression))))
        {
            return [];
        }

        var ordered = IsOrderedComparerCollection(collection);
        var comparator = owner is IObjectCreationOperation creation ? CollectionComparerArguments(creation).FirstOrDefault() : null;
        if (!UsesDefaultComparer(comparator, state, equality: !ordered))
        {
            return [];
        }

        return DefaultComponentComparers(element, hashes: !ordered, compares: compare, ordered);
    }

    internal bool UsesStoredComparer(IMethodSymbol method) => !method.IsStatic && IsComparerCollection(method.ContainingType)
        && (s_storedComparerOperators.Contains(method.Name) || IsBulkSetOperation(method)
            || (IsConcurrentDictionary(method.ContainingType) && method.Name is nameof(System.Collections.Concurrent.ConcurrentDictionary<,>.GetOrAdd) or nameof(System.Collections.Concurrent.ConcurrentDictionary<,>.AddOrUpdate) or nameof(System.Collections.Concurrent.ConcurrentDictionary<,>.TryRemove) or nameof(System.Collections.Concurrent.ConcurrentDictionary<,>.TryUpdate)));

    internal bool IsBulkSetOperation(IMethodSymbol method) => IsSet(method.ContainingType) && s_eagerSetOperators.Contains(method.Name);

    internal bool IsDictionaryValueSearch(IMethodSymbol method) => !method.IsStatic && method.Name == nameof(Dictionary<,>.ContainsValue) && method.Parameters.Length == 1
        && IsDictionary(method.ContainingType);
}
