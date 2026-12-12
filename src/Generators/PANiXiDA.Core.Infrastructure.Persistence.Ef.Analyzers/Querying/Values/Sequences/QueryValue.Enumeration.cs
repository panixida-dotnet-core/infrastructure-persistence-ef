using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    internal IEnumerable<IOperation> EnumerationSources(InvocationTarget call)
    {
        var owner = call.Method.ContainingType;
        var name = call.Method.Name;
        if (name is nameof(Enumerable.SequenceEqual) or SequenceEqualAsyncMethod && (IsLinq(owner) || IsMemoryExtension(call.Method)))
        {
            if (call.Source is { } first)
            {
                yield return first;
            }

            if (call.SecondInput is { } second)
            {
                yield return second;
            }

            yield break;
        }

        if (SingleEnumerationSource(call) is { } source)
        {
            yield return source;
        }
    }

    private IOperation? SingleEnumerationSource(InvocationTarget call)
    {
        var method = call.Method;
        var owner = method.ContainingType;
        var name = method.Name;
        if (name is nameof(System.Collections.IEnumerator.MoveNext) or MoveNextAsyncMethod && IsEnumerator(owner))
        {
            return call.Receiver;
        }

        if (IsListRangeInsertion(method))
        {
            return call.Argument(QueryParameterNames.Collection);
        }

        if (name == nameof(System.Threading.Tasks.Parallel.ForEach) && IsSynchronousParallel(method))
        {
            return call.Argument(QueryParameterNames.Source);
        }

        if (name is nameof(System.Threading.Tasks.Task.WhenAll) or nameof(System.Threading.Tasks.Task.WhenAny) or nameof(System.Threading.Tasks.Task.WaitAll) && PersistenceSymbols.IsDefinition(owner, module.Type(QueryMetadataNames.Task))
            && method.Parameters[0].Type.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)
        {
            return call.Argument(0);
        }

        if (IsBulkSetOperation(method))
        {
            return call.Argument(QueryParameterNames.Other);
        }

        return EnumeratesPrimaryInput(method) ? call.Source : null;
    }

    private bool EnumeratesPrimaryInput(IMethodSymbol method) => IsAsyncSequenceTerminal(method) || IsImmutableArrayMaterializer(method)
        || ((s_eagerSequenceOperators.Contains(method.Name) || s_elementOperators.Contains(method.Name))
            && (IsLinq(method.ContainingType) || PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(EfQueryableExtensions))));

    internal IMethodSymbol? EnumerationImplementation(INamedTypeSymbol type, ITypeSymbol? inputType)
    {
        var generic = module.Type(QueryMetadataNames.GenericIEnumerable);
        var nongeneric = module.Type(QueryMetadataNames.IEnumerable);
        var asyncSequence = module.Type(QueryMetadataNames.IAsyncEnumerable);
        var interfaces = type.AllInterfaces;
        var contract = inputType as INamedTypeSymbol;
        var view = contract is null ? [] : contract.AllInterfaces.Insert(0, contract);
        var selected = view.FirstOrDefault(item => PersistenceSymbols.IsDefinition(item, generic) || PersistenceSymbols.IsDefinition(item, asyncSequence));
        if (selected is null && PersistenceSymbols.IsDefinition(contract, nongeneric))
        {
            selected = contract;
        }

        selected ??= interfaces.FirstOrDefault(item => PersistenceSymbols.IsDefinition(item, generic))
            ?? interfaces.FirstOrDefault(item => PersistenceSymbols.IsDefinition(item, nongeneric) || PersistenceSymbols.IsDefinition(item, asyncSequence));
        var name = PersistenceSymbols.IsDefinition(selected, asyncSequence) ? QueryMemberNames.GetAsyncEnumerator : nameof(System.Collections.IEnumerable.GetEnumerator);
        return VirtualImplementation(type, InterfaceMethod(selected, name));
    }

    internal bool UsesCollectionFastPath(IMethodSymbol method) => IsEnumerableToDictionary(method)
        || (method is { IsStatic: true, TypeArguments.Length: 1 }
            && ((method.Name is nameof(Enumerable.Count) or nameof(Enumerable.Any) or nameof(Enumerable.ToArray) or nameof(Enumerable.ToList) && method.Parameters.Length == 1)
                || method.Name == QueryMemberNames.TryGetNonEnumeratedCount || UsesListElementFastPath(method))
            && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.Enumerable)));

    internal bool IsListRangeInsertion(IMethodSymbol method) => !method.IsStatic && method.Name is nameof(List<>.AddRange) or nameof(List<>.InsertRange)
        && IsList(method.ContainingType);

    internal static bool UsesListElementFastPath(IMethodSymbol method) => method.Name is nameof(Enumerable.ElementAt) or nameof(Enumerable.ElementAtOrDefault) or nameof(Enumerable.Last) or nameof(Enumerable.LastOrDefault)
        || ((method.Name is nameof(Enumerable.First) or nameof(Enumerable.FirstOrDefault) or nameof(Enumerable.Single) or nameof(Enumerable.SingleOrDefault)) && method.Parameters.All(parameter => parameter.Name != PredicateParameter));

    internal bool IsSystemIndex(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.Index));

    internal bool UsesSequenceEqualFastPath(IMethodSymbol method) => method.IsStatic && method.Name == nameof(Enumerable.SequenceEqual) && method.Arity == 1
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.Enumerable));

    private INamedTypeSymbol? GenericCollection(ITypeSymbol element) =>
        ConstructContract(QueryMetadataNames.GenericICollection, ResolveBoundType(element));

    internal IMethodSymbol? EnumeratorAdvance(INamedTypeSymbol type)
    {
        var asyncEnumerator = module.Type(QueryMetadataNames.IAsyncEnumerator);
        var contract = type.AllInterfaces.FirstOrDefault(item => PersistenceSymbols.IsDefinition(item, asyncEnumerator));
        var name = contract is null ? nameof(System.Collections.IEnumerator.MoveNext) : MoveNextAsyncMethod;
        contract ??= module.Type(QueryMetadataNames.IEnumerator);
        return VirtualImplementation(type, InterfaceMethod(contract, name));
    }

    internal IMethodSymbol? EnumeratorDisposal(INamedTypeSymbol type, IMethodSymbol advance)
    {
        var usesAsyncDisposal = IsValueTask(advance.ReturnType);
        var contract = module.Type(usesAsyncDisposal ? QueryMetadataNames.IAsyncDisposable : QueryMetadataNames.IDisposable);
        var name = usesAsyncDisposal ? QueryMemberNames.DisposeAsync : nameof(System.IDisposable.Dispose);
        return VirtualImplementation(type, InterfaceMethod(contract, name));
    }

    internal static IMethodSymbol? EnumeratorCurrent(INamedTypeSymbol type, INamedTypeSymbol? contract)
    {
        return VirtualImplementation(type, InterfaceGetter(contract, nameof(System.Collections.IEnumerator.Current)));
    }

    internal static bool ReadsEnumeratedElements(InvocationTarget call) =>
        call.Method.Name is not (nameof(System.Collections.IEnumerator.MoveNext) or MoveNextAsyncMethod)
        && (!s_predicateElementReaders.Contains(call.Method.Name) || call.Argument(PredicateParameter) is not null);

    internal static bool AdvancesAtMostOnce(InvocationTarget call) => call.Argument(PredicateParameter) is null
        && s_singleAdvanceOperators.Contains(call.Method.Name);

    internal bool DeferredReadsEnumeratedElements(IMethodSymbol method) => IsLinq(method.ContainingType)
        && s_deferredElementReaders.Contains(method.Name);

    private static int? SingleIterationCount(long first, long last) => first + 1 == last ? 1 : null;
}
