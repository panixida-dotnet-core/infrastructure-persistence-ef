using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void ApplyDeconstruction(IDeconstructionAssignmentOperation deconstruction, QueryState state, QueryState? exceptional)
    {
        var assignments = new List<(IOperation Target, IOperation? Value)>();
        var context = (Call: (IOperation)deconstruction, State: state, Exceptional: exceptional);
        CollectDeconstructionAssignments(deconstruction.Target, deconstruction.Value, evaluator.Deconstruction(deconstruction), context, assignments);
        var original = state.Copy();
        foreach (var (target, value) in assignments)
        {
            AssignTarget(target, value, state, original, exceptional);
        }
    }

    private void CollectDeconstructionAssignments(IOperation target, IOperation? value, DeconstructionInfo info,
        (IOperation Call, QueryState State, QueryState? Exceptional) context, List<(IOperation Target, IOperation? Value)> assignments)
    {
        switch (target)
        {
            case ITupleOperation tuple:
                CollectTupleAssignments(tuple, value, info, context, assignments);
                break;
            case IDeclarationExpressionOperation declaration:
                CollectDeconstructionAssignments(declaration.Expression, value, info, context, assignments);
                break;
            default:
                assignments.Add((target, value));
                break;
        }
    }

    private void CollectTupleAssignments(ITupleOperation tuple, IOperation? value, DeconstructionInfo info,
        (IOperation Call, QueryState State, QueryState? Exceptional) context, List<(IOperation Target, IOperation? Value)> assignments)
    {
        value = PersistenceOperations.UnwrapBuiltInConversions(value);
        var source = value == tuple ? null : value as ITupleOperation;
        var outputs = info.Method is { } method && value is not null
            ? AnalyzeDeconstruct(method, context.Call, value, context.State, context.Exceptional) : [];
        for (var index = 0; index < outputs.Length && index < tuple.Elements.Length; index++)
        {
            context.State.StoreEvaluation(tuple.Elements[index], outputs[index].Evidence, outputs[index].Origins);
        }

        for (var index = 0; index < tuple.Elements.Length; index++)
        {
            var element = tuple.Elements[index];
            var nested = info.Nested.IsDefaultOrEmpty ? default : info.Nested.ElementAtOrDefault(index);
            var input = TupleAssignmentInput(element, index, info.Method, (value, source, outputs.Length), context.State);
            CollectDeconstructionAssignments(element, input, nested, context, assignments);
        }
    }

    private IOperation? TupleAssignmentInput(IOperation element, int index, IMethodSymbol? method,
        (IOperation? Value, ITupleOperation? Source, int ResolvedOutputs) inputs, QueryState state)
    {
        if (index < inputs.ResolvedOutputs)
        {
            return element;
        }

        if (method is null && inputs.Source is null && inputs.Value is not null && Storage(element) is not null
            && TryTupleElement(inputs.Value, index, state, out var evidence, out var origins))
        {
            state.StoreEvaluation(element, evidence, origins);
            return element;
        }

        return inputs.Source is { } source && index < source.Elements.Length ? source.Elements[index] : null;
    }

    private ImmutableArray<(QueryGuarantees Evidence, ImmutableHashSet<IOperation> Origins)> AnalyzeDeconstruct(
        IMethodSymbol symbol, IOperation call, IOperation source, QueryState state, QueryState? exceptional)
    {
        if (TryGetSourceBody(symbol.ReducedFrom ?? symbol, out var method, out var body))
        {
            var values = new IOperation?[method.Parameters.Length];
            if (method.IsExtensionMethod)
            {
                values[0] = source;
            }

            if (AnalyzeFunction(body, method, call, state,
                inputs: new FunctionInputs(receiver: method.IsExtensionMethod ? null : source, constructedMethod: symbol.ReducedFrom ?? symbol, valueArguments: [.. values]),
                effects: new FunctionEffects(exceptional: exceptional)) is { } result)
            {
                state.ReplaceWith(result);
                return [.. method.Parameters.Where(parameter => parameter.RefKind == RefKind.Out)
                    .Select(parameter => (state.Get(parameter), state.GetOrigins(parameter)))];
            }
        }

        if (!symbol.IsImplicitlyDeclared)
        {
            InvalidateExposedValue(source, state);
        }

        return [];
    }
}
