using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void RecordArrayElements(IOperation array, IEnumerable<IOperation> elements, QueryState state)
    {
        var items = elements.ToArray();
        if (!TracksArrayElements(array.Type) && !items.Any(element => PersistenceSymbols.IsDelegate(element.Type)
            || (element is ISpreadOperation spread && state.ArrayElements(spread).Any())))
        {
            return;
        }

        state.ResetArrayElements(array);
        int? index = 0;
        foreach (var element in items)
        {
            if (element is ISpreadOperation spread)
            {
                index = AppendArraySpread(array, spread, index, state);
            }
            else
            {
                StoreArrayElement(array, index, ArrayValueOrigins(array.Type, element, state), state, replace: false);
                index++;
            }
        }
    }

    private int? AppendArraySpread(IOperation array, ISpreadOperation spread, int? index, QueryState state)
    {
        foreach (var copied in state.ArrayElements(spread).ToArray())
        {
            StoreArrayElement(array, index + copied.Index, state.GetOrigins(copied), state, replace: false);
        }

        return index + CommonArrayLength(evaluator.InputOrigins(spread.Operand, state));
    }

    private int? CommonArrayLength(IEnumerable<IOperation> arrays)
    {
        var lengths = arrays.Select(ArrayValueLength).Distinct().Take(2).ToArray();
        return lengths.Length == 1 ? lengths[0] : null;
    }

    private static void CaptureArraySpread(ISpreadOperation spread, ImmutableHashSet<IOperation> sources, QueryState state)
    {
        state.ResetArrayElements(spread);
        foreach (var source in sources)
        {
            foreach (var element in state.ArrayElements(source).ToArray())
            {
                StoreArrayElement(spread, element.Index, state.GetOrigins(element), state, replace: false);
            }
        }
    }

    private void AssignArrayElement(IOperation target, IOperation? value, QueryState state, QueryState input)
    {
        if (target is not IArrayElementReferenceOperation element || !TracksArrayElements(element.ArrayReference.Type))
        {
            return;
        }

        var arrays = evaluator.InputOrigins(element.ArrayReference, input);
        var index = PersistenceOperations.IntConstant(element.Indices.FirstOrDefault());
        var origins = ArrayValueOrigins(element.ArrayReference.Type, value, input);
        foreach (var destination in arrays)
        {
            StoreArrayElement(destination, index, origins, state, replace: index is not null && arrays.Count == 1);
        }
    }

    private void ReadArrayElementOrigins(IArrayElementReferenceOperation element, QueryState state)
    {
        var index = PersistenceOperations.IntConstant(element.Indices.FirstOrDefault());
        var origins = evaluator.InputOrigins(element.ArrayReference, state).SelectMany(state.ArrayElements)
            .Where(slot => index is null || slot.Index is null || slot.Index == index)
            .SelectMany(slot => state.GetOrigins(slot));
        state.StoreSourceResult(element, QueryGuarantees.None, [.. origins]);
    }

    private static void StoreArrayElement(IOperation array, int? index, ImmutableHashSet<IOperation> origins,
        QueryState state, bool replace)
    {
        var slot = new ArrayElementSlot(array, index);
        state.Assign(slot, QueryGuarantees.None, replace ? origins : state.GetOrigins(slot).Union(origins));
    }

    private ImmutableHashSet<IOperation> ArrayValueOrigins(ITypeSymbol? type, IOperation? value, QueryState state) =>
        IsPackedObjectArray(type) || evaluator.IsCancellationTokenCollection(type)
            ? evaluator.Origins(value, state) : evaluator.CallableOrigins(value, state);

    private int? ArrayValueLength(IOperation array) => array is ICollectionExpressionOperation expression
        && expression.Elements.All(element => element is not ISpreadOperation) ? expression.Elements.Length : evaluator.KnownElementCount(array);

    private static bool IsDelegateArray(ITypeSymbol? type) => type is IArrayTypeSymbol { Rank: 1, ElementType.TypeKind: TypeKind.Delegate };

    private static bool IsPackedObjectArray(ITypeSymbol? type) => type is IArrayTypeSymbol { Rank: 1, ElementType.SpecialType: SpecialType.System_Object };

    private bool TracksArrayElements(ITypeSymbol? type) => IsDelegateArray(type) || IsPackedObjectArray(type)
        || evaluator.IsCancellationTokenCollection(type);
}
