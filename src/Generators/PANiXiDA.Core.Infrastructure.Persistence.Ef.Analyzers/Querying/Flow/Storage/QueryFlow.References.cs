using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private object? Storage(IOperation operation)
    {
        switch (operation.Kind)
        {
            case OperationKind.LocalReference:
                return ((ILocalReferenceOperation)operation).Local;
            case OperationKind.ParameterReference:
                return ((IParameterReferenceOperation)operation).Parameter;
            case OperationKind.FlowCaptureReference:
                return ((IFlowCaptureReferenceOperation)operation).Id;
            case OperationKind.InstanceReference:
                return operation is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance, Type.IsValueType: true }
                    ? (graph, InstanceReferenceKind.ContainingTypeInstance) : null;
            case OperationKind.ArrayElementReference:
                return operation;
            case OperationKind.PropertyReference:
                return IsRefCollectionElement(((IPropertyReferenceOperation)operation).Property) ? operation : null;
            case OperationKind.ImplicitIndexerReference:
                var indexer = (IImplicitIndexerReferenceOperation)operation;
                return indexer.IndexerSymbol is IPropertySymbol property && IsRefCollectionElement(property) ? indexer : null;
            case OperationKind.Invocation:
                var method = ((IInvocationOperation)operation).TargetMethod;
                return method.ReturnsByRef || method.ReturnsByRefReadonly ? operation : null;
            case OperationKind.DeclarationExpression:
                return Storage(((IDeclarationExpressionOperation)operation).Expression);
            case OperationKind.Conversion:
                var conversion = (IConversionOperation)operation;
                return conversion.OperatorMethod is null ? Storage(conversion.Operand) : null;
            default:
                return null;
        }
    }

    private ImmutableHashSet<object> StorageLocations(IOperation operation, QueryState state)
    {
        if (ResolvedStorage(operation, state) is { } storage)
        {
            return state.StorageTargets(storage);
        }

        return operation switch
        {
            IConversionOperation { OperatorMethod: null } conversion => StorageLocations(conversion.Operand, state),
            IFieldReferenceOperation field when PersistenceSymbols.IsReferenceType(field.Type) || UsesValueMemberStorage(field.Type) =>
                [.. MemberSlots(field.Field, field.Instance, state)],
            IPropertyReferenceOperation property when UsesValueMemberStorage(property.Type) && QueryValue.IsAutoProperty(property.Property) =>
                [.. MemberSlots(property.Property, property.Instance, state)],
            _ => []
        };
    }

    private object? ResolvedStorage(IOperation operation, QueryState state) => Storage(operation)
        ?? (operation is IPropertyReferenceOperation property && state.HasStorageTargets(property) ? property : null);

    private void BindStorage(QueryState state, object target, IOperation source, bool capturesReference = false)
    {
        if (capturesReference || UsesValueMemberStorage(source.Type))
        {
            var locations = StorageLocations(source, state);
            if (!locations.IsEmpty)
            {
                state.BindStorageTargets(target, locations);
                return;
            }
        }

        state.BindStorage(target, Storage(source));
    }

    private bool IsRefCollectionElement(IPropertySymbol property) => (property.ReturnsByRef || property.ReturnsByRefReadonly)
        && (property.IsIndexer || evaluator.IsSpanEnumeratorCurrent(property) || evaluator.IsLinkedListNodeValue(property));

    private IOperation? IndexerReceiver(IOperation? operation) => operation switch
    {
        IPropertyReferenceOperation property when property.Property.IsIndexer || evaluator.IsLinkedListNodeValue(property.Property) => property.Instance,
        IImplicitIndexerReferenceOperation { IndexerSymbol: IPropertySymbol { IsIndexer: true } } indexer => indexer.Instance,
        IDynamicIndexerAccessOperation indexer => indexer.Operation,
        _ => null
    };

    private static bool WritesArgument(IArgumentOperation argument) => argument.Parameter?.RefKind is RefKind.Ref or RefKind.Out;

    private static bool CanBindArgumentStorage(IArgumentOperation argument, RefKind kind) => kind != RefKind.None
        && (kind is RefKind.Ref or RefKind.Out || argument.Value is not IConversionOperation { Conversion.IsIdentity: false });

    private void ForgetReferenceArguments(IEnumerable<IArgumentOperation> arguments, QueryState state)
    {
        foreach (var value in arguments.Where(WritesArgument).Select(argument => argument.Value))
        {
            if (ResolvedStorage(value, state) is { } storage)
            {
                state.ForgetStorage(storage);
                continue;
            }

            var members = StorageLocations(value, state);
            if (members.IsEmpty)
            {
                InvalidateUntrackedWrite(value, state);
                continue;
            }

            foreach (var member in members)
            {
                state.Forget(member);
            }
        }
    }

    private bool BindCollectionReference(QueryValue.InvocationTarget call, QueryState state)
    {
        if (evaluator.ReferencedDictionary(call) is { } dictionary)
        {
            var owners = evaluator.InputOrigins(dictionary, state).DefaultIfEmpty(dictionary).ToImmutableHashSet();
            var values = StoredDictionaryValues(owners, state).ToImmutableHashSet();
            var evidence = values.Aggregate(QueryGuarantees.Mapped, (known, value) => known & evaluator.Evaluate(value, state));
            if (call.Method.Name == QueryMemberNames.GetValueRefOrAddDefault)
            {
                foreach (var owner in owners)
                {
                    state.Forget(new EmptyCollection(owner));
                }

                if (call.Method.ReturnType.IsValueType)
                {
                    evidence = QueryGuarantees.None;
                }
            }

            state.StoreDictionaryReference(call.Operation, evidence, owners, values);
            return true;
        }

        if (evaluator.ReferencedCollection(call) is not { } source)
        {
            return false;
        }

        state.StoreElement(call.Operation, evaluator.InputEvidence(source, state) & QueryGuarantees.Mapped, evaluator.InputOrigins(source, state));
        return true;
    }
}
