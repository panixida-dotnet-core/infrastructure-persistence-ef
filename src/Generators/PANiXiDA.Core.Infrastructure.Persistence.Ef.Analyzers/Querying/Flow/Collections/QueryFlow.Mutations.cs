using System.Collections.Immutable;

using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private const string ArrayParameter = "array";
    private const string ChoicesParameter = "choices";
    private const string DestinationArrayParameter = "destinationArray";
    private const string GetItemsMember = "GetItems";
    private const string KeysParameter = "keys";
    private const string OldValueParameter = "oldValue";
    private const string ReplaceAnyExceptMember = "ReplaceAnyExcept";
    private const string ReplaceAnyMember = "ReplaceAny";
    private const string ShuffleMember = "Shuffle";
    private const string SourceArrayParameter = "sourceArray";
    private const string TryWriteMember = "TryWrite";

    private static readonly ImmutableHashSet<string> s_collectionInsertions =
        [nameof(List<>.Add), nameof(List<>.AddRange), nameof(List<>.Insert), nameof(List<>.InsertRange), nameof(HashSet<>.UnionWith), nameof(HashSet<>.SymmetricExceptWith)];

    private void ApplyCollectionMutation(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        var mutation = CollectionMutation(call.Method);
        if (mutation != QueryGuarantees.None && call.Receiver is { } collection)
        {
            Invalidate(state, collection, mutation);
        }

        ApplyArrayMutation(call, state, exceptional);
    }

    private QueryGuarantees CollectionMutation(IMethodSymbol method)
    {
        if (method is { Name: nameof(Array.SetValue), IsStatic: false, ContainingType.SpecialType: SpecialType.System_Array }
            || (method.Name is QueryMemberNames.Fill or nameof(Array.Clear) && evaluator.IsWritableSpan(method.ContainingType))
            || (method.Name == nameof(System.Collections.Concurrent.ConcurrentDictionary<,>.TryAdd) && evaluator.IsDictionary(method.ContainingType))
            || evaluator.IsQueueStackInsertion(method) || evaluator.IsLinkedListInsertion(method))
        {
            return QueryGuarantees.Both;
        }

        var mutation = NamedCollectionMutation(method.Name);
        return mutation != QueryGuarantees.None && (method.ContainingNamespace.ToDisplayString() == QueryMetadataNames.GenericCollectionsNamespace
            || evaluator.IsNonGenericList(method.ContainingType)) ? mutation : QueryGuarantees.None;
    }

    private static QueryGuarantees NamedCollectionMutation(string name)
    {
        if (s_collectionInsertions.Contains(name))
        {
            return QueryGuarantees.Both;
        }

        return name is nameof(Enumerable.Reverse) or nameof(Array.Sort) ? QueryGuarantees.Sorted : QueryGuarantees.None;
    }

    private void ApplyArrayMutation(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        var method = call.Method;
        var isArray = method.ContainingType.SpecialType == SpecialType.System_Array;
        if (evaluator.CopiesToCollection(method) && HasMutationExtent(call))
        {
            ApplyCollectionCopy(call, state);
            return;
        }

        switch (method.Name)
        {
            case QueryMemberNames.Replace or ReplaceAnyMember or ReplaceAnyExceptMember when evaluator.IsMemoryExtension(method):
                ApplyReplacementMutation(call, state, exceptional);
                break;
            case nameof(Console.Write) or TryWriteMember when method.IsStatic && evaluator.IsMemoryMarshal(method):
                MarkCollectionWrite(state, call.Argument(0), QueryGuarantees.Both);
                break;
            case ShuffleMember when evaluator.IsRandom(method):
                MarkCollectionWrite(state, call.Argument(0), QueryGuarantees.Sorted);
                break;
            case GetItemsMember when evaluator.SamplesIntoSpan(method):
                ApplySamplingMutation(call, state);
                break;
            case nameof(Enumerable.Reverse) or nameof(Array.Sort):
                ApplyOrderingMutation(call, state, isArray);
                break;
            case QueryMemberNames.Fill or nameof(Array.Clear) when isArray && HasMutationExtent(call):
                MarkCollectionWrite(state, call.Argument(ArrayParameter), QueryGuarantees.Both, call.Argument(ValueParameter));
                break;
            case nameof(Array.Copy) or nameof(Array.ConstrainedCopy) when isArray && HasMutationExtent(call):
                var source = call.Argument(SourceArrayParameter)!;
                var target = call.Argument(DestinationArrayParameter)!;
                CopyArrayElements(call, source, target, state);
                MarkCollectionWrite(state, target, QueryGuarantees.Both, sequence: source);
                break;
        }
    }

    private void ApplyCollectionCopy(QueryValue.InvocationTarget call, QueryState state)
    {
        foreach (var destination in call.Operation.Arguments.Where(argument => evaluator.IsCopyDestination(call.Method, call.Parameter(argument))))
        {
            if (call.Method.ContainingType.SpecialType == SpecialType.System_Array)
            {
                CopyArrayElements(call, call.Receiver!, destination, state);
            }

            MarkCollectionWrite(state, destination, QueryGuarantees.Both, sequence: call.Source);
        }
    }

    private void ApplyReplacementMutation(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        ApplyReplacementComparers(call, state, exceptional);
        var replacement = call.Argument(QueryParameterNames.NewValue);
        if (call.Argument(QueryParameterNames.Destination) is { } destination)
        {
            MarkCollectionWrite(state, destination, QueryGuarantees.Both, replacement, call.Source);
        }
        else
        {
            MarkCollectionWrite(state, call.Source, QueryGuarantees.Both, replacement);
        }
    }

    private void ApplyReplacementComparers(QueryValue.InvocationTarget call, QueryState state, QueryState? exceptional)
    {
        if (call.Argument(OldValueParameter) is not { } oldValue)
        {
            return;
        }

        var source = call.Source!;
        var count = evaluator.KnownElementCount(source);
        if (count == 0 || count > evaluator.KnownElementCount(call.Argument(QueryParameterNames.Destination)))
        {
            return;
        }

        var element = CollectionElementArgument(source, state);
        var old = CallbackValue(oldValue, state);
        var comparer = call.Argument(QueryParameterNames.Comparer);
        var (receiver, argument) = comparer is null ? (old, element) : (element, old);
        var targets = HasNullValue(oldValue, state) ? []
            : DefaultComparerTargets(source, evaluator.DefaultReplacementComparers(call, state), receiver, argument, state);
        if (comparer is not null)
        {
            var callback = new Callback([element, old], enumeratesResult: false, returnsResult: false);
            targets = targets.Concat(evaluator.ComparerCallbacks(call, comparer, state)
                .Select(target => (Target: (IOperation?)target.Operation, Callback: callback.ForComparer(target.Method))));
        }

        ApplyCallbackTargets(call.Operation, state, targets, count, exceptional);
    }

    private QueryValue.CallbackArgument CollectionElementArgument(IOperation source, QueryState state)
    {
        var element = evaluator.ElementArgument(source, state);
        var origins = evaluator.InputOrigins(source, state)
            .SelectMany(origin => state.CopiedElementOrigins(origin).Union(PersistenceOperations.LiteralCollectionElements(origin) ?? []))
            .SelectMany(item => evaluator.InputOrigins(item, state));
        return new QueryValue.CallbackArgument(element.Evidence, element.Origins.Union(origins));
    }

    private void ApplySamplingMutation(QueryValue.InvocationTarget call, QueryState state)
    {
        var choices = call.Argument(ChoicesParameter);
        var target = call.Argument(QueryParameterNames.Destination);
        if (evaluator.KnownElementCount(choices) is not 0 && evaluator.KnownElementCount(target) is not 0)
        {
            MarkCollectionWrite(state, target, QueryGuarantees.Both, sequence: choices);
        }
    }

    private void ApplyOrderingMutation(QueryValue.InvocationTarget call, QueryState state, bool isArray)
    {
        if (isArray && HasMutationExtent(call))
        {
            MarkCollectionWrite(state, call.Argument(ArrayParameter), QueryGuarantees.Sorted);
            MarkCollectionWrite(state, call.Argument(KeysParameter), QueryGuarantees.Sorted);
            MarkCollectionWrite(state, call.Argument(QueryParameterNames.Items), QueryGuarantees.Sorted);
        }
        else if (evaluator.IsMemoryExtension(call.Method))
        {
            foreach (var destination in call.Operation.Arguments.Where(argument => evaluator.IsWritableSpan(call.Parameter(argument)?.Type)))
            {
                MarkCollectionWrite(state, destination, QueryGuarantees.Sorted);
            }
        }
    }

    private static bool HasMutationExtent(QueryValue.InvocationTarget call) =>
        PersistenceOperations.ConstantValue((call.Argument(QueryParameterNames.Length) ?? call.Argument(QueryParameterNames.Count))?.Value) is not (0 or 0L);

    private void MarkCollectionWrite(QueryState state, IOperation? destination, QueryGuarantees evidence, IOperation? element = null,
        IOperation? sequence = null)
    {
        if (destination is null)
        {
            return;
        }

        Invalidate(state, destination, evidence);
        if (evaluator.HasReferenceElements && (element is not null || sequence is not null))
        {
            RecordTransferredElements(destination, element, sequence, state);
        }
    }

    private bool CanInsertListRange(QueryValue.InvocationTarget call) =>
        PersistenceOperations.IntConstant(call.Argument(QueryParameterNames.Index)?.Value) is not { } index
        || (index >= 0 && (evaluator.KnownElementCount(call.Receiver) is not { } length || index <= length));
}
