using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void ApplyArrayElement(IArrayElementReferenceOperation element, QueryState state)
    {
        if (evaluator.IsArraySlice(element))
        {
            RecordCopiedElements(element, [element.ArrayReference], state);
        }
        else
        {
            StoreElement(element, element.ArrayReference, state);
            if ((IsDelegateArray(element.ArrayReference.Type) || evaluator.IsCancellationToken(element.Type)) && ReadsMember(element))
            {
                ReadArrayElementOrigins(element, state);
            }
        }
    }

    private void ApplyPropertyRead(IPropertyReferenceOperation property, QueryState state, QueryState? exceptional)
    {
        if (property.Instance is { } instance)
        {
            if (IsRefCollectionElement(property.Property))
            {
                StoreElement(property, instance, state);
                return;
            }

            if (evaluator.IsKeyProjection(property.Property))
            {
                evaluator.CaptureKeyProjection(property, instance, state);
                return;
            }

            if (evaluator.IsTaskResult(property.Property))
            {
                CompleteTasks(instance, state, exceptional);
                return;
            }

            if (evaluator.IsLazyValue(property.Property))
            {
                ApplyLazyValue(property, instance, state, exceptional);
                return;
            }
        }

        if (property.Property.ReturnsByRef || ReadsMember(property))
        {
            ApplyDictionaryIndexerComparers(property, state, exceptional);
            if (property.Property.ContainingType.IsAnonymousType
                || (!ApplyAccessor(property, property.Property.GetMethod, property.Instance, state, exceptional: exceptional)
                    && property.Property.Type.IsReferenceType))
            {
                ReadMember(property, property.Property, property.Instance, state);
            }
        }
    }

    private void ApplyFieldRead(IFieldReferenceOperation field, QueryState state)
    {
        if (field.Instance is { } tuple && field.Field.ContainingType.IsTupleType)
        {
            ReadTupleField(field, tuple, state);
        }
        else if (field.Field.Type.IsReferenceType || UsesValueMemberStorage(field.Type))
        {
            ReadMember(field, field.Field, field.Instance, state);
        }
    }

    private void ReadTupleField(IFieldReferenceOperation field, IOperation tuple, QueryState state)
    {
        var index = QueryValue.TupleElementIndex(field.Field);
        if (index >= 0 && TryTupleElement(tuple, index, state, out var tupleEvidence, out var tupleOrigins))
        {
            state.Assign(field, tupleEvidence, tupleOrigins);
            return;
        }

        var offset = QueryValue.TupleRestOffset(field.Field);
        if (offset < 0)
        {
            return;
        }

        var tail = (INamedTypeSymbol)field.Field.Type;
        for (var component = 0; component < tail.TupleElements.Length; component++)
        {
            if (TryTupleElement(tuple, offset + component, state, out var evidence, out var origins))
            {
                state.Assign(((IOperation)field, component), evidence, origins);
            }
        }
    }
}
