using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Modules;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Conventions;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Declarations;

internal sealed partial class PersistenceDeclarations
{
    internal static void AnalyzeMigration(SymbolAnalysisContext context, PersistenceModule module)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type is not { TypeKind: TypeKind.Class, IsAbstract: false })
        {
            return;
        }

        var declarations = new PersistenceDeclarations(context, module);
        if (module.BaseType(type, PersistenceMetadataNames.Migration) is not null || module.BaseType(type, PersistenceMetadataNames.Snapshot) is not null)
        {
            declarations.CheckMigrationLocation();
            return;
        }

        declarations.CheckPersistenceSources();
    }

    private void CheckPersistenceSources()
    {
        var sources = _type.DeclaringSyntaxReferences.Where(reference =>
            DeclarationSource.IsMigrationSource(reference.SyntaxTree, module.Options, context.CancellationToken)).ToArray();
        if (sources.Length == 0 || !PersistenceContracts.Matches(_type, module.Compilation))
        {
            return;
        }

        var declarations = sources.Select(source => source.GetSyntax(context.CancellationToken))
            .OfType<TypeDeclarationSyntax>()
            .Where(part => !DeclarationSource.HasGeneratedAttribute(_type, module.Compilation, part));
        foreach (var part in declarations)
        {
            Report(PersistenceRules.PersistenceInMigrations, part,
                $"Move the declaration of '{_type.Name}' outside the '{PersistenceConventions.MigrationsDirectory}' directory.");
        }
    }

    private void CheckMigrationLocation()
    {
        foreach (var declaration in Declarations().Where(declaration =>
            !PersistenceOptions.SplitPath(declaration.SyntaxTree.FilePath).Any(PersistenceOptions.IsBuildOutputSegment)))
        {
            CheckLocation(declaration, PersistenceRules.MigrationLocation, [[PersistenceConventions.PersistenceDirectory, PersistenceConventions.CoreDirectory, PersistenceConventions.MigrationsDirectory]]);
        }
    }
}
