using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private const string GetArrayDataReferenceMember = "GetArrayDataReference";
    private const string GetReferenceMember = "GetReference";
    private const string OrDefaultSuffix = "OrDefault";

    internal void StoreMethodGroupValue(InvocationTarget call, QueryState state) =>
        state.Assign(call.Operation, Invocation(call, state), InvocationOrigins(call, state));

    internal IOperation? ReducedMethodReceiver(IMethodReferenceOperation reference, CancellationToken cancellationToken)
    {
        if (!reference.Method.IsExtensionMethod || reference.Syntax is not MemberAccessExpressionSyntax member)
        {
            return null;
        }

        var semantic = module.Compilation.GetSemanticModel(member.SyntaxTree);
        return semantic.GetSymbolInfo(member, cancellationToken).Symbol is IMethodSymbol { ReducedFrom: not null }
            ? semantic.GetOperation(member.Expression, cancellationToken) : null;
    }

    private ImmutableHashSet<IOperation> InvocationOrigins(InvocationTarget call, QueryState state)
    {
        if (CreatedInvocationOrigins(call, state) is { } created)
        {
            return created;
        }

        if (call.Source is { } source && ForwardedInvocationOrigins(call, source, state) is { } forwarded)
        {
            return forwarded;
        }

        if (AliasedSource(call) is { } alias)
        {
            var origins = InputOrigins(alias, state);
            return MaySuppressTaskExceptions(call) ? origins.Add(call.Operation) : origins;
        }

        return [call.Operation];
    }

    private ImmutableHashSet<IOperation>? CreatedInvocationOrigins(InvocationTarget call, QueryState state)
    {
        var method = call.Method;
        if (IsRepeat(method))
        {
            return RepeatOrigins(call, state);
        }

        if (IsChunk(method) || IsBufferedEnumerable(method) || ProducesTupleElements(method) || IsDeferredGrouping(method)
            || (IsDeferredProjection(method) && ExecutesCallbacksLocally(call, state)))
        {
            return [call.Operation];
        }

        if (TracksDictionaryResult(call))
        {
            return state.GetOrigins(call.Operation);
        }

        var dictionaryRead = IsDictionaryRead(method);
        if (dictionaryRead || (IsQueueStackElementOperator(method) && call.Receiver is IMethodReferenceOperation))
        {
            return CollectionReadOrigins(call, state, dictionaryRead);
        }

        if (HasTaskCallbackResult(method))
        {
            return state.GetOrigins(call.Operation).Where(origin => !IsTaskExpression(origin)).ToImmutableHashSet().Add(call.Operation);
        }

        if (IsSupportedAggregate(method))
        {
            var result = state.GetOrigins(call.Operation);
            return IsTaskExpression(call.Operation) ? result.Add(call.Operation) : result;
        }

        return null;
    }

    private ImmutableHashSet<IOperation> RepeatOrigins(InvocationTarget call, QueryState state)
    {
        var origins = RepeatCount(call) is not <= 0 && call.Argument(QueryParameterNames.Element) is { } element ? ElementCollectionOrigins(element, state) : [];
        return origins.Add(call.Operation);
    }

    private ImmutableHashSet<IOperation> CollectionReadOrigins(InvocationTarget call, QueryState state, bool dictionaryRead)
    {
        var origin = call.Receiver is IMethodReferenceOperation reference ? (IOperation)reference : call.Operation;
        var origins = ImmutableHashSet.Create(origin);
        return dictionaryRead && call.Argument(DefaultValueParameter) is { } fallback ? origins.Union(Origins(fallback, state)) : origins;
    }

    private ImmutableHashSet<IOperation>? ForwardedInvocationOrigins(InvocationTarget call, IOperation source, QueryState state)
    {
        var method = call.Method;
        if (IsLinkedListNodeResult(method))
        {
            return InputOrigins(source, state);
        }

        if (IsLinq(method.ContainingType) && method.Name is nameof(Enumerable.DefaultIfEmpty) or nameof(Enumerable.FirstOrDefault) or nameof(Enumerable.LastOrDefault) or nameof(Enumerable.SingleOrDefault)
            && call.Argument(DefaultValueParameter) is { } defaultValue
            && (call.Argument(PredicateParameter) is not null || KnownElementCount(source) is not > 0))
        {
            return DefaultResultOrigins(call, source, defaultValue, state);
        }

        if (AdditionalInput(call) is { } other)
        {
            return CombineInputOrigins(call, source, other, state);
        }

        if ((method.Name == nameof(System.Threading.Tasks.Task.FromResult) && IsAwaitable(method.ContainingType)) || HasDeferredSecondarySources(method)
            || IsDeferredCallbackApi(method) || (Selector(call) is not null && !IsCollectionConversion(method)))
        {
            return InputOrigins(source, state).Add(call.Operation);
        }

        if (IsDeferredLinqSequence(method))
        {
            return InputOrigins(source, state);
        }

        return null;
    }

    private ImmutableHashSet<IOperation> DefaultResultOrigins(InvocationTarget call, IOperation source, IArgumentOperation defaultValue, QueryState state) =>
        call.Method.Name == nameof(Enumerable.DefaultIfEmpty) ? InputOrigins(source, state).Union(ElementCollectionOrigins(defaultValue, state))
            : Origins(defaultValue, state).Add(call.Operation);

    private ImmutableHashSet<IOperation> CombineInputOrigins(InvocationTarget call, IOperation source, IOperation other, QueryState state)
    {
        var otherOrigins = call.Method.Name is nameof(Enumerable.Append) or nameof(Enumerable.Prepend) ? ElementCollectionOrigins(other, state) : InputOrigins(other, state);
        var inputs = InputOrigins(source, state).Union(otherOrigins);
        return IsDeferredCallbackApi(call.Method) ? inputs.Add(call.Operation) : inputs;
    }

    internal ImmutableHashSet<IOperation> InputOrigins(IOperation? input, QueryState state) =>
        input is IMethodReferenceOperation reference ? state.GetOrigins(reference) : Origins(input, state);

    internal QueryGuarantees InputEvidence(IOperation? input, QueryState state)
    {
        var evidence = input is IMethodReferenceOperation reference ? state.Get(reference) : Evaluate(input, state);
        return DeferredElementEvidence(evidence, InputOrigins(input, state), state);
    }

    internal QueryGuarantees DeferredElementEvidence(QueryGuarantees evidence, ImmutableHashSet<IOperation> origins, QueryState state) =>
        !origins.IsEmpty && origins.All(origin => origin is IInvocationOperation call
            && (IsChunk(call.TargetMethod) || IsDeferredGrouping(call.TargetMethod) || IsDeferredProjection(call.TargetMethod)))
            ? (evidence & QueryGuarantees.Sorted) | origins.Aggregate(QueryGuarantees.Mapped, (mapped, origin) => mapped & state.Get(origin))
            : evidence;

    internal IOperation? ReferencedCollection(InvocationTarget call)
    {
        var method = call.Method;
        return method.ReturnsByRef && method.Name is GetArrayDataReferenceMember or GetReferenceMember
            && IsMemoryMarshal(method)
            ? call.Source : null;
    }

    private static QueryGuarantees DefaultEvidence(ITypeSymbol type) =>
        HasUnmappedDefault(type) ? QueryGuarantees.None : QueryGuarantees.Mapped;

    private static ITypeSymbol? DefaultElementType(IMethodSymbol method) =>
        method.TypeArguments.Length == 1
        && (method.Name == nameof(Enumerable.DefaultIfEmpty) || method.Name.IndexOf(OrDefaultSuffix, StringComparison.Ordinal) >= 0)
            ? method.TypeArguments[0] : null;
}
