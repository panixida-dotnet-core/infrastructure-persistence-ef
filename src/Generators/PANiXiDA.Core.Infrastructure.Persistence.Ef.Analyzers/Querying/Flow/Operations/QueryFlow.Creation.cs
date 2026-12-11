using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private static (INamedTypeSymbol? Type, bool FieldAccess) InitializationTarget(IOperation operation) => operation.Kind switch
    {
        OperationKind.ObjectCreation => (((IObjectCreationOperation)operation).Constructor!.ContainingType, false),
        OperationKind.Invocation => MethodInitialization(((IInvocationOperation)operation).TargetMethod),
        OperationKind.FieldReference => ((IFieldReferenceOperation)operation).Field is { IsStatic: true, IsConst: false } field
            && ReadsMember(operation) ? (field.ContainingType, true) : default,
        OperationKind.PropertyReference => ((IPropertyReferenceOperation)operation).Property is { IsStatic: true } property
            && ReadsMember(operation) ? (property.ContainingType, QueryValue.IsAutoProperty(property)) : default,
        OperationKind.EventAssignment => EventReference((IEventAssignmentOperation)operation).Event is { IsStatic: true } item
            ? (item.ContainingType, false) : default,
        _ => default
    };

    private static (INamedTypeSymbol? Type, bool FieldAccess) MethodInitialization(IMethodSymbol method) =>
        method is { MethodKind: MethodKind.Constructor } or { IsStatic: true, MethodKind: not MethodKind.LocalFunction }
            ? (method.ContainingType, false) : default;

    private void ApplyObjectCreation(IObjectCreationOperation creation, QueryState state, QueryState? exceptional)
    {
        if (evaluator.IsCancellationSource(creation.Type))
        {
            state.InitializeCancellationSource(creation);
        }

        var constructor = creation.Constructor!;
        if (evaluator.SourceHelper(constructor) is { } sourceConstructor)
        {
            state.ReplaceWith(AnalyzeSourceHelper(sourceConstructor, creation, state,
                inputs: new FunctionInputs(receiver: creation, constructedMethod: constructor),
                exceptional: exceptional)
                ?? UnknownCallEffects(creation, state));
        }
        else
        {
            ForgetReferenceArguments(creation.Arguments, state);
        }

        if (evaluator.IsPriorityQueue(creation.Type))
        {
            ApplyPriorityQueueCreation(creation, state, exceptional);
        }

        var collectionSource = evaluator.CollectionConstructorSource(creation);
        RecordCollectionState(creation, collectionSource, state);
        if (collectionSource is not null)
        {
            if (evaluator.UsesCollectionConstructorFastPath(creation))
            {
                ApplyCollectionFastPath(constructor, collectionSource, state, exceptional, readsElements: true, atMostOne: false);
            }
            else
            {
                ApplyDeferredEffects(collectionSource, state, exceptional);
            }

            ApplyConstructorComparers(creation, collectionSource, state, exceptional);
            RecordCopiedElements(creation, [collectionSource], state);
        }

        if (evaluator.IsLazyType(creation.Type))
        {
            var factories = QueryValue.LazyFactory(creation) is { } factory
                ? evaluator.CallableOrigins(factory, state).DefaultIfEmpty(factory).ToImmutableHashSet() : [];
            state.Assign(new LazyFactory(creation), QueryGuarantees.Both, factories);
            state.Forget(new LazyValue(creation));
            state.Forget(new LazyInitialized(creation));
        }

        if (evaluator.IsDictionary(creation.Type))
        {
            var sources = evaluator.InputOrigins(collectionSource, state);
            var evidence = collectionSource is null ? QueryGuarantees.Mapped : QueryValue.KeyEvidence(sources, state);
            state.Assign(new KeyedCollectionKeys(creation), evidence, DictionaryKeyOrigins(sources, state));
            var values = new DictionaryValues(creation);
            if (!sources.IsEmpty)
            {
                state.Assign(values, QueryGuarantees.None, state.GetOrigins(values).Union(StoredDictionaryValues(sources, state)));
            }
        }
    }

    private void ApplyTuple(ITupleOperation literal, QueryState state)
    {
        var fields = (literal.Type as INamedTypeSymbol)?.TupleElements ?? [];
        for (var componentIndex = 0; componentIndex < literal.Elements.Length; componentIndex++)
        {
            var component = literal.Elements[componentIndex];
            Assign(state, ((IOperation)literal, componentIndex), component);
            if (!fields.IsDefaultOrEmpty)
            {
                var slot = new ObjectMember(literal, TupleMember(fields[componentIndex]));
                Assign(state, slot, component);
                if (UsesValueMemberStorage(component.Type))
                {
                    CopyValueMembers([slot], component, state, state, component.Type);
                }
            }
        }
    }
}
