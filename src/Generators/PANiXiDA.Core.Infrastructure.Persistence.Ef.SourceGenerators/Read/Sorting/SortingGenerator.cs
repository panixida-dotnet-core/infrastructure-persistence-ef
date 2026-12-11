using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Generators.Read.Sorting;

/// <summary>
/// Generates typed sorting selectors for the projected models of read model sorting classes.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed partial class SortingGenerator : IIncrementalGenerator
{
    private const string GeneratedFileSuffix = ".Sorting.g.cs";

    /// <summary>
    /// Registers generation for read model sorting classes declared in the consuming project.
    /// </summary>
    /// <param name="context">The generator initialization context.</param>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var sortingTypes = context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is TypeDeclarationSyntax { BaseList: not null },
                static (syntax, token) => syntax.SemanticModel.GetDeclaredSymbol((TypeDeclarationSyntax)syntax.Node, token))
            .Collect()
            .Combine(context.CompilationProvider);

        context.RegisterSourceOutput(sortingTypes, static (output, input) => Generate(output, input.Left, input.Right));
    }

    private static void Generate(SourceProductionContext context, ImmutableArray<INamedTypeSymbol?> candidates, Compilation compilation)
    {
        var contract = compilation.GetTypeByMetadataName(PersistenceMetadataNames.Sorting);
        if (contract is null)
        {
            return;
        }

        var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var sortingType in candidates.OfType<INamedTypeSymbol>())
        {
            if (sortingType.IsAbstract || !seen.Add(sortingType))
            {
                continue;
            }

            GenerateSorting(context, compilation, sortingType, contract);
        }
    }

    private static void GenerateSorting(SourceProductionContext context, Compilation compilation, INamedTypeSymbol sortingType, INamedTypeSymbol contract)
    {
        var contracts = sortingType.AllInterfaces.Where(type => SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, contract)).ToArray();
        if (contracts.Length == 0)
        {
            return;
        }

        if (contracts.Length == 1 && sortingType.FindImplementationForInterfaceMember(contracts[0].GetMembers(PersistenceMemberNames.ApplySorting).Single()) is not null)
        {
            return;
        }

        if (contracts.Length != 1 || contracts[0].TypeArguments[0] is not INamedTypeSymbol model || ContainsTypeParameter(model))
        {
            context.ReportDiagnostic(Diagnostic.Create(ConcreteModel, sortingType.Locations[0], sortingType.ToDisplayString()));
            return;
        }

        var containers = ContainingTypes(sortingType).Reverse().ToArray();
        if (containers.Any(type => type.DeclaringSyntaxReferences.Any(reference =>
            reference.GetSyntax(context.CancellationToken) is not TypeDeclarationSyntax declaration
            || !declaration.Modifiers.Any(SyntaxKind.PartialKeyword) || declaration.Modifiers.Any(SyntaxKind.FileKeyword))))
        {
            context.ReportDiagnostic(Diagnostic.Create(PartialSorting, sortingType.Locations[0], sortingType.ToDisplayString()));
            return;
        }

        var paths = new List<(string Path, string Selector)>();
        var models = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        List<string> guards = model.IsReferenceType && model.NullableAnnotation == NullableAnnotation.Annotated ? ["item == null"] : [];
        var projectionModel = model;
        var access = "item";
        if (model.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
        {
            projectionModel = (INamedTypeSymbol)model.TypeArguments[0];
            access = "item.Value";
            guards.Add("!item.HasValue");
        }

        CollectPaths(projectionModel, "", access, guards, new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default), (models, paths), context.CancellationToken);
        var collision = paths.GroupBy(path => path.Path, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1);
        if (collision is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(FieldCollision, sortingType.Locations[0], model.ToDisplayString(), string.Join(", ", collision.Select(path => path.Path))));
            return;
        }

        var mappings = GetEnumerationMappings(context, compilation, sortingType, model, contract, access, guards);
        if (mappings is null)
        {
            return;
        }

        var source = BuildSource(sortingType, model, containers, paths, ConstructorProjection.Build(models), mappings);
        var hintName = (sortingType.ContainingNamespace.IsGlobalNamespace ? "" : sortingType.ContainingNamespace.ToDisplayString() + ".")
            + string.Join("_", containers.Select(type => type.MetadataName)) + GeneratedFileSuffix;
        context.AddSource(hintName, SourceText.From(source, Encoding.UTF8));
    }
}
