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

    private static readonly DiagnosticDescriptor InvalidEnumerationMapping = new(
        PersistenceDiagnosticIds.InvalidEnumerationSortMapping, "Invalid enumeration sorting mapping",
        "Enumeration mapping '{0}' must be a static readonly field for '{1}' initialized with a lambda that selects a public string property directly; the concrete enumeration type must expose a public string DisplayName",
        PersistenceDiagnosticIds.Category, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor DuplicateEnumerationMapping = new(
        PersistenceDiagnosticIds.DuplicateEnumerationSortMapping, "Duplicate enumeration sorting mapping",
        "Enumeration mappings '{0}' and '{1}' both select the property '{2}'",
        PersistenceDiagnosticIds.Category, DiagnosticSeverity.Error, true);
}
