using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private const string AsNoTrackingMember = "AsNoTracking";
    private const string AsNoTrackingWithIdentityResolutionMember = "AsNoTrackingWithIdentityResolution";
    private const string AsSingleQueryMember = "AsSingleQuery";
    private const string AsSplitQueryMember = "AsSplitQuery";
    private const string AsTrackingMember = "AsTracking";
    private const string IgnoreAutoIncludesMember = "IgnoreAutoIncludes";
    private const string IgnoreQueryFiltersMember = "IgnoreQueryFilters";
    private const string IncludeMember = "Include";
    private const string TagWithCallSiteMember = "TagWithCallSite";
    private const string TagWithMember = "TagWith";
    private const string ThenIncludeMember = "ThenInclude";
    private const string EfQueryableExtensions = "Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions";

    private static readonly HashSet<string> s_efQueryOptions = new(StringComparer.Ordinal)
    {
        AsNoTrackingMember, AsNoTrackingWithIdentityResolutionMember, AsTrackingMember, IgnoreAutoIncludesMember,
        IgnoreQueryFiltersMember, IncludeMember, ThenIncludeMember, TagWithMember, TagWithCallSiteMember
    };

    private bool IsEfAsyncAction(IMethodSymbol method) => method.Name == ForEachAsyncMember
        && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(EfQueryableExtensions));

    private bool IsEfQueryOption(IMethodSymbol method)
    {
        return (s_efQueryOptions.Contains(method.Name)
                && PersistenceSymbols.IsDefinition(method.ContainingType, module.Type(EfQueryableExtensions)))
            || (method.Name is AsSplitQueryMember or AsSingleQueryMember
                && PersistenceSymbols.IsDefinition(method.ContainingType,
                    module.Type(QueryMetadataNames.RelationalQueryableExtensions)));
    }
}
