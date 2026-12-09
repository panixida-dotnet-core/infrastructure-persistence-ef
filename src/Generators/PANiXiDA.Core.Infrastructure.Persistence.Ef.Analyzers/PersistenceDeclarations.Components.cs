using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

internal sealed partial class PersistenceDeclarations
{
    private void CheckComponents(TypeDeclarationSyntax declaration, INamedTypeSymbol[] mappers, INamedTypeSymbol[] sorters, bool concrete)
    {
        if (mappers.Length + sorters.Length == 0)
        {
            return;
        }

        if (!concrete || _type.ContainingType is not null || _type.DeclaredAccessibility != Accessibility.Internal || !_type.IsSealed)
        {
            var canSeal = concrete && _type.ContainingType is null && _type.DeclaredAccessibility == Accessibility.Internal;
            var properties = canSeal ? ImmutableDictionary<string, string?>.Empty.Add(PersistenceDiagnosticIds.SealType, "true") : null;
            Report(PersistenceRules.ComponentDeclaration, declaration,
                $"Read model component '{_type.Name}' must be a top-level internal sealed class.", properties);
        }

        if (!concrete)
        {
            return;
        }

        foreach (var mapper in mappers)
        {
            CheckComponent(declaration, mapper.TypeArguments[2], "Mapper", mappers.Length + sorters.Length == 1);

            var feature = module.ReadFeature(mapper.TypeArguments[1]);
            if (!module.Aggregates.IsDefault && feature is null)
            {
                Report(PersistenceRules.ComponentSlice, declaration,
                    $"'{_type.Name}' maps '{mapper.TypeArguments[1]}', which must correspond to an aggregate root in '{module.ModuleName}'.");
            }
            else if (feature is not null && GetSlice(mapper.TypeArguments[2]) is { } slice && slice.Feature != feature)
            {
                CheckLocation(declaration, PersistenceRules.ComponentSlice, [Feature(feature, "Read", slice.Slice)]);
            }
        }

        foreach (var sorter in sorters)
        {
            var model = PersistenceSymbols.UnwrapNullable(sorter.TypeArguments[0]);
            CheckComponent(declaration, model, "Sorting", mappers.Length + sorters.Length == 1);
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
            CheckLocation(declaration, PersistenceRules.ComponentSlice, [Feature(slice.Feature, "Read", slice.Slice)]);
            return;
        }

        Report(PersistenceRules.ComponentSlice, declaration,
            $"'{model}' must be declared in '{module.ModuleName}.Application' under '<Feature>.Read.<Slice>' or '<Feature>.Common.ReadModels'.");
    }

    private (string Feature, string Slice)? GetSlice(ITypeSymbol model)
    {
        var application = module.ModuleName + PersistenceSymbols.Application;
        var modelNamespace = model.ContainingNamespace?.ToDisplayString();
        if (model.ContainingAssembly?.Name != application
            || !module.Contracts(model, PersistenceSymbols.ReadModel).Any()
            || modelNamespace is null
            || !modelNamespace.StartsWith(application + ".", StringComparison.Ordinal))
        {
            return null;
        }

        var parts = modelNamespace.Substring(application.Length + 1).Split('.');
        if (parts.Length >= 3 && parts[1] == "Read")
        {
            return (parts[0], parts[parts.Length - 1]);
        }

        return parts.Length >= 3 && parts[1] == "Common" && parts[2] == "ReadModels"
            ? (parts[0], "Common") : null;
    }
}
