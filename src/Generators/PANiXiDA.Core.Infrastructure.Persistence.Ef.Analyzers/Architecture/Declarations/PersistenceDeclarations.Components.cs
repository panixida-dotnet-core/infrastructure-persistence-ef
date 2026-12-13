using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Components;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Conventions;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Diagnostics;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Declarations;

internal sealed partial class PersistenceDeclarations
{
    private const string ReadModelsDirectory = "ReadModels";

    private const string CommonDirectory = "Common";
    private const string MapperSuffix = "Mapper";
    private const string SortingSuffix = "Sorting";

    private void CheckComponents(TypeDeclarationSyntax declaration, INamedTypeSymbol[] mappers, INamedTypeSymbol[] sorters, bool concrete)
    {
        if (mappers.Length + sorters.Length == 0)
        {
            return;
        }

        if (!concrete || _type.ContainingType is not null || _type.DeclaredAccessibility != Accessibility.Internal || !_type.IsSealed)
        {
            var canSeal = concrete && _type.ContainingType is null && _type.DeclaredAccessibility == Accessibility.Internal;
            var properties = canSeal ? ImmutableDictionary<string, string?>.Empty.Add(PersistenceDiagnosticProperties.SealType, PersistenceDiagnosticProperties.Enabled) : null;
            Report(PersistenceRules.ComponentDeclaration, declaration,
                $"Read model component '{_type.Name}' must be a top-level internal sealed class.", properties);
        }

        if (!concrete)
        {
            return;
        }

        foreach (var arguments in mappers.Select(mapper => mapper.TypeArguments))
        {
            CheckComponent(declaration, arguments[2], MapperSuffix, mappers.Length + sorters.Length == 1);

            var feature = module.ReadFeature(arguments[1]);
            if (module.HasDomain && feature is null)
            {
                Report(PersistenceRules.ComponentSlice, declaration,
                    $"'{_type.Name}' maps '{arguments[1]}', which must correspond to an aggregate root in '{module.ModuleName}'.");
            }
            else if (feature is not null && GetSlice(arguments[2]) is { } slice && slice.Feature != feature)
            {
                CheckComponentLocation(declaration, feature, slice.Slice);
            }
        }

        foreach (var sorter in sorters)
        {
            var model = PersistenceSymbols.UnwrapNullable(sorter.TypeArguments[0]);
            CheckComponent(declaration, model, SortingSuffix, mappers.Length + sorters.Length == 1);
        }
    }

    private void CheckSortingLocations(TypeDeclarationSyntax declaration, INamedTypeSymbol[] sorters)
    {
        foreach (var sorter in sorters)
        {
            var model = PersistenceSymbols.UnwrapNullable(sorter.TypeArguments[0]);
            if (!module.HasColocatedMapper(_type, model))
            {
                Report(PersistenceRules.SortingLocation, declaration,
                    $"'{_type.Name}' must share its directory and namespace with a mapper for '{model}'.");
            }
        }
    }

    private void CheckComponent(TypeDeclarationSyntax declaration, ITypeSymbol model, string suffix, bool canRename)
    {
        CheckName(declaration, PersistenceRules.ComponentName, model.Name + suffix, checkFile: true, canRename);
        if (GetSlice(model) is { } slice)
        {
            CheckComponentLocation(declaration, slice.Feature, slice.Slice);
            return;
        }

        Report(PersistenceRules.ComponentSlice, declaration,
            $"'{model}' must be declared in '{module.ModuleName}.Application' under '<Feature>.Read.<Slice>' or '<Feature>.Common.ReadModels'.");
    }

    private void CheckComponentLocation(TypeDeclarationSyntax declaration, string feature, string slice) =>
        CheckLocation(declaration, PersistenceRules.ComponentSlice, [Feature(feature, PersistenceConventions.ReadDirectory, slice)], ReadModelSources.NamespaceFormat);

    private (string Feature, string Slice)? GetSlice(ITypeSymbol model)
    {
        var application = module.ModuleName + PersistenceConventions.ApplicationAssemblySuffix;
        if (model.ContainingAssembly?.Name != application || !module.Contracts(model, PersistenceMetadataNames.ReadModel).Any())
        {
            return null;
        }

        if (module.ModelSources.Find(model) is { } source)
        {
            return ReadModelSourceIndex.Parse(source);
        }

        return GetLegacySlice(model, application);
    }

    private static (string Feature, string Slice)? GetLegacySlice(ITypeSymbol model, string application)
    {
        var modelNamespace = model.ContainingNamespace.ToDisplayString();
        if (!modelNamespace.StartsWith(application + PersistenceConventions.NamespaceSeparator, StringComparison.Ordinal))
        {
            return null;
        }

        var parts = modelNamespace.Substring(application.Length + 1).Split('.');
        if (parts.Length >= 3 && parts[1] == PersistenceConventions.ReadDirectory)
        {
            return (parts[0], parts[parts.Length - 1]);
        }

        return parts.Length >= 3 && parts[1] == CommonDirectory && parts[2] == ReadModelsDirectory
            ? (parts[0], CommonDirectory) : null;
    }
}
