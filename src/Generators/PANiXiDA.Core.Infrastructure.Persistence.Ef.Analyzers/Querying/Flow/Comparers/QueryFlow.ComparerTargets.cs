using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private IEnumerable<(IOperation? Target, Callback Callback)> ComparerTargets(QueryValue.InvocationTarget call, IOperation source,
        QueryState state, IArgumentOperation[] comparers, QueryValue.DefaultComparerCallback[] defaultMethods, ComparerOperands comparison)
    {
        var arguments = comparison.Arguments;
        var callback = new Callback(arguments, enumeratesResult: false, returnsResult: false);
        var targets = comparers.SelectMany(argument => evaluator.ComparerCallbacks(call, argument, state))
            .Select(target => (Target: (IOperation?)target.Operation, Callback: callback.ForComparer(target.Method)));
        if (arguments.Length != 2)
        {
            return targets;
        }

        if (comparison.CompareHead)
        {
            targets = targets.Concat(DefaultComparerTargets(source, defaultMethods, arguments[1], arguments[0], state));
        }

        if (comparison.CompareTail)
        {
            targets = targets.Concat(DefaultComparerTargets(source, defaultMethods, arguments[0], arguments[1], state));
        }

        return targets;
    }

    private IEnumerable<(IOperation? Target, Callback Callback)> DefaultComparerTargets(IOperation source,
        IEnumerable<QueryValue.DefaultComparerCallback> methods, QueryValue.CallbackArgument receiver, QueryValue.CallbackArgument argument, QueryState state) =>
        methods.Select(method => (Target: (IOperation?)source, Callback: DefaultComparerTarget(method, receiver, argument, state)));

    private Callback DefaultComparerTarget(QueryValue.DefaultComparerCallback target, QueryValue.CallbackArgument receiver,
        QueryValue.CallbackArgument argument, QueryState state)
    {
        var operands = target.Method.Parameters.IsEmpty ? [] : ImmutableArray.Create(ComparerComponent(argument, target.Components, state));
        return new Callback(operands, enumeratesResult: false, returnsResult: false, binding: (target.Method, ComparerComponent(receiver, target.Components, state)));
    }

    private QueryValue.CallbackArgument ComparerComponent(QueryValue.CallbackArgument argument,
        ImmutableArray<(int Index, ISymbol? Member)> components, QueryState state)
    {
        if (components.IsDefaultOrEmpty)
        {
            return argument;
        }

        foreach (var (index, member) in components)
        {
            var origins = ImmutableHashSet.CreateBuilder<IOperation>();
            var evidence = argument.Evidence;
            foreach (var value in argument.Origins)
            {
                if (member is not null)
                {
                    var slots = RecordMemberSlots(value, member, state);
                    foreach (var slot in slots)
                    {
                        origins.UnionWith(state.GetOrigins(slot));
                        evidence &= state.Get(slot);
                    }

                    if (slots.Count == 0)
                    {
                        evidence = QueryGuarantees.None;
                    }
                }
                else if (TryTupleElement(value, index, state, out var componentEvidence, out var componentOrigins))
                {
                    origins.UnionWith(componentOrigins);
                    evidence &= componentEvidence;
                }
                else
                {
                    evidence = QueryGuarantees.None;
                }
            }

            argument = new QueryValue.CallbackArgument(evidence, origins.ToImmutable());
        }

        return argument;
    }
}
