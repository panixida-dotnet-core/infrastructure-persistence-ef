using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

internal sealed partial class QueryFlow
{
    private readonly struct InitializedLazyFlag(IOperation operation)
    {
        internal IOperation Operation { get; } = operation;
    }

    private bool ApplyLazyInitialization(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if (evaluator.LazyInitializationFactory(call) is not { } factory)
        {
            return false;
        }

        var target = call.Argument("target")!;
        var flag = call.Argument("initialized");
        var initialized = flag is null ? LazyTargetInitialized(target, state) : LazyFlagInitialized(flag, state);
        var prior = CallbackValue(target, state);
        state.Assign(call.Operation, prior.Evidence, prior.Origins);
        if (initialized != true)
        {
            ApplyLazyInitializationFactory(call, factory, target, flag, state, exceptional, initialized is null);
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

        return AllOriginsNonNull(evaluator.InputOrigins(target, state)) ? true : null;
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

    private void ApplyLazyInitializationFactory(QueryValue.InvocationTarget call, IArgumentOperation factory, IArgumentOperation target,
        IArgumentOperation? flag, QueryState state, QueryState? exceptional, bool maySkip)
    {
        var skipped = maySkip ? state.Copy() : null;
        var syncLock = call.Argument("syncLock");
        var compareExchange = syncLock is null ? StorageLocations(target.Value, state) : [];
        if (syncLock is not null)
        {
            ForgetReferenceArguments([syncLock], state);
        }

        ApplyCallbackTargets(call.Operation, state, FactoryTargets(factory, [], state), count: 1, exceptional);
        var origins = state.GetOrigins(call.Operation);
        if (flag is null && !AllOriginsNonNull(origins))
        {
            exceptional?.Intersect(state);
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
