using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private const string DefaultMember = "Default";

    private const string ComparerType = "System.Collections.Generic.Comparer`1";

    private const string ComparerContract = "System.Collections.Generic.IComparer`1";

    private const string EqualityComparerContract = "System.Collections.Generic.IEqualityComparer`1";

    private bool IsOrderingComparer(IParameterSymbol? parameter) => parameter is { Name: QueryParameterNames.Comparer }
        && (PersistenceSymbols.IsDefinition(parameter.Type, module.Type(ComparerContract))
            || PersistenceSymbols.IsDefinition(parameter.Type, module.Type(QueryMetadataNames.IComparer)));

    internal bool IsEqualityComparer(IParameterSymbol? parameter) => parameter is not null
        && PersistenceSymbols.IsDefinition(parameter.Type, module.Type(EqualityComparerContract));

    internal bool UsesComparer(InvocationTarget call, IParameterSymbol? parameter)
    {
        if (call.Method.Name == nameof(Array.BinarySearch) && IsCollectionCallbackApi(call.Method))
        {
            return UsesBinarySearchComparer(call, parameter);
        }

        return IsOrderingComparer(parameter) ? UsesOrderingComparer(call) : UsesEqualityComparer(call, parameter);
    }

    private bool UsesBinarySearchComparer(InvocationTarget call, IParameterSymbol? parameter) =>
        (IsOrderingComparer(parameter) || (parameter?.Name == QueryParameterNames.Comparer && IsMemoryExtension(call.Method))) && BinarySearchCanCompare(call);

    private bool UsesOrderingComparer(InvocationTarget call)
    {
        var name = call.Method.Name;
        var linq = IsLinq(call.Method.ContainingType);
        var ordered = (linq && (IsLinqOrdering(name) || IsOrderingExtremum(name))) || (name == nameof(Array.Sort) && IsCollectionCallbackApi(call.Method));
        return (name == SequenceCompareToMethod && IsSpanComparison(call.Method))
            || (ordered && KnownElementCount(call.Source) is not < 2);
    }

    private bool UsesEqualityComparer(InvocationTarget call, IParameterSymbol? parameter)
    {
        var linq = IsLinq(call.Method.ContainingType);
        var comparesSpans = IsSpanComparison(call.Method) || IsSpanSearch(call.Method)
            || (call.Method.Name == nameof(Enumerable.Contains) && IsMemoryExtension(call.Method));
        return (linq || comparesSpans || IsKeyedMaterialization(call.Method)) && IsEqualityComparer(parameter)
            && (KnownElementCount(call.Source) is not 0 || HasDeferredSecondarySources(call.Method));
    }

    private bool UsesDefaultEquality(string name, IMethodSymbol method) => (IsSpanComparison(method) && name != SequenceCompareToMethod)
        || (method.TypeArguments.Length == 1 && (IsLinq(method.ContainingType) || IsMemoryExtension(method))
            && s_defaultEqualityOperators.Contains(name));

    private bool UsesDefaultComparer(InvocationTarget call, QueryState state, bool equality)
    {
        var supplied = call.Operation.Arguments.FirstOrDefault(argument =>
            equality ? IsEqualityComparer(call.Parameter(argument)) : IsOrderingComparer(call.Parameter(argument)));
        return UsesDefaultComparer(supplied, state, equality);
    }

    internal bool UsesDefaultComparer(IArgumentOperation? supplied, QueryState state, bool equality)
    {
        if (supplied is null)
        {
            return true;
        }

        var factory = module.Type(equality ? QueryMetadataNames.EqualityComparer : ComparerType);
        return InputOrigins(supplied, state).Any(origin => PersistenceOperations.IsNullConstant(origin)
            || origin is IPropertyReferenceOperation property && IsDefaultComparer(property, factory)
            || (!equality && IsLegacyDefaultComparer(origin)));
    }

    private static bool IsDefaultComparer(IPropertyReferenceOperation reference, INamedTypeSymbol? factory) =>
        reference.Property is { Name: DefaultMember, IsStatic: true } property && PersistenceSymbols.IsDefinition(property.ContainingType, factory);

    private bool IsLegacyDefaultComparer(IOperation origin) =>
        origin is IFieldReferenceOperation field && field.Field.IsStatic && field.Field.Name is DefaultMember or nameof(System.Collections.Comparer.DefaultInvariant)
            && PersistenceSymbols.IsDefinition(field.Field.ContainingType, module.Type(QueryMetadataNames.Comparer));
}
