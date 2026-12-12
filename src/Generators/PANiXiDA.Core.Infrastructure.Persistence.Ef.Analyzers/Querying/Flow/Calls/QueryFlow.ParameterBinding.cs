using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private static void BindCallbackParameters(FunctionExecution execution, QueryState state, QueryState entry)
    {
        var callback = execution.Inputs.Callback;
        foreach (var parameter in execution.Method.Parameters)
        {
            entry.UnbindStorage(parameter);
            if (callback.Arguments.IsDefault || parameter.Ordinal >= callback.Arguments.Length)
            {
                entry.Assign(parameter, QueryGuarantees.None, []);
            }
            else if (callback.Aggregates && parameter.Ordinal == 0 && !callback.IsInitialInvocation)
            {
                entry.Assign(parameter, state.Get(execution.Call), state.GetOrigins(execution.Call));
            }
            else
            {
                var argument = callback.Arguments[parameter.Ordinal];
                entry.Assign(parameter, callback.IsInitialInvocation ? argument.InitialEvidence : argument.Evidence, argument.Origins);
            }
        }
    }

    private void BindFunctionParameter(FunctionExecution execution, IParameterSymbol parameter, IArgumentOperation argument, QueryState state,
        QueryState entry)
    {
        if (execution.Enumerate)
        {
            var storage = (execution.Call, parameter);
            entry.Assign(parameter, state.Get(storage), state.GetOrigins(storage));
            return;
        }

        if (CanBindArgumentStorage(argument, parameter.RefKind) && StorageLocations(argument.Value, state) is var locations && !locations.IsEmpty)
        {
            entry.BindStorageTargets(parameter, locations);
            return;
        }

        entry.UnbindStorage(parameter);
        if (parameter.RefKind == RefKind.Out)
        {
            entry.Forget(parameter);
        }
        else if (parameter.RefKind == RefKind.Ref)
        {
            Assign(entry, parameter, argument.Value);
        }
        else
        {
            Assign(entry, parameter, argument);
            if (UsesValueMemberStorage(parameter.Type))
            {
                entry.CopyMemberValues([argument], parameter, state);
            }
        }
    }

    private void BindValueParameters(IMethodSymbol method, ImmutableArray<IOperation?> values, QueryState state, QueryState entry)
    {
        if (values.IsDefaultOrEmpty)
        {
            return;
        }

        var position = method.Parameters.Length - values.Length;
        foreach (var value in values)
        {
            var parameter = method.Parameters[position++];
            entry.UnbindStorage(parameter);
            if (value is null)
            {
                entry.Forget(parameter);
                continue;
            }

            Assign(entry, parameter, value);
            if (UsesValueMemberStorage(parameter.Type))
            {
                CopyValueMembers([parameter], value, entry, state, parameter.Type);
            }
        }
    }
}
