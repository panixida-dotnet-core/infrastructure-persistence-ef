using System.Collections.Immutable;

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

    private static async Task<bool> HasExternalFriendsAsync(Project project, IAssemblySymbol assembly, CancellationToken cancellation)
    {
        var friends = assembly.GetAttributes()
            .Where(attribute => attribute.AttributeClass!.ToDisplayString() == "System.Runtime.CompilerServices.InternalsVisibleToAttribute")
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

    private static async Task<Solution?> RenameAsync(Document document, INamedTypeSymbol type, string name, CancellationToken cancellation)
    {
        if (!SyntaxFacts.IsValidIdentifier(name) || type.Name == name || type.ContainingNamespace.GetTypeMembers(name, type.Arity).Length != 0)
        {
            return null;
        }

        var original = document.Project.Solution;
        var fileName = name + ".cs";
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
        var namePrefix = typeNamespace.IsGlobalNamespace ? string.Empty : typeNamespace.ToDisplayString(s_namespaceName) + ".";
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

    private static async Task<Solution?> NameArgumentsAsync(Document document, SemanticModel model, InvocationExpressionSyntax invocation,
        CancellationToken cancellation)
    {
        if (model.GetOperation(invocation, cancellation) is not IInvocationOperation call || !IsILike(call))
        {
            return null;
        }

        var arguments = call.Arguments
            .Where(argument => argument.Parameter!.Name is "matchExpression" or "pattern")
            .Select(argument => (Syntax: (ArgumentSyntax)argument.Syntax, argument.Parameter!.Name))
            .Where(argument => argument.Syntax.NameColon is null)
            .ToDictionary(argument => argument.Syntax, argument => argument.Name);
        if (arguments.Count == 0 || call.Arguments.Any(argument => argument.Parameter!.Name == "escapeCharacter"))
        {
            return null;
        }

        var annotation = new SyntaxAnnotation();
        var root = await invocation.SyntaxTree.GetRootAsync(cancellation).ConfigureAwait(false);
        var replacement = invocation.ReplaceNodes(arguments.Keys, (original, rewritten) =>
            rewritten.WithoutLeadingTrivia().WithNameColon(SyntaxFactory.NameColon(SyntaxFactory.IdentifierName(arguments[original])))
                .WithLeadingTrivia(rewritten.GetLeadingTrivia()))
            .WithAdditionalAnnotations(annotation, Formatter.Annotation);
        var updated = document.WithSyntaxRoot(root.ReplaceNode(invocation, replacement));
        var updatedModel = (await updated.GetSemanticModelAsync(cancellation).ConfigureAwait(false))!;
        var updatedRoot = await updatedModel.SyntaxTree.GetRootAsync(cancellation).ConfigureAwait(false);
        if (updatedModel.GetOperation(updatedRoot.GetAnnotatedNodes(annotation).Single(), cancellation) is not IInvocationOperation updatedCall || !IsILike(updatedCall)
            || TargetMethod(call).GetDocumentationCommentId() != TargetMethod(updatedCall).GetDocumentationCommentId()
            || !TargetMethod(call).ContainingAssembly.Identity.Equals(TargetMethod(updatedCall).ContainingAssembly.Identity)
            || !ArgumentOrder(call).SequenceEqual(ArgumentOrder(updatedCall), StringComparer.Ordinal))
        {
            return null;
        }

        return updated.Project.Solution;
    }

    private static IEnumerable<string> ArgumentOrder(IInvocationOperation call) => call.Arguments
        .OrderBy(argument => argument.Syntax.SpanStart).Select(argument => argument.Parameter!.Name);

    private static bool IsILike(IInvocationOperation call)
    {
        var method = TargetMethod(call);
        return method.Name == "ILike" && PersistenceSymbols.IsNpgsqlFunctions(method.ContainingType);
    }

    private static IMethodSymbol TargetMethod(IInvocationOperation call) => call.TargetMethod.ReducedFrom ?? call.TargetMethod;
}
