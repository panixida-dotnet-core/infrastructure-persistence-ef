using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class LayoutTests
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
        Assert.Equal(["PEF015"], withProjectRoot.Select(diagnostic => diagnostic.Id));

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

        Assert.Equal("PEF010", Assert.Single(diagnostics).Id);
    }
}
