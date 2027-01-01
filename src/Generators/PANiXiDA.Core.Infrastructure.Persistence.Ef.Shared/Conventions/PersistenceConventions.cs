namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Conventions;

internal static class PersistenceConventions
{
    internal const string InfrastructureAssemblySuffix = ".Infrastructure";
    internal const string ApplicationAssemblySuffix = ".Application";
    internal const string DomainAssemblySuffix = ".Domain";
    internal const string ReadDbModelSuffix = "ReadDbModel";
    internal const string PersistenceDirectory = "Persistence";
    internal const string FeaturesDirectory = "Features";
    internal const string CoreDirectory = "Core";
    internal const string ReadDirectory = "Read";
    internal const string DbModelsDirectory = "DbModels";
    internal const string WriteDirectory = "Write";
    internal const string MigrationsDirectory = "Migrations";
    internal const string CSharpExtension = ".cs";
    internal const string NamespaceSeparator = ".";
}
