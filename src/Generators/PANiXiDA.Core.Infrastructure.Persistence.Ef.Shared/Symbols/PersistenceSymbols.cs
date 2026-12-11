using Microsoft.CodeAnalysis;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

internal static class PersistenceSymbols
{
    private static readonly Func<INamedTypeSymbol, IEnumerable<INamedTypeSymbol>> s_nestedTypes = new(Types);

    internal static bool IsNpgsqlAssembly(IAssemblySymbol assembly) => assembly.Identity is { Name: PersistenceMetadataNames.NpgsqlAssembly } identity
        && identity.PublicKeyToken.AsSpan().SequenceEqual<byte>([0x5d, 0x8b, 0x90, 0xd5, 0x2f, 0x46, 0xfd, 0xa7]);

    internal static bool IsNpgsqlFunctions(INamedTypeSymbol type) => IsNpgsqlAssembly(type.ContainingAssembly)
        && type.ToDisplayString() == PersistenceMetadataNames.NpgsqlFunctions;

    internal static bool Equal(ISymbol? left, ISymbol? right)
    {
        return SymbolEqualityComparer.Default.Equals(left, right);
    }

    internal static bool IsDefinition(ITypeSymbol? type, INamedTypeSymbol? definition)
    {
        return definition is not null && Equal(type?.OriginalDefinition, definition);
    }

    internal static bool IsSpecialType(ITypeSymbol? type, SpecialType specialType) => type?.SpecialType == specialType;

    internal static bool IsNullable(ITypeSymbol? type) => IsSpecialType(type?.OriginalDefinition, SpecialType.System_Nullable_T);

    internal static bool IsDelegate(ITypeSymbol? type) => type is { TypeKind: TypeKind.Delegate };

    internal static bool IsReferenceType(ITypeSymbol? type) => type is { IsReferenceType: true };

    internal static ITypeSymbol UnwrapNullable(ITypeSymbol type) =>
        type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            ? nullable.TypeArguments[0] : type;

    internal static IEnumerable<INamedTypeSymbol> Contracts(ITypeSymbol type, INamedTypeSymbol? definition)
    {
        if (definition is null)
        {
            return [];
        }

        return type.AllInterfaces.Where(contract => IsDefinition(contract, definition));
    }

    internal static INamedTypeSymbol? BaseType(ITypeSymbol type, INamedTypeSymbol? definition)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (IsDefinition(current, definition))
            {
                return current;
            }
        }

        return null;
    }

    internal static IEnumerable<INamedTypeSymbol> Types(INamespaceSymbol root)
    {
        return root.GetNamespaceMembers().SelectMany(Types).Concat(root.GetTypeMembers().SelectMany(s_nestedTypes));
    }

    private static IEnumerable<INamedTypeSymbol> Types(INamedTypeSymbol type)
    {
        return type.GetTypeMembers().SelectMany(s_nestedTypes).Append(type);
    }
}
