using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Diagnostics;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.PostgreSql;

internal static class ILikeConventions
{
    private const string Wildcard = "%";

    internal static void Analyze(OperationAnalysisContext context, PersistenceOptions options)
    {
        var call = (IInvocationOperation)context.Operation;
        var method = call.TargetMethod.ReducedFrom ?? call.TargetMethod;
        if (method.Name != PersistenceMemberNames.ILike || !PersistenceSymbols.IsNpgsqlFunctions(method.ContainingType)
            || !options.IsAuthorSource(call.Syntax.SyntaxTree))
        {
            return;
        }

        var match = call.Arguments.First(argument => argument.Parameter!.Name == PersistenceMemberNames.MatchExpressionParameter);
        var pattern = call.Arguments.First(argument => argument.Parameter!.Name == PersistenceMemberNames.PatternParameter);
        var isSubstringOverload = method.Parameters.Length == 3;
        var named = IsNamed(match) && IsNamed(pattern);
        if (!isSubstringOverload || !named || match.Syntax.SpanStart > pattern.Syntax.SpanStart || !IsSubstring(pattern.Value))
        {
            var properties = isSubstringOverload && !named
                ? ImmutableDictionary<string, string?>.Empty.Add(PersistenceDiagnosticProperties.NameArguments, PersistenceDiagnosticProperties.Enabled) : null;
            context.ReportDiagnostic(Diagnostic.Create(PersistenceRules.ILikeArguments, call.Syntax.GetLocation(), properties,
                "Specify 'matchExpression' before 'pattern' by name and use a $\"%{value.Trim()}%\" pattern for PostgreSQL 'ILike'."));
        }

        if (HasNullGuard(call.Syntax, match.Value, call.SemanticModel!, context.CancellationToken))
        {
            context.ReportDiagnostic(Diagnostic.Create(PersistenceRules.ILikeGuard, call.Syntax.GetLocation(),
                "Remove the explicit null guard for 'matchExpression' after checking SQL null semantics."));
        }
    }

    private static bool IsNamed(IArgumentOperation argument) => ((ArgumentSyntax)argument.Syntax).NameColon is not null;

    private static bool IsSubstring(IOperation? value)
    {
        return value is IInterpolatedStringOperation { Parts.Length: 3 } pattern
            && pattern.Parts[0] is IInterpolatedStringTextOperation { Text.ConstantValue.Value: Wildcard }
            && pattern.Parts[1] is IInterpolationOperation
            {
                Alignment: null, FormatString: null,
                Expression: IInvocationOperation { TargetMethod: { Name: nameof(string.Trim), ContainingType.SpecialType: SpecialType.System_String }, Arguments.Length: 0 }
            }
            && pattern.Parts[2] is IInterpolatedStringTextOperation { Text.ConstantValue.Value: Wildcard };
    }

    private static bool HasNullGuard(SyntaxNode expression, IOperation match, SemanticModel model, CancellationToken cancellationToken)
    {
        while (true)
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

            var sibling = conjunction.Right == expression ? conjunction.Left : conjunction.Right;
            if (IsGuardingConjunct(sibling, model, match, cancellationToken))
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
                PersistenceOperations.IsNullConstant(comparison.LeftOperand) && SameReference(match, comparison.RightOperand)
                || PersistenceOperations.IsNullConstant(comparison.RightOperand) && SameReference(match, comparison.LeftOperand),
            IIsPatternOperation { Pattern: INegatedPatternOperation { Pattern: IConstantPatternOperation constant } } pattern =>
                PersistenceOperations.IsNullConstant(constant.Value) && SameReference(match, pattern.Value),
            _ => false
        };
    }

    private static bool SameReference(IOperation? left, IOperation? right)
    {
        left = PersistenceOperations.UnwrapBuiltInConversions(left);
        right = PersistenceOperations.UnwrapBuiltInConversions(right);
        if (left?.Kind != right?.Kind)
        {
            return false;
        }

        return left switch
        {
            null => true,
            ILocalReferenceOperation local => PersistenceSymbols.Equal(local.Local, ((ILocalReferenceOperation)right!).Local),
            IParameterReferenceOperation parameter => PersistenceSymbols.Equal(parameter.Parameter, ((IParameterReferenceOperation)right!).Parameter),
            IPropertyReferenceOperation property => SameProperty(property, (IPropertyReferenceOperation)right!),
            IFieldReferenceOperation field => SameField(field, (IFieldReferenceOperation)right!),
            IInstanceReferenceOperation instance => instance.ReferenceKind == ((IInstanceReferenceOperation)right!).ReferenceKind,
            _ => false
        };
    }

    private static bool SameProperty(IPropertyReferenceOperation left, IPropertyReferenceOperation right) =>
        left.Property.Parameters.IsEmpty && PersistenceSymbols.Equal(left.Property, right.Property)
        && SameReference(left.Instance, right.Instance);

    private static bool SameField(IFieldReferenceOperation left, IFieldReferenceOperation right) =>
        PersistenceSymbols.Equal(left.Field, right.Field) && SameReference(left.Instance, right.Instance);
}
