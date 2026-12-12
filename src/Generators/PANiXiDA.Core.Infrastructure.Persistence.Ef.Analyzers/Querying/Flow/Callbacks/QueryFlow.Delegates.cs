using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void ApplyDelegate(IInvocationOperation call, QueryState state, QueryState? exceptional)
    {
        var targets = evaluator.CallableOrigins(call.Instance!, state);
        var effects = targets.Select(target => AnalyzeDelegateTarget(target, call, state, bindArguments: true, exceptional: exceptional)
            ?? UnknownCallEffects(call, state));
        state.ReplaceWith(Merge(effects) ?? UnknownCallEffects(call, state));
    }

    private QueryState? AnalyzeDelegateTarget(IOperation target, IOperation call, QueryState state, bool bindArguments,
        Callback callback = default, QueryState? exceptional = null)
    {
        if (state.GetDelegateCombination(target) is { } combination)
        {
            return AnalyzeDelegateCombination(target, call, state, bindArguments, callback, exceptional, combination);
        }

        if (target is IMethodReferenceOperation reference && MethodInitialization(reference.Method).Type is { } type)
        {
            state = state.Copy();
            ApplyTypeInitializer(type, state, exceptional);
        }

        return target switch
        {
            _ when PersistenceOperations.IsNullConstant(target) => state.Copy(),
            IFlowAnonymousFunctionOperation anonymous when AnonymousFunctionGraph(anonymous) is { } body =>
                AnalyzeFunction(body, anonymous.Symbol, call, state,
                    inputs: new FunctionInputs(callback: callback, bindArguments: bindArguments),
                    effects: new FunctionEffects(exceptional: exceptional)),
            IAnonymousFunctionOperation anonymous => AnalyzeUnloweredCallback(anonymous, call, state, bindArguments, callback, exceptional),
            IMethodReferenceOperation { Method.MethodKind: MethodKind.LocalFunction } local =>
                AnalyzeLocalFunction(local.Method, call, state, bindArguments, callback, exceptional),
            IMethodReferenceOperation source when !HasBoundExtensionReceiver(source) && evaluator.SourceHelper(source.Method) is { } helper =>
                AnalyzeSourceHelper(helper, call, state,
                    inputs: new FunctionInputs(receiver: source.Method.IsStatic ? null : source, constructedMethod: source.Method, callback: callback, bindArguments: bindArguments),
                    exceptional: exceptional),
            IMethodReferenceOperation method when call is IInvocationOperation invocation =>
                ApplyMethodGroup(method, invocation, state, bindArguments, callback, exceptional),
            _ => null
        };
    }

    private QueryState? AnalyzeDelegateCombination(IOperation target, IOperation call, QueryState state, bool bindArguments, Callback callback,
        QueryState? exceptional, QueryState.DelegateCombination combination)
    {
        if (!functions.ActiveCombinations.Add(target))
        {
            return Unresolved(state);
        }

        try
        {
            if (combination.Removes)
            {
                return Merge(DelegateInvocationLists([target], state, []).Select(list => list.Aggregate(state, (input, candidate) =>
                    candidate is not null
                        ? AnalyzeDelegateTarget(candidate, call, input, bindArguments, callback, exceptional) ?? Unresolved(input)
                        : Unresolved(input))));
            }

            return Invoke(combination.Second, Invoke(combination.First, state));
        }
        finally
        {
            functions.ActiveCombinations.Remove(target);
        }

        QueryState Invoke(IEnumerable<IOperation> targets, QueryState input) => Merge(targets.Select(candidate =>
            AnalyzeDelegateTarget(candidate, call, input, bindArguments, callback, exceptional) ?? Unresolved(input))) ?? Unresolved(input);

        QueryState Unresolved(QueryState input) => bindArguments ? UnknownCallEffects(call, input) : UnknownCallback(call, input, callback);
    }

    private QueryState AnalyzeUnloweredCallback(IAnonymousFunctionOperation anonymous, IOperation call, QueryState state,
        bool bindArguments, Callback callback, QueryState? exceptional)
    {
        var input = bindArguments ? UnknownCallEffects(call, state) : UnknownCallback(call, state, callback);
        var operations = anonymous.Body.Operations;
        if (anonymous.Symbol.Parameters.IsEmpty && operations.Length == 2 && operations[0] is IExpressionStatementOperation expression
            && operations[1] is IReturnOperation { IsImplicit: true }
            && !expression.DescendantsAndSelf().Any(RequiresFlowGraph))
        {
            ApplyEffects(expression, input, exceptional, null);
            return input;
        }

        foreach (var operation in anonymous.Body.Descendants().Where(operation =>
            operation is ILocalReferenceOperation or IParameterReferenceOperation or IInstanceReferenceOperation))
        {
            InvalidateDynamicInput(operation, input);
            if (!ReadsMember(operation) && Storage(operation) is { } storage)
            {
                input.ForgetStorage(storage);
            }
        }

        return input;

        static bool RequiresFlowGraph(IOperation operation) => s_branchingOperationKinds.Contains(operation.Kind)
            || (operation.Kind == OperationKind.Binary
                && ((IBinaryOperation)operation).OperatorKind is BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr);
    }

    private IEnumerable<ImmutableArray<IOperation?>> DelegateInvocationLists(
        ImmutableHashSet<IOperation> targets, QueryState state, HashSet<IOperation> active)
    {
        if (targets.IsEmpty)
        {
            yield return [null];
            yield break;
        }

        foreach (var target in targets)
        {
            if (PersistenceOperations.IsNullConstant(target))
            {
                yield return [];
            }
            else if (state.GetDelegateCombination(target) is not { } combination)
            {
                yield return [target];
            }
            else if (active.Add(target))
            {
                foreach (var list in CombineDelegateInvocationLists(target, combination, state, active))
                {
                    yield return list;
                }
            }
            else
            {
                yield return [null];
            }
        }
    }

    private IEnumerable<ImmutableArray<IOperation?>> CombineDelegateInvocationLists(IOperation target, QueryState.DelegateCombination combination,
        QueryState state, HashSet<IOperation> active)
    {
        try
        {
            var second = DelegateInvocationLists(combination.Second, state, active).ToArray();
            foreach (var first in DelegateInvocationLists(combination.First, state, active))
            {
                foreach (var tail in second)
                {
                    yield return combination.Removes ? RemoveDelegateInvocation(first, tail) : first.AddRange(tail);
                }
            }
        }
        finally
        {
            active.Remove(target);
        }
    }

    private ImmutableArray<IOperation?> RemoveDelegateInvocation(ImmutableArray<IOperation?> source, ImmutableArray<IOperation?> removal)
    {
        for (var index = source.Length - removal.Length; removal.Length > 0 && index >= 0; index--)
        {
            if (source.Skip(index).Take(removal.Length).Zip(removal, SameDelegate).All(equal => equal))
            {
                return source.RemoveRange(index, removal.Length);
            }
        }

        return source;
    }

    private bool SameDelegate(IOperation? left, IOperation? right)
    {
        if (left == right)
        {
            return left is not null;
        }

        if (left is not IMethodReferenceOperation first || right is not IMethodReferenceOperation second
            || !PersistenceSymbols.Equal(first.Method, second.Method))
        {
            return false;
        }

        if (first.Method.MethodKind == MethodKind.LocalFunction)
        {
            return true;
        }

        return first.Method.IsStatic
            ? !HasBoundExtensionReceiver(first) && !HasBoundExtensionReceiver(second)
            : first.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }
                && second.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance };
    }
}
