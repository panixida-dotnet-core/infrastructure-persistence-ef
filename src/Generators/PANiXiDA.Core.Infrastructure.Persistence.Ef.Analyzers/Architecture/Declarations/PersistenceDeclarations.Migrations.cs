using Microsoft.CodeAnalysis;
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
        if (type is { TypeKind: TypeKind.Class, IsAbstract: false }
            && (module.BaseType(type, PersistenceMetadataNames.Migration) is not null || module.BaseType(type, PersistenceMetadataNames.Snapshot) is not null))
        {
            new PersistenceDeclarations(context, module).CheckMigrationLocation();
        }
    }

    private void CheckMigrationLocation()
    {
        foreach (var declaration in Declarations().Where(UsesLayout).Where(declaration =>
            !PersistenceOptions.SplitPath(declaration.SyntaxTree.FilePath).Any(PersistenceOptions.IsBuildOutputSegment)))
        {
            CheckLocation(declaration, PersistenceRules.MigrationLocation, [[PersistenceConventions.PersistenceDirectory, PersistenceConventions.CoreDirectory, PersistenceConventions.MigrationsDirectory]]);
        }
    }
}
