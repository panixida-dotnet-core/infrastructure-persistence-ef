using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void ApplyDynamicInvocation(IDynamicInvocationOperation call, QueryState state)
    {
        var receiver = call.Operation is IDynamicMemberReferenceOperation member ? member.Instance : call.Operation;
        if (receiver is not null)
        {
            InvalidateDynamicInput(receiver, state);
        }

        for (var index = 0; index < call.Arguments.Length; index++)
        {
            var argument = call.Arguments[index];
            InvalidateDynamicInput(argument, state);
            if (call.GetArgumentRefKind(index) is RefKind.Ref or RefKind.Out && Storage(argument) is { } storage)
            {
                state.ForgetStorage(storage);
            }
        }
    }

    private void InvalidateDynamicInput(IOperation value, QueryState state)
    {
        var origins = evaluator.InputOrigins(value, state);
        var collections = evaluator.IsCollectionType(value.Type) ? origins : [.. origins.Where(origin => evaluator.IsCollectionType(origin.Type))];
        if (!collections.IsEmpty)
        {
            state.InvalidateContents(collections, QueryGuarantees.Both);
        }

        if (evaluator.HasReferenceElements)
        {
            state.InvalidateElementOrdering(evaluator.ElementCollectionOrigins(origins, state));
        }
    }

    private void InvalidateExposedValue(IOperation operation, QueryState state, ITypeSymbol? valueType = null)
    {
        var value = PersistenceOperations.ArgumentValue(operation);
        ForgetExposedCollections(value, state);
        valueType ??= value.Type;
        if (evaluator.IsCollectionType(valueType))
        {
            Invalidate(state, operation, QueryGuarantees.Both);
        }

        if (PersistenceSymbols.IsReferenceType(valueType))
        {
            state.InvalidateElementOrdering(evaluator.ElementCollectionOrigins(operation, state,
                requiresMember: !evaluator.CanRepresentElement(valueType)));
        }
    }
}
