using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private const string TakeLastMethod = "TakeLast";
    private const string SkipLastMethod = "SkipLast";
    private const string AnyAsyncMember = "AnyAsync";
    private const string AsAsyncEnumerableMember = "AsAsyncEnumerable";
    private const string ConverterParameter = "converter";
    private const string CountAsyncMember = "CountAsync";
    private const string ElementAtAsyncMember = "ElementAtAsync";
    private const string ElementAtOrDefaultAsyncMember = "ElementAtOrDefaultAsync";
    private const string FirstAsyncMember = "FirstAsync";
    private const string FirstOrDefaultAsyncMember = "FirstOrDefaultAsync";
    private const string ForEachAsyncMember = "ForEachAsync";
    private const string LastAsyncMember = "LastAsync";
    private const string LastOrDefaultAsyncMember = "LastOrDefaultAsync";
    private const string LongCountAsyncMember = "LongCountAsync";
    private const string MaxAsyncMember = "MaxAsync";
    private const string MaxByAsyncMember = "MaxByAsync";
    private const string MaxByMember = "MaxBy";
    private const string MinAsyncMember = "MinAsync";
    private const string MinByAsyncMember = "MinByAsync";
    private const string MinByMember = "MinBy";
    private const string OrderDescendingMember = "OrderDescending";
    private const string OrderMember = "Order";
    private const string SingleAsyncMember = "SingleAsync";
    private const string SingleOrDefaultAsyncMember = "SingleOrDefaultAsync";
    private const string ToArrayAsyncMember = "ToArrayAsync";
    private const string ToListAsyncMember = "ToListAsync";

    private const string SelectorParameter = "selector";
    private const string ResultSelectorParameter = "resultSelector";
    private const string PredicateParameter = "predicate";
    private const string DefaultValueParameter = "defaultValue";
    private const string SequenceEqualAsyncMethod = "SequenceEqualAsync";
    private const string ExceptByMethod = "ExceptBy";
    private const string IntersectByMethod = "IntersectBy";
    private const string MoveNextAsyncMethod = "MoveNextAsync";

    private static readonly HashSet<string> s_sequenceMaterializers = new(StringComparer.Ordinal)
    {
        nameof(Enumerable.ToArray), ToArrayAsyncMember, nameof(Enumerable.ToList), ToListAsyncMember,
        QueryMemberNames.ToHashSet, QueryMemberNames.ToHashSetAsync,
    };

    private static readonly HashSet<string> s_sequenceOperators = new(s_sequenceMaterializers, StringComparer.Ordinal)
    {
        nameof(Enumerable.Where), nameof(Enumerable.Take), nameof(Enumerable.Skip), nameof(Queryable.AsQueryable),
        AsAsyncEnumerableMember, QueryMemberNames.ToAsyncEnumerable, nameof(Enumerable.AsEnumerable),
        nameof(Enumerable.OfType), nameof(Enumerable.Cast), nameof(Enumerable.TakeWhile), nameof(Enumerable.SkipWhile),
        TakeLastMethod, SkipLastMethod, nameof(Enumerable.DefaultIfEmpty),
    };

    private static readonly HashSet<string> s_elementOperators = new(StringComparer.Ordinal)
    {
        nameof(Enumerable.First), FirstAsyncMember, nameof(Enumerable.FirstOrDefault), FirstOrDefaultAsyncMember,
        nameof(Enumerable.Single), SingleAsyncMember, nameof(Enumerable.SingleOrDefault), SingleOrDefaultAsyncMember,
        nameof(Enumerable.Last), LastAsyncMember, nameof(Enumerable.LastOrDefault), LastOrDefaultAsyncMember,
        nameof(Enumerable.ElementAt), ElementAtAsyncMember, nameof(Enumerable.ElementAtOrDefault),
        ElementAtOrDefaultAsyncMember, MinByMember, MaxByMember, MinByAsyncMember, MaxByAsyncMember,
    };

    private static readonly HashSet<string> s_deferredOperators = new(StringComparer.Ordinal)
    {
        nameof(Enumerable.Where), nameof(Enumerable.Take), nameof(Enumerable.Skip), nameof(Queryable.AsQueryable),
        AsAsyncEnumerableMember, QueryMemberNames.ToAsyncEnumerable, nameof(Enumerable.AsEnumerable),
        nameof(Enumerable.OfType), nameof(Enumerable.Cast), nameof(Enumerable.TakeWhile), nameof(Enumerable.SkipWhile),
        TakeLastMethod, SkipLastMethod, nameof(Enumerable.DefaultIfEmpty),
    };

    private static readonly HashSet<string> s_primaryOrdering = new(StringComparer.Ordinal)
    {
        OrderMember, OrderDescendingMember, nameof(Queryable.OrderBy), nameof(Queryable.OrderByDescending),
        nameof(Enumerable.Reverse),
    };

    private static readonly HashSet<string> s_orderingExtrema = new(StringComparer.Ordinal)
    {
        nameof(Enumerable.Min), nameof(Enumerable.Max), MinByMember, MaxByMember, MinAsyncMember, MaxAsyncMember,
        MinByAsyncMember, MaxByAsyncMember,
    };

    private static readonly HashSet<string> s_predicateElementReaders = new(StringComparer.Ordinal)
    {
        nameof(Enumerable.Count), nameof(Enumerable.LongCount), nameof(Enumerable.Any), CountAsyncMember,
        LongCountAsyncMember, AnyAsyncMember,
    };

    private static readonly HashSet<string> s_singleAdvanceOperators = new(StringComparer.Ordinal)
    {
        nameof(Enumerable.Any), AnyAsyncMember, nameof(Enumerable.First), FirstAsyncMember,
        nameof(Enumerable.FirstOrDefault), FirstOrDefaultAsyncMember, nameof(System.Collections.IEnumerator.MoveNext),
        MoveNextAsyncMethod,
    };

    private static readonly HashSet<string> s_deferredElementReaders = new(StringComparer.Ordinal)
    {
        nameof(Enumerable.Where), nameof(Enumerable.TakeWhile), nameof(Enumerable.SkipWhile), nameof(Enumerable.Distinct),
        QueryMemberNames.DistinctBy, nameof(Enumerable.Union), QueryMemberNames.UnionBy, nameof(Enumerable.Intersect),
        IntersectByMethod, nameof(Enumerable.Except), ExceptByMethod,
    };

    private static readonly HashSet<string> s_defaultEqualityOperators = new(StringComparer.Ordinal)
    {
        nameof(Enumerable.Distinct), nameof(Enumerable.Union), nameof(Enumerable.Intersect), nameof(Enumerable.Except),
        QueryMemberNames.ToHashSet, QueryMemberNames.ToHashSetAsync, nameof(Enumerable.Contains),
        QueryMemberNames.ContainsAsync, nameof(Enumerable.SequenceEqual), SequenceEqualAsyncMethod,
    };

    private static readonly HashSet<string> s_eagerSequenceOperators = new(s_sequenceMaterializers, StringComparer.Ordinal)
    {
        nameof(Enumerable.Aggregate), nameof(Enumerable.All), nameof(Enumerable.Any), nameof(Enumerable.Average),
        nameof(Enumerable.Contains), nameof(Enumerable.Count), CountAsyncMember, nameof(Enumerable.LongCount),
        LongCountAsyncMember, nameof(Enumerable.Max), MaxAsyncMember, nameof(Enumerable.Min), MinAsyncMember,
        nameof(Enumerable.Sum), nameof(Enumerable.ToDictionary), QueryMemberNames.ToDictionaryAsync,
        nameof(Enumerable.ToLookup),
    };

    private static readonly HashSet<string> s_collectionCallbackOperators = new(StringComparer.Ordinal)
    {
        nameof(System.Threading.Tasks.Parallel.ForEach), nameof(List<>.Exists), nameof(Array.Find), nameof(Array.FindAll),
        nameof(Array.FindIndex), nameof(List<>.FindLast), nameof(Array.FindLastIndex), nameof(Array.TrueForAll),
        nameof(List<>.RemoveAll), nameof(Array.ConvertAll), nameof(Array.Sort), nameof(Array.BinarySearch),
    };

    private static readonly HashSet<string> s_eagerSetOperators = new(StringComparer.Ordinal)
    {
        nameof(HashSet<>.UnionWith), nameof(HashSet<>.IntersectWith), nameof(HashSet<>.ExceptWith),
        nameof(HashSet<>.SymmetricExceptWith), nameof(HashSet<>.IsSubsetOf), nameof(HashSet<>.IsProperSubsetOf),
        nameof(HashSet<>.IsSupersetOf), nameof(HashSet<>.IsProperSupersetOf), nameof(HashSet<>.Overlaps),
        nameof(HashSet<>.SetEquals),
    };

    private static readonly HashSet<string> s_storedComparerOperators = new(StringComparer.Ordinal)
    {
        nameof(List<>.Add), nameof(System.Collections.Concurrent.ConcurrentDictionary<,>.TryAdd),
        nameof(Enumerable.Contains), nameof(Dictionary<,>.ContainsKey), nameof(Dictionary<,>.TryGetValue),
        nameof(List<>.Remove),
    };


    private bool IsLinq(INamedTypeSymbol type) => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.Enumerable))
        || IsQueryable(type) || IsAsyncLinq(type);

    private bool IsQueryable(INamedTypeSymbol type) => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.Queryable));

    private bool IsAsyncLinq(INamedTypeSymbol type) => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.AsyncEnumerable));

    private bool IsRepeat(IMethodSymbol method) => method.IsStatic && method.Name == nameof(Enumerable.Repeat) && method.Parameters.Length == 2
        && (PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.Enumerable)) || IsAsyncLinq(method.ContainingType));

    private static int? RepeatCount(InvocationTarget call) => PersistenceOperations.IntConstant(call.Argument(QueryParameterNames.Count)!.Value);

    internal bool IsAsyncSequenceTerminal(IMethodSymbol method) =>
        (IsAsyncLinq(method.ContainingType) || IsEfAsyncAction(method) || IsKeyedMaterialization(method))
        && method.ReturnType is INamedTypeSymbol result && IsAwaitable(result);

    internal IArgumentOperation? Selector(InvocationTarget call) => call.Method.Name switch
    {
        nameof(Enumerable.Select) when IsLinq(call.Method.ContainingType) => call.Argument(SelectorParameter),
        nameof(Array.ConvertAll) when IsCollectionConversion(call.Method) => call.Argument(ConverterParameter),
        _ => null
    };

    internal bool IsCollectionConversion(IMethodSymbol method) => method.Name == nameof(Array.ConvertAll)
        && (method.ContainingType.SpecialType == SpecialType.System_Array || IsList(method.ContainingType));

    internal bool IsDeferredProjection(IMethodSymbol method) => IsLinq(method.ContainingType)
        && (method.Name is nameof(Enumerable.Select) or nameof(Enumerable.SelectMany) || (method.Name is nameof(Enumerable.Zip) or nameof(string.Join) or nameof(Enumerable.GroupJoin)
            && method.Parameters.Any(parameter => parameter.Name == ResultSelectorParameter)));

    internal bool IsFlatteningProjection(IMethodSymbol method) => method.Name == nameof(Enumerable.SelectMany) && IsLinq(method.ContainingType);

    private static bool IsLinqOrdering(string name) => s_primaryOrdering.Contains(name) || name is nameof(Queryable.ThenBy) or nameof(Queryable.ThenByDescending);

    private static bool IsOrderingExtremum(string name) => s_orderingExtrema.Contains(name);

    internal IArgumentOperation? OrderingSelector(InvocationTarget call) => IsLinq(call.Method.ContainingType)
        && (IsLinqOrdering(call.Method.Name) || IsOrderingExtremum(call.Method.Name)) ? call.Argument(QueryParameterNames.KeySelector) : null;

    private static bool IsDeduplication(string name) => name is nameof(Enumerable.Distinct) or QueryMemberNames.DistinctBy;

    private static bool IsElementOperator(IMethodSymbol method) => s_elementOperators.Contains(method.Name)
        || (method.Name is nameof(Enumerable.Min) or MinAsyncMember or nameof(Enumerable.Max) or MaxAsyncMember
            && method.Parameters.All(parameter => parameter.Name != SelectorParameter && parameter.Type.TypeKind != TypeKind.Delegate));


    private bool IsDeferredLinqSequence(IMethodSymbol method)
    {
        var definition = method.OriginalDefinition;
        return IsLinq(definition.ContainingType) && IsLinqSequence(definition.ReturnType)
            && definition.Parameters.FirstOrDefault() is { } source && IsLinqSequence(source.Type);
    }

    internal bool HasDeferredSecondarySources(IMethodSymbol method) => IsDeferredLinqSequence(method)
        && method.OriginalDefinition.Parameters.Skip(1).Any(parameter => IsLinqSequence(parameter.Type));

    internal ImmutableArray<IArgumentOperation> DeferredSecondarySources(InvocationTarget call) => HasDeferredSecondarySources(call.Method)
        ? [.. call.Operation.Arguments.Where(argument => call.Parameter(argument) is { Ordinal: > 0 } parameter
            && IsLinqSequence(parameter.OriginalDefinition.Type))]
        : [];

    private bool IsLinqSequence(ITypeSymbol type) => type.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.IAsyncEnumerable))
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.IQueryable))
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.IOrderedEnumerable))
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.IOrderedQueryable));

    private bool IsSetFilter(IMethodSymbol method) => method.Name is nameof(Enumerable.Except) or ExceptByMethod or nameof(Enumerable.Intersect) or IntersectByMethod
        && IsLinq(method.ContainingType);
}
