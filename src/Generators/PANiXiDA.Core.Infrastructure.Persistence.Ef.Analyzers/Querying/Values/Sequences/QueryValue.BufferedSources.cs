using System.Collections.Immutable;

using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    internal bool IsBufferedEnumerable(IMethodSymbol method) => method.IsStatic && IsLinqOrdering(method.Name)
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.Enumerable));

    internal void RememberBufferedInput(InvocationTarget call, QueryState state)
    {
        if (IsBufferedEnumerable(call.Method) && call.Source is { } source)
        {
            state.Assign(new BufferedInput(call.Operation), QueryGuarantees.None, InputOrigins(source, state));
        }
    }

    internal static bool HasBufferedInput(IOperation origin, QueryState state) => state.HasValue(new BufferedInput(origin));

    internal static ImmutableHashSet<IOperation> GetBufferedInput(IOperation origin, QueryState state) => state.GetOrigins(new BufferedInput(origin));

    internal (IMethodSymbol? Count, IMethodSymbol? Access) CollectionFastPath(IOperation receiver, IMethodSymbol operation, QueryState state,
        bool buffersSource = false)
    {
        var value = PersistenceOperations.ArgumentValue(receiver);
        if (ExactReceiverType(value, state) is not { } type)
        {
            return default;
        }

        var receiverTypeArgument = operation.MethodKind == MethodKind.Constructor || IsListRangeInsertion(operation);
        var dictionaryMaterializer = IsEnumerableToDictionary(operation);
        var element = FastPathElementType(operation, receiverTypeArgument, dictionaryMaterializer);
        var generic = GenericCollection(element);
        var count = Getter(generic);
        if (CountsBeforeConstructorEnumeration(operation) || (dictionaryMaterializer && CopiesDictionaryPairs(operation)))
        {
            return (count, null);
        }

        var sequenceEqual = UsesSequenceEqualFastPath(operation);
        if (UsesListElementFastPath(operation) || sequenceEqual)
        {
            var list = ConstructContract(QueryMetadataNames.GenericIList, ResolveBoundType(element));
            var access = VirtualImplementation(type, InterfaceGetter(list, WellKnownMemberNames.Indexer));
            return access is not null || sequenceEqual ? (count, access) : default;
        }

        if (receiverTypeArgument || buffersSource || operation.Name is nameof(Enumerable.ToArray) or nameof(Enumerable.ToList))
        {
            var copy = InterfaceMethod(generic, nameof(List<>.CopyTo));
            return (count, count is not null ? VirtualImplementation(type, copy) : null);
        }

        return (count ?? Getter(module.Type(QueryMetadataNames.ICollection)), null);

        IMethodSymbol? Getter(INamedTypeSymbol? contract) => VirtualImplementation(type, InterfaceGetter(contract, nameof(Enumerable.Count)));
    }

    private ITypeSymbol FastPathElementType(IMethodSymbol operation, bool receiverTypeArgument, bool dictionaryMaterializer)
    {
        if (dictionaryMaterializer || (operation.MethodKind == MethodKind.Constructor && IsHashDictionary(operation.ContainingType)))
        {
            return DictionarySourceElement(operation);
        }

        var typeArguments = receiverTypeArgument ? operation.ContainingType.TypeArguments : operation.TypeArguments;
        return typeArguments[0];
    }

    private readonly struct BufferedInput(IOperation operation)
    {
        internal IOperation Operation { get; } = operation;
    }
}
