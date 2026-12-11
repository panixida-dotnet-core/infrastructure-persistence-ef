using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private const string InitializedParameter = "initialized";
    private const string SyncLockParameter = "syncLock";
    private const string TargetParameter = "target";

    private readonly struct InitializedLazyFlag(IOperation operation)
    {
        internal IOperation Operation { get; } = operation;
    }

    private readonly struct ConstructedLazyTarget(IOperation operation)
    {
        internal IOperation Operation { get; } = operation;
    }

    private bool ApplyLazyInitialization(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if (!evaluator.IsLazyInitialization(call))
        {
            return false;
        }

        var target = call.Argument(TargetParameter)!;
        var flag = call.Argument(InitializedParameter);
        var initialized = flag is null ? LazyTargetInitialized(target, state) : LazyFlagInitialized(flag, state);
        var prior = CallbackValue(target, state);
        state.Assign(call.Operation, prior.Evidence, prior.Origins);
        if (initialized != true)
        {
            InitializeLazyTarget(call, target, flag, state, exceptional, initialized is null);
        }

        state.StoreSourceResult(call.Operation, state.Get(call.Operation), state.GetOrigins(call.Operation));
        return true;
    }

    private bool? LazyTargetInitialized(IArgumentOperation target, QueryState state)
    {
        if (HasNullValue(target, state))
        {
            return false;
        }

        var origins = evaluator.InputOrigins(target, state);
        return AllOriginsNonNull(origins) || (!origins.IsEmpty && origins.All(origin => state.Get(new ConstructedLazyTarget(origin)) == QueryGuarantees.Both))
            ? true : null;
    }

    private bool? LazyFlagInitialized(IArgumentOperation flag, QueryState state)
    {
        var origins = evaluator.InputOrigins(flag, state);
        if (!origins.IsEmpty && origins.All(origin => state.Get(new InitializedLazyFlag(origin)) == QueryGuarantees.Both))
        {
            return true;
        }

        return KnownBooleanOutcome(origins);
    }

    private void InitializeLazyTarget(QueryValue.InvocationTarget call, IArgumentOperation target,
        IArgumentOperation? flag, QueryState state, QueryState? exceptional, bool maySkip)
    {
        var skipped = maySkip ? state.Copy() : null;
        var syncLock = call.Argument(SyncLockParameter);
        var compareExchange = syncLock is null ? StorageLocations(target.Value, state) : [];
        if (syncLock is not null)
        {
            ForgetReferenceArguments([syncLock], state);
        }

        if (call.Argument(QueryParameterNames.ValueFactory) is { } factory)
        {
            ApplyCallbackTargets(call.Operation, state, FactoryTargets(factory, [], state), count: 1, exceptional);
            if (flag is null && !AllOriginsNonNull(state.GetOrigins(call.Operation)))
            {
                exceptional?.Intersect(state);
            }
        }
        else
        {
            ConstructLazyTarget(call, flag, state, exceptional);
        }

        ApplyLazyCompareExchange(call.Operation, compareExchange, state);
        if (skipped is not null)
        {
            state.Intersect(skipped);
        }

        WriteFrameworkOutput(target.Value, state.Get(call.Operation), state.GetOrigins(call.Operation), state);
        if (flag is not null)
        {
            state.Assign(new InitializedLazyFlag(call.Operation), QueryGuarantees.Both, []);
            WriteFrameworkOutput(flag.Value, QueryGuarantees.None, [call.Operation], state);
        }
    }

    private void ConstructLazyTarget(QueryValue.InvocationTarget call, IArgumentOperation? flag, QueryState state, QueryState? exceptional)
    {
        var operation = call.Operation;
        state.Assign(operation, QueryGuarantees.None, [operation]);
        state.StoreSourceResult(operation, QueryGuarantees.None, [operation]);
        if (evaluator.ResolveTypeParameter(call.Method.TypeArguments[0]) is INamedTypeSymbol type
            && AnalyzeDefaultConstruction(type, operation, state.Copy(), exceptional, includeEscapedEffects: false) is { } initialized)
        {
            state.ReplaceWith(initialized);
        }

        if (flag is null)
        {
            state.Assign(new ConstructedLazyTarget(operation), QueryGuarantees.Both, []);
        }
    }

    private static void ApplyLazyCompareExchange(IOperation call, ImmutableHashSet<object> locations, QueryState state)
    {
        var currentOrigins = locations.SelectMany(state.GetOrigins).ToImmutableHashSet();
        if (locations.IsEmpty || AllOriginsNull(currentOrigins))
        {
            return;
        }

        var current = locations.Aggregate(QueryGuarantees.Both, (evidence, location) => evidence & state.Get(location));
        if (AllOriginsNonNull(currentOrigins))
        {
            state.Assign(call, current, currentOrigins);
            return;
        }

        state.Assign(call, current & state.Get(call), currentOrigins.Union(state.GetOrigins(call)));
    }

    private static bool AllOriginsNonNull(ImmutableHashSet<IOperation> origins) =>
        !origins.IsEmpty && origins.All(origin => origin is IObjectCreationOperation or IArrayCreationOperation or IAnonymousObjectCreationOperation
            || origin.ConstantValue is { HasValue: true, Value: not null });
}
