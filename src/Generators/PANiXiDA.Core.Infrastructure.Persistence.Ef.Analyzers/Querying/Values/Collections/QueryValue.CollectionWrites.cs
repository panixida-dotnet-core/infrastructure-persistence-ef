using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private const string TryCopyToMember = "TryCopyTo";
    private const string ValueParameter = "value";

    internal (IArgumentOperation? Element, IArgumentOperation? Sequence) WrittenElements(InvocationTarget call)
    {
        var method = call.Method;
        if (IsDictionaryInsertion(method))
        {
            return (call.Argument(1), null);
        }

        if (IsQueueStackInsertion(method))
        {
            return (call.Argument(0), null);
        }

        if (IsLinkedListInsertion(method))
        {
            return (call.Argument(method.Parameters.Length - 1), null);
        }

        return WrittenCollectionElements(call, method.ContainingType);
    }

    private (IArgumentOperation? Element, IArgumentOperation? Sequence) WrittenCollectionElements(InvocationTarget call, INamedTypeSymbol owner)
    {
        var method = call.Method;
        if (method.Name == nameof(List<>.Add) && method.Parameters.Length == 1 && (IsList(owner) || IsSet(owner) || IsNonGenericList(owner)
            || PersistenceSymbols.IsDefinition(owner, module.Type(QueryMetadataNames.GenericICollection))))
        {
            return (call.Argument(0), null);
        }

        if (method.Name == nameof(List<>.Insert) && (IsList(owner) || IsNonGenericList(owner)
            || PersistenceSymbols.IsDefinition(owner, module.Type(QueryMetadataNames.GenericIList))))
        {
            return (call.Argument(1), null);
        }

        if (IsListRangeInsertion(method))
        {
            return (null, call.Argument(QueryParameterNames.Collection));
        }

        if (method.Name is nameof(HashSet<>.UnionWith) or nameof(HashSet<>.SymmetricExceptWith) && IsSet(owner))
        {
            return (null, call.Argument(QueryParameterNames.Other));
        }

        if ((method.Name == nameof(Array.SetValue) && owner.SpecialType == SpecialType.System_Array) || (method.Name == QueryMemberNames.Fill && IsWritableSpan(owner)))
        {
            return (call.Argument(ValueParameter), null);
        }

        return default;
    }

    internal bool IsQueueStackInsertion(IMethodSymbol method) => method.Parameters.Length == 1 && method.Name switch
    {
        nameof(Queue<>.Enqueue) => IsQueue(method.ContainingType),
        nameof(Stack<>.Push) => IsStack(method.ContainingType),
        _ => false
    };

    internal bool IsLinkedListInsertion(IMethodSymbol method) => !method.IsStatic && IsLinkedList(method.ContainingType)
        && method.Name is nameof(LinkedList<>.AddFirst) or nameof(LinkedList<>.AddLast) or nameof(LinkedList<>.AddBefore) or nameof(LinkedList<>.AddAfter);

    private bool IsLinkedListNodeResult(IMethodSymbol method) => IsLinkedList(method.ContainingType) && IsLinkedListNode(method.ReturnType);

    internal IArgumentOperation? WrittenDictionaryKey(InvocationTarget call) => IsDictionaryInsertion(call.Method) ? call.Argument(0) : null;

    private bool IsDictionaryInsertion(IMethodSymbol method) =>
        method.Name is nameof(List<>.Add) or nameof(System.Collections.Concurrent.ConcurrentDictionary<,>.TryAdd) && method.Parameters.Length == 2 && IsDictionary(method.ContainingType);

    internal bool CopiesToCollection(IMethodSymbol method)
    {
        var type = method.ContainingType;
        if (method.Name is nameof(List<>.CopyTo) or TryCopyToMember && (IsStorageViewType(type) || IsMemoryExtension(method)))
        {
            return true;
        }

        return !method.IsStatic && method.Name == nameof(List<>.CopyTo)
            && (type.SpecialType == SpecialType.System_Array
                || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.GenericImmutableArray))
                || type.AllInterfaces.Prepend(type).Any(contract =>
                    contract.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_ICollection_T
                    || PersistenceSymbols.IsDefinition(contract, module.Type(QueryMetadataNames.ICollection))));
    }

    internal bool IsCopyDestination(IMethodSymbol method, IParameterSymbol? parameter) =>
        parameter is not null && (!IsMemoryExtension(method) || parameter.Ordinal == 1)
        && (parameter.Type is IArrayTypeSymbol or { SpecialType: SpecialType.System_Array } || IsWritableView(parameter.Type));
}
