using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Modules;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal static partial class ReadQueries
{
    internal static void Analyze(OperationAnalysisContext context, PersistenceModule module)
    {
        if (context.ContainingSymbol is not IMethodSymbol method || !IsQueryMethod(method)
            || !module.Contracts(method.ContainingType, PersistenceMetadataNames.ReadRepository).Any())
        {
            return;
        }

        var repository = module.BaseType(method.ContainingType, PersistenceMetadataNames.EfReadRepository);
        if (ResultModel(method.ReturnType, module) is not { } result || (repository is null && result.SortModel is null))
        {
            return;
        }

        var body = (IMethodBodyOperation)context.Operation;
        var tree = body.Syntax.SyntaxTree;
        if (!module.Options.Enabled(tree, PersistenceOptions.Query) || !module.Options.IsAuthorSource(tree))
        {
            return;
        }

        var (pagination, basePagination) = PaginationEvidence(method.ContainingType, repository, module, context.CancellationToken);
        var location = ((MethodDeclarationSyntax)body.Syntax).Identifier.GetLocation();
        var evaluator = new QueryValue(module, result.Model, result.SortModel, repository, pagination, basePagination);
        var target = new QueryDiagnosticTarget($"'{method.Name}'", location, context.ReportDiagnostic);
        AnalyzeBody(body, method, evaluator, result, repository, target, context.CancellationToken);
    }

    internal static void AnalyzeInherited(SymbolAnalysisContext context, PersistenceModule module)
    {
        if (context.Symbol is not INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false } owner
            || owner.BaseType is not { DeclaringSyntaxReferences.IsEmpty: false } || !module.Contracts(owner, PersistenceMetadataNames.ReadRepository).Any()
            || owner.Locations.FirstOrDefault(location => location.SourceTree is { } tree && module.Options.IsAuthorSource(tree)
                && module.Options.Enabled(tree, PersistenceOptions.Query)) is not { } ownerLocation)
        {
            return;
        }

        var token = context.CancellationToken;
        var repository = module.BaseType(owner, PersistenceMetadataNames.EfReadRepository);
        var (current, _) = PaginationEvidence(owner, repository, module, token);
        for (var type = owner.BaseType; type is not null; type = type.BaseType)
        {
            if (type.DeclaringSyntaxReferences.IsEmpty)
            {
                break;
            }

            foreach (var method in type.GetMembers().OfType<IMethodSymbol>().Where(IsQueryMethod))
            {
                AnalyzeInheritedMethod(context, module, method, owner, ownerLocation, repository, current);
            }
        }
    }

    private static void AnalyzeInheritedMethod(SymbolAnalysisContext context, PersistenceModule module, IMethodSymbol method, INamedTypeSymbol owner,
        Location ownerLocation, INamedTypeSymbol? repository, QueryGuarantees current)
    {
        var definition = method.OriginalDefinition;
        var implementation = definition.PartialImplementationPart ?? definition;
        if (ResultModel(method.ReturnType, module) is not { } result || (repository is null && result.SortModel is null)
            || implementation.DeclaringSyntaxReferences.FirstOrDefault() is not { } reference
            || !module.Compilation.ContainsSyntaxTree(reference.SyntaxTree) || !module.Options.IsAuthorSource(reference.SyntaxTree)
            || !IsExposed(owner, method.ContainingType, method, module.Compilation))
        {
            return;
        }

        var token = context.CancellationToken;
        var declaringRepository = module.BaseType(definition.ContainingType, PersistenceMetadataNames.EfReadRepository);
        if (module.Contracts(definition.ContainingType, PersistenceMetadataNames.ReadRepository).Any()
            && module.Options.Enabled(reference.SyntaxTree, PersistenceOptions.Query)
            && PersistenceSymbols.Equal(repository, declaringRepository)
            && ResultModel(definition.ReturnType, module) is { } original
            && PersistenceSymbols.Equal(original.Model, result.Model) && PersistenceSymbols.Equal(original.SortModel, result.SortModel)
            && PaginationEvidence(definition.ContainingType, declaringRepository, module, token).Current == current)
        {
            return;
        }

        var declaration = reference.GetSyntax(token);
        if (module.Compilation.GetSemanticModel(reference.SyntaxTree).GetOperation(declaration, token) is not IMethodBodyOperation body)
        {
            return;
        }

        var inheritedPagination = PaginationEvidence(method.ContainingType, repository, module, token).Base;
        var receiver = new QueryValue.RepositoryReceiver(body, owner);
        var evaluator = new QueryValue(module, result.Model, result.SortModel, repository, current, inheritedPagination, receiver)
            .WithMethodBinding(method);
        var target = new QueryDiagnosticTarget($"'{method.Name}' inherited by '{owner.Name}'", ownerLocation,
            context.ReportDiagnostic, declaration.GetLocation());
        AnalyzeBody(body, implementation, evaluator, result, repository, target, token);
    }

    private static bool IsExposed(INamedTypeSymbol owner, INamedTypeSymbol declaringBase, IMethodSymbol method, Compilation compilation)
    {
        if (!method.ExplicitInterfaceImplementations.IsEmpty)
        {
            return method.ExplicitInterfaceImplementations.Any(contract => PersistenceSymbols.Equal(owner.FindImplementationForInterfaceMember(contract), method));
        }

        for (var type = owner; !PersistenceSymbols.Equal(type, declaringBase); type = type.BaseType!)
        {
            if (type.GetMembers(method.Name).Any(member => member.DeclaredAccessibility == Accessibility.Public
                && (member is not IMethodSymbol candidate || SameSignature(candidate))))
            {
                return owner.AllInterfaces.SelectMany(contract => contract.GetMembers(method.Name)).OfType<IMethodSymbol>()
                    .Any(contract => PersistenceSymbols.Equal(owner.FindImplementationForInterfaceMember(contract), method));
            }
        }

        return true;

        bool SameSignature(IMethodSymbol candidate)
        {
            if (candidate.Arity != method.Arity || candidate.Parameters.Length != method.Parameters.Length)
            {
                return false;
            }

            var matching = candidate.IsGenericMethod ? candidate.Construct([.. method.TypeArguments]) : candidate;
            return matching.Parameters.Zip(method.Parameters, (first, second) => first.RefKind == second.RefKind
                && compilation.ClassifyCommonConversion(first.Type, second.Type).IsIdentity).All(equal => equal);
        }
    }

    private static bool IsQueryMethod(IMethodSymbol method) => method is { IsStatic: false, IsAbstract: false }
        && (method.DeclaredAccessibility == Accessibility.Public || !method.ExplicitInterfaceImplementations.IsEmpty)
        && method.MethodKind is MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation;

    private static void AnalyzeBody(IMethodBodyOperation body, IMethodSymbol method, QueryValue evaluator, (ITypeSymbol Model, ITypeSymbol? SortModel) result,
        INamedTypeSymbol? repository, QueryDiagnosticTarget target, CancellationToken token)
    {
        var graph = ControlFlowGraph.Create(body, token);
        var evidence = QueryFlow.Analyze(graph, method, evaluator, token);
        if (result.SortModel is not null && (!evidence.HasFlag(QueryGuarantees.Sorted) || !PreservesIteratorOrder(body, token)))
        {
            target.Report(PersistenceRules.QuerySorting,
                $"{target.Description} must return '{result.SortModel}' collections using the matching IReadModelSorting on every result path.");
        }

        if (repository is not null && !evidence.HasFlag(QueryGuarantees.Mapped))
        {
            target.Report(PersistenceRules.QueryMapping,
                $"{target.Description} must return '{result.Model}' using an IReadModelMapper<{repository.TypeArguments[1]}, {repository.TypeArguments[2]}, {result.Model}> on every result path.");
        }
    }

    private readonly struct QueryDiagnosticTarget(string description, Location location, Action<Diagnostic> report, Location? declaration = null)
    {
        internal string Description { get; } = description;

        internal void Report(DiagnosticDescriptor rule, string message) =>
            report(Diagnostic.Create(rule, location, declaration is null ? [] : [declaration], properties: null, message));
    }
}
