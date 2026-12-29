using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class LayoutTests
{
    [Theory(DisplayName = "Bound EF store naming calls include static, fluent, callback and null-name overloads")]
    [InlineData("builder.ToTable(table => { });", 1)]
    [InlineData("builder.ToView(\"heroes\", view => { });", 1)]
    [InlineData("builder.ToTable((string?)null).ToView(null, schema: null);", 2)]
    [InlineData("RelationalEntityTypeBuilderExtensions.ToTable(builder, table => { });", 1)]
    [InlineData("RelationalEntityTypeBuilderExtensions.ToView(builder, \"v\");", 1)]
    [InlineData("RelationalPropertyBuilderExtensions.HasColumnName(builder.Property<string>(\"Name\"), null);", 1)]
    [InlineData("builder.ToTable(t => t.Property<string>(\"Name\").HasColumnName(\"hero\"));", 2)]
    [InlineData("builder.ToView(\"v\", v => v.Property<string>(\"Name\").HasColumnName(\"hero\"));", 2)]
    [InlineData("builder.Property<string>(\"Name\").HasMaxLength(HeroName.MaxLength);", 0)]
    [InlineData("builder.HasKey(\"Id\"); Other.ToTable(); Other.ToView(); Other.HasColumnName();", 0)]
    public async Task StoreNaming(string body, int count)
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Config.g.cs", $$"""
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using Sample.Game.Domain;
            internal static class Other
            {
                internal static void ToTable() { }
                internal static void ToView() { }
                internal static void HasColumnName() { }
            }
            internal sealed class Config : IEntityTypeConfiguration<Hero>
            {
                public void Configure(EntityTypeBuilder<Hero> builder)
                {
                    {{body}}
                }
            }
            """)], references: s_domain.Value);

        Assert.Equal(count, diagnostics.Length);
        Assert.All(diagnostics, item => Assert.Equal("PEF014", item.Id));
    }

    [Fact(DisplayName = "Nested helpers in a configuration cannot hide a bound EF call behind a type alias")]
    public async Task NestedStoreNaming()
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Mapping.cs", """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using Relational = Microsoft.EntityFrameworkCore.RelationalEntityTypeBuilderExtensions;
            internal sealed class Item;
            internal sealed class Mapping : IEntityTypeConfiguration<Item>
            {
                public void Configure(EntityTypeBuilder<Item> builder) => Helper.Map(builder);
                private static class Helper
                {
                    internal static void Map(EntityTypeBuilder<Item> builder) => Relational.ToTable<Item>(builder, table => { });
                }
            }
            """)]);

        Assert.Equal("PEF014", Assert.Single(diagnostics).Id);
    }

    [Theory(DisplayName = "All parts of concrete entity configurations participate in store naming analysis")]
    [InlineData(true, "Mapping.g.cs", "PEF013")]
    [InlineData(false, "Migrations/Mapping.cs", "PEF014,PEF026")]
    [InlineData(true, "Mapping.cs", "PEF013")]
    [InlineData(false, "Mapping.Designer.cs", "PEF014")]
    public async Task PartialConfiguration(bool auditable, string path, string expected)
    {
        var contract = auditable ? "PANiXiDA.Core.Infrastructure.Persistence.Ef.Write.AuditableEntityConfiguration<Hero>" : "IEntityTypeConfiguration<Hero>";
        var method = auditable ? "protected override void ConfigureEntity" : "public void Configure";
        const string imports = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using Sample.Game.Domain;
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
            """;
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
        [
            ("Persistence/Features/Heroes/Write/Config.cs", imports + $"internal sealed partial class Config : {contract};"),
            ("Persistence/Features/Heroes/Write/" + path, imports + $$"""
                internal sealed partial class Config
                {
                    {{method}}(EntityTypeBuilder<Hero> builder) => builder.ToTable(table => { });
                }
                """)
        ], references: s_domain.Value);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }
}
