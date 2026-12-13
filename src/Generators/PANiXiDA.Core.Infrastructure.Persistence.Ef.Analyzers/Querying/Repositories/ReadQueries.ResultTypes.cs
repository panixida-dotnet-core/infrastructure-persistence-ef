using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Modules;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal static partial class ReadQueries
{
    internal static (ITypeSymbol Model, ITypeSymbol? SortModel)? ResultModel(ITypeSymbol type, PersistenceModule module)
    {
        var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var collection = false;
        while (seen.Add(type))
        {
            if (IsReadModel(type, module))
            {
                return (type, collection ? type : null);
            }

            var (content, isCollection, isNullable) = ResultContent(type, module);
            if (content is null)
            {
                break;
            }

            if (collection && isNullable && IsReadModel(content, module))
            {
                return (content, type);
            }

            type = content;
            collection |= isCollection;
        }

        return null;
    }

    private static (ITypeSymbol? Type, bool Collection, bool Nullable) ResultContent(ITypeSymbol type, PersistenceModule module)
    {
        if (type is IArrayTypeSymbol array)
        {
            return (array.ElementType, true, false);
        }

        if (type is not INamedTypeSymbol named || type.SpecialType == SpecialType.System_String)
        {
            return default;
        }

        if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
        {
            return (named.TypeArguments[0], false, true);
        }

        if (IsWrapper(named, module))
        {
            return (named.TypeArguments[0], false, false);
        }

        return (CollectionElement(named, module), true, false);
    }

    private static ITypeSymbol? CollectionElement(INamedTypeSymbol type, PersistenceModule module)
    {
        if (IsPage(type, module))
        {
            return type.TypeArguments[0];
        }

        var elements = type.AllInterfaces.Prepend(type).Where(contract =>
            contract.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T
            || PersistenceSymbols.IsDefinition(contract, module.Type(QueryMetadataNames.IAsyncEnumerable)))
            .Select(contract => contract.TypeArguments[0]).Distinct<ITypeSymbol>(SymbolEqualityComparer.Default).ToArray();
        return elements.Length == 1 ? elements[0] : null;
    }

    private static bool IsReadModel(ITypeSymbol type, PersistenceModule module) =>
        PersistenceSymbols.IsDefinition(type, module.Type(PersistenceMetadataNames.ReadModel))
        || module.Contracts(type, PersistenceMetadataNames.ReadModel).Any();

    private static bool IsWrapper(INamedTypeSymbol type, PersistenceModule module) =>
        PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.GenericTask))
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.GenericValueTask))
        || PersistenceSymbols.IsDefinition(type, module.Type(PersistenceMetadataNames.GenericResult));
}
