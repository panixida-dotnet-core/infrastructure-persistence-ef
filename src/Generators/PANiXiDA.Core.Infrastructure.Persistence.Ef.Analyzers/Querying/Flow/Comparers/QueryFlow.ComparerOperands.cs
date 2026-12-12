using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private const string InnerKeySelectorParameter = "innerKeySelector";
    private const string ItemParameter = "item";
    private const string OuterKeySelectorParameter = "outerKeySelector";
    private const string SequenceCompareToMember = "SequenceCompareTo";
    private const string SequenceEqualAsyncMember = "SequenceEqualAsync";

    private bool ApplyComparers(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional, IOperation? selectedSource = null,
        IOperation? selectedSecond = null, ImmutableArray<QueryValue.CallbackArgument> comparedValues = default, int? count = null)
    {
        if (evaluator.SpanBinarySearchComparable(call) is { } comparable && call.Source is { } span)
        {
            return ApplySpanComparable(call, comparable, span, state, count, exceptional);
        }

        var comparers = call.Operation.Arguments.Where(argument => evaluator.UsesComparer(call, call.Parameter(argument))).ToArray();
        var defaultMethods = evaluator.DefaultComparerMethods(call, state).ToArray();
        var source = selectedSource ?? call.Source;
        if ((comparers.Length == 0 && defaultMethods.Length == 0) || source is null)
        {
            return false;
        }

        var operands = comparedValues.IsDefault
            ? FindComparerOperands(call, source, selectedSecond, state, comparers.Length == 0) : new ComparerOperands(comparedValues);
        if (operands is not { } comparison)
        {
            return false;
        }

        var targets = ComparerTargets(call, source, state, comparers, defaultMethods, comparison);
        return ApplyCallbackTargets(call.Operation, state, targets, count, exceptional);
    }

    private bool ApplySpanComparable(QueryValue.InvocationTarget call, IArgumentOperation comparable, IOperation span, QueryState state,
        int? count, QueryState? exceptional)
    {
        var spanOrigins = evaluator.InputOrigins(span, state);
        if (spanOrigins.Count > 0 && spanOrigins.All(origin => evaluator.KnownElementCount(origin) == 0))
        {
            return false;
        }

        var comparison = new Callback([evaluator.ElementArgument(span, state)], enumeratesResult: false, returnsResult: false);
        var comparisons = evaluator.SpanComparableCallbacks(call, comparable, state)
            .Select(target => (Target: (IOperation?)target.Operation, Callback: comparison.ForComparer(target.Method)));
        return ApplyCallbackTargets(call.Operation, state, comparisons, count, exceptional);
    }

    private readonly struct ComparerOperands(ImmutableArray<QueryValue.CallbackArgument> arguments, bool compareHead = false, bool compareTail = true)
    {
        internal ImmutableArray<QueryValue.CallbackArgument> Arguments { get; } = arguments;
        internal bool CompareHead { get; } = compareHead;
        internal bool CompareTail { get; } = compareTail;
    }

    private ComparerOperands? FindComparerOperands(QueryValue.InvocationTarget call, IOperation source, IOperation? selectedSecond,
        QueryState state, bool defaultComparerOnly)
    {
        if (evaluator.KeyedEqualityType(call) is not null)
        {
            return KeyedComparerOperands(call, source, state);
        }

        var orderingKey = new KeyedCollectionKeys(call.Operation);
        if (evaluator.OrderingSelector(call) is not null && state.GetOrigins(orderingKey) is var selectedKeys && !selectedKeys.IsEmpty)
        {
            var key = new QueryValue.CallbackArgument(state.Get(orderingKey), selectedKeys);
            return new ComparerOperands([key, key]);
        }

        if (evaluator.IsSpanComparison(call.Method) && call.SecondInput is { } compared)
        {
            return SpanComparisonOperands(call, source, compared, state);
        }

        if (evaluator.IsSpanSearch(call.Method) && call.SecondInput is { } searched)
        {
            return SpanSearchOperands(call, source, searched, state, defaultComparerOnly);
        }

        return CollectionComparerOperands(call, source, selectedSecond, state);
    }

    private ComparerOperands KeyedComparerOperands(QueryValue.InvocationTarget call, IOperation source, QueryState state)
    {
        var keys = new KeyedCollectionKeys(call.Operation);
        var sources = evaluator.InputOrigins(source, state);
        var selected = call.Argument(QueryParameterNames.KeySelector) is not null;
        var origins = selected ? state.GetOrigins(keys) : [.. QueryValue.KeyOrigins(sources, state)];
        var evidence = selected ? state.Get(keys) : QueryValue.KeyEvidence(sources, state);
        if (evaluator.KeyedSetSecondaryKeys(call) is { } secondary)
        {
            origins = origins.Add(secondary);
            evidence &= evaluator.InputEvidence(secondary, state);
        }

        if (origins.IsEmpty)
        {
            return new ComparerOperands([]);
        }

        var key = new QueryValue.CallbackArgument(evidence, origins);
        return new ComparerOperands([key, key]);
    }

    private ComparerOperands? SpanComparisonOperands(QueryValue.InvocationTarget call, IOperation source, IOperation compared, QueryState state)
    {
        var sequence = evaluator.HasSpanSecondOperand(call.Method);
        var sourceLength = evaluator.KnownElementCount(source);
        var otherLength = sequence ? evaluator.KnownElementCount(compared) : 1;
        var name = call.Method.Name;
        var comparesElements = (sourceLength, otherLength) switch
        {
            (0, _) or (_, 0) => false,
            (int length, int other) when name == nameof(Enumerable.SequenceEqual) => length == other,
            (int length, int other) when name is nameof(string.StartsWith) or nameof(string.EndsWith) => length >= other,
            _ => true
        };
        var canSkipEqualStorage = sequence && name != SequenceCompareToMember && call.Method.Parameters.Length == 2;
        if (!comparesElements || (canSkipEqualStorage && evaluator.AreSameSpan(source, compared)))
        {
            return null;
        }

        return new ComparerOperands([evaluator.ElementArgument(source, state),
            sequence ? evaluator.ElementArgument(compared, state) : CallbackValue(compared, state)]);
    }

    private ComparerOperands? SpanSearchOperands(QueryValue.InvocationTarget call, IOperation source, IOperation searched, QueryState state,
        bool defaultComparerOnly)
    {
        var pattern = evaluator.HasSpanSecondOperand(call.Method);
        var sourceLength = evaluator.KnownElementCount(source);
        var patternLength = pattern ? evaluator.KnownElementCount(searched) : 1;
        if (sourceLength == 0 || patternLength == 0 || (sourceLength is { } size && patternLength > size)
            || (!pattern && defaultComparerOnly && HasNullValue(searched, state)))
        {
            return null;
        }

        var head = call.Method.Parameters.Length == 2;
        var tail = !head || pattern && patternLength != 1;
        return new ComparerOperands([evaluator.ElementArgument(source, state),
            pattern ? evaluator.ElementArgument(searched, state) : CallbackValue(searched, state)], head, tail);
    }

    private ComparerOperands? CollectionComparerOperands(QueryValue.InvocationTarget call, IOperation source, IOperation? selectedSecond, QueryState state)
    {
        if (evaluator.IsSequentialCollectionSearch(call.Method) && call.Argument(0) is { } searchedItem)
        {
            var populated = evaluator.InputOrigins(source, state).DefaultIfEmpty(source)
                .Where(origin => state.Get(new EmptyCollection(origin)) != QueryGuarantees.Both).ToImmutableHashSet();
            var evidence = evaluator.InputEvidence(source, state) & QueryGuarantees.Mapped;
            return StoredComparerOperands(searchedItem, populated, evidence, state);
        }

        if (evaluator.IsDictionaryValueSearch(call.Method) && call.Argument(0) is { } searchedValue)
        {
            var values = StoredDictionaryValues(evaluator.InputOrigins(source, state).DefaultIfEmpty(source), state)
                .Where(value => !PersistenceOperations.IsNullConstant(value)).ToImmutableHashSet();
            return StoredComparerOperands(searchedValue, values, QueryGuarantees.None, state);
        }

        return SequenceComparerOperands(call, source, selectedSecond, state);
    }

    private ComparerOperands? StoredComparerOperands(IOperation searched, ImmutableHashSet<IOperation> values, QueryGuarantees evidence, QueryState state) =>
        values.IsEmpty || HasNullValue(searched, state) ? null
            : new ComparerOperands([new QueryValue.CallbackArgument(evidence, values), CallbackValue(searched, state)]);

    private ComparerOperands SequenceComparerOperands(QueryValue.InvocationTarget call, IOperation source, IOperation? selectedSecond, QueryState state)
    {
        if (call.Method.Name is nameof(Enumerable.Contains) or QueryMemberNames.ContainsAsync or nameof(Array.IndexOf) or nameof(Array.LastIndexOf) or nameof(List<>.Remove) && call.SecondInput is { } searched)
        {
            return new ComparerOperands([evaluator.ElementArgument(source, state), CallbackValue(searched, state)]);
        }

        if (call.Method.Name is nameof(Enumerable.SequenceEqual) or SequenceEqualAsyncMember && (selectedSecond ?? call.SecondInput) is { } second)
        {
            return new ComparerOperands([evaluator.ElementArgument(source, state), evaluator.ElementArgument(second, state)]);
        }

        if (call.Method.Name == nameof(Array.BinarySearch) && (call.Argument(ItemParameter) ?? call.Argument(ValueParameter)) is { } sought)
        {
            var element = evaluator.ElementArgument(source, state);
            var value = CallbackValue(sought, state);
            return new ComparerOperands(evaluator.IsMemoryExtension(call.Method) ? [value, element] : [element, value]);
        }

        return IdentityComparerOperands(call, source, state);
    }

    private ComparerOperands IdentityComparerOperands(QueryValue.InvocationTarget call, IOperation source, QueryState state)
    {
        var selectors = new[] { call.Argument(QueryParameterNames.KeySelector), call.Argument(OuterKeySelectorParameter), call.Argument(InnerKeySelectorParameter) }
            .OfType<IArgumentOperation>();
        if (selectors.All(selector =>
            {
                var targets = evaluator.CallableOrigins(selector, state);
                return !targets.IsEmpty && targets.All(target => IsIdentityProjection(target));
            }))
        {
            var sources = evaluator.EnumerationSources(call).Concat(evaluator.DeferredSecondarySources(call)).Append(source).ToImmutableHashSet();
            var evidence = sources.Aggregate(QueryGuarantees.Mapped, (known, input) => known & evaluator.InputEvidence(input, state));
            var element = new QueryValue.CallbackArgument(evidence, sources);
            return new ComparerOperands([element, element]);
        }

        return new ComparerOperands([]);
    }

    private QueryValue.CallbackArgument CallbackValue(IOperation? value, QueryState state) =>
        new(evaluator.InputEvidence(value, state), evaluator.InputOrigins(value, state));
}
