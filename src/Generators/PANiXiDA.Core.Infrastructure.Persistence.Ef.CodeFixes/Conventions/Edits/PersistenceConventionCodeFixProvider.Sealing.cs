using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Formatting;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.CodeFixes;

public sealed partial class PersistenceConventionCodeFixProvider
{
    private const string InternalsVisibleToAttribute = "System.Runtime.CompilerServices.InternalsVisibleToAttribute";

    private static async Task<bool> HasExternalFriendsAsync(Project project, IAssemblySymbol assembly, CancellationToken cancellation)
    {
        var friends = assembly.GetAttributes()
            .Where(attribute => attribute.AttributeClass!.ToDisplayString() == InternalsVisibleToAttribute)
            .ToArray();
        if (friends.Length == 0)
        {
            return false;
        }

        var solution = project.Solution;
        var dependents = solution.GetProjectDependencyGraph().GetProjectsThatTransitivelyDependOnThisProject(project.Id)
            .Select(id => solution.GetProject(id)!).ToLookup(candidate => candidate.AssemblyName, StringComparer.OrdinalIgnoreCase);
        foreach (var attribute in friends)
        {
            if (attribute.ConstructorArguments.FirstOrDefault().Value is not string name
                || !AssemblyIdentity.TryParseDisplayName(name, out var friend, out var parts)
                || (parts & ~(AssemblyIdentityParts.Name | AssemblyIdentityParts.PublicKey)) != 0
                || !await ContainsFriendAsync(friend).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;

        async Task<bool> ContainsFriendAsync(AssemblyIdentity friend)
        {
            foreach (var candidate in dependents[friend.Name])
            {
                var compilation = await candidate.GetCompilationAsync(cancellation).ConfigureAwait(false);
                if (compilation?.Assembly is { } consumer && assembly.GivesAccessTo(consumer)
                    && (!friend.HasPublicKey || friend.PublicKey.SequenceEqual(consumer.Identity.PublicKey)))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private static async Task<Solution?> SealAsync(Document document, TypeDeclarationSyntax declaration, INamedTypeSymbol type,
        CancellationToken cancellation)
    {
        var original = document.Project.Solution;
        if (type.IsSealed || type.IsStatic || type.GetMembers().Any(member => !member.IsImplicitlyDeclared && !member.IsOverride
            && (member.IsVirtual || member.DeclaredAccessibility is Accessibility.Protected or Accessibility.ProtectedAndInternal or Accessibility.ProtectedOrInternal))
            || (await SymbolFinder.FindDerivedClassesAsync(type, original, cancellationToken: cancellation)
            .ConfigureAwait(false)).Any())
        {
            return null;
        }

        var root = await declaration.SyntaxTree.GetRootAsync(cancellation).ConfigureAwait(false);
        var modifier = SyntaxFactory.Token(SyntaxKind.SealedKeyword).WithTrailingTrivia(SyntaxFactory.Space);
        var bare = declaration.WithoutLeadingTrivia();
        var partial = bare.Modifiers.IndexOf(SyntaxKind.PartialKeyword);
        var modifiers = bare.Modifiers.Insert(partial >= 0 ? partial : bare.Modifiers.Count, modifier);
        var updated = bare.WithModifiers(modifiers).WithLeadingTrivia(declaration.GetLeadingTrivia())
            .WithAdditionalAnnotations(Formatter.Annotation);
        var candidate = document.WithSyntaxRoot(root.ReplaceNode(declaration, updated)).Project.Solution;
        return await IsValidAsync(original, candidate, document.Project.Id, cancellation).ConfigureAwait(false) ? candidate : null;
    }
}
