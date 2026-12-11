using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private const string MoveNextAsyncMember = "MoveNextAsync";

    private void ApplyInvocationEffects(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        foreach (var argument in call.Operation.Arguments)
        {
            ForgetExposedCollections(argument.Value, state);
        }

        evaluator.RememberBufferedInput(call, state);
        ApplyTextFormatting(call, state, exceptional);
        ApplyDirectDefaultComparer(call, state, exceptional);
        ApplyFrameworkHashing(call, state, exceptional);
        if (call.Method is { Name: nameof(object.Equals), IsStatic: true, ContainingType.SpecialType: SpecialType.System_Object }
            && call.Argument(0) is { } left && call.Argument(1) is { } right)
        {
            ApplyObjectEquality(call.Operation, left, right, state, exceptional);
        }

        ApplyInvocationOutputs(call, state);
        CaptureInvocationProjection(call, state);
        CompleteInvocationTasks(call, state, exceptional);

        if (ApplyCollectionSearch(call, state, exceptional))
        {
            return;
        }

        if (evaluator.UsesSequenceEqualFastPath(call.Method) && call.Source is { } first && call.SecondInput is { } second)
        {
            ApplySequenceEqual(call, first, second, state, exceptional);
            return;
        }

        var asyncTerminal = evaluator.IsAsyncSequenceTerminal(call.Method);
        var emptyDictionary = ApplyInvocationEnumeration(call, state, exceptional, asyncTerminal);
        ApplyInvocationTransfers(call, state, exceptional);
        ApplyInvocationCallbacks(call, state, exceptional, asyncTerminal, emptyDictionary);
    }

    private void ApplyInvocationOutputs(QueryValue.InvocationTarget call, QueryState state)
    {
        if (CapturesTupleInputs(call, state))
        {
            evaluator.CaptureTupleInputs(call, state);
        }

        if (evaluator.RecoversBackingArray(call.Method) && call.Argument(0) is { } memory && call.Argument(1) is { } segment)
        {
            WriteFrameworkOutput(segment.Value, evaluator.Evaluate(memory, state), evaluator.Origins(memory, state), state);
        }

        if (evaluator.CollectionLookupOutput(call) is { } actual)
        {
            var origin = call.Receiver is IMethodReferenceOperation reference ? (IOperation)reference : call.Operation;
            WriteFrameworkOutput(actual.Value, evaluator.InputEvidence(call.Source, state) & QueryGuarantees.Mapped, [origin], state);
        }

        if (evaluator.SetsListCount(call.Method) && call.Argument(0) is { } list && call.Argument(1) is { } requestedCount
            && CountCanGrow(list, requestedCount.Value, state))
        {
            Invalidate(state, list, QueryGuarantees.Both);
        }
    }

    private void CaptureInvocationProjection(QueryValue.InvocationTarget call, QueryState state)
    {
        var convertsCollection = evaluator.IsCollectionConversion(call.Method);
        if (evaluator.Selector(call) is { } selector && call.Source is { } selectedFrom)
        {
            var targets = evaluator.CallableOrigins(selector, state);
            var indexed = IsIndexedSequence(selectedFrom, state);
            var identity = targets.Count > 0 && targets.All(target => IsIdentityProjection(target) || indexed && IsIdentityProjection(target, 1));
            var evidence = identity
                ? evaluator.InputEvidence(selectedFrom, state) : QueryGuarantees.None;
            var origins = convertsCollection ? [] : evaluator.InputOrigins(selectedFrom, state).Add(call.Operation);
            state.Assign(call.Operation, evidence, origins);
        }
    }

    private bool ApplyInvocationEnumeration(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional, bool asyncTerminal)
    {
        var asyncEnumeration = asyncTerminal || (call.Method.Name == MoveNextAsyncMember && evaluator.IsTaskExpression(call.Operation));
        if (evaluator.UsesCollectionFastPath(call.Method) && call.Source is { } fastPathSource)
        {
            return ApplyCollectionFastPath(call.Method, fastPathSource, state, exceptional, QueryValue.ReadsEnumeratedElements(call),
                QueryValue.AdvancesAtMostOnce(call), new FastPathAccess(index: call.Argument(QueryParameterNames.Index)));
        }
        if (evaluator.IsListRangeInsertion(call.Method) && call.Argument(QueryParameterNames.Collection) is { } collection)
        {
            if (CanInsertListRange(call))
            {
                ApplyCollectionFastPath(call.Method, collection, state, exceptional, readsElements: true, atMostOne: false);
            }
        }
        else
        {
            foreach (var source in evaluator.EnumerationSources(call))
            {
                ApplyDeferredEffects(source, state, asyncEnumeration ? null : exceptional, QueryValue.ReadsEnumeratedElements(call),
                    QueryValue.AdvancesAtMostOnce(call));
            }
        }

        return false;
    }

    private void ApplyInvocationTransfers(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        ApplyStoredInvocationComparers(call, state, exceptional);
        UpdateSequentialCollectionState(call, state);
        ApplyConcurrentDictionaryWrite(call, state, exceptional);
        ApplyConcurrentDictionaryPairRemoval(call, state, exceptional);
        ApplyPriorityQueueCall(call, state, exceptional);
        if (evaluator.ReferencedDictionary(call) is { } lookup && call.Argument(QueryParameterNames.Key) is { } lookupKey)
        {
            ApplyStoredComparers(call.Operation, evaluator.InputOrigins(lookup, state), lookupKey, state, exceptional, bulk: false);
        }

        if (evaluator.ChunkRetrievalSource(call, state) is { } chunkSource)
        {
            RecordCopiedElements(call.Operation, [chunkSource], state);
        }

        if (evaluator.HasReferenceElements && call.Receiver is { } receiver)
        {
            var (writtenElement, writtenSequence) = evaluator.WrittenElements(call);
            RecordTransferredElements(receiver, writtenElement, writtenSequence, state);
        }

        if (evaluator.WrittenDictionaryKey(call) is { } key && call.Source is { } dictionary)
        {
            AddKey(dictionary, key, state);
            if (call.Argument(1) is { } value)
            {
                RecordDictionaryValues(dictionary, value, state, state);
            }
        }

        if (evaluator.CopiedCollectionSource(call) is { } copiedFrom)
        {
            RecordCopiedElements(call.Operation, [copiedFrom], state);
        }
    }

    private void ApplyInvocationCallbacks(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional, bool asyncTerminal,
        bool emptyDictionary)
    {
        if (evaluator.RunsCallbackAsTask(call.Method))
        {
            StartInvocationCallbackTask(call, state);
            return;
        }

        if (call.Method.Name == nameof(System.Threading.Tasks.Parallel.Invoke) && evaluator.IsSynchronousParallel(call.Method))
        {
            ApplyParallelInvoke(call, state, exceptional);
            return;
        }

        if (ApplyThreadLocalParallelLoop(call, state, exceptional))
        {
            return;
        }

        if (evaluator.IsCancellationRegistration(call.Method))
        {
            ApplyCancellationRegistration(call, state, exceptional);
            return;
        }

        if (evaluator.IsSynchronousCancellation(call.Method))
        {
            ApplySynchronousCancellation(call, state, exceptional);
            return;
        }

        if (evaluator.IsLinkedCancellationSource(call.Method))
        {
            RecordLinkedCancellationSource(call, state);
            return;
        }

        if (evaluator.ReleasesCancellationRegistration(call.Method))
        {
            ReleaseCancellationRegistration(call.Receiver, state);
        }

        if (evaluator.ConcurrentDictionaryFactories(call) is { } factories)
        {
            ApplyConcurrentDictionaryFactories(call, factories, state, exceptional);
            return;
        }

        if (!asyncTerminal && (!evaluator.IsEagerCallbackApi(call.Method) || !evaluator.ExecutesCallbacksLocally(call, state)))
        {
            return;
        }

        var count = emptyDictionary ? 0 : evaluator.EagerCallbackCount(call);
        if (ApplyCallbackEffects(call, state, count, asyncTerminal ? null : exceptional) && asyncTerminal)
        {
            state.RecordAsyncCallbacks(call.Operation);
        }
    }

    private void WriteFrameworkOutput(IOperation target, QueryGuarantees evidence, ImmutableHashSet<IOperation> origins, QueryState state)
    {
        if (ResolvedStorage(target, state) is { } storage)
        {
            state.AssignStorage(storage, evidence, origins);
            return;
        }

        AssignMemberSlots([.. StorageLocations(target, state).OfType<ObjectMember>()], evidence, origins, state);
    }
}
