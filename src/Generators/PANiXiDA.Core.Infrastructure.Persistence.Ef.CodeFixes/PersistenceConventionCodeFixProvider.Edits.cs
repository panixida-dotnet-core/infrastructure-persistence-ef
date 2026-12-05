using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Rename;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.CodeFixes;

public sealed partial class PersistenceConventionCodeFixProvider
{
    private static async Task<Solution?> ApplyAsync(Document document, SyntaxNode node, ConventionEdit edit, CancellationToken cancellation)
    {
        var model = await document.GetSemanticModelAsync(cancellation).ConfigureAwait(false);
        if (model is null || IsLinked(document))
        {
            return null;
        }

        if (edit.Kind == EditKind.Arguments && node is InvocationExpressionSyntax invocation)
        {
            return await NameArgumentsAsync(document, model, invocation, cancellation).ConfigureAwait(false);
        }

        if (node is not TypeDeclarationSyntax declaration
            || model.GetDeclaredSymbol(declaration, cancellation) is not INamedTypeSymbol
            {
                TypeKind: TypeKind.Class, IsAbstract: false, DeclaredAccessibility: Accessibility.Internal, ContainingType: null, IsFileLocal: false
            } type
            || HasExternalFriends(document.Project, type)
            || type.DeclaringSyntaxReferences.Any(reference =>
                document.Project.Solution.GetDocument(reference.SyntaxTree) is { } part && IsLinked(part)))
        {
            return null;
        }

        return edit.Kind == EditKind.Seal
            ? await SealAsync(document, declaration, type, cancellation).ConfigureAwait(false)
            : await RenameAsync(document, type, edit.Name!, cancellation).ConfigureAwait(false);
    }

    private static bool IsLinked(Document document) =>
        document.FilePath is { } path && document.Project.Solution.GetDocumentIdsWithFilePath(path).Length > 1;

