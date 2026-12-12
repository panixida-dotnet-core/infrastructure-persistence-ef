using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private const string SourceIndexParameter = "sourceIndex";
    private const string DestinationIndexParameter = "destinationIndex";

    private void CopyArrayElements(QueryValue.InvocationTarget call, IOperation source, IOperation destination, QueryState state)
    {
        var sources = evaluator.InputOrigins(source, state);
        var destinations = evaluator.InputOrigins(destination, state);
        var sourceIndex = ArrayCopyIndex(call.Argument(SourceIndexParameter));
        var destinationIndex = ArrayCopyIndex(call.Argument(DestinationIndexParameter) ?? call.Argument(QueryParameterNames.Index));
        var length = call.Method.IsStatic ? ArrayCopyIndex(call.Argument(QueryParameterNames.Length))
            : CommonArrayLength(sources);

        var snapshot = sources.SelectMany(state.ArrayElements)
            .Where(slot => !(slot.Index < sourceIndex || slot.Index - sourceIndex >= length))
            .Select(slot => (Index: destinationIndex + (slot.Index - sourceIndex), Origins: state.GetOrigins(slot)))
            .ToArray();

        if (destinations.Count == 1 && destinationIndex is { } start && length is { } count)
        {
            var overwritten = state.ArrayElements(destinations.Single())
                .Where(slot => slot.Index is { } index && index >= start && index - start < count);
            foreach (var slot in overwritten.ToArray())
            {
                state.Forget(slot);
            }
        }

        foreach (var target in destinations)
        {
            foreach (var element in snapshot)
            {
                StoreArrayElement(target, element.Index, element.Origins, state, replace: false);
            }
        }
    }

    private static int? ArrayCopyIndex(IArgumentOperation? argument) =>
        argument is null ? 0 : PersistenceOperations.ConstantValue(argument.Value) switch
        {
            int index => index,
            long index => (int)index,
            _ => null
        };
}
