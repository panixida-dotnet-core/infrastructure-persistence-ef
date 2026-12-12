using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.CodeFixes;

public sealed partial class PersistenceConventionCodeFixProvider
{
    private static readonly SymbolDisplayFormat s_namespaceName = new(typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces);

    private static async Task<Solution?> ApplyAsync(Document document, SyntaxNode node, ConventionEdit edit, CancellationToken cancellation)
    {
        var model = await document.GetSemanticModelAsync(cancellation).ConfigureAwait(false);
        if (model is null || IsLinked(document))
        {
            return null;
        }

        if (edit.Kind == EditKind.Arguments)
        {
            return await NameArgumentsAsync(document, model, (InvocationExpressionSyntax)node, cancellation).ConfigureAwait(false);
        }

        var declaration = (TypeDeclarationSyntax)node;
        if (model.GetDeclaredSymbol(declaration, cancellation) is not INamedTypeSymbol
            {
                TypeKind: TypeKind.Class, IsAbstract: false, DeclaredAccessibility: Accessibility.Internal, ContainingType: null, IsFileLocal: false
            } type
            || await HasExternalFriendsAsync(document.Project, type.ContainingAssembly, cancellation).ConfigureAwait(false)
            || type.DeclaringSyntaxReferences.Any(reference =>
                document.Project.Solution.GetDocumentIdsWithFilePath(reference.SyntaxTree.FilePath).Length > 1))
        {
            return null;
        }

        return edit.Kind == EditKind.Seal
            ? await SealAsync(document, declaration, type, cancellation).ConfigureAwait(false)
            : await RenameAsync(document, type, edit.Name!, cancellation).ConfigureAwait(false);
    }

    private static bool IsLinked(Document document) =>
        document.FilePath is { } path && document.Project.Solution.GetDocumentIdsWithFilePath(path).Length > 1;

    private static async Task<bool> IsValidAsync(Solution original, Solution candidate, ProjectId project, CancellationToken cancellation,
        string? renamedType = null)
    {
        var affected = original.GetProjectDependencyGraph().GetProjectsThatTransitivelyDependOnThisProject(project).Append(project);
        foreach (var id in affected)
        {
            var oldCompilation = await original.GetProject(id)!.GetCompilationAsync(cancellation).ConfigureAwait(false);
            var newCompilation = await candidate.GetProject(id)!.GetCompilationAsync(cancellation).ConfigureAwait(false);
            if (oldCompilation is null || newCompilation is null
                || (renamedType is not null && !oldCompilation.GetTypesByMetadataName(renamedType).IsEmpty))
            {
                return false;
            }

            var errors = ErrorCounts(oldCompilation, cancellation);
            if (ErrorCounts(newCompilation, cancellation).Any(pair =>
                !errors.TryGetValue(pair.Key, out var previous) || pair.Value > previous))
            {
                return false;
            }
        }

        return true;
    }

    private static Dictionary<(string Id, string Message), int> ErrorCounts(Compilation compilation, CancellationToken cancellation) =>
        compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .GroupBy(diagnostic => (diagnostic.Id, diagnostic.GetMessage())).ToDictionary(group => group.Key, group => group.Count());
}
