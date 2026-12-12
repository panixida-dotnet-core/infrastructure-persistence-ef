using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void ApplyDirectDefaultComparer(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if (call.Method.Name is not (nameof(object.GetHashCode) or nameof(object.Equals) or nameof(System.Collections.IComparer.Compare)) || call.Argument(0) is not { } first)
        {
            return;
        }

        var methods = evaluator.DirectDefaultComparerMethods(call, first, state).ToArray();
        var second = call.Argument(1);
        if (methods.Length == 0 || HasNullValue(first, state) || (second is not null && HasNullValue(second, state)))
        {
            return;
        }

        var targets = methods.Select(method => (Target: (IOperation?)first,
            Callback: DefaultComparerTarget(method, ComparerOperand(first, method, state), second is null ? default : ComparerOperand(second, method, state), state)));
        ApplyCallbackTargets(call.Operation, state, targets, count: 1, exceptional);
    }

    private void ApplyFrameworkHashing(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if (!evaluator.HashesArguments(call.Method))
        {
            return;
        }

        var comparer = call.Method.Name == nameof(List<>.Add) ? call.Argument(1) : null;
        var hashesWithDefault = evaluator.UsesDefaultComparer(comparer, state, equality: true);
        foreach (var parameter in call.Method.Parameters)
        {
            if (call.Argument(parameter.Ordinal) is not { } argument || argument == comparer || HasNullValue(argument, state))
            {
                continue;
            }

            var targets = hashesWithDefault ? evaluator.ArgumentHashMethods(argument, state).Select(method => (Target: (IOperation?)argument,
                Callback: DefaultComparerTarget(method, ComparerOperand(argument, method, state), default, state))) : [];
            if (comparer is not null)
            {
                var value = new QueryValue.CallbackArgument(evaluator.InputEvidence(argument, state), evaluator.InputOrigins(argument, state));
                var callback = new Callback([value], enumeratesResult: false, returnsResult: false);
                targets = targets.Concat(evaluator.ComparerCallbacks(evaluator.InputOrigins(comparer, state), state, equality: true,
                    hashesOnly: true, comparerContract: call.Parameter(comparer)!.Type)
                    .Select(target => (Target: (IOperation?)target.Operation, Callback: callback.ForComparer(target.Method))));
            }

            ApplyCallbackTargets(call.Operation, state, targets, count: 1, exceptional);
        }
    }

    private QueryValue.CallbackArgument ComparerOperand(IArgumentOperation argument, QueryValue.DefaultComparerCallback method, QueryState state) =>
        new(evaluator.InputEvidence(argument, state), method.Components.IsDefaultOrEmpty ? evaluator.InputOrigins(argument, state) : [argument]);

    private bool HasNullValue(IOperation operation, QueryState state) => PersistenceOperations.IsNullConstant(PersistenceOperations.ArgumentValue(operation))
        || AllOriginsNull(evaluator.InputOrigins(operation, state));

    private static bool AllOriginsNull(ImmutableHashSet<IOperation> origins) =>
        !origins.IsEmpty && origins.All(PersistenceOperations.IsNullConstant);

    private void ApplyObjectEquality(IInvocationOperation call, IArgumentOperation left, IArgumentOperation right, QueryState state,
        QueryState? exceptional)
    {
        var leftOrigins = evaluator.InputOrigins(left, state);
        var rightOrigins = evaluator.InputOrigins(right, state);
        if (AllOriginsNull(leftOrigins) || AllOriginsNull(rightOrigins))
        {
            return;
        }

        if (ObjectEqualsSameReference(left, right, leftOrigins, rightOrigins))
        {
            return;
        }

        if (evaluator.ExactReceiverType(left.Value, state) is { } type && evaluator.ObjectEquals(type) is { } implementation)
        {
            if (type.SpecialType != SpecialType.None || implementation.IsImplicitlyDeclared
                || implementation.ContainingType.SpecialType == SpecialType.System_Object)
            {
                return;
            }

            if (TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true)
                && AnalyzeMethodEffects(body, method, call, state,
                    inputs: new FunctionInputs(receiver: left, constructedMethod: implementation, valueArguments: [right], bindArguments: false),
                    exceptional: exceptional) is { } result)
            {
                state.ReplaceWith(result);
                return;
            }
        }

        InvalidateDynamicInput(left, state);
        InvalidateDynamicInput(right, state);
    }

    private static bool ObjectEqualsSameReference(IArgumentOperation left, IArgumentOperation right,
        ImmutableHashSet<IOperation> leftOrigins, ImmutableHashSet<IOperation> rightOrigins)
    {
        var leftValue = PersistenceOperations.UnwrapBuiltInConversions(left.Value);
        var rightValue = PersistenceOperations.UnwrapBuiltInConversions(right.Value);
        if (!PersistenceSymbols.IsReferenceType(leftValue!.Type) || !PersistenceSymbols.IsReferenceType(rightValue!.Type))
        {
            return false;
        }

        var storage = QueryValue.TupleVariable(leftValue);
        return (storage is not null && Equals(storage, QueryValue.TupleVariable(rightValue)))
            || (leftOrigins.Count == 1 && leftOrigins.SetEquals(rightOrigins) && PersistenceSymbols.IsReferenceType(leftOrigins.Single().Type));
    }
}
