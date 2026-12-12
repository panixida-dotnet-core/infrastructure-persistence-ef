using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private const string EndMember = "End";
    private const string FromEndMember = "FromEnd";
    private const string FromStartMember = "FromStart";
    private const string StartMember = "Start";

    private readonly struct FastPathTraversal(IMethodSymbol operation, ITypeSymbol inputType, FastPathAccess access,
        QueryState? exceptional, (bool ReadsElements, bool AtMostOne) enumeration, (bool NeedsCount, bool CountsFirst, bool SkipsEmpty) counting,
        (int? Offset, bool? FromEnd) index)
    {
        internal IMethodSymbol Operation { get; } = operation;
        internal ITypeSymbol InputType { get; } = inputType;
        internal FastPathAccess Access { get; } = access;
        internal QueryState? Exceptional { get; } = exceptional;
        internal bool ReadsElements => enumeration.ReadsElements;
        internal bool AtMostOne => enumeration.AtMostOne;
        internal bool NeedsCount => counting.NeedsCount;
        internal bool CountsFirst => counting.CountsFirst;
        internal bool SkipsEmpty => counting.SkipsEmpty;

        internal bool CanAccess(IOperation size)
        {
            if (PersistenceOperations.IntConstant(size) is not { } length)
            {
                return true;
            }

            return Operation.Name switch
            {
                nameof(Enumerable.Single) or nameof(Enumerable.SingleOrDefault) => length == 1,
                nameof(Enumerable.ElementAtOrDefault) when index.Offset is { } position && index.FromEnd is { } end
                    => (uint)(end ? length - position : position) < (uint)length,
                _ => length > 0
            };
        }
    }

    private bool ApplyCollectionFastPath(IMethodSymbol operation, IOperation source, QueryState state, QueryState? exceptional,
        bool readsElements, bool atMostOne, FastPathAccess access = default)
    {
        var (offset, fromEnd) = IndexArgument(access.Index?.Value);
        var needsCount = operation.Name != nameof(Enumerable.ElementAt) || fromEnd is not false;
        var countsFirst = evaluator.CountsBeforeConstructorEnumeration(operation) || evaluator.IsEnumerableToDictionary(operation);
        var skipsEmpty = evaluator.DictionarySkipsEmptySource(operation);
        var inputType = source is IArgumentOperation argument ? argument.Parameter!.Type : operation.Parameters[0].Type;
        var traversal = new FastPathTraversal(operation, inputType, access, exceptional, (readsElements, atMostOne),
            (needsCount, countsFirst, skipsEmpty), (offset, fromEnd));
        var origins = evaluator.InputOrigins(source, state);
        var terminal = !access.BuffersSource && !origins.OfType<IInvocationOperation>()
            .Any(call => !QueryValue.HasBufferedInput(call, state) && evaluator.IsDeferredCallbackApi(call.TargetMethod))
            ? operation : null;

        var mayEnumerate = false;
        var paths = origins.DefaultIfEmpty(source).Select(origin =>
            {
                var (result, enumerates) = TraverseFastPath(origin, state.Copy(), traversal, terminal);
                mayEnumerate |= enumerates;
                return result;
            });
        state.ReplaceWith(Merge(paths));
        return skipsEmpty && !mayEnumerate;
    }

    private (QueryState State, bool Enumerates) TraverseFastPath(IOperation origin, QueryState input, FastPathTraversal traversal, IMethodSymbol? terminal)
    {
        var (count, indexer) = evaluator.CollectionFastPath(origin, traversal.Operation, input, traversal.Access.BuffersSource);
        if (count is not null || indexer is not null)
        {
            return ReadFastPathCollection(origin, input, traversal, count, indexer);
        }

        if (traversal.Operation.Name != QueryMemberNames.TryGetNonEnumeratedCount || QueryValue.HasBufferedInput(origin, input))
        {
            ApplyDeferredEffects([origin], input, traversal.Exceptional, traversal.InputType, traversal.ReadsElements, traversal.AtMostOne, terminal);
            return (input, true);
        }

        return (input, false);
    }

    private (QueryState State, bool Enumerates) ReadFastPathCollection(IOperation origin, QueryState input, FastPathTraversal traversal,
        IMethodSymbol? count, IMethodSymbol? indexer)
    {
        ImmutableHashSet<IOperation> sizes = [];
        var measured = count is not null && traversal.NeedsCount
            ? ReadCollectionAccessor(count, origin, input, traversal.Exceptional, returnsResult: indexer is not null || traversal.SkipsEmpty, out sizes)
            : input;
        if (measured is null)
        {
            return (input, false);
        }

        var enumerates = traversal.CountsFirst && (!traversal.SkipsEmpty || sizes.IsEmpty || sizes.Any(size => PersistenceOperations.IntConstant(size) != 0));
        if (enumerates)
        {
            ApplyDeferredEffects([origin], measured, traversal.Exceptional, traversal.InputType, traversal.ReadsElements, traversal.AtMostOne);
        }

        var proceeds = traversal.Operation.Name == nameof(Enumerable.ElementAt) || sizes.IsEmpty || sizes.Any(traversal.CanAccess);
        var result = indexer is not null && proceeds
            ? ReadCollectionAccessor(indexer, origin, measured, traversal.Exceptional, returnsResult: false, out _, traversal.Access.Index) ?? measured
            : measured;
        return (result, enumerates);
    }

    private QueryState? ReadCollectionAccessor(IMethodSymbol implementation, IOperation receiver, QueryState input, QueryState? exceptional,
        bool returnsResult, out ImmutableHashSet<IOperation> origins, IArgumentOperation? index = null)
    {
        origins = [];
        if (!TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true))
        {
            return input;
        }

        var token = body.OriginalOperation;
        var callback = new Callback([], enumeratesResult: false, returnsResult: returnsResult);
        var arguments = implementation.AssociatedSymbol is IPropertySymbol { IsIndexer: true } && PersistenceSymbols.IsSpecialType(index?.Value.Type, SpecialType.System_Int32)
            ? ImmutableArray.Create<IOperation?>(index) : [];
        var result = AnalyzeFunction(body, method, token, input,
            inputs: new FunctionInputs(receiver: receiver, constructedMethod: implementation, valueArguments: arguments, callback: callback, bindArguments: false),
            effects: new FunctionEffects(exceptional: exceptional));
        if (returnsResult && result is not null)
        {
            origins = result.GetOrigins(token);
            result.Forget(token);
        }

        return result;
    }

    private (int? Offset, bool? FromEnd) IndexArgument(IOperation? index)
    {
        if (PersistenceSymbols.IsSpecialType(index?.Type, SpecialType.System_Int32))
        {
            return (PersistenceOperations.IntConstant(index), false);
        }

        if (index is null || !evaluator.IsSystemIndex(index.Type))
        {
            return (null, null);
        }

        return index switch
        {
            IDefaultValueOperation => (0, false),
            IObjectCreationOperation creation => ConstructedIndex(creation),
            IUnaryOperation end when end.OperatorKind == UnaryOperatorKind.Hat => (PersistenceOperations.IntConstant(end.Operand), true),
            IConversionOperation conversion when PersistenceSymbols.IsSpecialType(conversion.Operand.Type, SpecialType.System_Int32) =>
                (PersistenceOperations.IntConstant(conversion.Operand), false),
            IInvocationOperation factory when factory.TargetMethod.Name is FromStartMember or FromEndMember
                && evaluator.IsSystemIndex(factory.TargetMethod.ContainingType) =>
                (PersistenceOperations.IntConstant(factory.Arguments[0].Value), factory.TargetMethod.Name == FromEndMember),
            IPropertyReferenceOperation bound when bound.Property.Name is StartMember or EndMember
                && evaluator.IsSystemIndex(bound.Property.ContainingType) =>
                (0, bound.Property.Name == EndMember),
            _ => (null, null)
        };

        static (int? Offset, bool? FromEnd) ConstructedIndex(IObjectCreationOperation creation)
        {
            if (creation.Arguments.IsEmpty)
            {
                return (0, false);
            }

            var first = creation.Arguments[0];
            var second = creation.Arguments[1];
            var (value, fromEnd) = first.Parameter!.Ordinal == 0 ? (first.Value, second.Value) : (second.Value, first.Value);
            return (PersistenceOperations.IntConstant(value), PersistenceOperations.ConstantValue(fromEnd) as bool?);
        }
    }
}
