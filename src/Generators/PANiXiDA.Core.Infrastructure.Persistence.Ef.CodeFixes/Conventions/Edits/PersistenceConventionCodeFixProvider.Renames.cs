using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Rename;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Conventions;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.CodeFixes;

public sealed partial class PersistenceConventionCodeFixProvider
{
    private static async Task<Solution?> RenameAsync(Document document, INamedTypeSymbol type, string name, CancellationToken cancellation)
    {
        if (!SyntaxFacts.IsValidIdentifier(name) || type.Name == name || type.ContainingNamespace.GetTypeMembers(name, type.Arity).Length != 0)
        {
            return null;
        }

        var original = document.Project.Solution;
        var fileName = name + PersistenceConventions.CSharpExtension;
        var authoredParts = document.Project.Documents.Where(part => Path.GetFileName(part.FilePath?.Replace('\\', '/')) == fileName)
            .Select(part => (DocumentId?)part.Id).ToImmutableHashSet();
        if (type.DeclaringSyntaxReferences.Any(reference => !authoredParts.Contains(original.GetDocumentId(reference.SyntaxTree))))
        {
            return null;
        }

        var references = await SymbolFinder.FindReferencesAsync(type, original, cancellation).ConfigureAwait(false);
        foreach (var reference in references.SelectMany(result => result.Locations))
        {
            if (IsLinked(reference.Document) || await ChangesNameOfAsync(reference, type, cancellation).ConfigureAwait(false))
            {
                return null;
            }
        }

        var candidate = await Renamer.RenameSymbolAsync(original, type, new SymbolRenameOptions(), name, cancellation).ConfigureAwait(false);
        foreach (var project in candidate.GetChanges(original).GetProjectChanges())
        {
            foreach (var id in project.GetChangedDocuments())
            {
                var root = await candidate.GetDocument(id)!.GetSyntaxRootAsync(cancellation).ConfigureAwait(false);
                if (root!.GetAnnotatedNodesAndTokens(ConflictAnnotation.Kind).Any())
                {
                    return null;
                }
            }
        }

        var typeNamespace = type.ContainingNamespace;
        var namePrefix = typeNamespace.IsGlobalNamespace ? string.Empty : typeNamespace.ToDisplayString(s_namespaceName) + PersistenceConventions.NamespaceSeparator;
        var metadataName = namePrefix + name + type.MetadataName.Substring(type.Name.Length);
        return await IsValidAsync(original, candidate, document.Project.Id, cancellation, metadataName).ConfigureAwait(false) ? candidate : null;
    }

    private static async Task<bool> ChangesNameOfAsync(ReferenceLocation reference, INamedTypeSymbol type, CancellationToken cancellation)
    {
        if (reference.Alias is not null)
        {
            return false;
        }

        var model = (await reference.Document.GetSemanticModelAsync(cancellation).ConfigureAwait(false))!;
        var root = await model.SyntaxTree.GetRootAsync(cancellation).ConfigureAwait(false);
        var nameOf = root.FindToken(reference.Location.SourceSpan.Start).Parent!.AncestorsAndSelf()
            .Select(node => model.GetOperation(node, cancellation)).OfType<INameOfOperation>().FirstOrDefault();
        return nameOf is not null && model.GetSymbolInfo(nameOf.Argument.Syntax, cancellation).Symbol is INamedTypeSymbol named
            && named.ContainingAssembly.Identity.Equals(type.ContainingAssembly.Identity)
            && named.OriginalDefinition.GetDocumentationCommentId() == type.OriginalDefinition.GetDocumentationCommentId();
    }
}
