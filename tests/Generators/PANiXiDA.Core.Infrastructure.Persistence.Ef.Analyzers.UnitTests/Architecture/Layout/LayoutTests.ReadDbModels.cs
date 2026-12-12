using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class LayoutTests
{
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
            """)], references: s_domain.Value);
        Assert.Equal(["PEF009", "PEF010", "PEF020"], diagnostics.Select(diagnostic => diagnostic.Id));
    }

    [Theory(DisplayName = "Aggregate location matches a single directory and namespace pair")]
    [InlineData("Heroes", "Heroes", true, "")]
    [InlineData("Children", "Heroes", true, "PEF010")]
    [InlineData("Heroes", "Children", true, "PEF010")]
    [InlineData("Children", "Children", true, "")]
    [InlineData("Children", "Heroes", false, "")]
    [InlineData("Children", "Unrecognized", false, "PEF010")]
    public async Task AggregateLocationPair(string folder, string featureNamespace, bool projectDirectory, string expected)
    {
        var options = new PersistenceWorkspace.Configuration(includeProjectDirectory: projectDirectory);
        var diagnostics = await PersistenceWorkspace.AnalyzeConfiguredAsync(
            [($"Persistence/Features/{folder}/Read/DbModels/ItemReadDbModel.cs", $$"""
                using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
                namespace Sample.Game.Infrastructure.Persistence.Features.{{featureNamespace}}.Read.DbModels;
                internal sealed class ItemReadDbModel : AuditableReadDbModel<int>;
                """)], options, references: s_domain.Value);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Theory(DisplayName = "An intra-module aggregate foreign key requires nullable and inverse navigations")]
    [InlineData("HeroReadDbModel?", "ICollection<ChildReadDbModel>", "")]
    [InlineData("HeroReadDbModel", "ICollection<OtherReadDbModel>", "PEF020,PEF020")]
    public async Task Navigations(string reference, string collection, string expected)
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Persistence/Features/Heroes/Read/DbModels/Models.cs", $$"""
            using System.Collections.Generic;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.DbModels;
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
            """)], references: s_domain.Value);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Theory(DisplayName = "Navigation checks resolve one accessible reference and one matching collection")]
    [InlineData("public HeroReadDbModel? Hero { get; }", "")]
    [InlineData("public HeroReadDbModel? Hero { get; } public HeroReadDbModel? OtherHero { get; }", "PEF020")]
    [InlineData("public static HeroReadDbModel? Hero { get; }", "PEF020")]
    [InlineData("internal HeroReadDbModel? Hero { get; }", "PEF020")]
    [InlineData("public HeroReadDbModel? this[int index] => null;", "PEF020")]
    public async Task AccessibleNavigations(string properties, string expected)
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Persistence/Features/Heroes/Read/DbModels/Models.cs", $$"""
            using System.Collections.Generic;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.DbModels;
            internal sealed class HeroReadDbModel : ReadDbModel<int>
            {
                public List<ChildReadDbModel> Children { get; } = [];
            }
            internal sealed class ChildReadDbModel : ReadDbModel<int>
            {
                public int HeroId { get; }
                {{properties}}
            }
            """)], references: s_domain.Value);

        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }
}
