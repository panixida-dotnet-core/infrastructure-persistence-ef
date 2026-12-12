using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private const string ArgParameter = "arg";
    private const string ProviderParameter = "provider";

    private void ApplyCompositeFormatting(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        var format = evaluator.FormatItems(call, state);
        if (format.IsNull)
        {
            return;
        }

        var provider = call.Argument(ProviderParameter);
        var (formatters, providerCompleted) = provider is not null && evaluator.MayUseCustomFormatter(provider, state)
            ? ResolveFormatters(call.Operation, provider, state, exceptional) : (ImmutableHashSet<IOperation>.Empty, true);
        if (!providerCompleted || (format.IsKnown && format.Items.IsEmpty))
        {
            return;
        }

        var invocation = new CompositeFormatting(call.Operation, provider, exceptional, formatters, format);
        if ((call.Argument(QueryParameterNames.Args) ?? call.Argument(ArgParameter)) is not { } packed)
        {
            var arguments = new[] { call.Argument(QueryParameterNames.Arg0), call.Argument(QueryParameterNames.Arg1), call.Argument(QueryParameterNames.Arg2) }.OfType<IOperation>().ToImmutableArray();
            ApplyCompositeArguments(new PackedStringArguments(arguments), state, invocation);
            return;
        }

        ApplyPackedStringValues(packed, state, (arguments, path) => ApplyCompositeArguments(arguments, path, invocation));
    }

    private readonly struct CompositeFormatting(IInvocationOperation call, IArgumentOperation? provider, QueryState? exceptional,
        ImmutableHashSet<IOperation>? formatters, QueryValue.CompositeFormatPlan format)
    {
        internal IInvocationOperation Call { get; } = call;
        internal IArgumentOperation? Provider { get; } = provider;
        internal QueryState? Exceptional { get; } = exceptional;
        internal ImmutableHashSet<IOperation>? Formatters { get; } = formatters;
        internal QueryValue.CompositeFormatPlan Format { get; } = format;
    }

    private void ApplyCompositeArguments(PackedStringArguments arguments, QueryState path, CompositeFormatting invocation)
    {
        if (!invocation.Format.IsKnown)
        {
            foreach (var alternatives in arguments.Values)
            {
                var aligned = path.Copy();
                ApplyFormattingAlternatives(alternatives, aligned,
                    (argument, input) => ApplyCompositeArgument(argument, input, invocation, allowsSpan: false));
                ApplyFormattingAlternatives(alternatives, path,
                    (argument, input) => ApplyCompositeArgument(argument, input, invocation, allowsSpan: true));
                path.Intersect(aligned);
            }

            return;
        }

        foreach (var (index, allowsSpan) in invocation.Format.Items)
        {
            ApplyFormattingAlternatives(arguments.At(index), path,
                (argument, input) => ApplyCompositeArgument(argument, input, invocation, allowsSpan));
        }
    }

    private void ApplyCompositeArgument(IOperation argument, QueryState path, CompositeFormatting invocation, bool allowsSpan)
    {
        if (invocation.Formatters is not { } formatters)
        {
            InvalidateDynamicInput(argument, path);
            return;
        }

        if (formatters.IsEmpty)
        {
            ApplyStringConversion(invocation.Call, argument, path, invocation.Exceptional, formatting: true, allowsSpan: allowsSpan,
                provider: invocation.Provider);
            return;
        }

        path.ReplaceWith(Merge(formatters.Select(formatter => FormatWithProvider(formatter, argument, path, invocation, allowsSpan))));
    }

    private QueryState FormatWithProvider(IOperation formatter, IOperation argument, QueryState input, CompositeFormatting invocation, bool allowsSpan)
    {
        var path = input.Copy();
        if (PersistenceOperations.IsNullConstant(formatter))
        {
            return ApplyDefaultFormatter(argument, path, invocation, allowsSpan);
        }

        if (evaluator.ExactReceiverType(formatter, path) is not { } type)
        {
            return InvalidateFormatterInputs();
        }

        if (evaluator.CustomFormatterMethod(type) is not { } implementation)
        {
            invocation.Exceptional?.Intersect(path);
            return path;
        }

        if (!TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true))
        {
            return InvalidateFormatterInputs();
        }

        var callback = new Callback([], enumeratesResult: false, returnsResult: true);
        QueryState? escaped = null;
        if (AnalyzeFunction(body, method, invocation.Call, path,
            inputs: new FunctionInputs(receiver: formatter, constructedMethod: implementation, valueArguments: [null, argument, invocation.Provider], callback: callback, bindArguments: false),
            effects: new FunctionEffects(exceptional: invocation.Exceptional, onEscape: exit => escaped = exit)) is { } formatted)
        {
            var outputs = formatted.GetOrigins(invocation.Call);
            formatted.Forget(invocation.Call);
            path = formatted;
            if (!outputs.IsEmpty && outputs.All(output => PersistenceOperations.ConstantValue(output) is string))
            {
                return path;
            }
        }
        else if (escaped is not null)
        {
            return escaped;
        }

        return ApplyDefaultFormatter(argument, path, invocation, allowsSpan);

        QueryState InvalidateFormatterInputs()
        {
            InvalidateDynamicInput(formatter, path);
            InvalidateDynamicInput(argument, path);
            return path;
        }
    }

    private QueryState ApplyDefaultFormatter(IOperation argument, QueryState path, CompositeFormatting invocation, bool allowsSpan)
    {
        ApplyStringConversion(invocation.Call, argument, path, invocation.Exceptional, formatting: true, allowsSpan: allowsSpan,
            provider: invocation.Provider);
        return path;
    }

    private (ImmutableHashSet<IOperation>? Formatters, bool Completed) ResolveFormatters(IInvocationOperation call, IArgumentOperation provider, QueryState state,
        QueryState? exceptional)
    {
        var callback = new Callback([], enumeratesResult: false, returnsResult: true);
        if (evaluator.ExactReceiverType(provider.Value, state) is { } type && evaluator.FormatProviderMethod(type) is { } implementation
            && TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true))
        {
            QueryState? escaped = null;
            if (AnalyzeFunction(body, method, call, state,
                inputs: new FunctionInputs(receiver: provider, constructedMethod: implementation, callback: callback, bindArguments: false),
                effects: new FunctionEffects(exceptional: exceptional, onEscape: exit => escaped = exit)) is { } formatted)
            {
                var formatters = formatted.GetOrigins(call);
                formatted.Forget(call);
                state.ReplaceWith(formatted);
                return (formatters.IsEmpty ? null : formatters, true);
            }

            if (escaped is not null)
            {
                state.ReplaceWith(escaped);
                return (null, false);
            }
        }

        InvalidateDynamicInput(provider, state);
        return (null, true);
    }
}
