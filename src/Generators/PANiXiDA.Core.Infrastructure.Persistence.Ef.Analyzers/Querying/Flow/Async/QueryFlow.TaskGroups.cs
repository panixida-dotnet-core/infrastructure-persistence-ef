using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private bool TryAssignTaskElement(IOperation target, IOperation? value, QueryState state, QueryState input)
    {
        if (target is not IArrayElementReferenceOperation { Indices.Length: 1 } element || !evaluator.IsTaskExpression(element)
            || PersistenceOperations.IntConstant(element.Indices[0]) is not { } index)
        {
            return false;
        }

        var arrays = evaluator.InputOrigins(element.ArrayReference, input);
        if (arrays.Count != 1)
        {
            return false;
        }

        var origins = evaluator.InputOrigins(value, input).Where(evaluator.IsTaskExpression);
        state.AssignTaskElement(arrays.Single(), index, [.. origins]);
        return true;
    }

    private void RecordTaskGroup(IOperation operation, QueryState state)
    {
        var members = TaskMembers(operation, state).ToImmutableArray();
        if (!members.IsEmpty)
        {
            state.RecordTaskGroup(operation, members);
        }
    }
}
