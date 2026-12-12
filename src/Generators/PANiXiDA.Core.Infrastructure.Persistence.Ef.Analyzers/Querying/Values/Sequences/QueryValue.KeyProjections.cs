using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private const string ToLookupAsyncMember = "ToLookupAsync";
    private const string AggregateByMember = "AggregateBy";
    private const string CountByMember = "CountBy";

    internal bool IsKeyProjection(IPropertySymbol property)
    {
        var owner = property.ContainingType;
        return (property.Name == nameof(Dictionary<,>.Keys) && IsDictionary(owner)) || (property.Name == nameof(System.Collections.Generic.KeyValuePair<,>.Key)
            && (PersistenceSymbols.IsDefinition(owner, module.Type(KeyValuePairType))
                || PersistenceSymbols.IsDefinition(owner, module.Type(QueryMetadataNames.IGrouping))));
    }

    internal void CaptureKeyProjection(IPropertyReferenceOperation property, IOperation owner, QueryState state)
    {
        var origins = InputOrigins(owner, state);
        if (property.Property.Name == nameof(System.Collections.Generic.KeyValuePair<,>.Key))
        {
            origins = [.. origins.SelectMany(origin => origin is IInvocationOperation call && IsCollectionElementOperator(call.TargetMethod)
                && new InvocationTarget(call).Source is { } collection ? InputOrigins(collection, state) : [origin])];
        }

        state.Assign(property, QueryGuarantees.None, origins);
    }

    internal static QueryGuarantees KeyEvidence(IEnumerable<IOperation> collections, QueryState state) =>
        collections.Select(collection => state.Get(new KeyedCollectionKeys(collection))).DefaultIfEmpty(QueryGuarantees.None)
            .Aggregate((left, right) => left & right) & QueryGuarantees.Mapped;

    internal static IEnumerable<IOperation> KeyOrigins(IEnumerable<IOperation> collections, QueryState state) =>
        collections.SelectMany(collection => state.GetOrigins(new KeyedCollectionKeys(collection)));

    internal IArgumentOperation? PairKey(IOperation element) => PairArgument(element, 0);

    internal IArgumentOperation? PairValue(IOperation element) => PairArgument(element, 1);

    private IArgumentOperation? PairArgument(IOperation element, int ordinal)
    {
        if (element is IObjectCreationOperation creation)
        {
            return creation.Constructor is { Parameters.Length: 2 } constructor
                && PersistenceSymbols.IsDefinition(creation.Type, module.Type(KeyValuePairType))
                ? creation.Arguments.FirstOrDefault(argument => PersistenceSymbols.Equal(argument.Parameter, constructor.Parameters[ordinal])) : null;
        }

        return element is IInvocationOperation { TargetMethod: { Name: nameof(Comparer<>.Create), IsStatic: true } } call
            && PersistenceSymbols.IsDefinition(call.TargetMethod.ContainingType, module.Type(QueryMetadataNames.KeyValuePair))
            ? new InvocationTarget(call).Argument(ordinal) : null;
    }

    internal bool IsKeyedMaterialization(IMethodSymbol method) => method.Name switch
    {
        nameof(Enumerable.ToDictionary) or nameof(Enumerable.ToLookup) => PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.Enumerable)),
        QueryMemberNames.ToDictionaryAsync => IsAsyncLinq(method.ContainingType)
            || PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(EfQueryableExtensions)),
        ToLookupAsyncMember => IsAsyncLinq(method.ContainingType),
        _ => false
    };

    internal bool IsDeferredGrouping(IMethodSymbol method) => method.Name == nameof(Enumerable.GroupBy)
        && (PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.Enumerable)) || IsAsyncLinq(method.ContainingType));

    internal bool IsKeyedAggregate(IMethodSymbol method) => IsLinq(method.ContainingType) && method.Name == AggregateByMember;

    internal ITypeSymbol? KeyedEqualityType(InvocationTarget call)
    {
        var method = call.Method;
        if (!(IsKeyedMaterialization(method) || IsDeferredGrouping(method) || IsKeyedSequenceOperator(method)) || method.TypeArguments.Length < 2)
        {
            return null;
        }

        var keyIndex = call.Argument(QueryParameterNames.KeySelector) is null ? 0 : 1;
        return method.TypeArguments[keyIndex];
    }

    private bool IsKeyedSequenceOperator(IMethodSymbol method) => IsLinq(method.ContainingType)
        && method.Name is QueryMemberNames.DistinctBy or QueryMemberNames.UnionBy or IntersectByMethod or ExceptByMethod
            or AggregateByMember or CountByMember;

    internal IArgumentOperation? KeyedSetSecondaryKeys(InvocationTarget call) => IsKeyedSequenceOperator(call.Method)
        && call.Method.Name is IntersectByMethod or ExceptByMethod ? call.SecondInput : null;
}
