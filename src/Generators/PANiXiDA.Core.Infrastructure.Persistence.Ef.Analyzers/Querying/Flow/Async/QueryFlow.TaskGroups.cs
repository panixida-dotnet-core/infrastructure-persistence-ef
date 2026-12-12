using System.Collections.Immutable;

using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void RecordTaskGroup(IOperation operation, QueryState state)
    {
        var members = TaskMembers(operation, state).ToImmutableArray();
        if (!members.IsEmpty)
        {
            state.RecordTaskGroup(operation, members);
        }
    }
}
