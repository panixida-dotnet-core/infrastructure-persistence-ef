using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Declarations;

internal static class PersistenceContracts
{
    private const string EntityFrameworkAssembly = "Microsoft.EntityFrameworkCore";

    internal static INamedTypeSymbol? EfContract(Compilation compilation, string name) =>
        Resolve(compilation, PersistenceMetadataNames.EfAssembly, name);

    internal static bool Matches(INamedTypeSymbol type, Compilation compilation)
    {
        return DerivesFrom(PersistenceMetadataNames.ReadDbModel)
            || DerivesFrom(PersistenceMetadataNames.AuditableConfiguration)
            || DerivesFrom(PersistenceMetadataNames.ReadContext)
            || DerivesFrom(PersistenceMetadataNames.WriteContext)
            || Implements(PersistenceMetadataNames.DomainAssembly, PersistenceMetadataNames.Repository)
            || Implements(PersistenceMetadataNames.ApplicationAssembly, PersistenceMetadataNames.ReadRepository)
            || Implements(PersistenceMetadataNames.EfAssembly, PersistenceMetadataNames.Mapper)
            || Implements(PersistenceMetadataNames.EfAssembly, PersistenceMetadataNames.Sorting)
            || Implements(EntityFrameworkAssembly, PersistenceMetadataNames.Configuration);

        bool DerivesFrom(string name) =>
            PersistenceSymbols.BaseType(type, EfContract(compilation, name)) is not null;

        bool Implements(string assembly, string name) =>
            PersistenceSymbols.Contracts(type, Resolve(compilation, assembly, name)).Any();
    }

    private static INamedTypeSymbol? Resolve(Compilation compilation, string assembly, string name) =>
        compilation.GetTypesByMetadataName(name).FirstOrDefault(type => type.ContainingAssembly.Name == assembly);
}
