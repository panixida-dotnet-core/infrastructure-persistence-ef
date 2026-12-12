using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private (ICollectionExpressionOperation? ComparerCollection, ICollectionExpressionOperation? Construction) BeginCollectionConstruction(
        IOperation operation, QueryState state, QueryState? exceptional)
    {
        var comparerCollection = operation is ICollectionExpressionOperation expression && evaluator.IsComparerCollectionExpression(expression)
            ? expression : null;
        if (comparerCollection is not null)
        {
            state.Assign(new EmptyCollection(comparerCollection), QueryGuarantees.Both, []);
            state.RecordCopiedElements(comparerCollection, []);
        }

        var construction = operation is ICollectionExpressionOperation { ConstructMethod.MethodKind: MethodKind.Constructor } expressionConstruction
            ? expressionConstruction : null;
        if (construction?.ConstructMethod is { } expressionConstructor)
        {
            ApplyTypeInitializer(expressionConstructor.ContainingType, state, exceptional);
            if (evaluator.SourceHelper(expressionConstructor) is { } method)
            {
                state.ForgetMemberValues(construction);
                state.ReplaceWith(AnalyzeSourceHelper(method, construction, state,
                    inputs: new FunctionInputs(receiver: construction, constructedMethod: expressionConstructor, bindArguments: false),
                    exceptional: exceptional));
            }
        }

        if (operation is IObjectCreationOperation concurrent && evaluator.IsConcurrentDictionary(concurrent.Type))
        {
            var startsEmpty = concurrent.Arguments.All(argument => argument.Parameter?.Name != QueryParameterNames.Collection);
            state.Assign(new DictionaryValues(concurrent), startsEmpty ? QueryGuarantees.Both : QueryGuarantees.None, []);
        }
        else if (operation is IObjectCreationOperation dictionary && evaluator.IsDictionary(dictionary.Type))
        {
            state.Assign(new DictionaryValues(dictionary), QueryGuarantees.None, []);
        }

        return (comparerCollection, construction);
    }

    private void ApplyConstructorComparers(IObjectCreationOperation creation, IOperation source, QueryState state, QueryState? exceptional)
    {
        var comparers = evaluator.CollectionConstructorComparers(creation, source, state).ToArray();
        var defaultMethods = evaluator.DefaultConstructorComparerMethods(creation, source, state).ToArray();
        if (comparers.Length == 0 && defaultMethods.Length == 0)
        {
            return;
        }

        var origins = evaluator.IsDictionary(creation.Type)
            ? DictionaryKeyOrigins(evaluator.InputOrigins(source, state), state) : [source];
        var element = new QueryValue.CallbackArgument(evaluator.InputEvidence(source, state) & QueryGuarantees.Mapped, origins);
        var callback = new Callback([element, element], enumeratesResult: false, returnsResult: false);
        var targets = comparers.Select(target => (Target: (IOperation?)target.Operation, Callback: callback.ForComparer(target.Method)))
            .Concat(DefaultComparerTargets(source, defaultMethods, element, element, state));
        ApplyCallbackTargets(creation, state, targets, count: null, exceptional);
    }

    private void ApplyCollectionExpressionInsertion(ICollectionExpressionOperation collection, IOperation element, QueryState state,
        QueryState? exceptional)
    {
        var spread = (element as ISpreadOperation)?.Operand;
        var count = spread is null ? 1 : evaluator.KnownElementCount(spread);
        if (count == 0)
        {
            return;
        }

        ApplyStoredComparers(collection, [collection], spread ?? element, state, exceptional, bulk: count != 1);
        state.Forget(new EmptyCollection(collection));
        if (evaluator.HasReferenceElements)
        {
            RecordTransferredElements(collection, spread is null ? element : null, spread, state);
        }
    }

    private void ApplySourceCollectionInsertion(ICollectionExpressionOperation collection, IOperation element, QueryState state, QueryState? exceptional)
    {
        if (!functions.CollectionInsertions.TryGetValue(element, out var insertion))
        {
            insertion = evaluator.CollectionInsertionMethod(collection, element, cancellationToken);
            functions.CollectionInsertions.Add(element, insertion);
        }

        if (insertion is null || IsOmittedPartialMethod(insertion) || evaluator.SourceHelper(insertion, dispatchResolved: true) is null)
        {
            return;
        }

        var spread = (element as ISpreadOperation)?.Operand;
        var count = spread is null ? 1 : evaluator.KnownElementCount(spread);
        if (count == 0)
        {
            return;
        }

        var receiver = new QueryValue.CallbackArgument(QueryGuarantees.None, [collection]);
        var value = spread is null ? new QueryValue.CallbackArgument(evaluator.InputEvidence(element, state), evaluator.InputOrigins(element, state))
            : new QueryValue.CallbackArgument(evaluator.InputEvidence(spread, state) & QueryGuarantees.Mapped, [spread]);
        var arguments = insertion.IsExtensionMethod ? ImmutableArray.Create(receiver, value) : [value];
        var callback = new Callback(arguments, enumeratesResult: false, returnsResult: false, binding: (insertion, insertion.IsStatic ? null : receiver));
        ApplyCallbackTargets(collection, state, [(element, callback)], count, exceptional);
    }

    private void ApplyCollectionBuilder(ICollectionExpressionOperation collection, QueryState state, QueryState? exceptional)
    {
        if (collection.ConstructMethod is not { IsStatic: true } factory || !TryGetSourceBody(factory, out var method, out var body))
        {
            return;
        }

        ApplyTypeInitializer(factory.ContainingType, state, exceptional);
        state.ForgetSourceResult(collection);
        var callback = new Callback([], enumeratesResult: false, returnsResult: true);
        if (AnalyzeFunction(body, method, collection, state,
            inputs: new FunctionInputs(constructedMethod: factory, valueArguments: [collection], callback: callback, bindArguments: false),
            effects: new FunctionEffects(exceptional: exceptional)) is { } result)
        {
            state.ReplaceWith(result);
            state.StoreSourceResult(collection, state.Get(collection), state.GetOrigins(collection));
        }
    }
}
