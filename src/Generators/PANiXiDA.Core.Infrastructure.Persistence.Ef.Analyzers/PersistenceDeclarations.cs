using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

internal sealed partial class PersistenceDeclarations(SymbolAnalysisContext context, PersistenceModule module)
{
    private const string PersistenceSegment = "Persistence";
    private readonly INamedTypeSymbol _type = (INamedTypeSymbol)context.Symbol;

    internal static void Analyze(SymbolAnalysisContext context, PersistenceModule module)
    {
        new PersistenceDeclarations(context, module).Analyze();
    }

    internal static void AnalyzeMigration(SymbolAnalysisContext context, PersistenceModule module)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type is { TypeKind: TypeKind.Class, IsAbstract: false }
            && (module.BaseType(type, PersistenceSymbols.Migration) is not null || module.BaseType(type, PersistenceSymbols.Snapshot) is not null))
        {
            new PersistenceDeclarations(context, module).CheckMigrationLocation();
        }
    }

    private void Analyze()
    {
        var authorDeclarations = Declarations().Where(declaration =>
            module.Options.IsAuthorSource(declaration.SyntaxTree)).ToArray();
        var concrete = _type is { TypeKind: TypeKind.Class, IsAbstract: false };

        if (_type.TypeKind != TypeKind.Interface)
        {
            CheckLayout(authorDeclarations, concrete);
        }

        if (!concrete)
        {
            return;
        }

        if (module.BaseType(_type, PersistenceSymbols.ReadDbModel) is not null
            && authorDeclarations.FirstOrDefault(declaration =>
                module.Options.Enabled(declaration.SyntaxTree, PersistenceOptions.Mapping)) is { } databaseModel)
        {
            CheckNavigations(databaseModel);
        }
    }

    private void CheckLayout(TypeDeclarationSyntax[] declarations, bool concrete)
    {
        var mappers = module.Contracts(_type, PersistenceSymbols.Mapper).ToArray();
        var sorters = module.Contracts(_type, PersistenceSymbols.Sorting).ToArray();
        var layoutDeclarations = declarations.Where(UsesLayout).ToArray();
        foreach (var declaration in layoutDeclarations)
        {
            CheckComponents(declaration, mappers, sorters, concrete);
            if (concrete)
            {
                CheckConcreteLayout(declaration);
            }
        }

        if (concrete && layoutDeclarations.FirstOrDefault() is { } firstDeclaration)
        {
            CheckSortingLocations(firstDeclaration, sorters);
        }
    }

    private void CheckConcreteLayout(TypeDeclarationSyntax declaration)
    {
        CheckRepository(declaration);
        CheckContext(declaration);
        if (module.Contracts(_type, PersistenceSymbols.Configuration).Any())
        {
            CheckAggregateLocation(declaration,
                module.BaseType(_type, PersistenceSymbols.AuditableConfiguration) is null
                    ? PersistenceRules.ConfigurationLocation : PersistenceRules.AuditableConfigurationLocation, "Write");
        }

        if (module.BaseType(_type, PersistenceSymbols.ReadDbModel) is null)
        {
            return;
        }

        if (!_type.Name.EndsWith(PersistenceSymbols.ReadDbModelSuffix, StringComparison.Ordinal))
        {
            Report(PersistenceRules.DbModelName, declaration,
                $"'{_type.Name}' must end with '{PersistenceSymbols.ReadDbModelSuffix}'.");
        }

        CheckAggregateLocation(declaration, PersistenceRules.DbModelLocation, "Read", "DbModels");
    }

    private IEnumerable<TypeDeclarationSyntax> Declarations() => _type.DeclaringSyntaxReferences
        .Select(reference => reference.GetSyntax(context.CancellationToken)).OfType<TypeDeclarationSyntax>();

    private void CheckMigrationLocation()
    {
        foreach (var declaration in Declarations().Where(UsesLayout).Where(declaration =>
            !PersistenceOptions.SplitPath(declaration.SyntaxTree.FilePath).Any(PersistenceOptions.IsBuildOutputSegment)))
        {
            CheckLocation(declaration, PersistenceRules.MigrationLocation, [[PersistenceSegment, "Core", "Migrations"]]);
        }
    }

    private bool UsesLayout(TypeDeclarationSyntax declaration) =>
        module.Options.Enabled(declaration.SyntaxTree, PersistenceOptions.Layout);

    private void Report(DiagnosticDescriptor rule, TypeDeclarationSyntax declaration, string message,
        ImmutableDictionary<string, string?>? properties = null)
    {
        context.ReportDiagnostic(Diagnostic.Create(rule, declaration.Identifier.GetLocation(), properties, message));
    }

    private void CheckName(TypeDeclarationSyntax declaration, DiagnosticDescriptor rule, string expected, bool checkFile, bool canRename)
    {
        var path = PersistenceOptions.SplitPath(declaration.SyntaxTree.FilePath).LastOrDefault();
        var wrongFile = checkFile && path is not null && path != expected + ".cs";
        if (_type.Name == expected && !wrongFile)
        {
            return;
        }

        var file = checkFile ? $" and be declared in '{expected}.cs'" : string.Empty;
        var properties = canRename && _type.Name != expected
            ? ImmutableDictionary<string, string?>.Empty.Add(PersistenceDiagnosticIds.ExpectedName, expected)
            : null;
        Report(rule, declaration, $"'{_type.Name}' must be named '{expected}'{file}.", properties);
    }

    private void CheckAggregateLocation(TypeDeclarationSyntax declaration, DiagnosticDescriptor rule, params string[] suffix)
    {
        if (module.HasDomain)
        {
            string[][] candidates = [.. module.Aggregates.Select(type => Feature(PersistenceModule.Pluralize(type.Name), suffix))];
            CheckLocation(declaration, rule, candidates);
        }
    }

    private void CheckLocation(TypeDeclarationSyntax declaration, DiagnosticDescriptor rule, string[][] candidates)
    {
        var locations = candidates.Select(parts => (Directory: parts, Namespace: module.AssemblyName + "." + string.Join(".", parts))).ToArray();
        var declaredNamespace = _type.ContainingNamespace.ToDisplayString();
        var directory = module.Options.RelativeDirectory(declaration.SyntaxTree.FilePath);
        if (!locations.Any(location => location.Namespace == declaredNamespace
            && (directory is null || location.Directory.SequenceEqual(directory, StringComparer.OrdinalIgnoreCase))))
        {
            var expected = locations.Length == 0
                ? "a feature for a concrete aggregate root in its module"
                : string.Join(", ", locations.Select(location => $"'{string.Join("/", location.Directory)}' ({location.Namespace})"));
            Report(rule, declaration, $"'{_type.Name}' must use the directory and namespace for {expected}.");
        }
    }

    private static string[] Feature(string feature, params string[] suffix) => [PersistenceSegment, "Features", feature, .. suffix];

    private void CheckContext(TypeDeclarationSyntax declaration)
    {
        if (module.BaseType(_type, PersistenceSymbols.ReadContext) is not null)
        {
            CheckName(declaration, PersistenceRules.ReadContext, module.ShortName + "ReadDbContext", checkFile: false, canRename: false);
            CheckLocation(declaration, PersistenceRules.ReadContext, [[PersistenceSegment, "Core"]]);
        }

        if (module.BaseType(_type, PersistenceSymbols.WriteContext) is not null)
        {
            CheckName(declaration, PersistenceRules.WriteContext, module.ShortName + "WriteDbContext", checkFile: false, canRename: false);
            CheckLocation(declaration, PersistenceRules.WriteContext, [[PersistenceSegment, "Core"]]);
        }
    }

    private void CheckRepository(TypeDeclarationSyntax declaration)
    {
        var writes = module.Contracts(_type, PersistenceSymbols.Repository).ToArray();
        var reads = module.Contracts(_type, PersistenceSymbols.ReadRepository).ToArray();
        if ((writes.Length != 0 || reads.Length != 0) && !_type.IsSealed)
        {
            Report(PersistenceRules.RepositorySealed, declaration, $"Repository '{_type.Name}' must be sealed.",
                ImmutableDictionary<string, string?>.Empty.Add(PersistenceDiagnosticIds.SealType, "true"));
        }

        foreach (var feature in writes.Select(contract => PersistenceModule.Pluralize(contract.TypeArguments[1].Name))
            .Distinct(StringComparer.Ordinal))
        {
            CheckName(declaration, PersistenceRules.WriteRepositoryName, feature + "Repository", checkFile: true,
                canRename: writes.Length == 1 && reads.Length == 0);
            CheckLocation(declaration, PersistenceRules.WriteRepositoryLocation, [Feature(feature, "Write")]);
        }

        if (reads.Length != 0 && module.HasDomain)
        {
            var feature = GetReadFeature();
            if (feature is null)
            {
                Report(PersistenceRules.ReadRepositoryName, declaration,
                    $"Read repository '{_type.Name}' must correspond to one aggregate root in '{module.ModuleName}'.");
                return;
            }

            CheckName(declaration, PersistenceRules.ReadRepositoryName, feature + "ReadRepository", checkFile: true,
                canRename: writes.Length == 0);
            CheckLocation(declaration, PersistenceRules.ReadRepositoryLocation, [Feature(feature, "Read")]);
        }
    }

    private string? GetReadFeature()
    {
        if (module.BaseType(_type, PersistenceSymbols.EfReadRepository) is { } repository
            && module.ReadFeature(repository.TypeArguments[2]) is { } readFeature)
        {
            return readFeature;
        }

        var features = module.Aggregates.Select(type => PersistenceModule.Pluralize(type.Name))
            .Where(feature => _type.AllInterfaces.Any(contract => contract.Name == "I" + feature + "ReadRepository"))
            .Take(2).ToArray();
        return features.Length == 1 ? features[0] : null;
    }
}