    private static bool HasExternalFriends(Project project, INamedTypeSymbol type)
    {
        var friends = type.ContainingAssembly.GetAttributes()
            .Where(attribute => attribute.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.InternalsVisibleToAttribute")
            .Select(attribute => (attribute.ConstructorArguments.FirstOrDefault().Value as string)?.Split(',')[0].Trim());
        return friends.Any(friend => !project.Solution.Projects.Any(candidate =>
            string.Equals(candidate.AssemblyName, friend, StringComparison.OrdinalIgnoreCase)));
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

        var root = await document.GetSyntaxRootAsync(cancellation).ConfigureAwait(false);
        var modifier = SyntaxFactory.Token(SyntaxKind.SealedKeyword).WithTrailingTrivia(SyntaxFactory.Space);
        var bare = declaration.WithoutLeadingTrivia();
        var partial = bare.Modifiers.IndexOf(SyntaxKind.PartialKeyword);
        var modifiers = bare.Modifiers.Insert(partial >= 0 ? partial : bare.Modifiers.Count, modifier);
        var updated = bare.WithModifiers(modifiers).WithLeadingTrivia(declaration.GetLeadingTrivia())
            .WithAdditionalAnnotations(Formatter.Annotation);
        var candidate = document.WithSyntaxRoot(root!.ReplaceNode(declaration, updated)).Project.Solution;
        return await IsValidAsync(original, candidate, document.Project.Id, cancellation).ConfigureAwait(false) ? candidate : null;
    }

    private static async Task<Solution?> RenameAsync(Document document, INamedTypeSymbol type, string name, CancellationToken cancellation)
    {
        if (!SyntaxFacts.IsValidIdentifier(name) || type.Name == name || type.ContainingNamespace.GetTypeMembers(name, type.Arity).Length != 0
            || type.DeclaringSyntaxReferences.Any(reference => document.Project.Solution.GetDocument(reference.SyntaxTree) is not { } part
                || Path.GetFileName(part.FilePath?.Replace('\\', '/')) != name + ".cs"))
        {
            return null;
        }

        var original = document.Project.Solution;
        var references = await SymbolFinder.FindReferencesAsync(type, original, cancellation).ConfigureAwait(false);
        if (references.SelectMany(result => result.Locations).Any(location => IsLinked(location.Document)))
        {
            return null;
        }

        var candidate = await Renamer.RenameSymbolAsync(original, type, new SymbolRenameOptions(), name, cancellation).ConfigureAwait(false);
        foreach (var project in candidate.GetChanges(original).GetProjectChanges())
        {
            foreach (var id in project.GetChangedDocuments())
            {
                var root = await candidate.GetDocument(id)!.GetSyntaxRootAsync(cancellation).ConfigureAwait(false);
                if (root?.GetAnnotatedNodesAndTokens(ConflictAnnotation.Kind).Any() == true)
                {
                    return null;
                }
            }
        }

        return await IsValidAsync(original, candidate, document.Project.Id, cancellation).ConfigureAwait(false) ? candidate : null;
    }

    private static async Task<bool> IsValidAsync(Solution original, Solution candidate, ProjectId project, CancellationToken cancellation)
    {
        var affected = original.GetProjectDependencyGraph().GetProjectsThatTransitivelyDependOnThisProject(project).Append(project);
        foreach (var id in affected)
        {
            var oldCompilation = await original.GetProject(id)!.GetCompilationAsync(cancellation).ConfigureAwait(false);
            var newCompilation = await candidate.GetProject(id)!.GetCompilationAsync(cancellation).ConfigureAwait(false);
            if (oldCompilation is null || newCompilation is null)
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

    private static async Task<Solution?> NameArgumentsAsync(Document document, SemanticModel model, InvocationExpressionSyntax invocation,
        CancellationToken cancellation)
    {
        if (model.GetOperation(invocation, cancellation) is not IInvocationOperation call || !IsILike(call))
        {
            return null;
        }

        var arguments = call.Arguments
            .Where(argument => argument.Parameter?.Name is "matchExpression" or "pattern")
            .Where(argument => argument.Syntax is ArgumentSyntax { NameColon: null })
            .ToDictionary(argument => (ArgumentSyntax)argument.Syntax, argument => argument.Parameter!.Name);
        if (arguments.Count == 0 || call.Arguments.Any(argument => argument.Parameter?.Name == "escapeCharacter"))
        {
            return null;
        }

        var annotation = new SyntaxAnnotation();
        var root = await document.GetSyntaxRootAsync(cancellation).ConfigureAwait(false);
        var replacement = invocation.ReplaceNodes(arguments.Keys, (original, rewritten) =>
            rewritten.WithoutLeadingTrivia().WithNameColon(SyntaxFactory.NameColon(SyntaxFactory.IdentifierName(arguments[original])))
                .WithLeadingTrivia(rewritten.GetLeadingTrivia()))
            .WithAdditionalAnnotations(annotation, Formatter.Annotation);
        var updated = document.WithSyntaxRoot(root!.ReplaceNode(invocation, replacement));
        var updatedModel = await updated.GetSemanticModelAsync(cancellation).ConfigureAwait(false);
        var updatedRoot = await updated.GetSyntaxRootAsync(cancellation).ConfigureAwait(false);
        var updatedCall = updatedModel?.GetOperation(updatedRoot!.GetAnnotatedNodes(annotation).Single(), cancellation) as IInvocationOperation;
        if (updatedCall is null || !IsILike(updatedCall)
            || call.TargetMethod.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                != updatedCall.TargetMethod.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            || !ArgumentOrder(call).SequenceEqual(ArgumentOrder(updatedCall), StringComparer.Ordinal))
        {
            return null;
        }

        return updated.Project.Solution;
    }

    private static IEnumerable<string?> ArgumentOrder(IInvocationOperation call) => call.Arguments
        .OrderBy(argument => argument.Syntax.SpanStart).Select(argument => argument.Parameter?.Name);

    private static bool IsILike(IInvocationOperation call)
    {
        var method = call.TargetMethod.ReducedFrom ?? call.TargetMethod;
        return method is { Name: "ILike", ContainingAssembly.Name: PersistenceSymbols.NpgsqlAssembly }
            && method.ContainingType.ToDisplayString() == PersistenceSymbols.NpgsqlFunctions;
    }
}
