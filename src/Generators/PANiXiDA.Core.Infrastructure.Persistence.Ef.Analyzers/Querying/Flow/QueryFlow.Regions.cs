using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private RegionResult AnalyzeRegion(ControlFlowRegion region, QueryState entry, QueryState? observed = null, RegionOptions options = default)
    {
        entry = entry.Copy();
        entry.UseScope(graph);
        var yieldSlot = new YieldedElements(graph);
        if (region.Kind == ControlFlowRegionKind.Root)
        {
            entry.Forget(yieldSlot);
            foreach (var local in graph.LocalFunctions)
            {
                functions.LocalFunctionOwners[local] = graph;
            }
        }

        return new RegionAnalysis(this, graph, evaluator, region, observed, options, cancellationToken).Run(entry, yieldSlot);
    }

    private readonly struct RegionOptions(bool validateReturnedSequences = false, bool returnsReference = false,
        bool consumeReturnedSequences = false, bool captureExceptions = false, bool returnsBoolean = false)
    {
        internal bool ValidateReturnedSequences { get; } = validateReturnedSequences;
        internal bool ReturnsReference { get; } = returnsReference;
        internal bool ConsumeReturnedSequences { get; } = consumeReturnedSequences;
        internal bool CaptureExceptions { get; } = captureExceptions;
        internal bool ReturnsBoolean { get; } = returnsBoolean;
    }

    private readonly struct RegionResult(QueryGuarantees? returns, QueryState? completed, ImmutableHashSet<IOperation> origins,
        ImmutableHashSet<object> storage, QueryState? rejectedFilter, QueryState? escapedException, bool? constantBoolean)
    {
        internal QueryGuarantees? Returns { get; } = returns;
        internal QueryState? Completed { get; } = completed;
        internal ImmutableHashSet<IOperation> Origins { get; } = origins;
        internal ImmutableHashSet<object> Storage { get; } = storage;
        internal QueryState? RejectedFilter { get; } = rejectedFilter;
        internal QueryState? EscapedException { get; } = escapedException;
        internal bool? ConstantBoolean { get; } = constantBoolean;

        internal RegionResult WithReturns(QueryGuarantees evidence) =>
            new(evidence, Completed, Origins, Storage, RejectedFilter, EscapedException, ConstantBoolean);
    }

    private sealed class RegionAnalysis(QueryFlow flow, ControlFlowGraph graph, QueryValue evaluator, ControlFlowRegion region,
        QueryState? observed, RegionOptions options, CancellationToken cancellationToken)
    {
        private readonly Dictionary<int, QueryState> _outputs = [];
        private readonly Dictionary<ControlFlowBranch, QueryState> _edges = [];
        private readonly Dictionary<int, Dictionary<(int Block, ControlFlowRegion? Region), QueryState>> _exceptionalInputs = [];
        private readonly Dictionary<int, QueryState>? _filterFailures = region.Kind == ControlFlowRegionKind.Filter ? [] : null;
        private readonly Dictionary<(int Block, ControlFlowRegion? Region), QueryState>? _escapedExceptions = options.CaptureExceptions ? [] : null;
        private readonly Queue<BasicBlock> _pending = new(graph.Blocks.Skip(region.FirstBlockOrdinal)
            .Take(region.LastBlockOrdinal - region.FirstBlockOrdinal + 1).Where(block => block.IsReachable && ExecutingRegion(block) == region));

        internal RegionResult Run(QueryState entry, YieldedElements yieldSlot)
        {
            while (_pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                AnalyzeBlock(_pending.Dequeue(), entry, yieldSlot);
            }

            return Summarize(yieldSlot);
        }

        private void AnalyzeBlock(BasicBlock block, QueryState entry, YieldedElements yieldSlot)
        {
            var exceptionalStates = _exceptionalInputs.TryGetValue(block.Ordinal, out var handlerInputs) ? handlerInputs.Values : null;
            var input = GetInput(block, _edges, region, entry, exceptionalStates);
            if (input is null)
            {
                return;
            }

            var cleanup = new List<ControlFlowRegion>();
            var handlers = GetHandlers(block.EnclosingRegion, region, cleanup).ToArray();
            var mayThrow = (handlers.Length > 0 || _filterFailures is not null || options.CaptureExceptions)
                && flow.CanThrowBlock(block, field => flow.CanFailStaticFieldAccess(field, input));
            var exceptional = mayThrow ? input.Copy() : null;
            flow.Process(block, input, exceptional, observed, yieldSlot);

            if (exceptional is not null)
            {
                _filterFailures?[block.Ordinal] = exceptional;

                DispatchException(handlers, cleanup, (block.Ordinal, null), exceptional);
            }

            if (_outputs.TryGetValue(block.Ordinal, out var previous) && previous.SameAs(input))
            {
                return;
            }

            _outputs[block.Ordinal] = input;
            Propagate(block.FallThroughSuccessor, input);
            Propagate(block.ConditionalSuccessor, input);
        }

        private RegionResult Summarize(YieldedElements yieldSlot)
        {
            var returns = _edges.Where(pair => IsValueReturn(pair.Key)).ToArray();
            var yields = _outputs.Values.Concat(_escapedExceptions?.Values.AsEnumerable() ?? [])
                .Where(state => state.HasValue(yieldSlot)).ToArray();
            var results = returns.Select(pair => pair.Value.Get(pair.Key)).Concat(yields.Select(state => state.Get(yieldSlot))).ToArray();
            QueryGuarantees? result = results.Length > 0
                ? results.Aggregate(QueryGuarantees.Both, (left, right) => left & right) : null;
            var rejected = _filterFailures is null ? null : Merge(_filterFailures.Values.Concat(_edges.Where(pair =>
                pair.Key.Semantics is ControlFlowBranchSemantics.StructuredExceptionHandling or ControlFlowBranchSemantics.Throw).Select(pair => pair.Value)));
            var origins = returns.SelectMany(pair => pair.Value.GetOrigins(pair.Key))
                .Concat(yields.SelectMany(state => state.GetOrigins(yieldSlot))).ToImmutableHashSet();
            var storage = options.ReturnsReference ? returns.SelectMany(pair => pair.Value.StorageTargets(pair.Key)).ToImmutableHashSet() : [];
            var boolean = options.ReturnsBoolean ? returns.Select(pair => KnownBoolean(pair.Key.Source.BranchValue!, pair.Value)).Distinct().Take(2).ToArray() : [];
            return new RegionResult(result, CompletedState(), origins, storage, rejected,
                _escapedExceptions is null ? null : Merge(_escapedExceptions.Values), boolean.Length == 1 ? boolean[0] : null);
        }

        private QueryState? CompletedState() => region.Kind switch
        {
            ControlFlowRegionKind.Root => _outputs.TryGetValue(region.LastBlockOrdinal, out var exit) ? exit : null,
            ControlFlowRegionKind.Filter => Merge(_edges.Where(pair => pair.Key.Destination is { IsReachable: true } target
                && ExecutingRegion(target) != region).Select(pair => pair.Value)),
            _ => Merge(_edges.Where(pair => pair.Key.Semantics == ControlFlowBranchSemantics.StructuredExceptionHandling).Select(pair => pair.Value))
        };

        private void DispatchException((ControlFlowRegion Region, ControlFlowRegion[] Cleanup)[] handlers,
            List<ControlFlowRegion> cleanup, (int Block, ControlFlowRegion? Region) from, QueryState search)
        {
            foreach (var (handler, handlerCleanup) in handlers)
            {
                if (handler.Kind == ControlFlowRegionKind.FilterAndHandler)
                {
                    search = DispatchFilter(handler, handlerCleanup, from, search);
                }
                else
                {
                    QueueHandler(handler.FirstBlockOrdinal, handlerCleanup, from, search);
                }
            }

            if (_escapedExceptions is not null
                && !handlers.Any(handler => handler.Region.Kind == ControlFlowRegionKind.Catch
                    && evaluator.CatchesAllExceptions(handler.Region.ExceptionType))
                && flow.CompleteCleanup(cleanup, search, observed, captureExceptions: true) is { } escaped)
            {
                _escapedExceptions[from] = escaped;
            }
        }

        private QueryState DispatchFilter(ControlFlowRegion handler, ControlFlowRegion[] cleanup,
            (int Block, ControlFlowRegion? Region) from, QueryState search)
        {
            var filter = flow.AnalyzeRegion(handler.NestedRegions[0], search, observed);
            if (filter.Completed is { } accepted)
            {
                QueueHandler(handler.NestedRegions[1].FirstBlockOrdinal, cleanup, from, accepted);
            }

            return filter.RejectedFilter is { } rejected ? Merge([search, rejected])! : search;
        }

        private void QueueHandler(int ordinal, ControlFlowRegion[] cleanup, (int Block, ControlFlowRegion? Region) from, QueryState state)
        {
            if (flow.CompleteCleanup(cleanup, state, observed, onException: (failed, thrown) => DispatchCleanupException(from.Block, failed, thrown))
                is not { } completedState)
            {
                return;
            }

            if (!_exceptionalInputs.TryGetValue(ordinal, out var inputs))
            {
                inputs = [];
                _exceptionalInputs.Add(ordinal, inputs);
            }

            if (!inputs.TryGetValue(from, out var previous) || !previous.SameAs(completedState))
            {
                inputs[from] = completedState;
                _pending.Enqueue(graph.Blocks[ordinal]);
            }
        }

        private void Propagate(ControlFlowBranch? branch, QueryState output)
        {
            if (branch is null || !CanTakeBranch(branch, output))
            {
                return;
            }

            if (IsValueReturn(branch))
            {
                var value = branch.Source.BranchValue!;
                output = output.Copy();
                flow.Assign(output, branch, value);
                if (options.ReturnsReference)
                {
                    output.BindStorageTargets(branch, flow.StorageLocations(value, output));
                }
            }

            if (flow.CompleteCleanup(branch.FinallyRegions, output, observed,
                onException: (failed, thrown) => DispatchCleanupException(branch.Source.Ordinal, failed, thrown)) is not { } completedOutput)
            {
                return;
            }

            if ((options.ConsumeReturnedSequences || options.ValidateReturnedSequences) && IsValueReturn(branch))
            {
                var returnedOrigins = completedOutput.GetOrigins(branch);
                var consumed = options.ConsumeReturnedSequences ? completedOutput : completedOutput.Copy();
                flow.ApplyDeferredEffects(returnedOrigins, consumed);
                completedOutput.Assign(branch, evaluator.DeferredElementEvidence(consumed.Get(branch), returnedOrigins, consumed), returnedOrigins);
            }

            _edges[branch] = completedOutput;
            if (branch.Destination is { IsReachable: true } next && ExecutingRegion(next) == region)
            {
                _pending.Enqueue(next);
            }
        }

        private void DispatchCleanupException(int ordinal, ControlFlowRegion failed, QueryState state)
        {
            var cleanup = new List<ControlFlowRegion>();
            var handlers = GetHandlers(failed, region, cleanup).ToArray();
            DispatchException(handlers, cleanup, (ordinal, failed), state);
        }
    }
}
