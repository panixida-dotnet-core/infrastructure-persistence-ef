using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Modules;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Conventions;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Diagnostics;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Declarations;

internal sealed partial class PersistenceDeclarations
{
    private const string ReadRepositorySuffix = "ReadRepository";
    private const string RepositorySuffix = "Repository";
    private const string InterfacePrefix = "I";

    private void CheckRepository(TypeDeclarationSyntax declaration)
    {
        var writes = module.Contracts(_type, PersistenceMetadataNames.Repository).ToArray();
        var reads = module.Contracts(_type, PersistenceMetadataNames.ReadRepository).ToArray();
        if ((writes.Length != 0 || reads.Length != 0) && !_type.IsSealed)
        {
            Report(PersistenceRules.RepositorySealed, declaration, $"Repository '{_type.Name}' must be sealed.",
                ImmutableDictionary<string, string?>.Empty.Add(PersistenceDiagnosticProperties.SealType, PersistenceDiagnosticProperties.Enabled));
        }

        foreach (var feature in writes.Select(contract => PersistenceModule.Pluralize(contract.TypeArguments[1].Name))
            .Distinct(StringComparer.Ordinal))
        {
            CheckName(declaration, PersistenceRules.WriteRepositoryName, feature + RepositorySuffix, checkFile: true,
                canRename: writes.Length == 1 && reads.Length == 0);
            CheckLocation(declaration, PersistenceRules.WriteRepositoryLocation, [Feature(feature, PersistenceConventions.WriteDirectory)]);
        }

        if (reads.Length != 0 && module.HasDomain)
        {
            if (GetReadRepositoryTarget() is not { } target)
            {
                Report(PersistenceRules.ReadRepositoryName, declaration,
                    $"Read repository '{_type.Name}' must correspond to an aggregate or one of its child collections in '{module.ModuleName}'.");
                return;
            }

            CheckName(declaration, PersistenceRules.ReadRepositoryName, target.Name, checkFile: true,
                canRename: writes.Length == 0);
            CheckLocation(declaration, PersistenceRules.ReadRepositoryLocation, [Feature(target.Feature, PersistenceConventions.ReadDirectory)]);
        }
    }

    private (string Feature, string Name)? GetReadRepositoryTarget()
    {
        if (module.BaseType(_type, PersistenceMetadataNames.EfReadRepository) is { } repository)
        {
            var databaseModel = repository.TypeArguments[2];
            var children = module.ChildReadTargets(databaseModel).ToArray();
            if (children.Length > 0)
            {
                var matches = children.Where(child => HasReadContract(child.RepositoryStem)).Take(2).ToArray();
                return matches.Length == 1 ? (matches[0].Feature, matches[0].RepositoryStem + ReadRepositorySuffix) : null;
            }

            if (module.ReadFeature(databaseModel) is { } readFeature)
            {
                return (readFeature, readFeature + ReadRepositorySuffix);
            }
        }

        var features = module.Aggregates.Select(type => PersistenceModule.Pluralize(type.Name))
            .Where(HasReadContract)
            .Take(2).ToArray();
        return features.Length == 1 ? (features[0], features[0] + ReadRepositorySuffix) : null;
    }

    private bool HasReadContract(string stem) =>
        _type.AllInterfaces.Any(contract => contract.Name == InterfacePrefix + stem + ReadRepositorySuffix);
}
