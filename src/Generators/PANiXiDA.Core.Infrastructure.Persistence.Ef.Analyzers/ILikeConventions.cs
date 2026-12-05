using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

internal static class ILikeConventions
{
    internal static void Analyze(OperationAnalysisContext context, PersistenceOptions options, INamedTypeSymbol extensions)
    {
        var call = (IInvocationOperation)context.Operation;
        var method = call.TargetMethod.ReducedFrom ?? call.TargetMethod;
        if (method.Name != "ILike" || !PersistenceSymbols.IsDefinition(method.ContainingType, extensions)
            || !options.Enabled(call.Syntax.SyntaxTree, PersistenceOptions.ILike) || !options.IsAuthorSource(call.Syntax.SyntaxTree))
        {
            return;
        }

        var match = call.Arguments.FirstOrDefault(argument => argument.Parameter?.Name == "matchExpression");
        var pattern = call.Arguments.FirstOrDefault(argument => argument.Parameter?.Name == "pattern");
        var hasEscape = call.Arguments.Any(argument => argument.Parameter?.Name == "escapeCharacter");
        var named = IsNamed(match) && IsNamed(pattern);
        if (!named || hasEscape || !IsSubstring(pattern?.Value))
        {
            var properties = !named && !hasEscape ? ImmutableDictionary<string, string?>.Empty.Add(PersistenceDiagnosticIds.NameArguments, "true") : null;
            context.ReportDiagnostic(Diagnostic.Create(PersistenceRules.ILikeArguments, call.Syntax.GetLocation(), properties,
                "Use named 'matchExpression' and 'pattern' arguments and a $\"%{value.Trim()}%\" pattern for PostgreSQL 'ILike'."));
        }

        if (match is not null && HasNullGuard(call, match.Value, context.CancellationToken))
        {
            context.ReportDiagnostic(Diagnostic.Create(PersistenceRules.ILikeGuard, call.Syntax.GetLocation(),
                "Remove the explicit null guard for 'matchExpression' after checking SQL null semantics."));
        }
    }

    private static bool IsNamed(IArgumentOperation? argument) => argument?.Syntax is ArgumentSyntax { NameColon: not null };

    private static bool IsSubstring(IOperation? value)
    {
        return value is IInterpolatedStringOperation { Parts.Length: 3 } pattern
            && pattern.Parts[0] is IInterpolatedStringTextOperation { Text.ConstantValue.Value: "%" }
            && pattern.Parts[1] is IInterpolationOperation
            {
                Alignment: null, FormatString: null,
                Expression: IInvocationOperation { TargetMethod: { Name: "Trim", ContainingType.SpecialType: SpecialType.System_String }, Arguments.Length: 0 }
            }
            && pattern.Parts[2] is IInterpolatedStringTextOperation { Text.ConstantValue.Value: "%" };
    }

    private static bool HasNullGuard(IInvocationOperation call, IOperation match, CancellationToken cancellationToken)
    {
        if (call.SemanticModel is not { } model)
        {
            return false;
        }

        for (var expression = call.Syntax; ;)
        {
            if (expression.Parent is ParenthesizedExpressionSyntax parenthesized)
            {
                expression = parenthesized;
                continue;
            }

            if (expression.Parent is not BinaryExpressionSyntax conjunction || !conjunction.IsKind(SyntaxKind.LogicalAndExpression))
            {
                return false;
            }

            if (conjunction.Right == expression && IsGuardingConjunct(conjunction.Left, model, match, cancellationToken))
            {
                return true;
            }

            expression = conjunction;
        }
    }

    private static bool IsGuardingConjunct(ExpressionSyntax expression, SemanticModel model, IOperation match, CancellationToken cancellationToken)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
        {
            expression = parenthesized.Expression;
        }

        if (expression is BinaryExpressionSyntax conjunction && conjunction.IsKind(SyntaxKind.LogicalAndExpression))
        {
            return IsGuardingConjunct(conjunction.Left, model, match, cancellationToken)
                || IsGuardingConjunct(conjunction.Right, model, match, cancellationToken);
        }

        return model.GetOperation(expression, cancellationToken) switch
        {
            IBinaryOperation { OperatorKind: BinaryOperatorKind.NotEquals } comparison =>
                IsNull(comparison.LeftOperand) && SameReference(match, comparison.RightOperand)
                || IsNull(comparison.RightOperand) && SameReference(match, comparison.LeftOperand),
            IIsPatternOperation { Pattern: INegatedPatternOperation { Pattern: IConstantPatternOperation constant } } pattern =>
                IsNull(constant.Value) && SameReference(match, pattern.Value),
            _ => false
        };
    }

    private static bool IsNull(IOperation operation) => operation.ConstantValue is { HasValue: true, Value: null };

    private static bool SameReference(IOperation? left, IOperation? right)
    {
        return (Unwrap(left), Unwrap(right)) switch
        {
            (ILocalReferenceOperation a, ILocalReferenceOperation b) => PersistenceSymbols.Equal(a.Local, b.Local),
            (IParameterReferenceOperation a, IParameterReferenceOperation b) => PersistenceSymbols.Equal(a.Parameter, b.Parameter),
            (IPropertyReferenceOperation a, IPropertyReferenceOperation b) when a.Arguments.IsEmpty && b.Arguments.IsEmpty
                => PersistenceSymbols.Equal(a.Property, b.Property) && SameReference(a.Instance, b.Instance),
            (IFieldReferenceOperation a, IFieldReferenceOperation b)
                => PersistenceSymbols.Equal(a.Field, b.Field) && SameReference(a.Instance, b.Instance),
            (IInstanceReferenceOperation a, IInstanceReferenceOperation b) => a.ReferenceKind == b.ReferenceKind,
            (null, null) => true,
            _ => false
        };
    }

    private static IOperation? Unwrap(IOperation? operation)
    {
        while (operation is IConversionOperation { OperatorMethod: null } conversion)
        {
            operation = conversion.Operand;
        }

        return operation;
    }
}
