using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class LayoutTests
{
    [Theory(DisplayName = "EF length limits must qualify a public domain constant in plain and auditable configurations")]
    [InlineData(false, "MaxLength", "PEF019")]
    [InlineData(true, "maxLength: MaxLength", "PEF019")]
    [InlineData(true, "40", "PEF019")]
    [InlineData(false, "HeroName.MaxLength", "")]
    [InlineData(true, "maxLength: NameLimit.MaxLength", "")]
    [InlineData(false, "global::Sample.Game.Domain.HeroName.MaxLength", "")]
    [InlineData(false, "Limits.MaxLength", "PEF019")]
    [InlineData(false, "MaxLength + 0", "PEF019")]
    [InlineData(false, "Inherited.MaxLength", "PEF019")]
    [InlineData(false, "StaticLimit.MaxLength", "PEF019")]
    [InlineData(false, "Limit.Other", "PEF019")]
    public async Task QualifiedMaximumLength(bool auditable, string length, string expected)
    {
        var limits = PersistenceWorkspace.CompileReference("Sample.Other.Domain", """
            namespace Sample.Other.Domain;
            public class Limit
            {
                public const int MaxLength = 40;
                public const int Other = 40;
            }
            public static class StaticLimit { public static readonly int MaxLength = 40; }
            """);
        var contract = auditable ? "AuditableEntityConfiguration<Hero>" : "IEntityTypeConfiguration<Hero>";
        var method = auditable ? "protected override void ConfigureEntity" : "public void Configure";
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Persistence/Features/Heroes/Write/Configuration.cs", $$"""
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Write;
            using Sample.Game.Domain;
            using Sample.Other.Domain;
            using static Sample.Game.Domain.HeroName;
            using NameLimit = Sample.Game.Domain.HeroName;
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
            internal sealed class Inherited : Limit;
            internal static class Limits { public const int MaxLength = 40; }
            internal sealed class Configuration : {{contract}}
            {
                {{method}}(EntityTypeBuilder<Hero> builder) => builder.Property<string>("Name").HasMaxLength({{length}});
            }
            """)], references: [s_domain.Value, limits]);

        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Theory(DisplayName = "Length limits in nested configuration helpers include generated declarations outside build outputs")]
    [InlineData("Persistence/Features/Heroes/Write/Config.cs", "PEF019")]
    [InlineData("Generated/Config.g.cs", "PEF019")]
    [InlineData("Persistence/Core/Migrations/Config.cs", "PEF019,PEF026")]
    [InlineData("obj/Config.cs", "")]
    [InlineData("bin/Config.cs", "")]
    public async Task NestedConfigurationLength(string file, string expected)
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([(file, """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using Sample.Game.Domain;
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
            internal sealed class Config : IEntityTypeConfiguration<Hero>
            {
                public void Configure(EntityTypeBuilder<Hero> builder) => Mapping.Apply(builder);

                private static class Mapping
                {
                    internal static void Apply(EntityTypeBuilder<Hero> builder) => builder.Property<string>("Name").HasMaxLength(40);
                }
            }
            """)], references: s_domain.Value);

        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Theory(DisplayName = "Length constants in another module must belong to the same product")]
    [InlineData("Sample.Other.Domain", "Sample.Game.Infrastructure", "")]
    [InlineData("External.Other.Domain", "Sample.Game.Infrastructure", "PEF019")]
    [InlineData("Sample.Other.Shared", "Sample.Game.Infrastructure", "PEF019")]
    [InlineData("Game.Domain", "Game.Infrastructure", "")]
    [InlineData("External.Game.Domain", "Game.Infrastructure", "PEF019")]
    public async Task LengthConstantAssembly(string assembly, string infrastructure, string expected)
    {
        var domain = PersistenceWorkspace.CompileReference(assembly, """
            using PANiXiDA.Core.Domain.AggregateRoots;
            using PANiXiDA.Core.Domain.Identifiers;
            namespace Other;
            public readonly record struct HeroId(System.Guid Value) : IStronglyTypedId;
            public sealed class Hero() : AggregateRoot<HeroId>(default);
            public sealed class Label { public const int MaxLength = 40; }
            """);
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Persistence/Features/Heroes/Write/Config.cs", $$"""
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using Other;
            namespace {{infrastructure}}.Persistence.Features.Heroes.Write;
            internal sealed class Item { public string Name { get; set; } = ""; }
            internal sealed class Config : IEntityTypeConfiguration<Item>
            {
                public void Configure(EntityTypeBuilder<Item> builder) => builder.Property(item => item.Name).HasMaxLength(Label.MaxLength);
            }
            """)], infrastructure, references: domain);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Theory(DisplayName = "EF convention-builder length arguments are checked even when the source annotation argument is omitted")]
    [InlineData("40", "PEF019")]
    [InlineData("HeroName.MaxLength", "")]
    [InlineData("null", "PEF019")]
    [InlineData("fromDataAnnotation: true, maxLength: 40", "PEF019")]
    [InlineData("fromDataAnnotation: true, maxLength: HeroName.MaxLength", "")]
    public async Task ConventionPropertyLength(string arguments, string expected)
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Persistence/Features/Heroes/Write/Configuration.cs", $$"""
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using Sample.Game.Domain;
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
            internal sealed class Configuration : IEntityTypeConfiguration<Hero>
            {
                public void Configure(EntityTypeBuilder<Hero> builder)
                {
                    var property = (IConventionProperty)builder.Property<string>("Name").Metadata;
                    property.Builder.HasMaxLength({{arguments}});
                }
            }
            """)], references: s_domain.Value);

        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Theory(DisplayName = "An incomplete EF length call does not supply a bound length argument")]
    [InlineData("HasMaxLength()")]
    [InlineData("HasMaxLength(length: 40)")]
    [InlineData("HasMaxLength(Missing)")]
    public async Task IncompleteMaxLengthCall(string call)
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Persistence/Features/Heroes/Write/Configuration.cs", $$"""
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            using Sample.Game.Domain;
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
            internal sealed class Configuration : IEntityTypeConfiguration<Hero>
            {
                public void Configure(EntityTypeBuilder<Hero> builder) => builder.Property<string>("Name").{{call}};
            }
            """)], compile: false, references: s_domain.Value);

        Assert.Empty(diagnostics);
    }
}
