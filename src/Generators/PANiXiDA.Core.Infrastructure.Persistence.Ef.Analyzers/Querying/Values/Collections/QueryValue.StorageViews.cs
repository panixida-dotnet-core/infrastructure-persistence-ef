using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private const string AsBytesMember = "AsBytes";
    private const string AsMemoryMember = "AsMemory";
    private const string SetCountMember = "SetCount";
    private const string TryGetArrayMember = "TryGetArray";

    private const string CollectionsMarshal = "System.Runtime.InteropServices.CollectionsMarshal";

    private object? SpanStorage(IOperation operation)
    {
        var value = UnwrapStorageConversions(operation);
        if (value is IInvocationOperation { TargetMethod: { Name: AsSpanMethod, Parameters.Length: 1 } method } wrapper && IsMemoryExtension(method)
            && new InvocationTarget(wrapper).Source is { } source)
        {
            value = UnwrapStorageConversions(source);
        }

        return TupleVariable(value);
    }

    private IOperation? UnwrapStorageConversions(IOperation? operation)
    {
        var value = operation is null ? null : PersistenceOperations.ArgumentValue(operation);
        while (value is IConversionOperation conversion && PreservesStorage(conversion))
        {
            value = conversion.Operand;
        }

        return value;
    }

    internal bool PreservesStorage(IConversionOperation conversion) => conversion.OperatorMethod is null || IsStorageViewConversion(conversion);

    private bool IsStorageView(IMethodSymbol method) => (method.Name is AsSpanMethod or AsMemoryMember && IsMemoryExtension(method))
        || (method.Name == AsSpanMethod && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(CollectionsMarshal)))
        || (IsMemoryMarshal(method) && (method.Name == AsMemoryMember
            || (method.Name == nameof(Enumerable.Cast) && method.TypeArguments.Length == 2
                && PersistenceSymbols.Equal(method.TypeArguments[0], method.TypeArguments[1]))))
        || (method.Name == QueryMemberNames.Slice && IsStorageViewType(method.ContainingType));

    private bool IsReinterpretedStorage(IMethodSymbol method) => method.Name is AsBytesMember or nameof(Enumerable.Cast) && IsMemoryMarshal(method);

    internal bool SetsListCount(IMethodSymbol method) => method.IsStatic && method.Name == SetCountMember
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(CollectionsMarshal));

    internal bool IsListCount(IPropertySymbol property) => property.Name == nameof(Enumerable.Count) && IsList(property.ContainingType);

    internal bool IsStorageViewConversion(IConversionOperation conversion) => IsStorageViewType(conversion.Type)
        && IsStorageViewType(conversion.OperatorMethod?.ContainingType);

    private bool IsStorageViewType(ITypeSymbol? type) => IsSpan(type) || IsMemory(type) || IsArraySegment(type);

    private bool IsArraySegment(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.ArraySegment));

    private bool IsSpan(ITypeSymbol? type) => IsWritableSpan(type)
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.ReadOnlySpan));

    internal bool IsWritableSpan(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.Span));

    internal bool IsWritableView(ITypeSymbol? type) => IsWritableSpan(type) || IsWritableMemory(type) || IsArraySegment(type);

    private bool IsWritableMemory(ITypeSymbol? type) => PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.Memory));

    private bool IsMemory(ITypeSymbol? type) => IsWritableMemory(type)
        || PersistenceSymbols.IsDefinition(type, module.Type(QueryMetadataNames.ReadOnlyMemory));

    internal bool IsMemoryExtension(IMethodSymbol method) =>
        PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.MemoryExtensions));

    internal bool IsMemoryMarshal(IMethodSymbol method) =>
        PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.MemoryMarshal));

    internal bool RecoversBackingArray(IMethodSymbol method) => method.IsStatic && method.Name == TryGetArrayMember && IsMemoryMarshal(method);

    internal bool IsRandom(IMethodSymbol method) =>
        PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(QueryMetadataNames.Random));

    internal bool SamplesIntoSpan(IMethodSymbol method) => !method.IsStatic && method.Parameters.Length == 2
        && method.Parameters[1].Name == QueryParameterNames.Destination && IsWritableSpan(method.Parameters[1].Type)
        && IsRandom(method);
}
