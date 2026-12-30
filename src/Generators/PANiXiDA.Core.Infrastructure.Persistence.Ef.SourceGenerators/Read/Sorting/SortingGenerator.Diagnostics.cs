using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Diagnostics;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Generators.Read.Sorting;

public sealed partial class SortingGenerator
{
    private static readonly DiagnosticDescriptor PartialSorting = new(
        PersistenceDiagnosticIds.SortingRequiresPartialType, "Sorting requires a partial sorting class",
        "Sorting type '{0}' and its containing types must be partial to generate sorting",
        PersistenceDiagnosticIds.Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor ConcreteModel = new(
        PersistenceDiagnosticIds.SortingRequiresConcreteProjection, "Sorting requires a concrete projection",
        "Sorting type '{0}' must implement exactly one IReadModelSorting contract with a concrete projected model",
        PersistenceDiagnosticIds.Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor FieldCollision = new(
        PersistenceDiagnosticIds.AmbiguousSortingFields, "Sorting field names are ambiguous",
        "Projected model '{0}' contains sorting paths that differ only by case: '{1}'",
        PersistenceDiagnosticIds.Category, DiagnosticSeverity.Error, true);
}
