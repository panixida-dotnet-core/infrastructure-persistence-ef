using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private const string FailureMember = "Failure";
    private const string SuccessMember = "Success";
    private const string WaitAsyncMember = "WaitAsync";

    private QueryGuarantees Invocation(InvocationTarget call, QueryState state)
    {
        var method = call.Method;
        if (IsRepeat(method))
        {
            return RepeatCount(call) is <= 0 ? QueryGuarantees.Both : Evaluate(call.Argument(QueryParameterNames.Element), state) & QueryGuarantees.Mapped;
        }

        if (IsChunk(method) || IsTupleIndex(method) || IsImmutableArrayMaterializer(method))
        {
            return InputEvidence(call.Source, state);
        }

        return RepositoryInvocationEvidence(call, state) ?? CollectionInvocationEvidence(call, state)
            ?? CapturedInvocationEvidence(call, state) ?? WrappedResultEvidence(call, state);
    }

    private QueryGuarantees? CapturedInvocationEvidence(InvocationTarget call, QueryState state)
    {
        var method = call.Method;
        if (Selector(call) is not null || IsDeferredProjection(method) || IsKeyedMaterialization(method) || IsDeferredGrouping(method))
        {
            return state.Get(call.Operation);
        }

        if (method.IsGenericMethod && IsWhenAll(method))
        {
            return InputEvidence(call.Source, state) & QueryGuarantees.Mapped;
        }

        if (HasTaskCallbackResult(method) || IsSupportedAggregate(method))
        {
            return state.Get(call.Operation);
        }

        return IsPassThrough(method) || IsIterationMember(method) ? PropagatedInvocationEvidence(call, state) : null;
    }

    private QueryGuarantees PropagatedInvocationEvidence(InvocationTarget call, QueryState state)
    {
        var method = call.Method;
        var name = method.Name;
        var source = InputEvidence(call.Source, state);
        var searchesForElement = name is nameof(Array.Find) or nameof(List<>.FindLast) && IsCollectionSearch(method);
        var readsElement = IsElementOperator(method) && ChunkRetrievalSource(call, state) is null;
        if (searchesForElement || IsArrayElementRead(method) || readsElement
            || s_primaryOrdering.Contains(name) || IsDeduplication(name) || name is QueryMemberNames.ToHashSet or QueryMemberNames.ToHashSetAsync)
        {
            source &= QueryGuarantees.Mapped;
        }

        var fallback = call.Argument(DefaultValueParameter);
        var implicitDefault = searchesForElement ? method.ReturnType : DefaultElementType(method);
        if (fallback is null && HasUnmappedDefault(implicitDefault))
        {
            return source & QueryGuarantees.Sorted;
        }

        return fallback is null ? source : source & Evaluate(fallback, state);
    }

    private QueryGuarantees WrappedResultEvidence(InvocationTarget call, QueryState state)
    {
        var type = call.Method.ContainingType;
        var name = call.Method.Name;
        if (ReadQueries.IsPage(type, module) && name == nameof(Comparer<>.Create))
        {
            return Evaluate(call.Argument(QueryParameterNames.Items), state);
        }

        if (PersistenceSymbols.IsDefinition(type, module.Type(PersistenceMetadataNames.Result)))
        {
            return name switch
            {
                SuccessMember => InputEvidence(call.Source, state),
                FailureMember => QueryGuarantees.Both,
                _ => QueryGuarantees.None
            };
        }

        if (name == nameof(System.Linq.Expressions.Expression.Empty) && (ReadQueries.IsPage(type, module)
            || type.SpecialType == SpecialType.System_Array
            || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.Enumerable))))
        {
            return QueryGuarantees.Both;
        }

        return QueryGuarantees.None;
    }

    private IOperation? AliasedSource(InvocationTarget call)
    {
        if (PaginationSource(call) is { } pageQuery)
        {
            return pageQuery;
        }

        var method = call.Method;
        var owner = method.ContainingType;
        if (ReadQueries.IsPage(owner, module) && method.Name == nameof(Comparer<>.Create))
        {
            return call.Argument(QueryParameterNames.Items);
        }

        return IsEfQueryOption(method) || IsAsyncSequenceWrapper(method) || IsReadOnlyWrapper(method) || IsStorageView(method)
            || IsAwaiterAccess(method) || IsReinterpretedStorage(method)
            || IsIterationMember(method)
            || (IsCollectionElementOperator(method) && ReturnsGrouping(method.ReturnType))
            || (IsPassThrough(method) && (s_deferredOperators.Contains(method.Name) || IsLinqOrdering(method.Name) || IsDeduplication(method.Name)
                || method.Name is nameof(System.Threading.Tasks.Task.ConfigureAwait) or QueryMemberNames.AsTask or nameof(System.Threading.Tasks.Task.FromResult) or WaitAsyncMember))
            || (method.Name == SuccessMember && PersistenceSymbols.IsDefinition(owner, module.Type(PersistenceMetadataNames.Result)))
            || (method.Name == PersistenceMemberNames.ProjectTo && MatchesMapper(owner, method))
            || (method.Name == PersistenceMemberNames.ApplySorting && MatchesSorter(owner, method))
            ? call.Source : null;
    }

    private bool ReturnsGrouping(ITypeSymbol type) => IsGrouping(type is INamedTypeSymbol { TypeArguments.Length: 1 } awaited && IsAwaitable(awaited)
        ? awaited.TypeArguments[0] : type);

    private bool IsGrouping(ITypeSymbol type) => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.IGrouping));

    private static bool HasUnmappedDefault(ITypeSymbol? type) => type is { IsValueType: true } && !PersistenceSymbols.IsNullable(type);

    private bool IsPassThrough(IMethodSymbol method)
    {
        var type = method.ContainingType;
        var name = method.Name;
        if (IsAwaiterAccess(method))
        {
            return true;
        }

        if (IsAwaitable(type))
        {
            return name is nameof(System.Threading.Tasks.Task.FromResult) or nameof(System.Threading.Tasks.Task.ConfigureAwait) or QueryMemberNames.AsTask or WaitAsyncMember;
        }

        if (IsLinq(type))
        {
            return s_sequenceOperators.Contains(name) || IsElementOperator(method) || IsLinqOrdering(name) || IsDeduplication(name);
        }

        return IsEfQueryOption(method) || IsAsyncSequenceWrapper(method) || IsReadOnlyWrapper(method) || IsStorageView(method)
            || IsCollectionSearch(method) || IsArrayElementRead(method) || IsCollectionCopy(method)
            || ((s_sequenceOperators.Contains(name) || IsElementOperator(method))
                && PersistenceSymbols.IsDefinition(type, module.Type(EfQueryableExtensions)));
    }

    private IArgumentOperation? AdditionalInput(InvocationTarget call)
    {
        return call.Method.Name is nameof(string.Concat) or nameof(Enumerable.Union) or QueryMemberNames.UnionBy or nameof(Enumerable.Append) or nameof(Enumerable.Prepend) && IsLinq(call.Method.ContainingType)
            ? call.SecondInput : null;
    }
}
