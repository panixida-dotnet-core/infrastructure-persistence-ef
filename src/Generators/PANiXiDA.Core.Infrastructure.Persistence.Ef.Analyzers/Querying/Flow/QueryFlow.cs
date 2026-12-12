using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow(ControlFlowGraph graph, QueryValue evaluator, QueryFlow.Functions functions,
    CancellationToken cancellationToken)
{
    private const string ValueParameter = "value";
    private readonly struct ReturnedBoolean(IOperation call)
    {
        internal IOperation Call { get; } = call;
    }

    private static readonly ImmutableHashSet<OperationKind> s_branchingOperationKinds =
    [
        OperationKind.Conditional, OperationKind.Coalesce, OperationKind.ConditionalAccess, OperationKind.SwitchExpression,
        OperationKind.Throw, OperationKind.Await
    ];

    internal static QueryGuarantees Analyze(ControlFlowGraph graph, IMethodSymbol method, QueryValue evaluator, CancellationToken cancellationToken,
        QueryState? initial = null)
    {
        initial ??= new QueryState();
        initial.AssignReceiver(graph, QueryGuarantees.None, [graph.OriginalOperation]);
        foreach (var reference in graph.OriginalOperation.Descendants().OfType<IParameterReferenceOperation>())
        {
            var parameter = reference.Parameter;
            if (parameter is { RefKind: not RefKind.Out, Type.IsReferenceType: true }
                && PersistenceSymbols.Equal(parameter.ContainingSymbol, method) && !initial.HasValue(parameter))
            {
                initial.Assign(parameter, QueryGuarantees.None, [reference]);
            }
        }

        return new QueryFlow(graph, evaluator, new Functions(), cancellationToken)
            .AnalyzeRegion(graph.Root, initial, options: new RegionOptions(validateReturnedSequences: true)).Returns
            ?? QueryGuarantees.Both;
    }

    private static bool CanTakeBranch(ControlFlowBranch branch, QueryState state)
    {
        var block = branch.Source;
        return block.ConditionKind == ControlFlowConditionKind.None
            || KnownBoolean(block.BranchValue!, state) is not { } condition
            || branch.IsConditionalSuccessor == (condition == (block.ConditionKind == ControlFlowConditionKind.WhenTrue));
    }

    private static bool? KnownBoolean(IOperation operation, QueryState state)
    {
        if (PersistenceOperations.ConstantValue(operation) is bool value)
        {
            return value;
        }

        return state.Get(new ReturnedBoolean(operation)) switch
        {
            QueryGuarantees.Sorted => true,
            QueryGuarantees.Mapped => false,
            _ => null
        };
    }

    private static bool? KnownBooleanOutcome(ImmutableHashSet<IOperation> origins)
    {
        var first = PersistenceOperations.ConstantValue(origins.FirstOrDefault()) as bool?;
        return first.HasValue && origins.All(origin => Equals(PersistenceOperations.ConstantValue(origin), first.Value)) ? first : null;
    }

    private static bool IsValueReturn(ControlFlowBranch branch) =>
        branch.Semantics == ControlFlowBranchSemantics.Return && branch.Source.BranchValue is not null;

    private static ControlFlowRegion ExecutingRegion(BasicBlock block)
    {
        var region = block.EnclosingRegion;
        while (region.Kind is not (ControlFlowRegionKind.Root or ControlFlowRegionKind.Finally or ControlFlowRegionKind.Filter)
            && region.EnclosingRegion is { } parent)
        {
            region = parent;
        }

        return region;
    }

    private static QueryState? GetInput(BasicBlock block, Dictionary<ControlFlowBranch, QueryState> edges,
        ControlFlowRegion region, QueryState entry, IEnumerable<QueryState>? exceptional)
    {
        var ordinary = block.Predecessors.Where(edges.ContainsKey).Select(branch => edges[branch]);
        if (block.Ordinal == region.FirstBlockOrdinal)
        {
            ordinary = ordinary.Prepend(entry);
        }

        return Merge(ordinary.Concat(exceptional ?? []));
    }

    private static QueryState? Merge(IEnumerable<QueryState> states)
    {
        QueryState? input = null;
        foreach (var state in states)
        {
            if (input is null)
            {
                input = state.Copy();
            }
            else
            {
                input.Intersect(state);
            }
        }

        return input;
    }

    private void Process(BasicBlock block, QueryState state, QueryState? exceptional, QueryState? observed, YieldedElements yieldSlot)
    {
        foreach (var operation in block.Operations)
        {
            ApplyEffects(operation, state, exceptional, observed);
            if (operation is IReturnOperation { Kind: OperationKind.YieldReturn, ReturnedValue: { } yielded })
            {
                var origins = evaluator.HasReferenceElements ? evaluator.ElementCollectionOrigins(yielded, state) : [];
                state.RecordYield(yieldSlot, evaluator.Evaluate(yielded, state), origins);
            }
        }

        if (block.BranchValue is { } value)
        {
            ApplyEffects(value, state, exceptional, observed);
        }
    }

    private void ApplyEffects(IOperation operation, QueryState state, QueryState? exceptional, QueryState? observed)
    {
        if (operation is IFlowAnonymousFunctionOperation anonymous)
        {
            functions.AnonymousOwners[anonymous] = graph;
            return;
        }

        if (operation is IAnonymousFunctionOperation or ILocalFunctionOperation || IsOmittedPartialCall(operation))
        {
            return;
        }

        var (comparerCollection, construction) = BeginCollectionConstruction(operation, state, exceptional);
        ApplyChildEffects(operation, state, exceptional, observed, comparerCollection, construction);

        var (initializedType, staticFieldAccess) = InitializationTarget(operation);
        if (initializedType is not null)
        {
            ApplyTypeInitializer(initializedType, state, exceptional, staticFieldAccess);
        }

        ApplyOperation(operation, state, exceptional, observed);
        exceptional?.Intersect(state);
        observed?.Intersect(state);
    }
}
