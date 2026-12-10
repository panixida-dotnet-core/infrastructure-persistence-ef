using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;


namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed class LayoutTests
{
    private static readonly Lazy<Microsoft.CodeAnalysis.MetadataReference> s_domain = new(() =>
        PersistenceWorkspace.CompileReference("Sample.Game.Domain", """
            using PANiXiDA.Core.Domain.AggregateRoots;
            using PANiXiDA.Core.Domain.Identifiers;
            namespace Sample.Game.Domain;
            public readonly record struct HeroId(System.Guid Value) : IStronglyTypedId;
            public sealed class Hero() : AggregateRoot<HeroId>(default);
            public sealed class Child() : AggregateRoot<HeroId>(default);
            public static class HeroName { public const int MaxLength = 40; }
            public static class Historical
            {
                public abstract class Hero() : AggregateRoot<HeroId>(default);
            }
            """));

    [Theory(DisplayName = "Opt-in rules can analyze compilations without the optional persistence assemblies")]
    [InlineData("Sample.Game.Infrastructure")]
    [InlineData("Sample.Infrastructure")]
    [InlineData(null)]
    public async Task MissingOptionalAssemblies(string? assembly)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var initial = PersistenceWorkspace.Create(assembly, [("Other.cs", "internal class Other { public int Value => 1; }")]);
        var references = initial.References.Where(reference => reference.Display is { } path && IsOptionalPersistenceAssembly(Path.GetFileName(path)));
        var compilation = initial.RemoveReferences(references);
        var configuration = new PersistenceWorkspace.Configuration(["layout", "ef_mapping", "query", "ilike"]);
        var analyzers = compilation.WithAnalyzers([new PersistenceArchitectureAnalyzer(), new PersistenceMigrationAnalyzer()],
            new AnalyzerOptions([], configuration));

        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        Assert.Empty(await analyzers.GetAnalyzerDiagnosticsAsync(cancellation));

        static bool IsOptionalPersistenceAssembly(string name) => name.StartsWith("PANiXiDA.", StringComparison.Ordinal)
            || name.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal) || name.StartsWith("Npgsql", StringComparison.Ordinal);
    }

    [Fact(DisplayName = "Navigation checking leaves cross-module lookalikes outside the sibling domain")]
    public async Task MissingSiblingDomain()
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Child.cs", """
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
            namespace Sample.Game.Infrastructure;
            internal sealed class ChildReadDbModel : ReadDbModel<int>
            {
                public int HeroId { get; init; }
            }
            """)], ["ef_mapping"]);
        Assert.Empty(diagnostics);
    }

    [Theory(DisplayName = "Repository names preserve irregular plurals and layout checks the project-relative path")]
    [InlineData("Child", "Children", "ChildrenRepository", "Children", true, "")]
    [InlineData("Hero", "Heroes", "HeroRepository", "Hero", false, "PEFPERSISTENCE001,PEFPERSISTENCE003,PEFPERSISTENCE018")]
    [InlineData("Hero", "Heroes", "HeroesRepository", "Hero", true, "PEFPERSISTENCE003")]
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
        var name = Assert.Single(diagnostics, diagnostic => diagnostic.Id == "PEFPERSISTENCE001");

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
        var names = diagnostics.Where(diagnostic => diagnostic.Id == "PEFPERSISTENCE001").ToArray();

        Assert.Equal(2, names.Length);
        Assert.All(names, diagnostic => Assert.Empty(diagnostic.Properties));
    }

    [Theory(DisplayName = "Read adapter names follow the sibling domain and closed repository contract")]
    [InlineData("HeroesReadRepository", "Heroes", "IHeroesReadRepository", true, "")]
    [InlineData("LegacyReadRepository", "Heroes", "IHeroesReadRepository", true, "PEFPERSISTENCE002")]
    [InlineData("HeroesReadRepository", "Characters", "IHeroesReadRepository", true, "PEFPERSISTENCE004")]
    [InlineData("HeroesReadRepository", "Heroes", "IReadRepository", true, "PEFPERSISTENCE002")]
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
    [InlineData("Hero", "PEFPERSISTENCE009", "")]
    [InlineData("RenamedDbModel", "PEFPERSISTENCE009", "PEFPERSISTENCE002")]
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
        Assert.Equal(adapter, string.Join(",", diagnostics.Where(diagnostic => diagnostic.Id is "PEFPERSISTENCE002" or "PEFPERSISTENCE004").Select(diagnostic => diagnostic.Id)));
        Assert.Equal(suffix, string.Join(",", diagnostics.Where(diagnostic => diagnostic.Id == "PEFPERSISTENCE009").Select(diagnostic => diagnostic.Id)));
    }

    [Theory(DisplayName = "DbContext class names and namespaces are checked against the project module")]
    [InlineData("GameReadDbContext", "Read", "Persistence/Core", "Persistence.Core", "")]
    [InlineData("OldReadDbContext", "Read", "Persistence/Core", "Persistence.Core", "PEFPERSISTENCE015")]
    [InlineData("GameWriteDbContext", "Write", "Persistence", "Persistence.Core", "PEFPERSISTENCE016")]
    [InlineData("GameWriteDbContext", "Write", "Persistence/Core", "Persistence.Setup", "PEFPERSISTENCE016")]
    public async Task Contexts(string typeName, string mode, string folder, string @namespace, string expected)
    {
        var interceptors = mode == "Write" ? ", System.Collections.Generic.IEnumerable<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor> interceptors" : "";
        var arguments = mode == "Write" ? "options, interceptors" : "options";
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [($"{folder}/{typeName}.cs", $$"""
                using Microsoft.EntityFrameworkCore;
                using PANiXiDA.Core.Infrastructure.Persistence.Ef.DbContexts;
                namespace Sample.Game.Infrastructure.{{@namespace}};
                internal sealed class {{typeName}}(DbContextOptions<{{typeName}}> options{{interceptors}})
                    : {{mode}}DbContext<{{typeName}}>({{arguments}});
                """)], ["layout"]);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Theory(DisplayName = "Auditable and plain entity configurations have distinct diagnostics")]
    [InlineData(true, "Outside/Config.cs", "PEFPERSISTENCE011,PEFPERSISTENCE013")]
    [InlineData(false, "Outside/Config.cs", "PEFPERSISTENCE012,PEFPERSISTENCE014")]
    [InlineData(true, "Persistence/Features/Heroes/Write/Config.cs", "PEFPERSISTENCE013")]
    [InlineData(true, "Persistence/Features/Children/Write/Config.cs", "PEFPERSISTENCE011,PEFPERSISTENCE013")]
    [InlineData(false, "Persistence/Features/Children/Write/Config.cs", "PEFPERSISTENCE012,PEFPERSISTENCE014")]
    [InlineData(false, "Outside/Config.Designer.cs", "")]
    public async Task ConfigurationPlacement(bool auditable, string path, string expected)
    {
        var contract = auditable ? "AuditableEntityConfiguration<Hero>" : "IEntityTypeConfiguration<Hero>";
        var method = auditable ? "protected override void ConfigureEntity" : "public void Configure";
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([(path, $$"""
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Write;
            using Sample.Game.Domain;
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
            internal sealed class Config : {{contract}}
            {
                {{method}}(EntityTypeBuilder<Hero> builder) => builder.ToTable("heroes");
            }
            """)], ["layout", "ef_mapping"], references: s_domain.Value);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Fact(DisplayName = "Read database model suffix and unresolved local references are diagnosed independently")]
    public async Task ReadDatabaseModelNaming()
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Model.cs", """
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
            namespace Sample.Game.Infrastructure;
            internal sealed class LegacyChild : AuditableReadDbModel<int>
            {
                public int HeroId { get; init; }
            }
            """)], ["layout", "ef_mapping"], references: s_domain.Value);
        Assert.Equal(["PEFPERSISTENCE009", "PEFPERSISTENCE010", "PEFPERSISTENCE020"], diagnostics.Select(diagnostic => diagnostic.Id));
    }

    [Theory(DisplayName = "Aggregate location matches a single directory and namespace pair")]
    [InlineData("Heroes", "Heroes", true, "")]
    [InlineData("Children", "Heroes", true, "PEFPERSISTENCE010")]
    [InlineData("Heroes", "Children", true, "PEFPERSISTENCE010")]
    [InlineData("Children", "Children", true, "")]
    [InlineData("Children", "Heroes", false, "")]
    [InlineData("Children", "Unrecognized", false, "PEFPERSISTENCE010")]
    public async Task AggregateLocationPair(string folder, string featureNamespace, bool projectDirectory, string expected)
    {
        var options = new PersistenceWorkspace.Configuration(["layout"], includeProjectDirectory: projectDirectory);
        var diagnostics = await PersistenceWorkspace.AnalyzeConfiguredAsync(
            [($"Persistence/Features/{folder}/Read/DbModels/ItemReadDbModel.cs", $$"""
                using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
                namespace Sample.Game.Infrastructure.Persistence.Features.{{featureNamespace}}.Read.DbModels;
                internal sealed class ItemReadDbModel : AuditableReadDbModel<int>;
                """)], options, references: s_domain.Value);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Fact(DisplayName = "A non-module project and an opt-out module do not enforce persistence layout")]
    public async Task OptInAndModuleScope()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.DbContexts;
            internal sealed class NotNamedForModule(DbContextOptions<NotNamedForModule> options)
                : ReadDbContext<NotNamedForModule>(options);
            """;
        Assert.Empty(await PersistenceWorkspace.AnalyzeAsync([("Outside.cs", source)], ["layout"], "Sample.Game.Worker"));
        Assert.Empty(await PersistenceWorkspace.AnalyzeAsync([("Outside.cs", source)], []));
    }

    [Fact(DisplayName = "Namespace checking remains available without project directory metadata")]
    public async Task MetadataOnlyLayout()
    {
        const string source = """
            using Microsoft.EntityFrameworkCore;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.DbContexts;
            namespace Sample.Game.Infrastructure.Persistence.Core;
            internal sealed class GameReadDbContext(DbContextOptions<GameReadDbContext> options)
                : ReadDbContext<GameReadDbContext>(options);
            """;
        var files = new[] { ("/workspace/linked/GameReadDbContext.cs", source) };
        var withProjectRoot = await PersistenceWorkspace.AnalyzeAsync(files, ["layout"]);
        Assert.Equal(["PEFPERSISTENCE015"], withProjectRoot.Select(diagnostic => diagnostic.Id));

        var metadataOnly = new PersistenceWorkspace.Configuration(["layout"], includeProjectDirectory: false);
        Assert.Empty(await PersistenceWorkspace.AnalyzeConfiguredAsync(files, metadataOnly));
    }

    [Fact(DisplayName = "A source-specific option overrides the global convention group")]
    public async Task OptionOverride()
    {
        var options = new PersistenceWorkspace.Configuration(["layout"], forSource: new Dictionary<string, string>
        {
            ["panixida_ef.layout"] = "false"
        });
        var diagnostics = await PersistenceWorkspace.AnalyzeConfiguredAsync([("Context.cs", """
            using Microsoft.EntityFrameworkCore;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.DbContexts;
            internal sealed class Incorrect(DbContextOptions<Incorrect> options) : ReadDbContext<Incorrect>(options);
            """)], options);
        Assert.Empty(diagnostics);
    }

    [Theory(DisplayName = "Migration placement checks generated source and snapshots")]
    [InlineData("Persistence/Core/Migrations", true, "")]
    [InlineData("Obsolete/Migrations", true, "PEFPERSISTENCE017,PEFPERSISTENCE017")]
    [InlineData("Obsolete/Migrations", false, "")]
    [InlineData("obj/Persistence/Migrations", true, "")]
    [InlineData("bin/Persistence/Migrations", true, "")]
    public async Task Migrations(string directory, bool enabled, string expected)
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [
                ($"{directory}/OldMigration.Designer.cs", """
                    // <auto-generated />
                    using Microsoft.EntityFrameworkCore.Migrations;
                    namespace Sample.Game.Infrastructure.Persistence.Core.Migrations;
                    internal sealed class OldMigration : Migration
                    {
                        protected override void Up(MigrationBuilder builder) { }
                    }
                    """),
                ($"{directory}/ContextModelSnapshot.cs", """
                    using Microsoft.EntityFrameworkCore;
                    using Microsoft.EntityFrameworkCore.Infrastructure;
                    namespace Sample.Game.Infrastructure.Persistence.Core.Migrations;
                    internal sealed class ContextModelSnapshot : ModelSnapshot
                    {
                        protected override void BuildModel(ModelBuilder builder) { }
                    }
                    """)
            ], enabled ? ["layout"] : []);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Theory(DisplayName = "A common Application model uses Read Common and sorters require a colocated matching mapper")]
    [InlineData("Common", false, "")]
    [InlineData("Common", true, "PEFPERSISTENCE008")]
    [InlineData("Details", false, "PEFPERSISTENCE007,PEFPERSISTENCE007")]
    public async Task Components(string folder, bool wrongMapper, string expected)
    {
        var application = PersistenceWorkspace.CompileReference("Sample.Game.Application", """
            namespace Sample.Game.Application.Heroes.Common.ReadModels;
            public sealed record HeroReadModel : PANiXiDA.Core.Application.Querying.IReadModel;
            public sealed record OtherReadModel : PANiXiDA.Core.Application.Querying.IReadModel;
            """);
        var mapperModel = wrongMapper ? "OtherReadModel" : "HeroReadModel";
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [
                ($"Persistence/Features/Heroes/Read/{folder}/{mapperModel}Mapper.cs", $$"""
                    using System.Linq;
                    using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
                    using Sample.Game.Application.Heroes.Common.ReadModels;
                    namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.{{folder}};
                    internal sealed class HeroReadDbModel : PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models.ReadDbModel<int>;
                    internal sealed class {{mapperModel}}Mapper : IReadModelMapper<int, HeroReadDbModel, {{mapperModel}}>
                    {
                        public static IQueryable<{{mapperModel}}> ProjectTo(IQueryable<HeroReadDbModel> query) => throw new System.Exception();
                    }
                    """),
                ($"Persistence/Features/Heroes/Read/{folder}/HeroReadModelSorting.cs", $$"""
                    using System.Linq;
                    using PANiXiDA.Core.Application.Querying.Sorting;
                    using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;
                    using Sample.Game.Application.Heroes.Common.ReadModels;
                    namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.{{folder}};
                    internal sealed class HeroReadModelSorting : IReadModelSorting<HeroReadModel>
                    {
                        public static SortingParameters DefaultSorting => SortingParameters.None;
                        public static IQueryable<HeroReadModel> ApplySorting(IQueryable<HeroReadModel> query, SortingParameters sorting) => query;
                    }
                    """)
            ], ["layout"], references: [application, s_domain.Value]);
        Assert.Equal(expected, string.Join(",", diagnostics.Where(diagnostic => diagnostic.Id != "PEFPERSISTENCE010").Select(diagnostic => diagnostic.Id)));
        Assert.Single(diagnostics, diagnostic => diagnostic.Id == "PEFPERSISTENCE010");
    }

    [Theory(DisplayName = "A partial sorter shares its mapper directory if any declaration is colocated")]
    [InlineData("Details", 0)]
    [InlineData("Elsewhere", 1)]
    public async Task PartialSorterColocation(string mapperFolder, int expected)
    {
        var application = PersistenceWorkspace.CompileReference("Sample.Game.Application", """
            namespace Sample.Game.Application.Heroes.Read.Details;
            public sealed record HeroReadModel : PANiXiDA.Core.Application.Querying.IReadModel;
            """);
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [
                ($"Persistence/Features/Heroes/Read/{mapperFolder}/HeroReadModelMapper.cs", """
                    using System.Linq;
                    using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
                    using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
                    using Sample.Game.Application.Heroes.Read.Details;
                    namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.Details;
                    internal sealed class HeroReadDbModel : ReadDbModel<int>;
                    internal sealed class HeroReadModelMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>
                    {
                        public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> query) => throw new System.Exception();
                    }
                    """),
                ("Persistence/Features/Heroes/Read/Details/HeroReadModelSorting.cs", """
                    using System.Linq;
                    using PANiXiDA.Core.Application.Querying.Sorting;
                    using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;
                    using Sample.Game.Application.Heroes.Read.Details;
                    namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.Details;
                    internal sealed partial class HeroReadModelSorting : IReadModelSorting<HeroReadModel>
                    {
                        public static SortingParameters DefaultSorting => SortingParameters.None;
                        public static IQueryable<HeroReadModel> ApplySorting(IQueryable<HeroReadModel> query, SortingParameters sorting) => query;
                    }
                    """),
                ("Persistence/Features/Heroes/Read/Other/HeroReadModelSorting.cs", """
                    namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.Details;
                    internal sealed partial class HeroReadModelSorting { }
                    """)
            ], ["layout"], references: application);

        Assert.Equal(expected, diagnostics.Count(diagnostic => diagnostic.Id == "PEFPERSISTENCE008"));
        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "PEFPERSISTENCE007"
            && diagnostic.Location.SourceTree!.FilePath.Contains("/Other/", StringComparison.Ordinal));
    }

    [Theory(DisplayName = "Colocation uses the directories available in compiler input paths")]
    [InlineData("HeroReadModelMapper.cs", "HeroReadModelSorting.cs", true)]
    [InlineData("Different/HeroReadModelMapper.cs", "HeroReadModelSorting.cs", false)]
    [InlineData("Read\\Details\\HeroReadModelMapper.cs", "Read/Details/HeroReadModelSorting.cs", true)]
    [InlineData("Read/Details/HeroReadModelMapper.cs", "read/details/HeroReadModelSorting.cs", true)]
    [InlineData("Generated/HeroReadModelMapper.cs", "Generated/HeroReadModelSorting.cs", true)]
    [InlineData("obj/HeroReadModelMapper.cs", "obj/HeroReadModelSorting.cs", false)]
    [InlineData("bin/HeroReadModelMapper.cs", "bin/HeroReadModelSorting.cs", false)]
    public void ComponentsWithCompilerPaths(string mapperPath, string sortingPath, bool colocated)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Mapper.cs", """
            using System.Linq;
            using PANiXiDA.Core.Application.Querying;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
            internal sealed record HeroReadModel : IReadModel;
            internal sealed class HeroReadDbModel : ReadDbModel<int>;
            internal sealed class HeroReadModelMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>
            {
                public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> query) => throw new System.Exception();
            }
            """), ("Sorting.cs", """
            using System.Linq;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
            internal sealed class HeroReadModelSorting;
            internal abstract class AbstractMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>
            {
                public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> query) => throw new System.Exception();
            }
            internal readonly struct ValueMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>
            {
                public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> query) => throw new System.Exception();
            }
                internal static class OtherComponents
                {
                    internal sealed record OtherReadModel : PANiXiDA.Core.Application.Querying.IReadModel;
                    internal sealed class OtherReadModelMapper : IReadModelMapper<int, HeroReadDbModel, OtherReadModel>
                    {
                        public static IQueryable<OtherReadModel> ProjectTo(IQueryable<HeroReadDbModel> query) => throw new System.Exception();
                    }
                }
            """)]);
        var trees = compilation.SyntaxTrees.ToArray();
        compilation = compilation.RemoveAllSyntaxTrees().AddSyntaxTrees(trees[0].WithFilePath(mapperPath), trees[1].WithFilePath(sortingPath));
        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var options = new PersistenceOptions(new PersistenceWorkspace.Configuration(["layout"], includeProjectDirectory: false));
        var module = new PersistenceModule(compilation, options);
        var sorter = compilation.GetTypeByMetadataName("HeroReadModelSorting")!;
        var model = compilation.GetTypeByMetadataName("HeroReadModel")!;

        Assert.Equal(colocated, module.HasColocatedMapper(sorter, model));
    }

    [Fact(DisplayName = "Nullable struct sorters use the underlying mapper and Application slice")]
    public async Task NullableSorterLayout()
    {
        var application = PersistenceWorkspace.CompileReference("Sample.Game.Application", """
            namespace Sample.Game.Application.Heroes.Read.Details;
            public readonly record struct HeroReadModel : PANiXiDA.Core.Application.Querying.IReadModel;
            """);
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [
                ("Persistence/Features/Heroes/Read/Details/HeroReadModelMapper.cs", """
                    using System.Linq;
                    using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
                    using Sample.Game.Application.Heroes.Read.Details;
                    namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.Details;
                    internal sealed class HeroReadDbModel : PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models.ReadDbModel<int>;
                    internal sealed class HeroReadModelMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>
                    {
                        public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> input) => throw new System.Exception();
                    }
                    """),
                ("Persistence/Features/Heroes/Read/Details/HeroReadModelSorting.cs", """
                    using System.Linq;
                    using PANiXiDA.Core.Application.Querying.Sorting;
                    using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;
                    using Sample.Game.Application.Heroes.Read.Details;
                    namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.Details;
                    internal sealed class HeroReadModelSorting : IReadModelSorting<HeroReadModel?>
                    {
                        public static SortingParameters DefaultSorting => SortingParameters.None;
                        public static IQueryable<HeroReadModel?> ApplySorting(IQueryable<HeroReadModel?> query, SortingParameters sorting) => query;
                    }
                    """)
            ], ["layout"], references: application);
        Assert.Empty(diagnostics);
    }

    [Theory(DisplayName = "Invalid component declarations are diagnosed even when they are non-concrete")]
    [InlineData("internal abstract class", "PEFPERSISTENCE006")]
    [InlineData("internal readonly struct", "PEFPERSISTENCE006")]
    [InlineData("internal class", "PEFPERSISTENCE006")]
    public async Task ComponentShape(string declaration, string expected)
    {
        var application = PersistenceWorkspace.CompileReference("Sample.Game.Application", """
            namespace Sample.Game.Application.Heroes.Read.Details;
            public sealed record HeroReadModel : PANiXiDA.Core.Application.Querying.IReadModel;
            """);
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [("Persistence/Features/Heroes/Read/Details/HeroReadModelMapper.cs", $$"""
                using System.Linq;
                using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
                using Sample.Game.Application.Heroes.Read.Details;
                namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.Details;
                internal sealed class HeroReadDbModel : PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models.ReadDbModel<int>;
                {{declaration}} HeroReadModelMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>
                {
                    public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> input) => throw new System.Exception();
                }
                """)], ["layout"], references: [application]);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Theory(DisplayName = "Mapper placement checks the Application model and mapped database aggregate")]
    [InlineData("Sample.Game.Application.Heroes.Read.Details", "HeroReadDbModel", "")]
    [InlineData("Sample.Game.Application.Heroes.Read.Browse.Details", "HeroReadDbModel", "")]
    [InlineData("Sample.Game.Application", "HeroReadDbModel", "PEFPERSISTENCE007")]
    [InlineData("Sample.Game.Application.Heroes", "HeroReadDbModel", "PEFPERSISTENCE007")]
    [InlineData("Sample.Game.Application.Heroes.Read", "HeroReadDbModel", "PEFPERSISTENCE007")]
    [InlineData("Sample.Game.Application.Heroes.Write.Details", "HeroReadDbModel", "PEFPERSISTENCE007")]
    [InlineData("Sample.Game.Application.Heroes.Common.Views", "HeroReadDbModel", "PEFPERSISTENCE007")]
    [InlineData("Sample.Game.Features.Heroes.Read.Details", "HeroReadDbModel", "PEFPERSISTENCE007")]
    [InlineData("Sample.Game.Application.Heroes.Read.Details", "OrphanReadDbModel", "PEFPERSISTENCE007")]
    [InlineData("Sample.Game.Application.Heroes.Read.Details", "ChildReadDbModel", "PEFPERSISTENCE007")]
    public async Task MapperSliceAndAggregate(string modelNamespace, string databaseType, string expected)
    {
        var application = PersistenceWorkspace.CompileReference("Sample.Game.Application", $$"""
            namespace {{modelNamespace}};
            public sealed record HeroReadModel : PANiXiDA.Core.Application.Querying.IReadModel;
            """);
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [("Persistence/Features/Heroes/Read/Details/HeroReadModelMapper.cs", $$"""
                using System.Linq;
                using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
                using {{modelNamespace}};
                namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.Details;
                internal sealed class {{databaseType}} : PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models.ReadDbModel<int>;
                internal sealed class HeroReadModelMapper : IReadModelMapper<int, {{databaseType}}, HeroReadModel>
                {
                    public static IQueryable<HeroReadModel> ProjectTo(IQueryable<{{databaseType}}> input) => throw new System.Exception();
                }
                """)], ["layout"], references: [application, s_domain.Value]);
        Assert.Equal(expected, string.Join(",", diagnostics.Where(diagnostic => diagnostic.Id != "PEFPERSISTENCE010").Select(diagnostic => diagnostic.Id)));
    }

    [Theory(DisplayName = "A model with a matching namespace must also belong to the sibling Application assembly")]
    [InlineData("Sample.Game.Application", "")]
    [InlineData("Sample.Other.Application", "PEFPERSISTENCE007")]
    public async Task MapperModelAssembly(string assembly, string expected)
    {
        var application = PersistenceWorkspace.CompileReference(assembly, """
            namespace Sample.Game.Application.Heroes.Read.Details;
            public sealed record HeroReadModel : PANiXiDA.Core.Application.Querying.IReadModel;
            """);
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [("Persistence/Features/Heroes/Read/Details/HeroReadModelMapper.cs", """
                using System.Linq;
                using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
                using Sample.Game.Application.Heroes.Read.Details;
                namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.Details;
                internal sealed class HeroReadDbModel : PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models.ReadDbModel<int>;
                internal sealed class HeroReadModelMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>
                {
                    public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> input) => throw new System.Exception();
                }
                """)], ["layout"], references: [application]);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Theory(DisplayName = "An incomplete mapper declaration still identifies an invalid Application payload")]
    [InlineData("HeroReadModel", ";")]
    [InlineData("HeroReadModel[]", " : PANiXiDA.Core.Application.Querying.IReadModel;")]
    public async Task InvalidMapperPayload(string payload, string modelDeclaration)
    {
        var application = PersistenceWorkspace.CompileReference("Sample.Game.Application", $$"""
            namespace Sample.Game.Application.Heroes.Read.Details;
            public sealed record HeroReadModel{{modelDeclaration}}
            """);
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [("Persistence/Features/Heroes/Read/Details/HeroReadModelMapper.cs", $$"""
                using System.Linq;
                using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
                using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
                using Sample.Game.Application.Heroes.Read.Details;
                namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.Details;
                internal sealed class HeroReadDbModel : ReadDbModel<int>;
                internal sealed class HeroReadModelMapper : IReadModelMapper<int, HeroReadDbModel, {{payload}}>
                {
                    public static IQueryable<{{payload}}> ProjectTo(IQueryable<HeroReadDbModel> query) => throw new System.Exception();
                }
                """)], ["layout"], compile: false, references: application);

        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "PEFPERSISTENCE007");
    }

    [Theory(DisplayName = "Length constants in another module must belong to the same product")]
    [InlineData("Sample.Other.Domain", "Sample.Game.Infrastructure", "")]
    [InlineData("External.Other.Domain", "Sample.Game.Infrastructure", "PEFPERSISTENCE019")]
    [InlineData("Sample.Other.Shared", "Sample.Game.Infrastructure", "PEFPERSISTENCE019")]
    [InlineData("Game.Domain", "Game.Infrastructure", "")]
    [InlineData("External.Game.Domain", "Game.Infrastructure", "PEFPERSISTENCE019")]
    public async Task LengthConstantAssembly(string assembly, string infrastructure, string expected)
    {
        var domain = PersistenceWorkspace.CompileReference(assembly, """
            namespace Other;
            public sealed class Label { public const int MaxLength = 40; }
            """);
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Config.cs", """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using Other;
            namespace Sample.Game.Infrastructure;
            internal sealed class Item { public string Name { get; set; } = ""; }
            internal sealed class Config : IEntityTypeConfiguration<Item>
            {
                public void Configure(EntityTypeBuilder<Item> builder) => builder.Property(item => item.Name).HasMaxLength(Label.MaxLength);
            }
            """)], ["ef_mapping"], infrastructure, references: domain);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Theory(DisplayName = "EF naming and length checks bind actual methods and public domain constants")]
    [InlineData("HeroName.MaxLength", true, "PEFPERSISTENCE014,PEFPERSISTENCE014,PEFPERSISTENCE014")]
    [InlineData("Other.MaxLength", true, "PEFPERSISTENCE014,PEFPERSISTENCE014,PEFPERSISTENCE014,PEFPERSISTENCE019")]
    [InlineData("40", false, "PEFPERSISTENCE019")]
    public async Task Configuration(string limit, bool explicitNames, string expected)
    {
        var storeNames = explicitNames ? """
            builder.ToTable("table");
            builder.ToView(name: "view");
            builder.Property(item => item.Name).HasColumnName("name");
            """ : "builder.ToTable(table => { });";
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Configuration.cs", $$"""
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using Sample.Game.Domain;
            namespace Sample.Game.Infrastructure;
            internal sealed class Item { public string Name { get; set; } = ""; }
            internal static class Other { public const int MaxLength = 40; }
            internal sealed class Configuration : IEntityTypeConfiguration<Item>
            {
                public void Configure(EntityTypeBuilder<Item> builder)
                {
                    {{storeNames}}
                    builder.Property(item => item.Name).HasMaxLength({{limit}});
                    HasMaxLength(100);
                }

                private static void HasMaxLength(int value) { }
            }
            """)], ["ef_mapping"], references: s_domain.Value);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Fact(DisplayName = "A configured store name and a domain length are checked only inside an entity configuration")]
    public async Task ConfigurationMethodScope()
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Configuration.cs", """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using Sample.Game.Domain;
            namespace Sample.Game.Infrastructure;
            internal abstract class BaseConfiguration : IEntityTypeConfiguration<Hero>
            {
                public void Configure(EntityTypeBuilder<Hero> builder) => builder.ToTable("example");
            }
            internal static class Unrelated
            {
                internal static void Name(EntityTypeBuilder<Hero> builder) => builder.ToTable("outside");
            }
            internal sealed class Configuration : IEntityTypeConfiguration<Hero>
            {
                public void Configure(EntityTypeBuilder<Hero> builder)
                {
                    builder.ToTable(table => { });
                    builder.ToTable(name: null, schema: "mapped_schema");
                    builder.ToView(name: null, schema: "mapped_schema");
                    builder.Property<string>("Name").HasColumnName(null);
                    builder.Property<string>("Name").HasMaxLength((int)HeroName.MaxLength);
                    ((Microsoft.EntityFrameworkCore.Metadata.IConventionEntityType)builder.Metadata).Builder.ToTable(name: null);
                }
            }
            """)], ["ef_mapping"], references: s_domain.Value);
        Assert.Empty(diagnostics);
    }

    [Theory(DisplayName = "EF convention-builder length arguments are checked even when the source annotation argument is omitted")]
    [InlineData("40", "PEFPERSISTENCE019")]
    [InlineData("HeroName.MaxLength", "")]
    [InlineData("null", "PEFPERSISTENCE019")]
    [InlineData("fromDataAnnotation: true, maxLength: 40", "PEFPERSISTENCE019")]
    [InlineData("fromDataAnnotation: true, maxLength: HeroName.MaxLength", "")]
    public async Task ConventionPropertyLength(string arguments, string expected)
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Configuration.cs", $$"""
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using Sample.Game.Domain;
            namespace Sample.Game.Infrastructure;
            internal sealed class Configuration : IEntityTypeConfiguration<Hero>
            {
                public void Configure(EntityTypeBuilder<Hero> builder)
                {
                    var property = (IConventionProperty)builder.Property<string>("Name").Metadata;
                    property.Builder.HasMaxLength({{arguments}});
                }
            }
            """)], ["ef_mapping"], references: s_domain.Value);

        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Theory(DisplayName = "An incomplete EF length call does not supply a bound length argument")]
    [InlineData("HasMaxLength()")]
    [InlineData("HasMaxLength(length: 40)")]
    [InlineData("HasMaxLength(Missing)")]
    public async Task IncompleteMaxLengthCall(string call)
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Configuration.cs", $$"""
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using Sample.Game.Domain;
            namespace Sample.Game.Infrastructure;
            internal sealed class Configuration : IEntityTypeConfiguration<Hero>
            {
                public void Configure(EntityTypeBuilder<Hero> builder) => builder.Property<string>("Name").{{call}};
            }
            """)], ["ef_mapping"], compile: false, references: s_domain.Value);

        Assert.Empty(diagnostics);
    }

    [Theory(DisplayName = "An assembly with the EF name but a different identity cannot supply EF mapping methods")]
    [InlineData("Microsoft.EntityFrameworkCore")]
    [InlineData("Microsoft.EntityFrameworkCore.Relational")]
    public async Task EntityFrameworkAssemblyLookalike(string assemblyName)
    {
        var lookalike = PersistenceWorkspace.CompileReference(assemblyName, """
            namespace Lookalike;
            public static class Configuration
            {
                public static void ToTable(string name) { }
                public static void HasMaxLength(int maxLength) { }
            }
            """);
        var aliased = lookalike.WithProperties(lookalike.Properties.WithAliases(["LookalikeEf"]));
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Configuration.cs", """
            extern alias LookalikeEf;
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using Sample.Game.Domain;
            namespace Sample.Game.Infrastructure;
            internal sealed class Configuration : IEntityTypeConfiguration<Hero>
            {
                public void Configure(EntityTypeBuilder<Hero> builder)
                {
                    LookalikeEf::Lookalike.Configuration.ToTable("fake");
                    LookalikeEf::Lookalike.Configuration.HasMaxLength(40);
                }
            }
            """)], ["ef_mapping"], references: [s_domain.Value, aliased]);

        Assert.Empty(diagnostics);
    }

    [Theory(DisplayName = "An intra-module aggregate foreign key requires nullable and inverse navigations")]
    [InlineData("HeroReadDbModel?", "ICollection<ChildReadDbModel>", "")]
    [InlineData("HeroReadDbModel", "ICollection<OtherReadDbModel>", "PEFPERSISTENCE020,PEFPERSISTENCE020")]
    public async Task Navigations(string reference, string collection, string expected)
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Models.cs", $$"""
            using System.Collections.Generic;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
            namespace Sample.Game.Infrastructure;
            internal sealed class HeroReadDbModel : ReadDbModel<int>
            {
                public {{collection}} Children { get; } = new List<{{(collection.Contains("Other", StringComparison.Ordinal) ? "Other" : "Child")}}ReadDbModel>();
            }
            internal sealed class ChildReadDbModel : ReadDbModel<int>
            {
                public int HeroId { get; }
                public int UnrelatedModuleId { get; }
                public {{reference}} Hero { get; } = null!;
            }
            internal sealed class OtherReadDbModel : ReadDbModel<int>;
            """)], ["ef_mapping"], references: s_domain.Value);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Fact(DisplayName = "A module with a domain assembly and no aggregates has no valid database model feature")]
    public async Task EmptyDomainHasNoFeatures()
    {
        var domain = PersistenceWorkspace.CompileReference("Sample.Game.Domain", """
            namespace Sample.Game.Domain;
            public sealed class Marker;
            """);
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Persistence/Features/Heroes/Read/DbModels/HeroReadDbModel.cs", """
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.DbModels;
            internal sealed class HeroReadDbModel : ReadDbModel<int>
            {
                public Sample.Game.Domain.Marker? Marker { get; init; }
            }
            """)], ["layout"], references: domain);

        Assert.Equal("PEFPERSISTENCE010", Assert.Single(diagnostics).Id);
    }

    [Theory(DisplayName = "Navigation checks resolve one accessible reference and one matching collection")]
    [InlineData("public HeroReadDbModel? Hero { get; }", "")]
    [InlineData("public HeroReadDbModel? Hero { get; } public HeroReadDbModel? OtherHero { get; }", "PEFPERSISTENCE020")]
    [InlineData("public static HeroReadDbModel? Hero { get; }", "PEFPERSISTENCE020")]
    [InlineData("internal HeroReadDbModel? Hero { get; }", "PEFPERSISTENCE020")]
    [InlineData("public HeroReadDbModel? this[int index] => null;", "PEFPERSISTENCE020")]
    public async Task AccessibleNavigations(string properties, string expected)
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Models.cs", $$"""
            using System.Collections.Generic;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
            namespace Sample.Game.Infrastructure;
            internal sealed class HeroReadDbModel : ReadDbModel<int>
            {
                public List<ChildReadDbModel> Children { get; } = [];
            }
            internal sealed class ChildReadDbModel : ReadDbModel<int>
            {
                public int HeroId { get; }
                {{properties}}
            }
            """)], ["ef_mapping"], references: s_domain.Value);

        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }
}
