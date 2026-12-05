using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.CodeFixes;

public sealed partial class PersistenceConventionCodeFixProvider
{
    private sealed class PersistenceFixAll : FixAllProvider
    {
        internal static PersistenceFixAll Instance { get; } = new();

        public override async Task<CodeAction?> GetFixAsync(FixAllContext context)
        {
            if (context.CodeActionEquivalenceKey is not (null or EquivalenceKey))
            {
                return null;
            }

            var cancellation = context.CancellationToken;
            var diagnostics = await GetDiagnosticsAsync(context).ConfigureAwait(false);
            var solution = context.Solution;
            var edits = new List<(DocumentId Id, SyntaxAnnotation Annotation, ConventionEdit Edit)>();
            foreach (var group in diagnostics.Where(item => item.Location.SourceTree is not null).GroupBy(item => item.Location.SourceTree))
            {
                if (context.Solution.GetDocument(group.Key!) is not { } document
                    || await document.GetSyntaxRootAsync(cancellation).ConfigureAwait(false) is not { } root)
                {
                    continue;
                }

                var annotations = new Dictionary<SyntaxNode, SyntaxAnnotation>();
                foreach (var diagnostic in group.OrderBy(item => item.Location.SourceSpan.Start))
                {
                    if (Candidate(root, diagnostic) is not { } candidate)
                    {
                        continue;
                    }

                    if (!annotations.TryGetValue(candidate.Node, out var annotation))
                    {
                        annotation = new SyntaxAnnotation();
                        annotations.Add(candidate.Node, annotation);
                    }

                    edits.Add((document.Id, annotation, candidate.Edit));
                }

                if (annotations.Count > 0)
                {
                    var annotated = root.ReplaceNodes(annotations.Keys, (original, rewritten) =>
                        rewritten.WithAdditionalAnnotations(annotations[original]));
                    solution = solution.WithDocumentSyntaxRoot(document.Id, annotated);
                }
            }

            var changed = false;
            foreach (var edit in edits.OrderBy(item => item.Edit.Kind))
            {
                cancellation.ThrowIfCancellationRequested();
                var document = solution.GetDocument(edit.Id)!;
                var root = await document.GetSyntaxRootAsync(cancellation).ConfigureAwait(false);
                if (root!.GetAnnotatedNodes(edit.Annotation).FirstOrDefault() is { } node
                    && await ApplyAsync(document, node, edit.Edit, cancellation).ConfigureAwait(false) is { } updated)
                {
                    solution = updated;
                    changed = true;
                }
            }

            return changed ? CodeAction.Create(Title, _ => Task.FromResult(solution), EquivalenceKey) : null;
        }

        private static async Task<ImmutableArray<Diagnostic>> GetDiagnosticsAsync(FixAllContext context)
        {
            if (context.Scope == FixAllScope.Document && context.Document is { } document)
            {
                return await context.GetDocumentDiagnosticsAsync(document).ConfigureAwait(false);
            }

            var projects = context.Scope == FixAllScope.Solution ? context.Solution.Projects : [context.Project];
            var diagnostics = await Task.WhenAll(projects.Where(project => project.Language == LanguageNames.CSharp)
                .Select(context.GetAllDiagnosticsAsync)).ConfigureAwait(false);
            return [.. diagnostics.SelectMany(items => items)];
        }
    }
}
