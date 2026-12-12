using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private const string AggregateAsyncMember = "AggregateAsync";
    private const string FromInclusiveParameter = "fromInclusive";
    private const string ToExclusiveParameter = "toExclusive";

    internal int? EagerCallbackCount(InvocationTarget call)
    {
        if (call.Method.Name == nameof(System.Threading.Tasks.Parallel.For) && IsSynchronousParallel(call.Method)
            && Bound(call.Argument(FromInclusiveParameter)!.Value) is { } first && Bound(call.Argument(ToExclusiveParameter)!.Value) is { } last)
        {
            return first >= last ? 0 : SingleIterationCount(first, last);
        }

        if (call.Method.Name is not (nameof(System.Threading.Tasks.Parallel.ForEach) or nameof(HashSet<>.RemoveWhere) or nameof(Array.ConvertAll)) && !IsAggregate(call.Method))
        {
            return null;
        }

        var count = KnownElementCount(call.Source);
        return count is { } length && IsAggregate(call.Method) && call.Argument(QueryParameterNames.Seed) is null
            ? Math.Max(0, length - 1) : count;

        static long? Bound(IOperation operation) => PersistenceOperations.ConstantValue(operation) switch
        {
            int value => value,
            long value => value,
            _ => null
        };
    }

    internal int? KnownElementCount(IOperation? source)
    {
        source = UnwrapStorageConversions(source);
        switch (source?.Kind)
        {
            case OperationKind.ArrayCreation:
                var sizes = ((IArrayCreationOperation)source).DimensionSizes;
                return sizes.Length == 1 ? PersistenceOperations.IntConstant(sizes[0]) : null;
            case OperationKind.PropertyReference:
                var property = ((IPropertyReferenceOperation)source).Property;
                return property.Name == nameof(System.Linq.Expressions.Expression.Empty) && IsSpan(property.ContainingType) ? 0 : null;
            case OperationKind.DefaultValue:
                return IsSpan(source.Type) ? 0 : null;
            case OperationKind.Invocation:
                return KnownInvocationElementCount(new InvocationTarget((IInvocationOperation)source));
            case OperationKind.ObjectCreation:
                var creation = (IObjectCreationOperation)source;
                if (creation.Syntax is BaseObjectCreationExpressionSyntax list
                    && creation.Arguments.All(argument => argument.Parameter?.Type.SpecialType == SpecialType.System_Int32))
                {
                    return CollectionInitializerCount(creation.Type, list.Initializer);
                }

                break;
            case OperationKind.FlowCaptureReference:
                if (source.Syntax is BaseObjectCreationExpressionSyntax { ArgumentList: null or { Arguments.Count: 0 } } captured)
                {
                    return CollectionInitializerCount(source.Type, captured.Initializer);
                }

                break;
        }

        return null;
    }

    private int? CollectionInitializerCount(ITypeSymbol? type, InitializerExpressionSyntax? initializer)
    {
        var count = initializer?.Expressions.Count ?? 0;
        return IsList(type) || (count <= 1 && IsSet(type)) ? count : null;
    }

    private int? KnownInvocationElementCount(InvocationTarget call)
    {
        var method = call.Method;
        var type = method.ContainingType;
        if (method.Name == nameof(System.Linq.Expressions.Expression.Empty) && (type.SpecialType == SpecialType.System_Array
            || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.Enumerable))))
        {
            return 0;
        }

        if (IsRepeat(method))
        {
            return RepeatCount(call);
        }

        if (method.Name is nameof(Enumerable.AsEnumerable) or nameof(Queryable.AsQueryable) or QueryMemberNames.ToAsyncEnumerable && IsLinq(type))
        {
            return KnownElementCount(call.Source);
        }

        if (method.Name != AsSpanMethod || !IsMemoryExtension(method))
        {
            return null;
        }

        return method.Parameters.Length == 1 ? KnownElementCount(call.Source) : PersistenceOperations.IntConstant(call.Argument(QueryParameterNames.Length)?.Value);
    }

    private static bool IsAggregate(IMethodSymbol method) => method.Name is nameof(Enumerable.Aggregate) or AggregateAsyncMember;

    internal bool IsSupportedAggregate(IMethodSymbol method) => IsAggregate(method)
        && (PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.Enumerable)) || IsAsyncLinq(method.ContainingType));

    internal void StoreAggregateSeed(InvocationTarget call, QueryState state)
    {
        if (call.Argument(QueryParameterNames.Seed) is { } seed)
        {
            state.Assign(call.Operation, Evaluate(seed, state), Origins(seed, state));
        }
        else if (call.Source is { } source)
        {
            state.Assign(call.Operation, InputEvidence(source, state) & QueryGuarantees.Mapped, [source]);
        }
    }
}
