using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

internal static class ReadQueries
{
    internal static void Analyze(OperationBlockAnalysisContext context, PersistenceModule module)
    {
        if (context.OwningSymbol is not IMethodSymbol { IsStatic: false, IsAbstract: false } method
            || (method.DeclaredAccessibility != Accessibility.Public && method.ExplicitInterfaceImplementations.IsEmpty)
            || method.MethodKind is not (MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation)
            || !module.Contracts(method.ContainingType, PersistenceSymbols.ReadRepository).Any())
        {
            return;
        }

        var repository = module.BaseType(method.ContainingType, PersistenceSymbols.EfReadRepository);
        if (ResultModel(method.ReturnType, module) is not { } result || (repository is null && result.SortModel is null))
        {
            return;
        }

        foreach (var operation in context.OperationBlocks)
        {
            var tree = operation.Syntax.SyntaxTree;
            if (!module.Options.Enabled(tree, PersistenceOptions.Query) || !module.Options.IsAuthorSource(tree))
            {
                continue;
            }

            var body = operation.Parent as IMethodBodyOperation ?? operation as IMethodBodyOperation;
            if (body is null)
            {
                continue;
            }

            var graph = ControlFlowGraph.Create(body, context.CancellationToken);
            var evaluator = new QueryValue(module, result.Model, result.SortModel, repository);
            var evidence = QueryFlow.Analyze(graph, evaluator, context.CancellationToken);
            var location = method.Locations.FirstOrDefault(item => item.SourceTree == tree) ?? body.Syntax.GetLocation();
            if (result.SortModel is not null && (!evidence.HasFlag(QueryEvidence.Sorted)
                || !PreservesIteratorOrder(body, context.CancellationToken)))
            {
                context.ReportDiagnostic(Diagnostic.Create(PersistenceRules.QuerySorting, location,
                    $"'{method.Name}' must return '{result.SortModel}' collections using the matching IReadModelSorting on every result path."));
            }

            if (repository is not null && !evidence.HasFlag(QueryEvidence.Mapped))
            {
                context.ReportDiagnostic(Diagnostic.Create(PersistenceRules.QueryMapping, location,
                    $"'{method.Name}' must return '{result.Model}' using an IReadModelMapper<{repository.TypeArguments[1]}, {repository.TypeArguments[2]}, {result.Model}> on every result path."));
            }
        }
    }

    private static bool PreservesIteratorOrder(IMethodBodyOperation body, CancellationToken cancellationToken)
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

    private static (ITypeSymbol Model, ITypeSymbol? SortModel)? ResultModel(ITypeSymbol type, PersistenceModule module)
    {
        var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var collection = false;
        while (seen.Add(type))
        {
            if (IsReadModel(type, module))
            {
                return (type, collection ? type : null);
            }

            if (type is IArrayTypeSymbol array)
            {
                type = array.ElementType;
                collection = true;
                continue;
            }

            if (type is not INamedTypeSymbol named || type.SpecialType == SpecialType.System_String)
            {
                break;
            }

            if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            {
                type = named.TypeArguments[0];
                if (collection && IsReadModel(type, module))
                {
                    return (type, named);
                }

                continue;
            }

            if (IsWrapper(named, module))
            {
                type = named.TypeArguments[0];
                continue;
            }

            if (IsPage(named, module))
            {
                type = named.TypeArguments[0];
                collection = true;
                continue;
            }

            var elements = named.AllInterfaces.Prepend(named).Where(contract =>
                contract.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T
                || PersistenceSymbols.IsDefinition(contract, module.Type("System.Collections.Generic.IAsyncEnumerable`1")))
                .Select(contract => contract.TypeArguments[0]).Distinct(SymbolEqualityComparer.Default).ToArray();

            if (elements.Length != 1 || elements[0] is not ITypeSymbol element)
            {
                break;
            }

            type = element;
            collection = true;
        }

        return null;
    }

    private static bool IsReadModel(ITypeSymbol type, PersistenceModule module) =>
        PersistenceSymbols.IsDefinition(type, module.Type(PersistenceSymbols.ReadModel))
        || module.Contracts(type, PersistenceSymbols.ReadModel).Any();

    private static bool IsWrapper(INamedTypeSymbol type, PersistenceModule module) =>
        PersistenceSymbols.IsDefinition(type, module.Type("System.Threading.Tasks.Task`1"))
        || PersistenceSymbols.IsDefinition(type, module.Type("System.Threading.Tasks.ValueTask`1"))
        || PersistenceSymbols.IsDefinition(type, module.Type(PersistenceSymbols.GenericResult));

    internal static bool IsPage(INamedTypeSymbol type, PersistenceModule module) =>
        PersistenceSymbols.IsDefinition(type, module.Type(PersistenceSymbols.Pagination))
        || PersistenceSymbols.IsDefinition(type, module.Type(PersistenceSymbols.CursorPagination));
}
