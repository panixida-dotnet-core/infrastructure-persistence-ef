using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

internal sealed partial class QueryState
{
    internal (object Storage, int Index) TupleStorage(object storage, int index) => (Key(storage), index);

    internal bool TryGetTupleElement(object storage, int index, out QueryGuarantees evidence, out ImmutableHashSet<IOperation> origins)
    {
        var found = _values.TryGetValue(TupleStorage(storage, index), out var value);
        evidence = value.Evidence;
        origins = found ? value.Origins : [];
        return found;
    }

    internal void AssignReceiver(ControlFlowGraph scope, QueryGuarantees evidence, ImmutableHashSet<IOperation> origins) =>
        Assign((scope, InstanceReferenceKind.ContainingTypeInstance), evidence, origins);

    internal void RecordYield(YieldedElements storage, QueryGuarantees evidence, ImmutableHashSet<IOperation> origins)
    {
        var yielded = new QueryValueState(evidence, origins);
        _values[storage] = _values.TryGetValue(storage, out var prior) ? prior.Merge(yielded) : yielded;
    }

    internal QueryGuarantees ReceiverEvidence() => ReadReceiver()?.Evidence ?? QueryGuarantees.None;

    internal ImmutableHashSet<IOperation> ReceiverOrigins(IOperation instance) =>
        ReadReceiver()?.Origins ?? [instance];

    private QueryValueState? ReadReceiver()
    {
        for (var scope = _scope; scope is not null; scope = scope.Parent)
        {
            if (_values.TryGetValue((scope, InstanceReferenceKind.ContainingTypeInstance), out var receiver))
            {
                return receiver;
            }
        }

        return null;
    }

    internal QueryGuarantees? GetEvaluation(IOperation operation) =>
        _values.TryGetValue(ValueTuple.Create(operation), out var evaluated) ? evaluated.Evidence : null;

    internal ImmutableHashSet<IOperation>? GetEvaluationOrigins(IOperation operation) =>
        _values.TryGetValue(ValueTuple.Create(operation), out var evaluated) ? evaluated.Origins : null;

    internal void StoreEvaluation(IOperation operation, QueryGuarantees evidence, ImmutableHashSet<IOperation> origins) =>
        Assign(ValueTuple.Create(operation), evidence, origins);

    internal (QueryGuarantees Evidence, ImmutableHashSet<IOperation> Origins)? GetSourceResult(IOperation operation) =>
        operation is IAwaitOperation or IInvocationOperation or IPropertyReferenceOperation or IEventReferenceOperation or IDynamicMemberReferenceOperation
            or IFieldReferenceOperation or IArrayElementReferenceOperation
            or ICollectionExpressionOperation { ConstructMethod.IsStatic: true }
            or IPatternOperation or IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.PatternInput }
            or IConversionOperation { OperatorMethod: not null }
            or IUnaryOperation { OperatorMethod: not null } or IBinaryOperation { OperatorMethod: not null }
            or ICompoundAssignmentOperation { OperatorMethod: not null } or IIncrementOrDecrementOperation { OperatorMethod: not null }
        && _values.TryGetValue(new SourceResult(operation), out var result) ? (result.Evidence, result.Origins) : null;

    internal void StoreSourceResult(IOperation operation, QueryGuarantees evidence, ImmutableHashSet<IOperation> origins)
    {
        _values.Remove(ValueTuple.Create(operation));
        Assign(new SourceResult(operation), evidence, origins);
    }

    internal void ForgetSourceResult(IOperation operation)
    {
        _values.Remove(ValueTuple.Create(operation));
        _values.Remove(new SourceResult(operation));
    }

    private QueryValueState Read(object storage) =>
        _values.TryGetValue(storage, out var value) ? value : QueryValueState.Unknown;

    private QueryValueState ReadValue(object storage)
    {
        var key = Key(storage);
        if (storage is CaptureId || !_references.TryGetValue(key, out var locations))
        {
            return Read(key);
        }

        QueryValueState? result = null;
        foreach (var location in locations)
        {
            var value = Read(location);
            result = result?.Merge(value) ?? value;
        }

        return result ?? QueryValueState.Unknown;
    }

    private readonly struct SourceResult(IOperation operation)
    {
        internal IOperation Operation { get; } = operation;
    }
}
