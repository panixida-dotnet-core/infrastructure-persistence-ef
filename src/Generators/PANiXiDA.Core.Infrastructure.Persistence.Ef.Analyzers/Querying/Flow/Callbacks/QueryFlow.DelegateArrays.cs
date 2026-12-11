using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void RecordDelegateElements(IOperation array, IEnumerable<IOperation> elements, QueryState state)
    {
        var items = elements.ToArray();
        if (!IsDelegateArray(array.Type) && !items.Any(element => PersistenceSymbols.IsDelegate(element.Type)
            || (element is ISpreadOperation spread && state.DelegateElements(spread).Any())))
        {
            return;
        }

        state.ResetDelegateElements(array);
        int? index = 0;
        foreach (var element in items)
        {
            if (element is ISpreadOperation spread)
            {
                index = AppendDelegateSpread(array, spread, index, state);
            }
            else
            {
                StoreDelegateElement(array, index, evaluator.CallableOrigins(element, state), state, replace: false);
                index++;
            }
        }
    }

    private int? AppendDelegateSpread(IOperation array, ISpreadOperation spread, int? index, QueryState state)
    {
        foreach (var copied in state.DelegateElements(spread).ToArray())
        {
            StoreDelegateElement(array, index + copied.Index, state.GetOrigins(copied), state, replace: false);
        }

        var lengths = evaluator.InputOrigins(spread.Operand, state).Select(DelegateArrayLength).Distinct().ToArray();
        return index + (lengths.Length == 1 ? lengths[0] : null);
    }

    private static void CaptureDelegateSpread(ISpreadOperation spread, ImmutableHashSet<IOperation> sources, QueryState state)
    {
        state.ResetDelegateElements(spread);
        foreach (var source in sources)
        {
            foreach (var element in state.DelegateElements(source).ToArray())
            {
                StoreDelegateElement(spread, element.Index, state.GetOrigins(element), state, replace: false);
            }
        }
    }

    private void AssignDelegateElement(IOperation target, IOperation? value, QueryState state, QueryState input)
    {
        if (target is not IArrayElementReferenceOperation element || !IsDelegateArray(element.ArrayReference.Type))
        {
            return;
        }

        var arrays = evaluator.InputOrigins(element.ArrayReference, input);
        var index = PersistenceOperations.IntConstant(element.Indices.FirstOrDefault());
        var origins = evaluator.CallableOrigins(value, input);
        foreach (var destination in arrays)
        {
            StoreDelegateElement(destination, index, origins, state, replace: index is not null && arrays.Count == 1);
        }
    }

    private void ReadDelegateElement(IArrayElementReferenceOperation element, QueryState state)
    {
        var index = PersistenceOperations.IntConstant(element.Indices.FirstOrDefault());
        var origins = evaluator.InputOrigins(element.ArrayReference, state).SelectMany(state.DelegateElements)
            .Where(slot => index is null || slot.Index is null || slot.Index == index)
            .SelectMany(slot => state.GetOrigins(slot));
        state.StoreSourceResult(element, QueryGuarantees.None, origins.ToImmutableHashSet());
    }

    private static void StoreDelegateElement(IOperation array, int? index, ImmutableHashSet<IOperation> origins,
        QueryState state, bool replace)
    {
        var slot = new DelegateArrayElement(array, index);
        state.Assign(slot, QueryGuarantees.None, replace ? origins : state.GetOrigins(slot).Union(origins));
    }

    private int? DelegateArrayLength(IOperation array) => array is ICollectionExpressionOperation expression
        && expression.Elements.All(element => element is not ISpreadOperation) ? expression.Elements.Length : evaluator.KnownElementCount(array);

    private static bool IsDelegateArray(ITypeSymbol? type) => type is IArrayTypeSymbol { Rank: 1, ElementType.TypeKind: TypeKind.Delegate };
}
