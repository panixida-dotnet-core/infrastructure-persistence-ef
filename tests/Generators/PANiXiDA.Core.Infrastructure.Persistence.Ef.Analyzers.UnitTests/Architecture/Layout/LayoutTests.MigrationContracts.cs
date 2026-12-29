using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class LayoutTests
{
    [Fact(DisplayName = "All nine persistence roles are rejected once per concrete declaration in Migrations")]
    public async Task MigrationSourceContracts()
    {
        const string source = """
            using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using PANiXiDA.Core.Application.Persistence;
            using PANiXiDA.Core.Application.Querying.Sorting;
            using PANiXiDA.Core.Domain.Abstractions;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.DbContexts;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Write;
            using Sample.Game.Application.Heroes.Read.List;
            using Sample.Game.Domain;
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.List;

            internal sealed class Writer : IRepository<HeroId, Hero>
            {
                public void Add(Hero hero) { }
                public void Update(Hero hero) { }
                public void Delete(Hero hero) { }
                public Task<Hero?> GetByIdAsync(HeroId id, CancellationToken token) => throw new System.Exception();
            }

            internal abstract class BaseReader : IReadRepository<int>
            {
                public Task<bool> AnyAsync(CancellationToken token) => throw new System.Exception();
                public Task<bool> ExistsByIdAsync(int id, CancellationToken token) => throw new System.Exception();
            }

            internal sealed class Reader : BaseReader;
            internal sealed class Model : AuditableReadDbModel<int>;

            internal sealed class Mapper : IReadModelMapper<int, Model, ResultModel>
            {
                public static IQueryable<ResultModel> ProjectTo(IQueryable<Model> query) => throw new System.Exception();
            }

            internal sealed class Sorter : IReadModelSorting<ResultModel>
            {
                public static SortingParameters DefaultSorting => SortingParameters.None;
                public static IQueryable<ResultModel> ApplySorting(IQueryable<ResultModel> query, SortingParameters sorting) => query;
            }

            internal sealed class Audited : AuditableEntityConfiguration<Hero>
            {
                protected override void ConfigureEntity(EntityTypeBuilder<Hero> builder) { }
            }

            internal sealed class Plain : IEntityTypeConfiguration<Hero>
            {
                public void Configure(EntityTypeBuilder<Hero> builder) { }
            }

            internal sealed class ReadContext(DbContextOptions<ReadContext> options) : ReadDbContext<ReadContext>(options);
            internal sealed class WriteContext(DbContextOptions<WriteContext> options) : WriteDbContext<WriteContext>(options, []);
            """;
        var application = PersistenceWorkspace.CompileReference("Sample.Game.Application", """
            namespace Sample.Game.Application.Heroes.Read.List;
            public sealed record ResultModel : PANiXiDA.Core.Application.Querying.IReadModel;
            """);

        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([(MigrationSource, source)], references: [s_domain.Value, application]);

        Assert.All(diagnostics, item => Assert.Equal("PEF026", item.Id));
        Assert.Equal(["Writer", "Reader", "Model", "Mapper", "Sorter", "Audited", "Plain", "ReadContext", "WriteContext"],
            diagnostics.Select(item => source.Substring(item.Location.SourceSpan.Start, item.Location.SourceSpan.Length)));
    }
}
