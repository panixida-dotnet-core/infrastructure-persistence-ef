using Microsoft.CodeAnalysis;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared;

internal static class PersistenceSymbols
{
    internal const string Infrastructure = ".Infrastructure";
    internal const string Application = ".Application";
    internal const string Domain = ".Domain";
    internal const string ReadDbModelSuffix = "ReadDbModel";

    private const string Ef = "PANiXiDA.Core.Infrastructure.Persistence.Ef.";
    private const string App = "PANiXiDA.Core.Application.";
    private const string MicrosoftEf = "Microsoft.EntityFrameworkCore.";
    private const string DomainLibrary = "PANiXiDA.Core.Domain.";

    internal const string Repository = DomainLibrary + "Abstractions.IRepository`2";
    internal const string AggregateRoot = DomainLibrary + "AggregateRoots.IAggregateRoot";
    internal const string ReadRepository = App + "Persistence.IReadRepository`1";
    internal const string ReadModel = App + "Querying.IReadModel";
    internal const string Pagination = App + "Querying.Pagination.PaginationResult`1";
    internal const string CursorPagination = App + "Querying.Cursor.CursorPaginationResult`1";
    internal const string Result = "PANiXiDA.Core.ResultPattern.Result";
    internal const string GenericResult = Result + "`1";
    internal const string EfReadRepository = Ef + "Read.EfReadRepository`3";
    internal const string Mapper = Ef + "Read.Mapping.IReadModelMapper`3";
    internal const string Sorting = Ef + "Read.Sorting.IReadModelSorting`1";
    internal const string ReadDbModel = Ef + "Read.Models.ReadDbModel`1";
    internal const string ReadContext = Ef + "DbContexts.ReadDbContext`1";
    internal const string WriteContext = Ef + "DbContexts.WriteDbContext`1";
    internal const string AuditableConfiguration = Ef + "Write.AuditableEntityConfiguration`1";
    internal const string Configuration = MicrosoftEf + "IEntityTypeConfiguration`1";
    internal const string Migration = MicrosoftEf + "Migrations.Migration";
    internal const string Snapshot = MicrosoftEf + "Infrastructure.ModelSnapshot";
    private const string NpgsqlFunctions = MicrosoftEf + "NpgsqlDbFunctionsExtensions";
    private const string NpgsqlAssembly = "Npgsql.EntityFrameworkCore.PostgreSQL";
    private static readonly Func<INamedTypeSymbol, IEnumerable<INamedTypeSymbol>> s_nestedTypes = new(Types);

    internal static bool IsNpgsqlAssembly(IAssemblySymbol assembly) => assembly.Identity is { Name: NpgsqlAssembly } identity
        && identity.PublicKeyToken.AsSpan().SequenceEqual<byte>([0x5d, 0x8b, 0x90, 0xd5, 0x2f, 0x46, 0xfd, 0xa7]);

    internal static bool IsNpgsqlFunctions(INamedTypeSymbol type) => IsNpgsqlAssembly(type.ContainingAssembly)
        && type.ToDisplayString() == NpgsqlFunctions;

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
