using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void Assign(QueryState state, object storage, IOperation value) =>
        state.Assign(storage, evaluator.Evaluate(value, state), evaluator.Origins(value, state));

    private ObjectMember[] MemberSlots(ISymbol member, IOperation? owner, QueryState state)
    {
        if (member is IFieldSymbol { ContainingType.IsTupleType: true } tupleField)
        {
            var (root, offset) = QueryValue.TupleRoot(owner);
            if (offset > 0 && root?.Type is INamedTypeSymbol { IsTupleType: true } tuple
                && QueryValue.TupleElementIndex(tupleField) is var index && index >= 0)
            {
                owner = root;
                tupleField = tuple.TupleElements[offset + index];
            }

            member = TupleMember(tupleField);
        }

        if (owner is null)
        {
            return member.IsStatic ? [new ObjectMember(null, evaluator.ResolveStaticMember(member))] : [];
        }

        return [.. MemberOwners(owner, state).Select(origin => new ObjectMember(origin, member.OriginalDefinition))];
    }

    private IEnumerable<object> MemberOwners(IOperation owner, QueryState state)
    {
        if (UsesValueMemberStorage(owner.Type))
        {
            var locations = StorageLocations(owner, state);
            if (!locations.IsEmpty)
            {
                return locations;
            }
        }

        return evaluator.InputOrigins(owner, state);
    }

    private static bool UsesValueMemberStorage(ITypeSymbol? type) =>
        ArithmeticType(type) is INamedTypeSymbol { TypeKind: TypeKind.Struct, SpecialType: SpecialType.None };

    private static IFieldSymbol TupleMember(IFieldSymbol field) => (field.CorrespondingTupleField ?? field).OriginalDefinition;

    private bool TryTupleElement(IOperation? tuple, int index, QueryState state, out QueryGuarantees evidence, out ImmutableHashSet<IOperation> origins)
    {
        if (QueryValue.TupleVariable(tuple) is CaptureId capture && state.TryGetTupleElement(capture, index, out evidence, out origins))
        {
            return true;
        }

        var tupleType = tuple is IArgumentOperation argument ? argument.Value.Type : tuple?.Type;
        if (tupleType is INamedTypeSymbol { IsTupleType: true } type && index < type.TupleElements.Length)
        {
            var member = TupleMember(type.TupleElements[index]);
            ObjectMember[] slots = tuple is IArgumentOperation ? [new ObjectMember(tuple, member)]
                : [.. StorageLocations(tuple!, state).Select(location => new ObjectMember(location, member))];
            if (TryReadMemberSlots(slots, state, out evidence, out origins))
            {
                return true;
            }
        }

        return evaluator.TryTupleElement(tuple, index, state, out evidence, out origins);
    }

    private void ReadMember(IOperation reference, ISymbol member, IOperation? owner, QueryState state)
    {
        if (TryReadMemberSlots(MemberSlots(member, owner, state), state, out var evidence, out var origins))
        {
            state.StoreSourceResult(reference, evidence, origins);
        }
        else
        {
            state.ForgetSourceResult(reference);
        }
    }

    private static bool TryReadMemberSlots(ObjectMember[] slots, QueryState state, out QueryGuarantees evidence,
        out ImmutableHashSet<IOperation> origins)
    {
        if (!slots.Any(slot => state.HasValue(slot)))
        {
            evidence = QueryGuarantees.None;
            origins = [];
            return false;
        }

        evidence = slots.Aggregate(QueryGuarantees.Both, (known, slot) => known & state.Get(slot));
        origins = [.. slots.SelectMany(slot => state.GetOrigins(slot))];
        return true;
    }

    private void AssignMember(IOperation target, IOperation? value, QueryState state, QueryState input)
    {
        var (member, owner) = target switch
        {
            IFieldReferenceOperation field
                when field.Field.ContainingType.IsTupleType || field.Field.Type.IsReferenceType || UsesValueMemberStorage(field.Field.Type)
                => ((ISymbol?)field.Field, field.Instance),
            IPropertyReferenceOperation property when (property.Property.Type.IsReferenceType || UsesValueMemberStorage(property.Property.Type))
                && QueryValue.IsAutoProperty(property.Property)
                => (property.Property, property.Instance),
            IEventReferenceOperation reference => (evaluator.GetFieldLikeEvent(reference.Event), reference.Instance),
            _ => (null, null)
        };
        if (member is null)
        {
            return;
        }

        var slots = MemberSlots(member, owner, input);
        if (UsesValueMemberStorage(target.Type))
        {
            CopyValueMembers([.. slots.Cast<object>()], value, state, input, target.Type);
            return;
        }

        AssignMemberSlots(slots, evaluator.Evaluate(value, input), evaluator.Origins(value, input), state);
    }

    private static void AssignMemberSlots(ObjectMember[] slots, QueryGuarantees evidence, ImmutableHashSet<IOperation> origins, QueryState state)
    {
        if (slots.Length == 1)
        {
            state.Assign(slots[0], evidence, origins);
            return;
        }

        foreach (var slot in slots)
        {
            state.Assign(slot, state.Get(slot) & evidence, state.GetOrigins(slot).Union(origins));
        }
    }

    private void CopyValueMembers(ImmutableHashSet<object> locations, IOperation? value, QueryState state, QueryState input, ITypeSymbol? type)
    {
        if (locations.Count == 0)
        {
            return;
        }

        var sources = value is null ? [] : MemberOwners(value, input).ToArray();
        var original = locations.Count > 1 && ReferenceEquals(state, input) ? input.Copy() : input;
        var components = GetTupleValues(type, value, input);
        foreach (var location in locations)
        {
            state.CopyMemberValues(sources, location, original, replaces: locations.Count == 1);
        }

        foreach (var (member, evidence, origins) in components)
        {
            AssignMemberSlots([.. locations.Select(location => new ObjectMember(location, member))], evidence, origins, state);
        }
    }

    private (IFieldSymbol Member, QueryGuarantees Evidence, ImmutableHashSet<IOperation> Origins)[] GetTupleValues(ITypeSymbol? type,
        IOperation? value, QueryState input) => type is INamedTypeSymbol { IsTupleType: true } tuple && value is not null
        ? [.. tuple.TupleElements.Select((field, index) => TryTupleElement(value, index, input, out var evidence, out var origins)
            ? (TupleMember(field), evidence, origins) : (TupleMember(field), QueryGuarantees.None, ImmutableHashSet<IOperation>.Empty))] : [];

    private static IOperation? MemberInstance(IOperation? operation) => operation switch
    {
        IFieldReferenceOperation field => field.Instance,
        IPropertyReferenceOperation { Property.IsIndexer: false } property => property.Instance,
        IDynamicMemberReferenceOperation member => member.Instance,
        _ => null
    };

    private List<ObjectMember> RecordMemberSlots(IOperation input, ISymbol member, QueryState state)
    {
        var result = new List<ObjectMember>();
        var pending = new Queue<IOperation>();
        var visited = new HashSet<IOperation>();
        pending.Enqueue(input);
        while (pending.Count > 0)
        {
            var value = pending.Dequeue();
            if (!visited.Add(value))
            {
                continue;
            }

            var argumentSlot = new ObjectMember(value, member.OriginalDefinition);
            if (value is IArgumentOperation && state.HasValue(argumentSlot))
            {
                result.Add(argumentSlot);
                continue;
            }

            var slots = MemberSlots(member, value, state).Where(slot => state.HasValue(slot)).ToArray();
            if (slots.Length > 0)
            {
                result.AddRange(slots);
                continue;
            }

            var sources = PersistenceOperations.LiteralCollectionElements(value)
                ?? evaluator.InputOrigins(evaluator.ElementSource(value) ?? value, state).Concat(state.CopiedElementOrigins(value));
            foreach (var source in sources)
            {
                pending.Enqueue(source);
            }
        }

        return result;
    }
}
