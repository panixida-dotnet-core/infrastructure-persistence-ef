using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class LayoutTests
{
    [Theory(DisplayName = "Repository names preserve irregular plurals and layout checks the project-relative path")]
    [InlineData("Child", "Children", "ChildrenRepository", "Children", true, "")]
    [InlineData("Hero", "Heroes", "HeroRepository", "Hero", false, "PEF001,PEF003,PEF018")]
    [InlineData("Hero", "Heroes", "HeroesRepository", "Hero", true, "PEF003")]
    public async Task Repositories(string aggregate, string feature, string name, string folder, bool seal, string expected)
    {
        var source = $$"""
            using System.Threading;
            using System.Threading.Tasks;
            using PANiXiDA.Core.Domain.Abstractions;
            using Sample.Game.Domain;
            namespace Sample.Game.Infrastructure.Persistence.Features.{{feature}}.Write;
            internal {{(seal ? "sealed" : "")}} class {{name}} : IRepository<HeroId, {{aggregate}}>
            {
                public void Add({{aggregate}} entity) { }
                public void Update({{aggregate}} entity) { }
                public void Delete({{aggregate}} entity) { }
                public Task<{{aggregate}}?> GetByIdAsync(HeroId id, CancellationToken ct) => throw new System.Exception();
            }
            """;
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [($"Persistence/Features/{folder}/Write/{name}.cs", source)], ["layout"], references: s_domain.Value);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Fact(DisplayName = "A type implementing both repository contracts receives a write-name diagnostic without a rename")]
    public async Task CombinedRepositoryName()
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [("Persistence/Features/Heroes/Write/HybridRepository.cs", """
                using System.Threading;
                using System.Threading.Tasks;
                using PANiXiDA.Core.Application.Persistence;
                using PANiXiDA.Core.Domain.Abstractions;
                using Sample.Game.Domain;
                namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
                internal sealed class HybridRepository : IRepository<HeroId, Hero>, IReadRepository<HeroId>
                {
                    public void Add(Hero entity) { }
                    public void Update(Hero entity) { }
                    public void Delete(Hero entity) { }
                    public Task<Hero?> GetByIdAsync(HeroId id, CancellationToken ct) => Task.FromResult<Hero?>(null);
                    public Task<bool> ExistsByIdAsync(HeroId id, CancellationToken ct) => Task.FromResult(false);
                    public Task<bool> AnyAsync(CancellationToken ct) => Task.FromResult(false);
                }
                """)], ["layout"], references: s_domain.Value);
        var name = Assert.Single(diagnostics, diagnostic => diagnostic.Id == "PEF001");
        Assert.Equal("PEf", name.Descriptor.Category);

        Assert.Empty(name.Properties);
    }

    [Fact(DisplayName = "Different write contracts on one implementation produce semantically ambiguous rename diagnostics")]
    public async Task MultipleWriteContracts()
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [("Persistence/Features/Heroes/Write/CompositeRepository.cs", """
                using System.Threading;
                using System.Threading.Tasks;
                using PANiXiDA.Core.Domain.Abstractions;
                using Sample.Game.Domain;
                namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
                internal sealed class CompositeRepository : IRepository<HeroId, Hero>, IRepository<HeroId, Child>
                {
                    public void Add(Hero entity) { }
                    public void Update(Hero entity) { }
                    public void Delete(Hero entity) { }
                    public void Add(Child entity) { }
                    public void Update(Child entity) { }
                    public void Delete(Child entity) { }
                    Task<Hero?> IRepository<HeroId, Hero>.GetByIdAsync(HeroId id, CancellationToken ct) => Task.FromResult<Hero?>(null);
                    Task<Child?> IRepository<HeroId, Child>.GetByIdAsync(HeroId id, CancellationToken ct) => Task.FromResult<Child?>(null);
                }
                """)], ["layout"], references: s_domain.Value);
        var names = diagnostics.Where(diagnostic => diagnostic.Id == "PEF001").ToArray();

        Assert.Equal(2, names.Length);
        Assert.All(names, diagnostic => Assert.Empty(diagnostic.Properties));
    }

    [Theory(DisplayName = "Read adapter names follow the sibling domain and closed repository contract")]
    [InlineData("HeroesReadRepository", "Heroes", "IHeroesReadRepository", true, "")]
    [InlineData("LegacyReadRepository", "Heroes", "IHeroesReadRepository", true, "PEF002")]
    [InlineData("HeroesReadRepository", "Characters", "IHeroesReadRepository", true, "PEF004")]
    [InlineData("HeroesReadRepository", "Heroes", "IReadRepository", true, "PEF002")]
    [InlineData("HeroesReadRepository", "Heroes", "IReadRepository", false, "")]
    public async Task ReadRepository(string typeName, string feature, string contract, bool domain, string expected)
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [($"Persistence/Features/{feature}/Read/{typeName}.cs", $$"""
                using System.Threading;
                using System.Threading.Tasks;
                using PANiXiDA.Core.Application.Persistence;
                namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read;
                internal interface IHeroesReadRepository<T> : IReadRepository<T> where T : struct;
                internal sealed class {{typeName}} : {{contract}}<int>
                {
                    public Task<bool> AnyAsync(CancellationToken token) => Task.FromResult(false);
                    public Task<bool> ExistsByIdAsync(int id, CancellationToken token) => Task.FromResult(false);
                }
                """)], ["layout"], references: domain ? [s_domain.Value] : []);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Theory(DisplayName = "The database model identifies the aggregate of an EF read repository")]
    [InlineData("HeroReadDbModel", "", "")]
    [InlineData("Hero", "PEF009", "")]
    [InlineData("RenamedDbModel", "PEF009", "PEF002")]
    public async Task RepositoryDatabaseFeature(string type, string suffix, string adapter)
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [("Persistence/Features/Heroes/Read/HeroesReadRepository.cs", $$"""
                using Microsoft.EntityFrameworkCore;
                using Sample.Game.Infrastructure.Persistence.Core;
                using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read;
                using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
                namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read;
                internal sealed class {{type}} : ReadDbModel<int>;
                internal sealed class HeroesReadRepository(GameReadDbContext context)
                    : EfReadRepository<GameReadDbContext, int, {{type}}>(context);
                """),
             ("Persistence/Core/GameReadDbContext.cs", """
                using Microsoft.EntityFrameworkCore;
                using PANiXiDA.Core.Infrastructure.Persistence.Ef.DbContexts;
                namespace Sample.Game.Infrastructure.Persistence.Core;
                internal sealed class GameReadDbContext(DbContextOptions<GameReadDbContext> options)
                    : ReadDbContext<GameReadDbContext>(options);
                """)], ["layout"], references: s_domain.Value);
        Assert.Equal(adapter, string.Join(",", diagnostics.Where(diagnostic => diagnostic.Id is "PEF002" or "PEF004").Select(diagnostic => diagnostic.Id)));
        Assert.Equal(suffix, string.Join(",", diagnostics.Where(diagnostic => diagnostic.Id == "PEF009").Select(diagnostic => diagnostic.Id)));
    }
}
