using System.Collections.Immutable;
using System.Composition;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Diagnostics;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.CodeFixes;

/// <summary>
/// Corrects persistence conventions when the edit preserves the public contract and query behavior.
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(PersistenceConventionCodeFixProvider)), Shared]
public sealed partial class PersistenceConventionCodeFixProvider : CodeFixProvider
{
    private const string Title = "Apply safe EF persistence convention fixes";
    private const string EquivalenceKey = nameof(PersistenceConventionCodeFixProvider);

    /// <inheritdoc />
    public override ImmutableArray<string> FixableDiagnosticIds =>
    [
        PersistenceDiagnosticIds.WriteRepositoryName,
        PersistenceDiagnosticIds.ReadRepositoryName,
        PersistenceDiagnosticIds.ComponentName,
        PersistenceDiagnosticIds.ComponentDeclaration,
        PersistenceDiagnosticIds.RepositorySealed,
        PersistenceDiagnosticIds.ILikeArguments
    ];

    /// <inheritdoc />
    public override FixAllProvider GetFixAllProvider() => PersistenceFixAll.Instance;

    /// <inheritdoc />
    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var cancellation = context.CancellationToken;
        var root = await context.Document.GetSyntaxRootAsync(cancellation).ConfigureAwait(false);
        if (root is null)
        {
            return;
        }

        foreach (var diagnostic in context.Diagnostics)
        {
            if (Candidate(root, diagnostic) is { } candidate
                && await ApplyAsync(context.Document, candidate.Node, candidate.Edit, cancellation).ConfigureAwait(false) is { } solution)
            {
                context.RegisterCodeFix(CodeAction.Create(candidate.Edit.ActionTitle, _ => Task.FromResult(solution), EquivalenceKey), diagnostic);
            }
        }
    }

    private static (SyntaxNode Node, ConventionEdit Edit)? Candidate(SyntaxNode root, Diagnostic diagnostic)
    {
        var span = diagnostic.Location.SourceSpan;
        if (!root.FullSpan.Contains(span))
        {
            return null;
        }

        var node = root.FindNode(span, getInnermostNodeForTie: true);
        if (diagnostic.Properties.ContainsKey(PersistenceDiagnosticProperties.NameArguments)
            && node.FirstAncestorOrSelf<InvocationExpressionSyntax>() is { } invocation)
        {
            return (invocation, new ConventionEdit(EditKind.Arguments, null));
        }

        if (node.FirstAncestorOrSelf<TypeDeclarationSyntax>() is not { } declaration)
        {
            return null;
        }

        if (diagnostic.Properties.ContainsKey(PersistenceDiagnosticProperties.SealType))
        {
            return (declaration, new ConventionEdit(EditKind.Seal, null));
        }

        return diagnostic.Properties.TryGetValue(PersistenceDiagnosticProperties.ExpectedName, out var name) && name is not null
            ? (declaration, new ConventionEdit(EditKind.Rename, name)) : null;
    }

    private enum EditKind { Arguments, Seal, Rename }

    private sealed class ConventionEdit(EditKind kind, string? name)
    {
        internal EditKind Kind { get; } = kind;
        internal string? Name { get; } = name;
        internal string ActionTitle => Kind switch
        {
            EditKind.Arguments => "Name the PostgreSQL ILike arguments",
            EditKind.Seal => "Seal the internal type",
            _ => $"Rename the internal type to '{Name}'"
        };
    }
}
