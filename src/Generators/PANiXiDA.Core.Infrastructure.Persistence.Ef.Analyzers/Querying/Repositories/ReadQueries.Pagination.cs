using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Modules;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal static partial class ReadQueries
{
    private static (QueryGuarantees Current, QueryGuarantees Base) PaginationEvidence(INamedTypeSymbol owner, INamedTypeSymbol? repository,
        PersistenceModule module, CancellationToken cancellationToken)
    {
        for (INamedTypeSymbol? type = owner; repository is not null && type is not null && !PersistenceSymbols.Equal(type, repository); type = type.BaseType)
        {
            var method = type.GetMembers(PersistenceMemberNames.ApplyPagination).OfType<IMethodSymbol>()
                .FirstOrDefault(candidate => candidate.IsOverride && QueryValue.IsPaginationMethod(candidate, repository));
            if (method is not null)
            {
                var (current, inherited) = AnalyzePagination(method, repository, module, cancellationToken);
                return (current, PersistenceSymbols.Equal(type, owner) ? inherited : current);
            }
        }

        return (QueryGuarantees.Both, QueryGuarantees.Both);
    }

    private static (QueryGuarantees Current, QueryGuarantees Base) AnalyzePagination(IMethodSymbol method, INamedTypeSymbol repository,
        PersistenceModule module, CancellationToken cancellationToken)
    {
        if (method.OverriddenMethod is not { } parent)
        {
            return (QueryGuarantees.Both, QueryGuarantees.Both);
        }

        var (inherited, _) = AnalyzePagination(parent, repository, module, cancellationToken);
        var definition = method.OriginalDefinition;
        var symbol = definition.PartialImplementationPart ?? definition;
        var syntax = symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken);
        if (syntax is not MethodDeclarationSyntax declaration || !module.Compilation.ContainsSyntaxTree(declaration.SyntaxTree))
        {
            return (QueryGuarantees.None, inherited);
        }

        var semantic = module.Compilation.GetSemanticModel(declaration.SyntaxTree);
        if (semantic.GetOperation(declaration, cancellationToken) is not IMethodBodyOperation body)
        {
            return (QueryGuarantees.None, inherited);
        }

        var graph = ControlFlowGraph.Create(body, cancellationToken);
        var model = symbol.TypeParameters[0];
        var evaluator = new QueryValue(module, model, model, repository, QueryGuarantees.None, inherited);
        var initial = new QueryState();
        initial.Assign(symbol.Parameters[0], QueryGuarantees.Both, []);
        return (QueryFlow.Analyze(graph, symbol, evaluator, cancellationToken, initial), inherited);
    }

    internal static bool PreservesIteratorOrder(IOperation body, CancellationToken cancellationToken)
    {
        var syntax = body.Syntax;
        var yields = syntax.DescendantNodes(node => node == syntax
                || node is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
            .OfType<YieldStatementSyntax>().Where(statement => statement.IsKind(SyntaxKind.YieldReturnStatement)).ToArray();
        if (yields.Length == 0)
        {
            return true;
        }

        if (body.SemanticModel is not { } model
            || yields[0].FirstAncestorOrSelf<CommonForEachStatementSyntax>() is not ForEachStatementSyntax loop
            || loop.Ancestors().Any(node => node is CommonForEachStatementSyntax or ForStatementSyntax or WhileStatementSyntax or DoStatementSyntax)
            || model.GetDeclaredSymbol(loop, cancellationToken) is not { } item)
        {
            return false;
        }

        return yields.All(statement =>
            statement.FirstAncestorOrSelf<CommonForEachStatementSyntax>() == loop
            && statement.Expression is { } expression
            && PersistenceSymbols.Equal(model.GetSymbolInfo(expression, cancellationToken).Symbol, item));
    }

    internal static bool IsPage(INamedTypeSymbol type, PersistenceModule module) =>
        PersistenceSymbols.IsDefinition(type, module.Type(PersistenceMetadataNames.Pagination))
        || PersistenceSymbols.IsDefinition(type, module.Type(PersistenceMetadataNames.CursorPagination));
}
