using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Conventions;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Declarations;

internal sealed partial class PersistenceDeclarations
{
    private void CheckFeatureVisibility(TypeDeclarationSyntax[] declarations)
    {
        if (_type.TypeKind != TypeKind.Class)
        {
            return;
        }

        var mapper = _type.Name.EndsWith(MapperSuffix, StringComparison.Ordinal);
        if (!mapper && !_type.Name.EndsWith(RepositorySuffix, StringComparison.Ordinal)
            && !_type.Name.EndsWith(PersistenceConventions.ReadDbModelSuffix, StringComparison.Ordinal))
        {
            return;
        }

        var expected = mapper ? Accessibility.Internal : Accessibility.Public;
        if (_type.DeclaredAccessibility == expected || !IsPersistenceFeature())
        {
            return;
        }

        var declaration = declarations.FirstOrDefault(part => DeclarationSource.IsAuthored(part.SyntaxTree, module.Options, context));
        if (declaration is not null)
        {
            Report(PersistenceRules.FeatureVisibility, declaration, $"'{_type.Name}' must be {(mapper ? "internal" : "public")}.");
        }
    }

    private bool IsPersistenceFeature()
    {
        var root = $"{module.AssemblyName}.{PersistenceConventions.PersistenceDirectory}.{PersistenceConventions.FeaturesDirectory}";
        var name = _type.ContainingNamespace.ToDisplayString();
        return name == root || name.StartsWith(root + PersistenceConventions.NamespaceSeparator, StringComparison.Ordinal);
    }
}
