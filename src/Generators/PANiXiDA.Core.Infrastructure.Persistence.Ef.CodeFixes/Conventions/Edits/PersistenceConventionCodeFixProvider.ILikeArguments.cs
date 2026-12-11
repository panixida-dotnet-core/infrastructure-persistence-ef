using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.CodeFixes;

public sealed partial class PersistenceConventionCodeFixProvider
{
    private const string EscapeCharacterParameter = "escapeCharacter";

    private static async Task<Solution?> NameArgumentsAsync(Document document, SemanticModel model, InvocationExpressionSyntax invocation,
        CancellationToken cancellation)
    {
        if (model.GetOperation(invocation, cancellation) is not IInvocationOperation call || !IsILike(call))
        {
            return null;
        }

        var arguments = call.Arguments
            .Where(argument => argument.Parameter!.Name is PersistenceMemberNames.MatchExpressionParameter or PersistenceMemberNames.PatternParameter)
            .Select(argument => (Syntax: (ArgumentSyntax)argument.Syntax, argument.Parameter!.Name))
            .Where(argument => argument.Syntax.NameColon is null)
            .ToDictionary(argument => argument.Syntax, argument => argument.Name);
        if (arguments.Count == 0 || call.Arguments.Any(argument => argument.Parameter!.Name == EscapeCharacterParameter))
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
        return method.Name == PersistenceMemberNames.ILike && PersistenceSymbols.IsNpgsqlFunctions(method.ContainingType);
    }

    private static IMethodSymbol TargetMethod(IInvocationOperation call) => call.TargetMethod.ReducedFrom ?? call.TargetMethod;
}
