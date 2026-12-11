using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private const string ComparableParameter = "comparable";

    private const string SequenceCompareToMethod = "SequenceCompareTo";

    private const string AsSpanMethod = "AsSpan";

    private ITypeSymbol? CollectionEqualitySearchType(IMethodSymbol method)
    {
        var owner = method.ContainingType;
        var indexedSearch = method.Name is nameof(Array.IndexOf) or nameof(Array.LastIndexOf);
        if (IsReadOnlyCollectionSearch(method) || IsSequentialCollectionSearch(method)
            || (IsList(owner) && (indexedSearch || method.Name is nameof(Enumerable.Contains) or nameof(List<>.Remove))))
        {
            return owner.TypeArguments[0];
        }

        if (IsSpanSearch(method) || (owner.SpecialType == SpecialType.System_Array && indexedSearch && method.TypeArguments.Length == 1))
        {
            return method.TypeArguments[0];
        }

        return IsDictionaryValueSearch(method) ? owner.TypeArguments[1] : null;
    }

    internal bool IsSequentialCollectionSearch(IMethodSymbol method) => !method.IsStatic && method.Parameters.Length == 1
        && (method.Name == nameof(Enumerable.Contains) && IsSequentialCollection(method.ContainingType)
            || (method.Name is nameof(Array.Find) or nameof(List<>.FindLast) || method is { Name: nameof(List<>.Remove), ReturnType.SpecialType: SpecialType.System_Boolean })
                && IsLinkedList(method.ContainingType));


    internal bool IsSpanSearch(IMethodSymbol method) => method.Name is nameof(Array.IndexOf) or nameof(Array.LastIndexOf) or nameof(Enumerable.Count) && HasSpanComparisonSignature(method);

    internal bool IsSpanComparison(IMethodSymbol method) => method.Name is nameof(string.StartsWith) or nameof(string.EndsWith) or nameof(Enumerable.SequenceEqual) or SequenceCompareToMethod
        && HasSpanComparisonSignature(method);

    private bool HasSpanComparisonSignature(IMethodSymbol method) => method.Arity == 1 && method.Parameters.Length is 2 or 3
        && IsMemoryExtension(method) && IsSpan(method.Parameters[0].Type);

    internal bool HasSpanSecondOperand(IMethodSymbol method) => IsSpan(method.Parameters[1].Type);

    internal bool AreSameSpan(IOperation first, IOperation second) => SpanStorage(first) is { } storage && storage.Equals(SpanStorage(second));

    internal IArgumentOperation? SpanBinarySearchComparable(InvocationTarget call) => call.Method.Name == nameof(Array.BinarySearch)
        && IsMemoryExtension(call.Method) && BinarySearchCanCompare(call) ? call.Argument(ComparableParameter) : null;

    internal IEnumerable<ComparerCallback> SpanComparableCallbacks(InvocationTarget call, IArgumentOperation comparable, QueryState state)
    {
        var contract = ConstructContract(QueryMetadataNames.GenericIComparable, ResolveBoundType(call.Method.TypeArguments[0]));
        return contract is null ? [] : ComparerCallbacks(InputOrigins(comparable, state), state, equality: false, comparerContract: contract);
    }
}
