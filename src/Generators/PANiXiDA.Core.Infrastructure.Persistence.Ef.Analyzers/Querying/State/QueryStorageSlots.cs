using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

internal readonly struct KeyedCollectionKeys(IOperation collection)
{
    internal IOperation Collection { get; } = collection;
}

internal readonly struct DictionaryValues(IOperation collection)
{
    internal IOperation Collection { get; } = collection;
}

internal readonly struct ObjectMember(object? instance, ISymbol symbol)
{
    internal object? Instance { get; } = instance;
    internal ISymbol Symbol { get; } = symbol;
}

internal readonly struct CollectionComparer(IOperation instance, bool equality)
{
    internal IOperation Instance { get; } = instance;
    internal bool Equality { get; } = equality;
}

internal readonly struct EmptyCollection(IOperation instance)
{
    internal IOperation Instance { get; } = instance;
}

internal readonly struct YieldedElements(ControlFlowGraph scope)
{
    internal ControlFlowGraph Scope { get; } = scope;
}

internal readonly struct InitializedType(INamedTypeSymbol type)
{
    internal INamedTypeSymbol Type { get; } = type;
}

internal readonly struct DelegateArrayElement(IOperation array, int? index)
{
    internal IOperation Array { get; } = array;
    internal int? Index { get; } = index;
}
