# PANiXiDA.Core.Infrastructure.Persistence.Ef

`PANiXiDA.Core.Infrastructure.Persistence.Ef` is a .NET library that provides Entity Framework Core persistence infrastructure for PANiXiDA Core applications.

It is designed for application and infrastructure packages that use `PANiXiDA.Core.Application` persistence abstractions, PostgreSQL, DDD aggregate roots, and read models.

## Status

[![CI](https://github.com/panixida-dotnet-core/infrastructure-persistence-ef/actions/workflows/ci.yml/badge.svg)](https://github.com/panixida-dotnet-core/infrastructure-persistence-ef/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/PANiXiDA.Core.Infrastructure.Persistence.Ef.svg)](https://www.nuget.org/packages/PANiXiDA.Core.Infrastructure.Persistence.Ef)
[![NuGet downloads](https://img.shields.io/nuget/dt/PANiXiDA.Core.Infrastructure.Persistence.Ef.svg)](https://www.nuget.org/packages/PANiXiDA.Core.Infrastructure.Persistence.Ef)
[![Target Framework](https://img.shields.io/badge/target-net10.0-512BD4)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/github/license/panixida-dotnet-core/infrastructure-persistence-ef.svg)](LICENSE)

## Overview

The package bridges PANiXiDA application-layer persistence contracts with EF Core. It provides base write and read DbContexts, repository base classes, a unit of work implementation, audit shadow properties, soft-delete behavior, PostgreSQL DI registration, and helpers for read-model sorting and pagination.

The library is intentionally infrastructure-focused. Domain model design, command/query handlers, and concrete repositories stay in consuming applications.

## Features

- PostgreSQL registration extensions for write/read EF Core infrastructure and automatic scoped repository registration.
- `WriteDbContext<TDbContext>` with HiLo configuration, optional context-derived schema naming, assembly configuration scanning, and plural table names.
- `ReadDbContext<TDbContext>` with no-tracking queries, automatic read model registration, optional context-derived schema naming, and migration exclusion for read models.
- Base `EfRepository<TDbContext, TId, TAggregateRoot>` with async queries and synchronous methods that register pending changes in EF's change tracker.
- `AggregateTracker` implementation that collects aggregate roots from the registered write DbContexts' change trackers.
- Automatic PostgreSQL `xmin` optimistic concurrency tokens for mapped domain entities and aggregate roots.
- `EfUnitOfWork<TDbContext>` implementation for transaction boundaries.
- Keyed `IUnitOfWork` registration by write `DbContext` type for modular applications.
- Auditable entity configuration with `CreatedAt`, `UpdatedAt`, and `DeletedAt` shadow or mapped CLR properties, including value objects.
- SaveChanges interceptor that updates audit values and converts deletes with `DeletedAt` into soft deletes.
- Read repository helpers for page-based pagination, cursor pagination, dynamic sorting, and projection through `IReadModelMapper`.

## Quick Start

### Requirements

- .NET 10 SDK
- PostgreSQL when using the built-in DI registration methods
- Docker for local integration tests because they use Testcontainers with PostgreSQL

### Installation

Reference the package directly in each project containing a DbContext or code
you want to analyze. Keep its analyzer assets enabled.

```bash
dotnet add package PANiXiDA.Core.Infrastructure.Persistence.Ef
```

## Persistence conventions

The package enables architecture diagnostics automatically. Assemblies ending
in `.Infrastructure` are checked for persistence layout, EF mappings, read
repository sorting and projection. Npgsql `ILike` checks apply in any project
that loads the analyzers. To treat the default warnings as errors, add this to
`.editorconfig`.

```ini
[*.cs]
dotnet_analyzer_diagnostic.category-PEf.severity = error
```

Apply available fixes in the IDE or run `dotnet format analyzers` from the
solution root. A type rename fix requires the source file to already have the
target name. Use `dotnet format analyzers --verify-no-changes` to check for
formatter changes and `dotnet build` to enforce diagnostics configured as errors.

## Configuration

The built-in PostgreSQL registration methods read the connection string named `PostgreSqlConnectionString`.

```json
{
  "ConnectionStrings": {
    "PostgreSqlConnectionString": "Host=localhost;Port=5432;Database=panixida;Username=postgres;Password=postgres"
  }
}
```

### Register EF Infrastructure

```csharp
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.DbContexts;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.DependencyInjection;

public static class PersistenceRegistration
{
    public static IServiceCollection AddPersistence(
        IServiceCollection services,
        IConfiguration configuration)
    {
        return services.AddPostgreSqlEfRepository<AppWriteDbContext, AppReadDbContext>(
            configuration);
    }
}

public sealed class AppWriteDbContext(
    DbContextOptions<AppWriteDbContext> options,
    IEnumerable<IInterceptor> interceptors)
    : WriteDbContext<AppWriteDbContext>(options, interceptors)
{
}

public sealed class AppReadDbContext(
    DbContextOptions<AppReadDbContext> options)
    : ReadDbContext<AppReadDbContext>(options)
{
}
```

By default, a DbContext uses the provider's default schema for its tables, and a write DbContext keeps `__EFMigrationsHistory` there as well. Override `UseContextNameAsSchema` to derive the table schema from the context type name. For a write DbContext, its migration history follows the same schema:

```csharp
public sealed class OrdersWriteDbContext(
    DbContextOptions<OrdersWriteDbContext> options,
    IEnumerable<IInterceptor> interceptors)
    : WriteDbContext<OrdersWriteDbContext>(options, interceptors)
{
    protected override bool UseContextNameAsSchema => true;
}

public sealed class OrdersReadDbContext(
    DbContextOptions<OrdersReadDbContext> options)
    : ReadDbContext<OrdersReadDbContext>(options)
{
    protected override bool UseContextNameAsSchema => true;
}

services.AddPostgreSqlEfRepository<OrdersWriteDbContext, OrdersReadDbContext>(
    configuration);
```

The `WriteDbContext`, `ReadDbContext`, and `DbContext` suffixes are removed before conversion to snake_case, so both contexts above use the `orders` schema. Only write DbContexts configure migration history; read DbContexts currently configure table mapping only and are not migration owners.

Use `AddPostgreSqlWriteEfRepository<TWriteDbContext>` when the application only needs write-side infrastructure, or `AddPostgreSqlReadEfRepository<TReadDbContext>` when it only needs read-side infrastructure.

Repositories are registered automatically as scoped services. Keep write repositories in the write DbContext assembly and read repositories in the read DbContext assembly.

Use concrete, non-generic `internal` or `public` implementations and `internal` or `public` non-generic interfaces derived from `IRepository<TId, TAggregateRoot>` or `IReadRepository<TId>`. Register each repository contract only once.

Each write registration exposes its `IUnitOfWork` under the write `DbContext` type as a keyed service:

```csharp
var unitOfWork = serviceProvider.GetRequiredKeyedService<IUnitOfWork>(
    typeof(AppWriteDbContext));
```

Persistence infrastructure does not register a non-keyed `IUnitOfWork`. A host-level mediator or messaging runtime can expose its own non-keyed proxy that resolves the keyed Unit of Work for the active module.

## Usage

### Write Repository

```csharp
using Microsoft.EntityFrameworkCore.Metadata.Builders;

using PANiXiDA.Core.Domain.Abstractions;
using PANiXiDA.Core.Domain.AggregateRoots;
using PANiXiDA.Core.Domain.Identifiers;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Write;

public readonly record struct OrderId(Guid Value) : IStronglyTypedId;

public sealed class Order(OrderId id) : AggregateRoot<OrderId>(id)
{
    public string Number { get; private set; } = string.Empty;
}

public sealed class OrderConfiguration : AuditableEntityConfiguration<Order>
{
    protected override void ConfigureEntity(EntityTypeBuilder<Order> builder)
    {
        builder.HasKey(order => order.Id);
        builder.Property(order => order.Id)
            .HasConversion(id => id.Value, value => new OrderId(value));
        builder.Property(order => order.Number).HasMaxLength(64).IsRequired();
    }
}

public interface IOrderRepository : IRepository<OrderId, Order>
{
}

public sealed class OrderRepository(AppWriteDbContext dbContext)
    : EfRepository<AppWriteDbContext, OrderId, Order>(dbContext), IOrderRepository
{
}
```

`WriteDbContext` applies concrete `IEntityTypeConfiguration<TEntity>` implementations from its assembly through the bundled source generator. Keep configuration and entity types `internal` or `public`, and give configurations a parameterless constructor; non-public constructors are supported. Abstract types, open generic types and configurations without a parameterless constructor are skipped. No attributes, partial classes or additional registration calls are needed. Overrides of `ConfigureEntity`, `ConfigureAudit`, `ConfigureSoftDelete` and `IsSoftDeleteEnabled` work as usual.

`EfRepository` loads tracked aggregates. Use the same scoped write DbContext to load, modify, and save them. Synchronous `Add`, `Update`, and `Delete` stage changes; `IUnitOfWork.SaveChangesAsync` persists them and reports database errors. HiLo value generation may access the database during `Add`.

Saving works with or without an explicit transaction; `CommitTransactionAsync` only commits. `ExecuteInTransactionAsync` saves and commits when it creates the transaction; an existing transaction's owner remains responsible for both.

The scoped `AggregateTracker` collects roots from all registered write contexts. `Clear` preserves EF state and original tokens; new events make a cleared root visible again. Collect domain events before saving physical deletions, which detach roots. For external delivery, save an outbox atomically with business changes and dispatch after commit.

#### Optimistic concurrency

`WriteDbContext` automatically configures PostgreSQL `xmin` for keyed domain entities and aggregates mapped to tables. TPH and TPC are supported; TPT and entity splitting (`SplitToTable`) are rejected. Detached updates require the original token.

For child changes, call `Update(root)` before saving to refresh an audited root's `UpdatedAt` and `xmin`. A stale root causes a concurrency conflict and rolls back that save. Configure orphan deletion for children removed from collections. Saving children directly does not automatically update the root's token.

`EfUnitOfWork` preserves failures from the action, `SaveChangesAsync`, commit, rollback and transaction disposal. Disposal is attempted even if rollback or commit fails. A single failure is rethrown with its original exception instance and stack trace; multiple failures produce an `AggregateException` in execution order. Existing aggregates are preserved; use `Flatten()` to inspect nested failures. A single cancellation remains cancellation; cancellation combined with another failure is reported as an aggregate failure.

`WriteDbContext` translates `DbUpdateConcurrencyException` from synchronous and asynchronous saves
to Application `ConcurrencyException`, preserving the EF exception as `InnerException`.
Existing callers catching the EF exception should catch the Application exception instead.
Other failures and cancellation are unchanged. Do not suppress conflicts on `xmin` updates: Npgsql expects a returned row to refresh the generated token.
Entity version checks still require a configured concurrency token. Bulk updates/deletes are outside this save pipeline.

### Read Models

Projected models used by `IReadModelMapper` and `EfReadRepository.GetByIdAsync` / `GetPagedResultAsync`
must implement `PANiXiDA.Core.Application.Querying.IReadModel`. When upgrading to version 5,
add the interface to existing projection types and propagate the constraint in generic wrappers.

```csharp
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;
using PANiXiDA.Core.Application.Querying;
using PANiXiDA.Core.Application.Querying.Sorting;

public sealed class OrderReadDbModel : AuditableReadDbModel<Guid>
{
    public string Number { get; set; } = string.Empty;
}

public sealed record OrderReadModel(Guid Id, string Number) : IReadModel;

public sealed class ArchivedOrderReadDbModel : ReadDbModel<Guid>
{
    public string Number { get; set; } = string.Empty;
}

internal sealed class OrderReadModelMapper
    : IReadModelMapper<Guid, OrderReadDbModel, OrderReadModel>,
        IReadModelMapper<Guid, OrderReadDbModel, ArchivedOrderReadDbModel, OrderReadModel>
{
    public static IQueryable<OrderReadModel> ProjectTo(IQueryable<OrderReadDbModel> query)
    {
        return query.Select(order => new OrderReadModel(order.Id, order.Number));
    }

    public static IQueryable<OrderReadModel> ProjectTo(
        IQueryable<OrderReadDbModel> orders,
        IQueryable<ArchivedOrderReadDbModel> archive)
    {
        var active = orders.Select(order => new { order.Id, order.Number });
        var archived = archive.Select(order => new { order.Id, order.Number });
        return active.Concat(archived).Select(order => new OrderReadModel(order.Id, order.Number));
    }
}

public sealed partial class OrderReadModelSorting : IReadModelSorting<OrderReadModel>
{
    public static SortingParameters DefaultSorting { get; } =
        SortingParameters.Ascending(nameof(OrderReadModel.Number));
}
```

Keep concrete, non-generic `internal` or `public` `ReadDbModel<TId>` types in the read DbContext project and reference this package there with analyzers enabled. The bundled generator registers them automatically and adds a typed soft-delete filter for `AuditableReadDbModel<TId>`; no extra startup calls or attributes are required. By default they are mapped as no-tracking models and excluded from migrations, which is useful when read models point to tables or views owned by another context.

The package generates `ApplySorting` for partial `IReadModelSorting<TReadModel>` implementations from public scalar properties, including nested paths such as `department.name`. At the first repeated type, scalar fields such as `manager.name` remain available; further nesting stops. CLR and camelCase paths are matched ignoring case. `DefaultSorting` is required; use `SortingParameters.None` for no defaults. Client criteria take precedence, and missing default fields are appended automatically.

Plain positional records are supported across assemblies, including Application read models and nested record structs. Keep read models as DTOs and perform transformations in `Select`, for example `new Model(row.Name.ToUpper())`. Referenced constructors are matched by parameter/property names and types; this relies on the DTO convention because hidden transformations cannot be verified from metadata. Nullable projections (`IReadModelSorting<Model?>`) use the model's field paths and null keys for null rows. For nullable root projections in EF queries, use reference types: nullable structs are supported in memory, but their SQL translation is limited by EF. Sorting and pagination run after projection; counts also use the projected query, including supported `GroupBy` and `Distinct` projections.

#### Sorting domain enumerations

Declare a static readonly `EnumerationSortMapping<TReadModel, TEnumeration>` field on the sorting class to associate a public string property with an enumeration. Use a partial `Enumeration<TEnumeration>` type with a public string `DisplayName` and public static readonly values.

```csharp
using PANiXiDA.Core.Application.Querying.Sorting;
using PANiXiDA.Core.Domain.Enumerations;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;

public sealed record OrderListItem(int Id, string Status);

public sealed partial class OrderStatus(int id, string name, string displayName, int? rank = null)
    : Enumeration<OrderStatus>(id, name, rank)
{
    public static readonly OrderStatus Draft = new(1, nameof(Draft), "Draft", rank: 10);
    public static readonly OrderStatus Submitted = new(2, nameof(Submitted), "Submitted", rank: 20);
    public static readonly OrderStatus Cancelled = new(3, nameof(Cancelled), "Cancelled");

    public string DisplayName { get; } = displayName;
}

public sealed partial class OrderListItemSorting : IReadModelSorting<OrderListItem>
{
    private static readonly EnumerationSortMapping<OrderListItem, OrderStatus> StatusSort =
        new(item => item.Status);

    public static SortingParameters DefaultSorting { get; } = SortingParameters.Ascending(nameof(OrderListItem.Id));
}
```

Sorting by `Status` compares `Rank`, then `DisplayName` using invariant case-insensitive comparison, then the stored code. Values without a rank follow ranked values in both directions. Unknown and null codes follow declared values. The generated sort uses SQL `CASE` before pagination and applies remaining criteria and defaults after the code.

Initialize the field with a lambda that directly reads the property. The generator validates the selector and the enumeration at build time and reports invalid or duplicate mappings on the fields. For a nullable projection, use `new(item => item!.Status)` for a reference type or `new(item => item!.Value.Status)` for a nullable struct. The generated selector treats a null projection as a null code.

### Read Repository

```csharp
using PANiXiDA.Core.Application.Persistence;
using PANiXiDA.Core.Application.Querying.Pagination;
using PANiXiDA.Core.Application.Querying.Sorting;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read;

public interface IOrderReadRepository : IReadRepository<Guid>
{
    Task<OrderReadModel?> GetByIdAsync(Guid id, CancellationToken cancellationToken);

    Task<PaginationResult<OrderReadModel>> GetPageAsync(
        PaginationParameters pagination,
        SortingParameters sortingParameters,
        CancellationToken cancellationToken);
}

public sealed class OrderReadRepository(AppReadDbContext dbContext)
    : EfReadRepository<AppReadDbContext, Guid, OrderReadDbModel>(dbContext), IOrderReadRepository
{
    private readonly IQueryable<ArchivedOrderReadDbModel> _archive = dbContext.Set<ArchivedOrderReadDbModel>();

    public Task<OrderReadModel?> GetByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        return GetByIdAsync<OrderReadModel, OrderReadModelMapper>(id, cancellationToken);
    }

    public Task<PaginationResult<OrderReadModel>> GetPageAsync(
        PaginationParameters pagination,
        SortingParameters sortingParameters,
        CancellationToken cancellationToken)
    {
        return GetPagedResultAsync<OrderReadModel, OrderReadModelMapper, OrderReadModelSorting>(
            Query,
            pagination,
            sortingParameters,
            cancellationToken);
    }
}
```

A mapper can also implement `IReadModelMapper<TId, TDbReadModel, TAdditionalDbReadModel, TReadModel>` for two sources.
The first source belongs to the repository. Both sources use the same identifier type and read context.
The analyzer checks that the called overload implements the contract for the repository's primary model and the returned read model.

For example, use the following body in `GetPageAsync` to sort, count, and page current and archived orders together.

```csharp
var query = OrderReadModelMapper.ProjectTo(Query, _archive);

return GetPagedResultAsync<OrderReadModel, OrderReadModelSorting>(
    query,
    pagination,
    sortingParameters,
    cancellationToken);
```

For an unpaginated list, the same sorting class applies its defaults:

```csharp
var query = OrderReadModelMapper.ProjectTo(Query);
query = OrderReadModelSorting.ApplySorting(query, sortingParameters);
var items = await query.ToListAsync(cancellationToken);
```

## Behavior Notes

- `AuditableEntityConfiguration<TEntity>` reuses properties by CLR name or exact `CreatedAt`, `UpdatedAt`, and `DeletedAt` column names; missing properties become shadow properties. Configure mappings in `ConfigureEntity`; overriding `ConfigureAudit` is not required.
- Scalar value objects require EF converters with `DateTime` provider values. Audit metadata is cached per EF model.
- Added entities receive current UTC `CreatedAt` and `UpdatedAt`, overwriting supplied values.
- Modified entities receive a new `UpdatedAt`; `CreatedAt` is marked as not modified.
- Deleted entities that have `DeletedAt` are converted to modified entities and receive `DeletedAt` and `UpdatedAt`.
- `AuditableReadDbModel<TId>` and auditable write configurations apply a query filter that hides rows where `DeletedAt` is not null.
- `EfReadRepository` sorts by projected read model fields through generated typed selectors. Unsupported fields and directions are rejected; sorting does not discover members through runtime reflection.

## Project Structure

```text
.
|-- src/
|   |-- PANiXiDA.Core.Infrastructure.Persistence.Ef/
|   `-- Generators/
|       |-- PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers/
|       |-- PANiXiDA.Core.Infrastructure.Persistence.Ef.CodeFixes/
|       |-- PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared/
|       `-- PANiXiDA.Core.Infrastructure.Persistence.Ef.SourceGenerators/
|-- tests/
|   |-- Generators/
|   |   |-- PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests/
|   |   |-- PANiXiDA.Core.Infrastructure.Persistence.Ef.CodeFixes.UnitTests/
|   |   `-- PANiXiDA.Core.Infrastructure.Persistence.Ef.SourceGenerators.UnitTests/
|   |-- PANiXiDA.Core.Infrastructure.Persistence.Ef.IntegrationTests/
|   `-- PANiXiDA.Core.Infrastructure.Persistence.Ef.UnitTests/
|-- .github/workflows/ci.yml
|-- Directory.Build.props
|-- Directory.Build.targets
|-- Directory.Packages.props
|-- global.json
|-- version.json
|-- LICENSE
`-- README.md
```

## Development

### Build

```bash
dotnet restore
dotnet build --configuration Release
```

### Format

```bash
dotnet format
```

### Test

```bash
dotnet test --configuration Release
```

Integration tests start a PostgreSQL container through Testcontainers. Docker must be running before executing the full test suite.

To run the package unit tests:

```bash
dotnet test tests/PANiXiDA.Core.Infrastructure.Persistence.Ef.UnitTests/PANiXiDA.Core.Infrastructure.Persistence.Ef.UnitTests.csproj --configuration Release
```

To run only integration tests:

```bash
dotnet test tests/PANiXiDA.Core.Infrastructure.Persistence.Ef.IntegrationTests/PANiXiDA.Core.Infrastructure.Persistence.Ef.IntegrationTests.csproj --configuration Release
```

### Test With Coverage

```bash
dotnet test --configuration Release --coverage --coverage-output-format cobertura --coverage-output coverage.cobertura.xml
```

### Pack

```bash
dotnet pack --configuration Release
```

### Full Local Validation

```bash
dotnet restore
dotnet format
dotnet build --configuration Release
dotnet test --configuration Release
dotnet pack --configuration Release
```

### Continuous integration

Every pull request and push to `main` runs formatting, tests, and mandatory
SonarQube analysis. Publishing from `main` starts only after the SonarQube
Quality Gate succeeds.

## Tooling and Conventions

This repository uses:

- .NET 10
- Nullable enabled
- Implicit usings enabled
- Central package management
- Microsoft Testing Platform
- xUnit v3
- FluentAssertions
- Testcontainers for PostgreSQL integration tests
- Nerdbank.GitVersioning

## License

This project is licensed under the Apache-2.0 license.

See the [LICENSE](LICENSE) file for details.

## Maintainers

Maintained by PANiXiDA.

For questions or improvements, use GitHub Issues or Pull Requests.
