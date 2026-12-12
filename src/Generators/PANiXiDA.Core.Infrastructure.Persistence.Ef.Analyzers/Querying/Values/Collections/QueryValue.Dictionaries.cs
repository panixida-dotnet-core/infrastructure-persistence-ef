using System.Collections.Concurrent;
using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private const string AddValueFactoryParameter = "addValueFactory";
    private const string DictionaryParameter = "dictionary";
    private const string GetValueOrDefaultMember = "GetValueOrDefault";
    private const string GetValueRefOrNullRefMember = "GetValueRefOrNullRef";
    private const string UpdateValueFactoryParameter = "updateValueFactory";

    private bool TracksDictionaryResult(InvocationTarget call) =>
        ReferencedDictionary(call) is not null || ReturnsConcurrentDictionaryValue(call.Method);

    private bool ReturnsConcurrentDictionaryValue(IMethodSymbol method) =>
        method.Name is nameof(ConcurrentDictionary<,>.GetOrAdd) or nameof(ConcurrentDictionary<,>.AddOrUpdate)
        && IsConcurrentDictionary(method.ContainingType);

    internal bool IsConcurrentDictionary(ITypeSymbol? type) =>
        PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.ConcurrentDictionary));

    internal ITypeSymbol? ConcurrentDictionaryKeyComparerContract(ITypeSymbol type) =>
        ConstructContract(EqualityComparerContract, ResolveTypeParameter(((INamedTypeSymbol)type).TypeArguments[0]));

    internal (IArgumentOperation? Add, IArgumentOperation? Update)? ConcurrentDictionaryFactories(InvocationTarget call)
    {
        var method = call.Method;
        if (!ReturnsConcurrentDictionaryValue(method))
        {
            return null;
        }

        if (method.Name == nameof(ConcurrentDictionary<,>.AddOrUpdate))
        {
            return (call.Argument(AddValueFactoryParameter), call.Argument(UpdateValueFactoryParameter));
        }

        return call.Argument(QueryParameterNames.ValueFactory) is { } add ? (add, null) : null;
    }

    internal IArgumentOperation? ReferencedDictionary(InvocationTarget call) => call.Method is
    {
        ReturnsByRef: true, TypeArguments.Length: 2,
        Name: GetValueRefOrNullRefMember or QueryMemberNames.GetValueRefOrAddDefault
    }
        && PersistenceSymbols.IsDefinition(call.Method.ContainingType, module.Type(CollectionsMarshal)) ? call.Argument(DictionaryParameter) : null;

    internal bool IsEnumerableToDictionary(IMethodSymbol method) => method.IsStatic && method.Name == nameof(Enumerable.ToDictionary) && method.Arity is 2 or 3
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.Enumerable));

    internal bool DictionarySkipsEmptySource(IMethodSymbol method) => IsEnumerableToDictionary(method) && !CopiesDictionaryPairs(method);

    private bool CopiesDictionaryPairs(IMethodSymbol method) => method.Parameters.All(parameter => parameter.Name != QueryParameterNames.KeySelector)
        && PersistenceSymbols.IsDefinition(DictionarySourceElement(method), module.Type(KeyValuePairType));

    private static ITypeSymbol DictionarySourceElement(IMethodSymbol method)
    {
        var source = (INamedTypeSymbol)method.Parameters[0].Type;
        var enumerable = source.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T ? source
            : source.AllInterfaces.Single(contract => contract.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T);
        return enumerable.TypeArguments[0];
    }

    private bool IsDictionaryExtension(IMethodSymbol method) =>
        PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.CollectionExtensions));

    private bool IsDictionaryRead(IMethodSymbol method) => method.Name == GetValueOrDefaultMember && IsDictionaryExtension(method);

    private bool IsCollectionLookup(IMethodSymbol method)
    {
        var dictionaryExtension = IsDictionaryExtension(method);
        if ((method.IsStatic && !dictionaryExtension) || method.Parameters.LastOrDefault() is not { RefKind: RefKind.Out } result
            || HasUnmappedDefault(result.Type))
        {
            return false;
        }

        var owner = method.ContainingType;
        return method.Name switch
        {
            nameof(Dictionary<,>.TryGetValue) => IsSet(owner) || IsDictionary(owner),
            nameof(List<>.Remove) => dictionaryExtension || IsDictionary(owner),
            QueryMemberNames.TryPeek => IsQueue(owner) || IsStack(owner),
            QueryMemberNames.TryDequeue => IsQueue(owner),
            nameof(System.Collections.Concurrent.ConcurrentStack<>.TryPop) => IsStack(owner),
            _ => false
        };
    }

    internal IArgumentOperation? CollectionLookupOutput(InvocationTarget call) => IsCollectionLookup(call.Method)
        ? call.Argument(call.Method.Parameters.Last().Name) : null;
}
