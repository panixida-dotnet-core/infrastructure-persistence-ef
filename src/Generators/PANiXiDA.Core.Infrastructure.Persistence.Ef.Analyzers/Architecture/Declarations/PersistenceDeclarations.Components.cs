using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Diagnostics;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Declarations;

internal sealed partial class PersistenceDeclarations
{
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

        var canRename = mappers.Length + sorters.Length == 1;
        foreach (var mapper in mappers)
        {
            CheckName(declaration, PersistenceRules.ComponentName, mapper.TypeArguments[2].Name + MapperSuffix, checkFile: true, canRename);
        }

        foreach (var sorter in sorters)
        {
            var model = PersistenceSymbols.UnwrapNullable(sorter.TypeArguments[0]);
            CheckName(declaration, PersistenceRules.ComponentName, model.Name + SortingSuffix, checkFile: true, canRename);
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
}
