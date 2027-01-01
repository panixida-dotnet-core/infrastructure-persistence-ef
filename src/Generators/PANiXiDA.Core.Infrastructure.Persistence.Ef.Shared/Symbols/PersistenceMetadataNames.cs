namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

internal static class PersistenceMetadataNames
{
    internal const string EfAssembly = "PANiXiDA.Core.Infrastructure.Persistence.Ef";
    private const string Ef = EfAssembly + ".";
    internal const string ApplicationAssembly = "PANiXiDA.Core.Application";
    internal const string DomainAssembly = "PANiXiDA.Core.Domain";
    private const string App = ApplicationAssembly + ".";
    private const string MicrosoftEf = "Microsoft.EntityFrameworkCore.";
    private const string DomainLibrary = DomainAssembly + ".";

    internal const string Repository = DomainLibrary + "Abstractions.IRepository`2";
    internal const string AggregateRoot = DomainLibrary + "AggregateRoots.IAggregateRoot";
    internal const string Entity = DomainLibrary + "Entities.IEntity";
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
    internal const string AuditableReadDbModel = Ef + "Read.Models.AuditableReadDbModel`1";
    internal const string NpgsqlFunctions = MicrosoftEf + "NpgsqlDbFunctionsExtensions";
    internal const string NpgsqlAssembly = "Npgsql.EntityFrameworkCore.PostgreSQL";
}
