using System.Collections.Immutable;

using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Diagnostics;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture;

internal static class PersistenceRules
{
    private const string MessageFormat = "{0}";

    internal static readonly DiagnosticDescriptor WriteRepositoryName = Create(
        PersistenceDiagnosticIds.WriteRepositoryName, "Name write repositories for their aggregate");

    internal static readonly DiagnosticDescriptor ReadRepositoryName = Create(
        PersistenceDiagnosticIds.ReadRepositoryName, "Name read repositories for their aggregate");

    internal static readonly DiagnosticDescriptor WriteRepositoryLocation = Create(
        PersistenceDiagnosticIds.WriteRepositoryLocation, "Place write repositories in their aggregate Write root");

    internal static readonly DiagnosticDescriptor ReadRepositoryLocation = Create(
        PersistenceDiagnosticIds.ReadRepositoryLocation, "Place read repositories in their aggregate Read root");

    internal static readonly DiagnosticDescriptor ComponentName = Create(
        PersistenceDiagnosticIds.ComponentName, "Name read model components and files for their model");

    internal static readonly DiagnosticDescriptor ComponentDeclaration = Create(
        PersistenceDiagnosticIds.ComponentDeclaration, "Use top-level internal sealed read model components");

    internal static readonly DiagnosticDescriptor ComponentSlice = Create(
        PersistenceDiagnosticIds.ComponentSlice, "Place read model components in the corresponding Application slice");

    internal static readonly DiagnosticDescriptor SortingLocation = Create(
        PersistenceDiagnosticIds.SortingLocation, "Place sorting alongside a mapper for the same model");

    internal static readonly DiagnosticDescriptor DbModelName = Create(
        PersistenceDiagnosticIds.DbModelName, "Use the ReadDbModel suffix");

    internal static readonly DiagnosticDescriptor DbModelLocation = Create(
        PersistenceDiagnosticIds.DbModelLocation, "Place read database models in an aggregate Read DbModels directory");

    internal static readonly DiagnosticDescriptor AuditableConfigurationLocation = Create(
        PersistenceDiagnosticIds.AuditableConfigurationLocation, "Place auditable configurations in an aggregate Write root");

    internal static readonly DiagnosticDescriptor ConfigurationLocation = Create(
        PersistenceDiagnosticIds.ConfigurationLocation, "Place entity configurations in an aggregate Write root");

    internal static readonly DiagnosticDescriptor AuditableStoreName = Create(
        PersistenceDiagnosticIds.AuditableStoreName, "Use conventional store names in auditable configurations");

    internal static readonly DiagnosticDescriptor StoreName = Create(
        PersistenceDiagnosticIds.StoreName, "Use conventional store names in entity configurations");

    internal static readonly DiagnosticDescriptor ReadContext = Create(
        PersistenceDiagnosticIds.ReadContext, "Name and place the read DbContext for its module");

    internal static readonly DiagnosticDescriptor WriteContext = Create(
        PersistenceDiagnosticIds.WriteContext, "Name and place the write DbContext for its module");

    internal static readonly DiagnosticDescriptor MigrationLocation = Create(
        PersistenceDiagnosticIds.MigrationLocation, "Place migrations and snapshots in Persistence Core Migrations");

    internal static readonly DiagnosticDescriptor RepositorySealed = Create(
        PersistenceDiagnosticIds.RepositorySealed, "Seal concrete repositories");

    internal static readonly DiagnosticDescriptor MaximumLength = Create(
        PersistenceDiagnosticIds.MaximumLength, "Qualify a public MaxLength constant with its domain type");

    internal static readonly DiagnosticDescriptor Navigations = Create(
        PersistenceDiagnosticIds.Navigations, "Declare bidirectional read database model navigations");

    internal static readonly DiagnosticDescriptor QuerySorting = Create(
        PersistenceDiagnosticIds.QuerySorting, "Apply the matching sorter to the returned collection");

    internal static readonly DiagnosticDescriptor QueryMapping = Create(
        PersistenceDiagnosticIds.QueryMapping, "Apply the matching mapper to the returned read model");

    internal static readonly DiagnosticDescriptor ILikeArguments = Create(
        PersistenceDiagnosticIds.ILikeArguments, "Use ordered named substring arguments for PostgreSQL ILIKE");

    internal static readonly DiagnosticDescriptor ILikeGuard = Create(
        PersistenceDiagnosticIds.ILikeGuard, "Rely on SQL null semantics for PostgreSQL ILIKE");

    internal static readonly DiagnosticDescriptor RepositoryImplementation = new(
        PersistenceDiagnosticIds.RepositoryImplementation, "Provide exactly one concrete implementation per repository contract",
        MessageFormat, PersistenceDiagnosticIds.Category, DiagnosticSeverity.Warning, isEnabledByDefault: true,
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    internal static readonly DiagnosticDescriptor PersistenceInMigrations = Create(
        PersistenceDiagnosticIds.PersistenceInMigrations, "Keep authored persistence declarations outside Migrations");

    internal static readonly DiagnosticDescriptor FeatureVisibility = Create(
        PersistenceDiagnosticIds.FeatureVisibility, "Use the intended visibility for persistence feature classes");

    internal static ImmutableArray<DiagnosticDescriptor> AuthorSource { get; } =
    [
        WriteRepositoryName,
        ReadRepositoryName,
        WriteRepositoryLocation,
        ReadRepositoryLocation,
        ComponentName,
        ComponentDeclaration,
        SortingLocation,
        DbModelName,
        DbModelLocation,
        AuditableConfigurationLocation,
        ConfigurationLocation,
        ReadContext,
        WriteContext,
        RepositorySealed,
        QuerySorting,
        QueryMapping,
        ILikeArguments,
        ILikeGuard,
        RepositoryImplementation,
        FeatureVisibility,
    ];

    private static DiagnosticDescriptor Create(string id, string title)
    {
        return new DiagnosticDescriptor(id, title, MessageFormat, PersistenceDiagnosticIds.Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);
    }
}
