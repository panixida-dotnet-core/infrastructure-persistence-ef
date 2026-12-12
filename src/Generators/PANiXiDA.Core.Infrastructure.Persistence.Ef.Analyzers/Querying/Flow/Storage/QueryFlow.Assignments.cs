using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void AssignTarget(IOperation target, IOperation? value, QueryState state, QueryState input, QueryState? exceptional)
    {
        InitializeAssignmentTarget(target, state, exceptional);
        if (target is IPropertyReferenceOperation property
            && ApplyAccessor(property, property.Property.SetMethod, property.Instance, state, value, exceptional))
        {
            return;
        }

        var storage = ResolvedStorage(target, input);
        if (storage is not null && UsesValueMemberStorage(target.Type))
        {
            CopyValueMembers(state.StorageTargets(storage), value, state, input, target.Type);
        }

        if (QueryValue.TupleVariable(target) is { } tupleVariable)
        {
            CopyTupleValues(tupleVariable, target.Type, value, state, input);
        }

        if (target is IFieldReferenceOperation { Field.ContainingType.IsTupleType: true } field)
        {
            AssignTupleField(field, value, state, input);
        }

        if (TryAssignTaskElement(target, value, state, input))
        {
            return;
        }

        AssignDictionaryIndexers(target, value, state, input, exceptional);
        AssignArrayElement(target, value, state, input);

        if (value is not null && evaluator.HasReferenceElements)
        {
            var collections = IndexerReceiver(target) is { } receiver
                ? evaluator.InputOrigins(receiver, input)
                : [.. input.StorageTargets(storage).OfType<IOperation>().SelectMany(input.GetOrigins)];
            if (!collections.IsEmpty)
            {
                state.AddCopiedElements(collections, evaluator.ElementCollectionOrigins(value, input));
            }
        }

        if (storage is null)
        {
            InvalidateUntrackedWrite(target, state);
            AssignMember(target, value, state, input);
        }
        else
        {
            state.AssignStorage(storage, evaluator.Evaluate(value, input), evaluator.Origins(value, input));
        }
    }

    private void InitializeAssignmentTarget(IOperation target, QueryState state, QueryState? exceptional)
    {
        if (target is IFieldReferenceOperation { Field: { IsStatic: true, IsConst: false } staticField })
        {
            ApplyTypeInitializer(staticField.ContainingType, state, exceptional, staticFieldAccess: true);
        }
        else if (target is IPropertyReferenceOperation { Property: { IsStatic: true } staticProperty })
        {
            ApplyTypeInitializer(staticProperty.ContainingType, state, exceptional, QueryValue.IsAutoProperty(staticProperty));
        }
    }

    private void AssignDictionaryIndexers(IOperation target, IOperation? value, QueryState state, QueryState input, QueryState? exceptional)
    {
        if (target is IPropertyReferenceOperation indexer)
        {
            AssignDictionaryIndexer(indexer, value, state, input, exceptional);
        }
        else if (target is IFlowCaptureReferenceOperation capture)
        {
            foreach (var captured in input.GetOrigins(capture.Id).OfType<IPropertyReferenceOperation>().Where(property =>
                evaluator.IsConcurrentDictionary(property.Property.ContainingType)))
            {
                AssignDictionaryIndexer(captured, value, state, input, exceptional);
            }
        }
    }

    private void AssignDictionaryIndexer(IPropertyReferenceOperation indexer, IOperation? value, QueryState state, QueryState input,
        QueryState? exceptional)
    {
        ApplyDictionaryIndexerComparers(indexer, state, exceptional, writes: true);
        var owner = indexer.Property.ContainingType;
        if (value is not null && indexer is { Property.IsIndexer: true, Instance: { } dictionary }
            && evaluator.IsDictionary(owner))
        {
            RecordDictionaryValues(dictionary, value, state, input);
        }
    }

    private void AssignTupleField(IFieldReferenceOperation field, IOperation? value, QueryState state, QueryState input)
    {
        var (root, offset) = QueryValue.TupleRoot(field.Instance);
        var variable = QueryValue.TupleVariable(root);
        var index = QueryValue.TupleElementIndex(field.Field);
        if (index >= 0)
        {
            if (variable is not null)
            {
                state.Assign(state.TupleStorage(variable, offset + index), evaluator.Evaluate(value, input), evaluator.Origins(value, input));
            }

            return;
        }

        var tailOffset = QueryValue.TupleRestOffset(field.Field);
        if (tailOffset >= 0 && root?.Type is INamedTypeSymbol { IsTupleType: true } tuple)
        {
            var start = offset + tailOffset;
            var stored = input.Copy();
            for (var component = start; component < tuple.TupleElements.Length; component++)
            {
                var evidence = TryTupleElement(value, component - start, stored, out var mapped, out var origins)
                    ? mapped : QueryGuarantees.None;

                if (variable is not null)
                {
                    state.Assign(state.TupleStorage(variable, component), evidence, origins);
                }

                AssignMemberSlots(MemberSlots(tuple.TupleElements[component], root, stored), evidence, origins, state);
            }
        }
    }

    private void CopyTupleValues(object storage, ITypeSymbol? type, IOperation? value, QueryState state, QueryState input)
    {
        if (type is not INamedTypeSymbol { IsTupleType: true } tuple)
        {
            return;
        }

        for (var index = 0; index < tuple.TupleElements.Length; index++)
        {
            var target = state.TupleStorage(storage, index);
            if (TryTupleElement(value, index, input, out var evidence, out var origins))
            {
                state.Assign(target, evidence, origins);
            }
            else
            {
                state.Forget(target);
            }
        }
    }

    private void Invalidate(QueryState state, IOperation target, QueryGuarantees invalidated) =>
        state.InvalidateContents(evaluator.Origins(target, state), invalidated);

    private void InvalidateUntrackedWrite(IOperation? target, QueryState state)
    {
        if (target is IDynamicIndexerAccessOperation dynamicIndexer)
        {
            InvalidateDynamicInput(dynamicIndexer.Operation, state);
            return;
        }

        if (IndexerReceiver(target) is { } collection)
        {
            Invalidate(state, collection, QueryGuarantees.Both);
            return;
        }

        for (var receiver = MemberInstance(target); receiver is not null; receiver = MemberInstance(receiver))
        {
            if (target is IDynamicMemberReferenceOperation)
            {
                InvalidateDynamicInput(receiver, state);
                continue;
            }

            var origins = MemberReceiverElementOrigins(receiver, state);
            if (!origins.IsEmpty)
            {
                state.InvalidateElementOrdering(origins);
                return;
            }
        }
    }

    private ImmutableHashSet<IOperation> MemberReceiverElementOrigins(IOperation receiver, QueryState state)
    {
        var model = evaluator.CanRepresentElement(receiver.Type);
        if (PersistenceSymbols.IsReferenceType(receiver.Type))
        {
            return evaluator.ElementCollectionOrigins(receiver, state, requiresMember: !model);
        }

        return model ? ValueElementOrigins(receiver, state) : [];
    }

    private ImmutableHashSet<IOperation> ValueElementOrigins(IOperation receiver, QueryState state)
    {
        var locations = state.StorageTargets(Storage(receiver));
        IEnumerable<object> storage = receiver is IInstanceReferenceOperation ? locations.OfType<IOperation>() : locations;
        return [.. storage.SelectMany(location => state.GetOrigins(location))];
    }
}
