using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    private const string Project = "HeroMapper.ProjectTo(Query)";
    private const string Sorted = "HeroSorter.ApplySorting(" + Project + ", SortingParameters.None)";

    [Theory(DisplayName = "Read queries check the actual value on every reachable branch")]
    [InlineData(Project + ".ToArray()", "PEF021")]
    [InlineData(Sorted + ".ToArray()", "")]
    [InlineData("choice ? " + Sorted + ".ToArray() : " + Project + ".ToArray()", "PEF021")]
    [InlineData("choice ? " + Sorted + ".ToArray() : " + Sorted + ".ToArray()", "")]
    [InlineData("choice switch { true => " + Sorted + ".ToArray(), false => " + Project + ".ToArray() }", "PEF021")]
    [InlineData("new[]{new HeroReadModel()}", "PEF021,PEF022")]
    [InlineData("HeroMapper.ProjectTo(Query, false).ToArray()", "PEF021")]
    public async Task Expressions(string expression, string expected)
    {
        await AnalyzeAsync($"public HeroReadModel[] Read(bool choice) => {expression};", expected);
    }

    private static IEnumerable<string> QueryDiagnosticIds(IEnumerable<Diagnostic> diagnostics) =>
        diagnostics.Select(diagnostic => diagnostic.Id).Where(id => id is "PEF021" or "PEF022");

    private static async Task AnalyzeAsync(string method, string expected, string extra = "", bool modelAsStruct = false, bool modelAsSealed = true,
        string? modelDeclaration = null, string sourcePath = "Repository.cs", bool compile = true, bool checkOverflow = false,
        params MetadataReference[] references)
    {
        var model = modelDeclaration ?? (modelAsStruct ? "readonly record struct" : modelAsSealed ? "sealed partial record" : "partial record");
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [(sourcePath, $$"""
            using System;
            using System.Collections.Concurrent;
            using System.Collections.Generic;
            using System.Collections.ObjectModel;
            using System.Linq;
            using System.Runtime.InteropServices;
            using System.Threading;
            using System.Threading.Tasks;
            using Microsoft.EntityFrameworkCore;
            using PANiXiDA.Core.Application.Persistence;
            using PANiXiDA.Core.Application.Querying;
            using PANiXiDA.Core.Application.Querying.Pagination;
            using PANiXiDA.Core.Application.Querying.Cursor;
            using PANiXiDA.Core.Application.Querying.Sorting;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.DbContexts;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
            using PANiXiDA.Core.ResultPattern;
            namespace Sample.Game.Infrastructure;
            internal sealed class HeroReadDbModel : ReadDbModel<int>;
            internal {{model}} HeroReadModel : IReadModel;
            internal sealed class GameReadDbContext(DbContextOptions<GameReadDbContext> options)
                : ReadDbContext<GameReadDbContext>(options);
            internal sealed class HeroMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>
            {
                public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> query) => query.Select(item => new HeroReadModel());
                public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> query, bool activeOnly) =>
                    query.Where(item => !activeOnly || item.Id > 0).Select(item => new HeroReadModel());
            }
            internal sealed class HeroSorter : IReadModelSorting<HeroReadModel>
            {
                public static SortingParameters DefaultSorting => SortingParameters.None;
                public static IQueryable<HeroReadModel> ApplySorting(IQueryable<HeroReadModel> query, SortingParameters sorting) => query;
            }
            internal interface IExample : IReadRepository<int>
            {
                IAsyncEnumerable<HeroReadModel> Stream();
            }
            internal sealed partial class Adapter(GameReadDbContext context)
                : EfReadRepository<GameReadDbContext, int, HeroReadDbModel>(context){{(method.Contains("IExample.Stream", StringComparison.Ordinal) ? ", IExample" : "")}}
            {
                {{method}}
            }
            {{extra}}
            """)]).AddReferences(references);
        var options = new PersistenceWorkspace.Configuration();
        var diagnostics = await PersistenceWorkspace.AnalyzeCompilationAsync(
            compilation.WithOptions(compilation.Options.WithOverflowChecks(checkOverflow)), options, compile);
        Assert.Equal(expected, string.Join(",", QueryDiagnosticIds(diagnostics)));
    }
}
