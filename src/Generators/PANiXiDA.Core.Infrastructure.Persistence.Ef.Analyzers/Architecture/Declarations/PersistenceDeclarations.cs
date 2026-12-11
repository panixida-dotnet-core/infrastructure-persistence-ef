using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Modules;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Conventions;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Declarations;

internal sealed partial class PersistenceDeclarations(SymbolAnalysisContext context, PersistenceModule module)
{
    private const string DbModelsDirectory = "DbModels";

    private readonly INamedTypeSymbol _type = (INamedTypeSymbol)context.Symbol;

    internal static void Analyze(SymbolAnalysisContext context, PersistenceModule module)
    {
        new PersistenceDeclarations(context, module).Analyze();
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

        if (module.BaseType(_type, PersistenceMetadataNames.ReadDbModel) is not null
            && authorDeclarations.FirstOrDefault(declaration =>
                module.Options.Enabled(declaration.SyntaxTree, PersistenceOptions.Mapping)) is { } databaseModel)
        {
            CheckNavigations(databaseModel);
        }
    }

    private void CheckLayout(TypeDeclarationSyntax[] declarations, bool concrete)
    {
        var mappers = module.Contracts(_type, PersistenceMetadataNames.Mapper).ToArray();
        var sorters = module.Contracts(_type, PersistenceMetadataNames.Sorting).ToArray();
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
        if (module.Contracts(_type, PersistenceMetadataNames.Configuration).Any())
        {
            CheckAggregateLocation(declaration,
                module.BaseType(_type, PersistenceMetadataNames.AuditableConfiguration) is null
                    ? PersistenceRules.ConfigurationLocation : PersistenceRules.AuditableConfigurationLocation, PersistenceConventions.WriteDirectory);
        }

        if (module.BaseType(_type, PersistenceMetadataNames.ReadDbModel) is null)
        {
            return;
        }

        if (!_type.Name.EndsWith(PersistenceConventions.ReadDbModelSuffix, StringComparison.Ordinal))
        {
            Report(PersistenceRules.DbModelName, declaration,
                $"'{_type.Name}' must end with '{PersistenceConventions.ReadDbModelSuffix}'.");
        }

        CheckAggregateLocation(declaration, PersistenceRules.DbModelLocation, PersistenceConventions.ReadDirectory, DbModelsDirectory);
    }

    private IEnumerable<TypeDeclarationSyntax> Declarations() => _type.DeclaringSyntaxReferences
        .Select(reference => reference.GetSyntax(context.CancellationToken)).OfType<TypeDeclarationSyntax>();

    private bool UsesLayout(TypeDeclarationSyntax declaration) =>
        module.Options.Enabled(declaration.SyntaxTree, PersistenceOptions.Layout);

    private void Report(DiagnosticDescriptor rule, TypeDeclarationSyntax declaration, string message,
        ImmutableDictionary<string, string?>? properties = null)
    {
        context.ReportDiagnostic(Diagnostic.Create(rule, declaration.Identifier.GetLocation(), properties, message));
    }
}
