using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Modules;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue(PersistenceModule module, ITypeSymbol model, ITypeSymbol? sortModel, INamedTypeSymbol? repository,
    QueryGuarantees pagination, QueryGuarantees basePagination, QueryValue.RepositoryReceiver? repositoryReceiver = null)
{
    private readonly ImmutableDictionary<ITypeParameterSymbol, ITypeSymbol> _typeArguments =
        ImmutableDictionary.Create<ITypeParameterSymbol, ITypeSymbol>(SymbolEqualityComparer.Default);

    internal void CaptureEvaluation(IOperation operation, QueryState state)
    {
        var value = PersistenceOperations.ArgumentValue(operation);
        state.StoreEvaluation(operation, EvaluateCurrent(value, state), CurrentOrigins(value, state));
    }

    internal ImmutableHashSet<IOperation> Origins(IOperation? operation, QueryState state) =>
        operation is null ? [] : state.GetEvaluationOrigins(operation) ?? CurrentOrigins(operation, state);

    internal ImmutableHashSet<IOperation> CallableOrigins(IOperation? operation, QueryState state)
    {
        var origins = Origins(operation, state);
        return origins.Except(origins.OfType<IInvocationOperation>().Where(call => IsInvocationMarker(call, state)));
    }

    private bool IsInvocationMarker(IInvocationOperation call, QueryState state)
    {
        if (IsAnalyzedCall(call))
        {
            var result = state.GetOrigins(call);
            return !result.IsEmpty && !result.Contains(call);
        }

        return call.TargetMethod.Name == nameof(System.Threading.Tasks.Task.FromResult) && IsAwaitable(call.TargetMethod.ContainingType);
    }

    private ImmutableHashSet<IOperation> CurrentOrigins(IOperation operation, QueryState state)
    {
        if (state.GetSourceResult(operation) is { } result)
        {
            return result.Origins;
        }

        if (ValueOperand(operation) is { } operand)
        {
            return Origins(operand, state);
        }

        return operation switch
        {
            ILocalReferenceOperation local => state.GetOrigins(local.Local),
            IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } instance => state.ReceiverOrigins(instance),
            IParameterReferenceOperation parameter => ParameterOrigins(parameter, state),
            IFlowCaptureReferenceOperation capture => state.GetOrigins(capture.Id),
            IDelegateCreationOperation creation => Origins(creation.Target, state),
            IPropertyReferenceOperation { Instance: { } owner } property when IsValueProperty(property.Property) => Origins(owner, state),
            IImplicitIndexerReferenceOperation { IndexerSymbol: IMethodSymbol method } indexer when IsStorageView(method) => Origins(indexer.Instance, state),
            IObjectCreationOperation creation => CreationOrigins(creation, state),
            IInvocationOperation call => CurrentInvocationOrigins(call, state),
            _ => [operation]
        };
    }

    private static ImmutableHashSet<IOperation> ParameterOrigins(IParameterReferenceOperation parameter, QueryState state)
    {
        var origins = state.GetOrigins(parameter.Parameter);
        return origins.IsEmpty && PersistenceSymbols.IsDelegate(parameter.Type) ? [parameter] : origins;
    }

    private ImmutableHashSet<IOperation> CreationOrigins(IObjectCreationOperation creation, QueryState state)
    {
        if (creation.Arguments.Length == 1 && (IsValueTask(creation.Type) || IsTaskValueTaskWrapper(creation) || PersistenceSymbols.IsNullable(creation.Type)))
        {
            return Origins(creation.Arguments[0], state);
        }

        return BackingCollection(creation) is { } collection ? Origins(collection, state) : [creation];
    }

    private ImmutableHashSet<IOperation> CurrentInvocationOrigins(IInvocationOperation call, QueryState state)
    {
        if (!IsAnalyzedCall(call))
        {
            return InvocationOrigins(new InvocationTarget(call), state);
        }

        var result = state.GetOrigins(call);
        return state.ForwardsTask(call) ? result : result.Add(call);
    }

    internal QueryGuarantees Evaluate(IOperation? operation, QueryState state) =>
        operation is null ? QueryGuarantees.None : state.GetEvaluation(operation) ?? EvaluateCurrent(operation, state);

    private QueryGuarantees EvaluateCurrent(IOperation operation, QueryState state)
    {
        if (state.GetSourceResult(operation) is { } result)
        {
            return result.Evidence;
        }

        if (PersistenceOperations.IsNullConstant(operation))
        {
            return EmptyResultEvidence(operation.Type);
        }

        if (ValueOperand(operation) is { } operand)
        {
            return Evaluate(operand, state);
        }

        switch (operation.Kind)
        {
            case OperationKind.LocalReference:
                return state.Get(((ILocalReferenceOperation)operation).Local);
            case OperationKind.InstanceReference:
                if (((IInstanceReferenceOperation)operation).ReferenceKind == InstanceReferenceKind.ContainingTypeInstance)
                {
                    return state.ReceiverEvidence();
                }

                break;
            case OperationKind.ParameterReference:
                return state.Get(((IParameterReferenceOperation)operation).Parameter);
            case OperationKind.FlowCaptureReference:
                return state.Get(((IFlowCaptureReferenceOperation)operation).Id);
            case OperationKind.Invocation:
                var call = (IInvocationOperation)operation;
                return IsAnalyzedCall(call) ? state.Get(call) : Invocation(new InvocationTarget(call), state);
            case OperationKind.ObjectCreation:
                return Creation((IObjectCreationOperation)operation, state);
            case OperationKind.ArrayElementReference:
                var element = (IArrayElementReferenceOperation)operation;
                return Evaluate(element.ArrayReference, state) & (IsArraySlice(element) ? QueryGuarantees.Both : QueryGuarantees.Mapped);
            case OperationKind.PropertyReference:
                return EvaluateProperty((IPropertyReferenceOperation)operation, state);
            case OperationKind.ImplicitIndexerReference:
                return EvaluateIndexer((IImplicitIndexerReferenceOperation)operation, state);
            case OperationKind.FieldReference:
                var field = (IFieldReferenceOperation)operation;
                if (field.Field.ContainingType.IsTupleType)
                {
                    return state.Get(field);
                }

                break;
            case OperationKind.ArrayCreation:
                return ArrayCreation((IArrayCreationOperation)operation, state);
            case OperationKind.CollectionExpression:
                var collection = (ICollectionExpressionOperation)operation;
                return Collection(collection.Elements, state, collection.Type);
            case OperationKind.Spread:
                return Evaluate(((ISpreadOperation)operation).Operand, state);
        }

        return QueryGuarantees.None;
    }

    private IOperation? ValueOperand(IOperation operation) => operation.Kind switch
    {
        OperationKind.Argument => ((IArgumentOperation)operation).Value,
        OperationKind.Await => ((IAwaitOperation)operation).Operation,
        OperationKind.TranslatedQuery => ((ITranslatedQueryOperation)operation).Operation,
        OperationKind.SimpleAssignment => ((ISimpleAssignmentOperation)operation).Value,
        OperationKind.Conversion when PreservesStorage((IConversionOperation)operation) => ((IConversionOperation)operation).Operand,
        _ => null
    };

    private QueryGuarantees EvaluateProperty(IPropertyReferenceOperation operation, QueryState state)
    {
        var property = operation.Property;
        if (IsCollectionIndexer(property) || IsLinkedListNodeValue(property))
        {
            return Evaluate(operation.Instance, state) & QueryGuarantees.Mapped;
        }

        if (IsKeyProjection(property))
        {
            return KeyEvidence(state.GetOrigins(operation), state);
        }

        return IsValueProperty(property) ? Evaluate(operation.Instance, state) : QueryGuarantees.None;
    }

    private QueryGuarantees EvaluateIndexer(IImplicitIndexerReferenceOperation operation, QueryState state) => operation.IndexerSymbol switch
    {
        IPropertySymbol property when IsCollectionIndexer(property) => Evaluate(operation.Instance, state) & QueryGuarantees.Mapped,
        IMethodSymbol method when IsListSlice(method) || IsStorageView(method) => Evaluate(operation.Instance, state),
        _ => QueryGuarantees.None
    };

    private QueryGuarantees EmptyResultEvidence(ITypeSymbol? type) =>
        type is not null && ReadQueries.ResultModel(ResolveBoundType(type), module) is not null
            ? QueryGuarantees.None : QueryGuarantees.Both;

    private QueryValue(PersistenceModule module, ITypeSymbol model, ITypeSymbol? sortModel, INamedTypeSymbol? repository,
        QueryGuarantees pagination, QueryGuarantees basePagination, QueryValue.RepositoryReceiver? repositoryReceiver,
        ImmutableDictionary<ITypeParameterSymbol, ITypeSymbol> typeArguments)
        : this(module, model, sortModel, repository, pagination, basePagination, repositoryReceiver)
    {
        _typeArguments = typeArguments;
    }
}
