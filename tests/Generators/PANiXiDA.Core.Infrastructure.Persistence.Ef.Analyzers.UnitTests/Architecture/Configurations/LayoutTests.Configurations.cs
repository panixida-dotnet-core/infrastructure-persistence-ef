using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class LayoutTests
{
    [Theory(DisplayName = "Auditable and plain entity configurations have distinct diagnostics")]
    [InlineData(true, "Outside/Config.cs", "PEF011,PEF013")]
    [InlineData(false, "Outside/Config.cs", "PEF012,PEF014")]
    [InlineData(true, "Persistence/Features/Heroes/Write/Config.cs", "PEF013")]
    [InlineData(true, "Persistence/Features/Children/Write/Config.cs", "PEF011,PEF013")]
    [InlineData(false, "Persistence/Features/Children/Write/Config.cs", "PEF012,PEF014")]
    [InlineData(false, "Outside/Config.Designer.cs", "PEF014")]
    [InlineData(false, "Generated/Config.cs", "PEF014")]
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
            """)], references: s_domain.Value);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Theory(DisplayName = "EF naming and length checks bind actual methods and public domain constants")]
    [InlineData("HeroName.MaxLength", true, "PEF014,PEF014,PEF014")]
    [InlineData("Other.MaxLength", true, "PEF014,PEF014,PEF014,PEF019")]
    [InlineData("40", false, "PEF014,PEF019")]
    public async Task Configuration(string limit, bool explicitNames, string expected)
    {
        var storeNames = explicitNames ? """
            builder.ToTable("table");
            builder.ToView(name: "view");
            builder.Property(item => item.Name).HasColumnName("name");
            """ : "builder.ToTable(table => { });";
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Persistence/Features/Heroes/Write/Configuration.cs", $$"""
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using Sample.Game.Domain;
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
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
            """)], references: s_domain.Value);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Fact(DisplayName = "A configured store name and a domain length are checked only inside an entity configuration")]
    public async Task ConfigurationMethodScope()
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Persistence/Features/Heroes/Write/Configuration.cs", """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using Sample.Game.Domain;
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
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
            """)], references: s_domain.Value);
        Assert.Equal(5, diagnostics.Length);
        Assert.All(diagnostics, diagnostic => Assert.Equal("PEF014", diagnostic.Id));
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
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Persistence/Features/Heroes/Write/Configuration.cs", """
            extern alias LookalikeEf;
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using Sample.Game.Domain;
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
            internal sealed class Configuration : IEntityTypeConfiguration<Hero>
            {
                public void Configure(EntityTypeBuilder<Hero> builder)
                {
                    LookalikeEf::Lookalike.Configuration.ToTable("fake");
                    LookalikeEf::Lookalike.Configuration.HasMaxLength(40);
                }
            }
            """)], references: [s_domain.Value, aliased]);

        Assert.Empty(diagnostics);
    }
}
