using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private const string ItemsMember = "Items";
    private const string ListMember = "List";
    private const string NextMember = "Next";
    private const string PreviousMember = "Previous";
    private const string SpanMember = "Span";
    private const string ValueOrDefaultMember = "ValueOrDefault";
    private const string ValueRefMember = "ValueRef";
    private const string ValuesMember = "Values";
    private const string ResultValueProperty = "Value";

    private bool IsEnumerator(INamedTypeSymbol type)
    {
        return PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.IEnumerator))
            || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.GenericIEnumerator))
            || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.IAsyncEnumerator))
            || IsSpan(type.ContainingType)
            || PersistenceSymbols.IsDefinition(type.ContainingType, module.Type(ConfiguredAsyncEnumerable));
    }

    private bool IsCollectionIndexer(IPropertySymbol property)
    {
        var owner = property.ContainingType.OriginalDefinition;
        return property.IsIndexer && (owner.SpecialType is SpecialType.System_Collections_Generic_IList_T
            or SpecialType.System_Collections_Generic_IReadOnlyList_T
            || IsNonGenericList(owner)
            || IsSpan(owner)
            || IsArraySegment(owner)
            || IsImmutableArray(owner)
            || PersistenceSymbols.IsDefinition(owner, module.Type(QueryMetadataNames.List))
            || IsDictionary(owner)
            || IsReadOnlyCollection(owner));
    }

    private bool IsValueProperty(IPropertySymbol property)
    {
        var owner = property.ContainingType;
        return IsIterationMember(property)
            || IsLinkedListNodeValue(property)
            || (property.Name is nameof(Enumerable.First) or nameof(Enumerable.Last) && IsLinkedList(owner))
            || (property.Name is NextMember or PreviousMember or ListMember && IsLinkedListNode(owner))
            || (property.Name == SpanMember && IsMemory(owner))
            || (property.Name == nameof(ArraySegment<>.Array) && IsArraySegment(owner))
            || (property.Name == nameof(Nullable<>.Value) && PersistenceSymbols.IsNullable(owner))
            || (property.Name == nameof(KeyValuePair<,>.Value) && PersistenceSymbols.IsDefinition(owner, module.Type(KeyValuePairType)))
            || (property.Name == ValuesMember && IsDictionary(owner))
            || (property.IsIndexer && IsLookup(owner))
            || (property.Name is ResultValueProperty or ValueOrDefaultMember && PersistenceSymbols.IsDefinition(owner, module.Type(PersistenceMetadataNames.GenericResult)))
            || (property.Name == ItemsMember && ReadQueries.IsPage(owner, module))
            || IsTaskResult(property);
    }

    internal bool IsLinkedListNodeValue(IPropertySymbol property) => property.Name is nameof(LinkedListNode<>.Value) or ValueRefMember && IsLinkedListNode(property.ContainingType);

    private bool IsIterationMember(ISymbol member)
    {
        if (member.Name is not (nameof(System.Collections.IEnumerable.GetEnumerator) or QueryMemberNames.GetAsyncEnumerator or nameof(System.Collections.IEnumerator.Current)))
        {
            return false;
        }

        var type = member.ContainingType;
        return type.ContainingNamespace.ToDisplayString() is QueryMetadataNames.CollectionsNamespace or QueryMetadataNames.GenericCollectionsNamespace
            || IsReadOnlyCollection(type) || IsArraySegment(type) || IsArraySegment(type.ContainingType)
            || IsSpan(type) || IsSpan(type.ContainingType)
            || IsImmutableArray(type) || IsImmutableArray(type.ContainingType)
            || PersistenceSymbols.IsDefinition(type, module.Type(ConfiguredAsyncEnumerable))
            || PersistenceSymbols.IsDefinition(type.ContainingType, module.Type(ConfiguredAsyncEnumerable));
    }

    internal bool IsSpanEnumeratorCurrent(IPropertySymbol property) =>
        property.Name == nameof(System.Collections.IEnumerator.Current) && IsSpan(property.ContainingType.ContainingType);
}
