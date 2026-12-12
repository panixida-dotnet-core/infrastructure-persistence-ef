using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryFlow
{
    private void BindPattern(IPatternOperation pattern, IOperation value, QueryState state, QueryState? exceptional, QueryState? observed)
    {
        switch (pattern.Kind)
        {
            case OperationKind.DeclarationPattern:
                BindLocal(((IDeclarationPatternOperation)pattern).DeclaredSymbol);
                break;
            case OperationKind.ListPattern:
                var list = (IListPatternOperation)pattern;
                BindLocal(list.DeclaredSymbol);
                BindListPattern(list, value, state, exceptional, observed);
                break;
            case OperationKind.RecursivePattern:
                var recursive = (IRecursivePatternOperation)pattern;
                BindLocal(recursive.DeclaredSymbol);
                BindRecursivePattern(recursive, value, state, exceptional, observed);
                break;
            case OperationKind.BinaryPattern:
                var binary = (IBinaryPatternOperation)pattern;
                BindPattern(binary.LeftPattern, value, state, exceptional, observed);
                BindPattern(binary.RightPattern, value, state, exceptional, observed);
                break;
            case OperationKind.NegatedPattern:
                BindPattern(((INegatedPatternOperation)pattern).Pattern, value, state, exceptional, observed);
                break;
        }

        void BindLocal(ISymbol? declared)
        {
            if (declared is ILocalSymbol local)
            {
                Assign(state, local, value);
            }
        }
    }

    private void BindListPattern(IListPatternOperation list, IOperation value, QueryState state, QueryState? exceptional, QueryState? observed)
    {
        var origins = evaluator.InputOrigins(value, state);
        if (AllOriginsNull(origins)
            || (list.Patterns.Length == 1 && list.Patterns[0] is ISlicePatternOperation { Pattern: null }))
        {
            return;
        }

        var length = ApplyListPatternMember(list.LengthSymbol, value, state, exceptional);
        var required = list.Patterns.Count(item => item is not ISlicePatternOperation);
        var hasSlice = required != list.Patterns.Length;
        if (length is { Origins.IsEmpty: false } known && known.Origins.All(origin => PersistenceOperations.ConstantValue(origin) is int count
            && (hasSlice ? count < required : count != required)))
        {
            return;
        }

        var evidence = evaluator.InputEvidence(value, state);
        var elements = evaluator.CollectionElementSources(origins, state).ToImmutableHashSet();
        var source = new QueryValue.CallbackArgument(evidence, origins);
        foreach (var item in list.Patterns)
        {
            if (item is ISlicePatternOperation slice)
            {
                BindListSlice(slice, list.InputType, value, source, state, exceptional, observed);
            }
            else if (!BindListItem(item, list.IndexerSymbol, value, new QueryValue.CallbackArgument(evidence, elements),
                state, exceptional, observed))
            {
                return;
            }
        }
    }

    private void BindListSlice(ISlicePatternOperation slice, ITypeSymbol inputType, IOperation value, QueryValue.CallbackArgument source,
        QueryState state, QueryState? exceptional, QueryState? observed)
    {
        if (slice.Pattern is not { } slicePattern)
        {
            return;
        }

        if (ApplyListPatternMember(slice.SliceSymbol, value, state, exceptional) is { } accessed)
        {
            state.StoreSourceResult(slice, accessed.Evidence, accessed.Origins);
        }
        else
        {
            var sliceOrigins = source.Origins;
            if (inputType is IArrayTypeSymbol || slice.SliceSymbol is IMethodSymbol method && evaluator.IsListSlice(method))
            {
                RecordCopiedElements(slice, [value], state);
                sliceOrigins = [slice];
            }

            state.StoreSourceResult(slice, source.Evidence, sliceOrigins);
        }

        BindPattern(slicePattern, slice, state, exceptional, observed);
    }

    private bool BindListItem(IPatternOperation item, ISymbol? indexer, IOperation value, QueryValue.CallbackArgument source,
        QueryState state, QueryState? exceptional, QueryState? observed)
    {
        if (item is IDiscardPatternOperation)
        {
            return true;
        }

        var accessed = ApplyListPatternMember(indexer, value, state, exceptional);
        if (accessed is { Origins.IsEmpty: false } knownItem && item is IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: var expected } }
            && knownItem.Origins.All(origin => origin.ConstantValue is { HasValue: true, Value: var actual } && !Equals(actual, expected)))
        {
            return false;
        }

        state.StoreSourceResult(item, accessed?.Evidence ?? source.Evidence & QueryGuarantees.Mapped, accessed?.Origins ?? source.Origins);
        BindPattern(item, item, state, exceptional, observed);
        return true;
    }

    private QueryValue.CallbackArgument? ApplyListPatternMember(ISymbol? member, IOperation receiver, QueryState state, QueryState? exceptional)
    {
        var implementation = member is IPropertySymbol property ? property.GetMethod : member as IMethodSymbol;
        if (implementation is { } candidate && evaluator.ExactReceiverType(receiver, state) is { } actual)
        {
            implementation = QueryValue.VirtualImplementation(actual, candidate);
        }

        if (!TryGetSourceBody(implementation, out var method, out var body, dispatchResolved: true))
        {
            return null;
        }

        var token = body.OriginalOperation;
        var callback = new Callback([], enumeratesResult: false, returnsResult: true);
        if (AnalyzeFunction(body, method, token, state,
            inputs: new FunctionInputs(receiver: receiver, constructedMethod: implementation, callback: callback, bindArguments: false),
            effects: new FunctionEffects(exceptional: exceptional)) is not { } result)
        {
            return null;
        }

        var value = new QueryValue.CallbackArgument(result.Get(token), result.GetOrigins(token));
        result.Forget(token);
        state.ReplaceWith(result);
        return value;
    }

    private void BindRecursivePattern(IRecursivePatternOperation pattern, IOperation value, QueryState state,
        QueryState? exceptional, QueryState? observed)
    {
        var outputs = pattern.DeconstructSymbol is IMethodSymbol method ? AnalyzeDeconstruct(method, pattern, value, state, exceptional) : [];
        for (var index = 0; index < pattern.DeconstructionSubpatterns.Length; index++)
        {
            var subpattern = pattern.DeconstructionSubpatterns[index];
            if (index < outputs.Length)
            {
                state.StoreSourceResult(subpattern, outputs[index].Evidence, outputs[index].Origins);
            }
            else if (pattern.DeconstructSymbol is null && TryTupleElement(value, index, state, out var evidence, out var origins))
            {
                state.StoreSourceResult(subpattern, evidence, origins);
            }
            else
            {
                state.ForgetSourceResult(subpattern);
            }

            BindPattern(subpattern, subpattern, state, exceptional, observed);
        }

        foreach (var property in pattern.PropertySubpatterns)
        {
            var instance = property.Member;
            while (instance is IMemberReferenceOperation { Instance: { } receiver })
            {
                instance = receiver;
            }

            if (instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.PatternInput })
            {
                state.StoreSourceResult(instance, evaluator.InputEvidence(value, state), evaluator.InputOrigins(value, state));
            }

            ApplyEffects(property.Member, state, exceptional, observed);
            BindPattern(property.Pattern, property.Member, state, exceptional, observed);
        }
    }
}
