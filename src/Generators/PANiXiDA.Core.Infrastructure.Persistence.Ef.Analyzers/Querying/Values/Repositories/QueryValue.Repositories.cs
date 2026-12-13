using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private const string GetByIdAsyncMember = "GetByIdAsync";
    private const string GetPagedResultAsyncMember = "GetPagedResultAsync";

    private QueryGuarantees? RepositoryInvocationEvidence(InvocationTarget call, QueryState state)
    {
        var method = call.Method;
        var type = method.ContainingType;
        var name = method.Name;
        if (PaginationSource(call) is { } pageQuery)
        {
            var effective = call.UsesBaseReceiver ? basePagination : pagination;
            return Evaluate(pageQuery, state) & effective;
        }

        if (IsRepositoryHelper(method))
        {
            return RepositoryHelperEvidence(call, state);
        }

        if (name == PersistenceMemberNames.ApplySorting && MatchesSorter(type, method))
        {
            return QueryGuarantees.Sorted | InputEvidence(call.Source, state);
        }

        return IsMapperProjection(method) ? QueryGuarantees.Mapped : null;
    }

    private QueryGuarantees RepositoryHelperEvidence(InvocationTarget call, QueryState state)
    {
        var method = call.Method;
        var name = method.Name;
        if (name == GetByIdAsyncMember && HasUnmappedDefault(method.TypeArguments[0]))
        {
            return QueryGuarantees.None;
        }

        QueryGuarantees mapping;
        if (name == GetPagedResultAsyncMember && method.Arity == 2)
        {
            mapping = Evaluate(call.Argument(0), state) & QueryGuarantees.Mapped;
        }
        else
        {
            mapping = MatchesMapper(method.TypeArguments[1]) ? QueryGuarantees.Mapped : QueryGuarantees.None;
        }

        if (name == GetPagedResultAsyncMember)
        {
            var sorter = method.TypeArguments[method.Arity - 1];
            var sorting = MatchesSorter(sorter) ? QueryGuarantees.Sorted : QueryGuarantees.None;
            return (mapping | sorting) & pagination;
        }

        return mapping;
    }

    private IOperation? PaginationSource(InvocationTarget call) =>
        IsPaginationMethod(call.Method, repository) ? call.Argument(0) : null;

    internal static bool IsPaginationMethod(IMethodSymbol method, INamedTypeSymbol? repository)
    {
        if (repository is null || method is not { Name: PersistenceMemberNames.ApplyPagination, Arity: 1, Parameters.Length: 2 })
        {
            return false;
        }

        method = method.OriginalDefinition;
        while (method.OverriddenMethod is { } parent)
        {
            method = parent.OriginalDefinition;
        }

        return PersistenceSymbols.Equal(method.ContainingType.OriginalDefinition, repository.OriginalDefinition);
    }

    private bool IsRepositoryHelper(IMethodSymbol method)
    {
        if (repository is null || method.Name is not (GetByIdAsyncMember or GetPagedResultAsyncMember)
            || (method.Arity != 2 && (method.Name != GetPagedResultAsyncMember || method.Arity != 3))
            || !TypesEqual(method.TypeArguments[0], model))
        {
            return false;
        }

        return TypesEqual(method.ContainingType, repository);
    }

    internal bool IsMapperProjection(IMethodSymbol method) =>
        method.MethodKind == MethodKind.Ordinary
        && !method.ContainingType.IsStatic
        && MatchesMapper(method.ContainingType)
        && ReadQueries.ResultModel(ResolveBoundType(method.ReturnType), module) is { } result
        && TypesEqual(result.Model, model);

    private bool MatchesMapper(ITypeSymbol mapper, IMethodSymbol? method = null)
    {
        return repository is not null && Matches(mapper, PersistenceMetadataNames.Mapper, method, contract =>
            TypesEqual(contract.TypeArguments[0], repository.TypeArguments[1])
            && TypesEqual(contract.TypeArguments[1], repository.TypeArguments[2])
            && TypesEqual(contract.TypeArguments[2], model));
    }

    private bool MatchesSorter(ITypeSymbol sorter, IMethodSymbol? method = null) =>
        Matches(sorter, PersistenceMetadataNames.Sorting, method, contract =>
            TypesEqual(contract.TypeArguments[0], sortModel ?? model));

    private bool Matches(ITypeSymbol type, string metadataName, IMethodSymbol? method, Func<INamedTypeSymbol, bool> arguments)
    {
        type = ResolveTypeParameter(type);
        var definition = module.Type(metadataName);
        var visited = new HashSet<ITypeParameterSymbol>(SymbolEqualityComparer.Default);

        return Contracts(type).Any(contract => arguments(contract) && (method is null || PersistenceSymbols.Equal(contract, type)
            || contract.GetMembers(method.Name).Any(member => PersistenceSymbols.Equal(
                type.FindImplementationForInterfaceMember(member), method))));

        IEnumerable<INamedTypeSymbol> Contracts(ITypeSymbol candidate)
        {
            candidate = ResolveTypeParameter(candidate);
            if (candidate is ITypeParameterSymbol parameter)
            {
                return visited.Add(parameter) ? parameter.ConstraintTypes.SelectMany(Contracts) : [];
            }

            var implemented = PersistenceSymbols.Contracts(candidate, definition);
            return PersistenceSymbols.IsDefinition(candidate, definition)
                ? implemented.Prepend((INamedTypeSymbol)candidate) : implemented;
        }
    }

    internal readonly struct RepositoryReceiver(IOperation origin, INamedTypeSymbol type)
    {
        internal IOperation Origin { get; } = origin;
        internal INamedTypeSymbol Type { get; } = type;
    }
}
