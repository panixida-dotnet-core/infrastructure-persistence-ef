using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private const string ActionParameter = "action";
    private const string AppendFormattedMember = "AppendFormatted";
    private const string AppendJoinMember = "AppendJoin";
    private const string ValuesParameter = "values";

    private void ApplyTextFormatting(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        var method = call.Method;
        var isString = method.ContainingType.SpecialType == SpecialType.System_String && method.IsStatic;
        if (evaluator.ConvertsObjectToString(method) && call.Argument(0) is { } converted)
        {
            ApplyObjectStringConversion(call, converted, state, exceptional);
            return;
        }

        switch (method.Name)
        {
            case nameof(System.Collections.Immutable.ImmutableArray.Create) when isString && method.Arity == 1:
                ApplyStringCreationCallback(call, state, exceptional);
                break;
            case nameof(string.Format) when isString:
            case nameof(System.Text.StringBuilder.AppendFormat) when evaluator.IsStringBuilder(method.ContainingType):
                ApplyCompositeFormatting(call, state, exceptional);
                break;
            case nameof(string.Join) or nameof(string.Concat) when isString:
            case AppendJoinMember when evaluator.IsStringBuilder(method.ContainingType):
                ApplyStringJoining(call, state, exceptional);
                break;
            case nameof(Enumerable.Append) or nameof(List<>.Insert) when evaluator.IsStringBuilder(method.ContainingType) && ObjectFormattingArgument(call) is { } value:
                ApplyStringConversion(call.Operation, value, state, exceptional);
                break;
            case AppendFormattedMember when evaluator.IsStringBuilderHandler(method.ContainingType) && call.Argument(ValueParameter) is { } formatted:
                ApplyStringConversion(call.Operation, formatted, state, exceptional, formatting: true);
                break;
            case nameof(Console.Write) or nameof(Console.WriteLine) when evaluator.WritesFormattedText(call, state):
                ApplyConsoleFormatting(call, state, exceptional);
                break;
        }
    }

    private void ApplyStringCreationCallback(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        var length = PersistenceOperations.IntConstant(call.Argument(QueryParameterNames.Length)!.Value);
        if (length is <= 0)
        {
            return;
        }

        var buffer = new QueryValue.CallbackArgument(QueryGuarantees.None, []);
        var callback = new Callback([buffer, CallbackValue(call.Argument(QueryParameterNames.State), state)], enumeratesResult: false, returnsResult: false);
        var targets = evaluator.CallableOrigins(call.Argument(ActionParameter)!, state).DefaultIfEmpty()
            .Select(target => (Target: (IOperation?)target, Callback: callback));
        var skipped = length is null ? state.Copy() : null;
        ApplyCallbackTargets(call.Operation, state, targets, count: 1, exceptional);
        if (skipped is not null)
        {
            state.Intersect(skipped);
        }
    }

    private void ApplyConsoleFormatting(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if (call.Argument(QueryParameterNames.Format) is not null)
        {
            ApplyCompositeFormatting(call, state, exceptional);
        }
        else if (ObjectFormattingArgument(call) is { } text)
        {
            ApplyStringConversion(call.Operation, text, state, exceptional, formatting: true, allowsSpan: false);
        }
    }

    private static IArgumentOperation? ObjectFormattingArgument(QueryValue.InvocationTarget call) =>
        call.Argument(ValueParameter) is { } value && PersistenceSymbols.IsSpecialType(call.Parameter(value)!.Type, SpecialType.System_Object)
            ? value : null;

    private void ApplyObjectStringConversion(QueryValue.InvocationTarget call, IArgumentOperation value, QueryState state, QueryState? exceptional)
    {
        var type = evaluator.ExactReceiverType(value.Value, state);
        if (type is null || evaluator.ObjectConversionFormatter(type) is not { } implementation)
        {
            ApplyStringConversion(call.Operation, value, state, exceptional);
            return;
        }

        var provider = call.Argument(1);
        if (TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true)
            && AnalyzeMethodEffects(body, method, call.Operation, state,
                inputs: new FunctionInputs(receiver: value, constructedMethod: implementation, valueArguments: method.Parameters.Length == 1 ? [provider] : [null, provider], bindArguments: false),
                exceptional: exceptional) is { } result)
        {
            state.ReplaceWith(result);
        }
        else
        {
            InvalidateExposedValue(value, state);
        }
    }

    private void ApplyStringJoining(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if ((call.Argument(ValuesParameter) ?? call.Argument(QueryParameterNames.Args)) is not { } values)
        {
            foreach (var argument in new[] { call.Argument(QueryParameterNames.Arg0), call.Argument(QueryParameterNames.Arg1), call.Argument(QueryParameterNames.Arg2) }.OfType<IArgumentOperation>())
            {
                ApplyStringConversion(call.Operation, argument, state, exceptional);
            }

            return;
        }

        var packedType = call.Parameter(values)!.Type;
        if (evaluator.StringSequenceElement(packedType) is { } element)
        {
            ApplyDeferredEffects(values, state, exceptional);
            ApplyEnumeratedStringValue(call.Operation, values, element, state, exceptional);
            return;
        }

        if (packedType is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_String }
            || (packedType is INamedTypeSymbol { TypeArguments.Length: 1 } span && span.TypeArguments[0].SpecialType == SpecialType.System_String))
        {
            return;
        }

        ApplyPackedStringValues(values, state, (arguments, path) =>
        {
            foreach (var argument in arguments)
            {
                ApplyStringConversion(call.Operation, argument, path, exceptional);
            }
        });
    }

    private void ApplyEnumeratedStringValue(IOperation call, IOperation values, ITypeSymbol element, QueryState state, QueryState? exceptional)
    {
        var count = evaluator.KnownElementCount(values);
        if (element.SpecialType == SpecialType.System_String || count == 0)
        {
            return;
        }

        if (element.IsTupleType)
        {
            ApplyTuplePrinting((INamedTypeSymbol)element, call, values, state, exceptional);
        }
        else if (element is INamedTypeSymbol { IsSealed: true } type && evaluator.ObjectToString(type) is { } implementation)
        {
            var receiver = new QueryValue.CallbackArgument(evaluator.InputEvidence(values, state) & QueryGuarantees.Mapped,
                [values]);
            if (implementation.IsImplicitlyDeclared && type.IsRecord)
            {
                ApplySynthesizedRecordPrinting(type, call, values, state, exceptional, receiver);
            }
            else if (evaluator.SourceHelper(implementation, dispatchResolved: true) is not null)
            {
                var callback = new Callback([], enumeratesResult: false, returnsResult: false, binding: (implementation, receiver));
                ApplyCallbackTargets(call, state, [(values, callback)], count, exceptional);
            }
            else if (!implementation.IsImplicitlyDeclared && implementation.ContainingType.SpecialType != SpecialType.System_Object
                && evaluator.CanRepresentElement(type))
            {
                state.InvalidateElementOrdering(evaluator.ElementCollectionOrigins(values, state));
            }
        }
        else if (evaluator.CanRepresentElement(element))
        {
            state.InvalidateElementOrdering(evaluator.ElementCollectionOrigins(values, state));
        }
    }

    private void ApplyPackedStringValues(IOperation packed, QueryState state, Action<ImmutableArray<IOperation>, QueryState> apply)
    {
        var paths = evaluator.InputOrigins(packed, state).Select(origin =>
        {
            var path = state.Copy();
            switch (origin)
            {
                case IArrayCreationOperation { Initializer: { } initializer }:
                    apply(initializer.ElementValues, path);
                    break;
                case ICollectionExpressionOperation collection when collection.Elements.All(element => element is not ISpreadOperation):
                    apply(collection.Elements, path);
                    break;
                default:
                    path.InvalidateElementOrdering(evaluator.ElementCollectionOrigins([origin], path));
                    break;
            }

            return path;
        });
        if (Merge(paths) is { } merged)
        {
            state.ReplaceWith(merged);
        }
    }
}
