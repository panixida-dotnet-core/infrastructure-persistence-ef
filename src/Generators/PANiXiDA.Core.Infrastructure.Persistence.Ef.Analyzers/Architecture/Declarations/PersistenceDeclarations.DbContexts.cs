using Microsoft.CodeAnalysis.CSharp.Syntax;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Conventions;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Declarations;

internal sealed partial class PersistenceDeclarations
{
    private const string ReadContextSuffix = "ReadDbContext";
    private const string WriteContextSuffix = "WriteDbContext";

    private void CheckContext(TypeDeclarationSyntax declaration)
    {
        if (module.BaseType(_type, PersistenceMetadataNames.ReadContext) is not null)
        {
            CheckName(declaration, PersistenceRules.ReadContext, module.ShortName + ReadContextSuffix, checkFile: false, canRename: false);
            CheckLocation(declaration, PersistenceRules.ReadContext, [[PersistenceConventions.PersistenceDirectory, PersistenceConventions.CoreDirectory]]);
        }

        if (module.BaseType(_type, PersistenceMetadataNames.WriteContext) is not null)
        {
            CheckName(declaration, PersistenceRules.WriteContext, module.ShortName + WriteContextSuffix, checkFile: false, canRename: false);
            CheckLocation(declaration, PersistenceRules.WriteContext, [[PersistenceConventions.PersistenceDirectory, PersistenceConventions.CoreDirectory]]);
        }
    }
}
