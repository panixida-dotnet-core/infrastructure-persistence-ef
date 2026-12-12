using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private const string AsReadOnlyMember = "AsReadOnly";
    private const string CloneMember = "Clone";
    private const string GetSubArrayMember = "GetSubArray";
    private const string WithCancellationMember = "WithCancellation";

    private QueryGuarantees? CollectionInvocationEvidence(InvocationTarget call, QueryState state)
    {
        var method = call.Method;
        if (AdditionalInput(call) is { } other)
        {
            return InputEvidence(call.Source, state) & Evaluate(other, state) & QueryGuarantees.Mapped;
        }

        if (IsSetFilter(method) || IsQueueStackElementOperator(method) || IsLinkedListNodeResult(method))
        {
            return InputEvidence(call.Source, state) & QueryGuarantees.Mapped;
        }

        if (IsDictionaryRead(method))
        {
            var fallback = call.Argument(DefaultValueParameter);
            var fallbackEvidence = fallback is not null ? Evaluate(fallback, state) : DefaultEvidence(method.ReturnType);
            return InputEvidence(call.Source, state) & fallbackEvidence & QueryGuarantees.Mapped;
        }

        if (TracksDictionaryResult(call))
        {
            return state.Get(call.Operation);
        }

        if (ReferencedCollection(call) is { } referenced)
        {
            return InputEvidence(referenced, state) & QueryGuarantees.Mapped;
        }

        return null;
    }

    private bool IsCollectionSearch(IMethodSymbol method) => method.Name is nameof(Array.Find) or nameof(List<>.FindLast) or nameof(Array.FindAll)
        && (method.ContainingType.SpecialType == SpecialType.System_Array || IsList(method.ContainingType));

    private bool IsCollectionElementOperator(IMethodSymbol method) =>
        (IsElementOperator(method) && IsLinq(method.ContainingType))
        || (method.Name is nameof(Array.Find) or nameof(List<>.FindLast) && IsCollectionSearch(method)) || IsArrayElementRead(method)
        || IsQueueStackElementOperator(method) || IsDictionaryRead(method);

    private bool IsQueueStackElementOperator(IMethodSymbol method) => method.Parameters.Length == 0 && method.Name switch
    {
        nameof(Queue<>.Peek) => IsQueue(method.ContainingType) || IsStack(method.ContainingType),
        nameof(Queue<>.Dequeue) => IsQueue(method.ContainingType),
        nameof(Stack<>.Pop) => IsStack(method.ContainingType),
        _ => false
    };

    internal bool CanRepresentElement(ITypeSymbol? type)
    {
        var element = sortModel ?? model;
        return PersistenceSymbols.Equal(type, element)
            || (type is { IsReferenceType: true } && element.IsReferenceType
                && module.Compilation.ClassifyCommonConversion(element, type).IsReference);
    }

    internal bool HasReferenceElements => (sortModel ?? model).IsReferenceType;

    internal bool IsArraySlice(IArrayElementReferenceOperation element) => element.Indices.Length == 1
        && PersistenceSymbols.IsDefinition(element.Indices[0].Type, module.Type(QueryMetadataNames.Range));

    internal bool IsCollectionType(ITypeSymbol? type) => type is IArrayTypeSymbol or { SpecialType: SpecialType.System_Array } || IsStorageViewType(type)
        || (type is INamedTypeSymbol named && (IsLinqSequence(named) || named.AllInterfaces.Any(IsLinqSequence)));

    private bool IsCollectionCopy(IMethodSymbol method)
    {
        var type = method.ContainingType;
        return method.Name switch
        {
            nameof(List<>.GetRange) or QueryMemberNames.Slice => IsList(type),
            nameof(Array.FindAll) => IsCollectionSearch(method),
            nameof(Enumerable.ToArray) => IsList(type) || IsStorageViewType(type) || IsQueue(type) || IsStack(type),
            CloneMember => type.SpecialType == SpecialType.System_Array,
            GetSubArrayMember => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.RuntimeHelpers)),
            _ => false
        };
    }

    internal bool IsListSlice(IMethodSymbol method) => method.Name is nameof(List<>.GetRange) or QueryMemberNames.Slice && IsList(method.ContainingType);

    internal IOperation? CopiedCollectionSource(InvocationTarget call)
    {
        var method = call.Method;
        var owner = method.ContainingType;
        var materializes = s_sequenceMaterializers.Contains(method.Name)
            && (IsLinq(owner) || PersistenceSymbols.IsDefinition(owner, module.Type(EfQueryableExtensions)));
        return materializes || IsCollectionCopy(method) || IsImmutableArrayMaterializer(method)
            || (IsKeyedMaterialization(method) && call.Argument(QueryParameterNames.ElementSelector) is null)
            ? call.Source : null;
    }

    internal bool IsMaterializedCollection(ITypeSymbol? type)
    {
        if (type is INamedTypeSymbol { TypeArguments.Length: 1 } named && IsAwaitable(named))
        {
            type = named.TypeArguments[0];
        }

        return type is IArrayTypeSymbol || PersistenceSymbols.IsSpecialType(type, SpecialType.System_Array) || IsList(type) || IsImmutableArray(type)
            || IsSet(type) || IsDictionary(type) || IsLookup(type) || IsSequentialCollection(type)
            || IsReadOnlyCollection(type) || IsStorageViewType(type);
    }

    private static bool IsArrayElementRead(IMethodSymbol method) =>
        method is { Name: nameof(Array.GetValue), ContainingType.SpecialType: SpecialType.System_Array };

    private bool IsAsyncSequenceWrapper(IMethodSymbol method)
    {
        return method.Name is WithCancellationMember or nameof(System.Threading.Tasks.Task.ConfigureAwait)
            && (PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.TaskAsyncEnumerableExtensions))
                || PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(ConfiguredAsyncEnumerable)));
    }

    private bool IsReadOnlyWrapper(IMethodSymbol method)
    {
        return method.Name == AsReadOnlyMember && (method.ContainingType.SpecialType == SpecialType.System_Array
            || PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.List)));
    }

    private IArgumentOperation? BackingCollection(IObjectCreationOperation creation)
    {
        if (IsReadOnlyCollection(creation.Type) || IsLinkedListNode(creation.Type))
        {
            return creation.Arguments.FirstOrDefault();
        }

        return IsStorageViewType(creation.Type)
            ? creation.Arguments.FirstOrDefault(argument => argument.Parameter is { Ordinal: 0, Type: IArrayTypeSymbol }) : null;
    }

    private bool IsReadOnlyCollection(ITypeSymbol? type) =>
        PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.ReadOnlyCollection));

    private bool IsReadOnlyCollectionSearch(IMethodSymbol method) => !method.IsStatic && method.Parameters.Length == 1
        && (method.Name is nameof(Enumerable.Contains) or nameof(List<>.IndexOf)) && IsReadOnlyCollection(method.ContainingType);
}
