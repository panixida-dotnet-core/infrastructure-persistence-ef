using System.Collections.Immutable;

using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private bool IsList(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.List));

    private bool IsQueue(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.Queue));

    private bool IsStack(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.Stack));

    private bool IsLinkedList(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.LinkedList));

    private bool IsLinkedListNode(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.LinkedListNode));

    internal bool IsSequentialCollection(ITypeSymbol? type) => IsQueue(type) || IsStack(type) || IsLinkedList(type);

    private bool IsImmutableArray(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.GenericImmutableArray));

    private bool IsImmutableArrayMaterializer(IMethodSymbol method) =>
        method is { Name: nameof(System.Collections.Immutable.ImmutableArray.ToImmutableArray) or nameof(System.Collections.Immutable.ImmutableArray.CreateRange), IsStatic: true, TypeArguments.Length: 1, Parameters.Length: 1 }
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.ImmutableArray));

    internal bool IsSet(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.HashSet))
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.SortedSet))
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.ISet))
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.IReadOnlySet));

    internal bool IsDictionary(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.Dictionary))
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.SortedDictionary))
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.IDictionary))
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.IReadOnlyDictionary)) || IsConcurrentDictionary(type);

    private bool IsLookup(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.ILookup))
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.Lookup));

    internal bool IsNonGenericList(ITypeSymbol type) => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.IList));
}
