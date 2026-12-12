using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void RecordLinkedCancellationSource(QueryValue.InvocationTarget call, QueryState state)
    {
        var linked = call.Operation;
        state.InitializeCancellationSource(linked);
        foreach (var (tokens, optional) in evaluator.LinkedCancellationTokens(call, state))
        {
            var sources = evaluator.CancellationRegistrationSources(tokens, state);
            if (!optional && (evaluator.CancellationRequested(tokens) == true
                || tokens.Count == 1 && sources.Count > 0 && sources.All(state.IsCancellationRequested)))
            {
                state.InitializeCancellationSource(linked);
                state.MarkCancellationRequested(linked);
                return;
            }

            foreach (var source in sources)
            {
                state.RetainCancellationRegistration(source, linked, [], [],
                    optional || sources.Count != 1 || tokens.Count != 1, linkedSource: linked);
            }
        }
    }
}
