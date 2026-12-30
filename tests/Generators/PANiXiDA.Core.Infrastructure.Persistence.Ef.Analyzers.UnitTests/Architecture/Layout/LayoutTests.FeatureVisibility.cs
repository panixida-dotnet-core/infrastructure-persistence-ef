using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class LayoutTests
{
    private const string FeaturesNamespace = PersistenceWorkspace.Infrastructure + ".Persistence.Features";

    [Theory(DisplayName = "Persistence features expose repositories and database models and keep mappers internal")]
    [InlineData("internal sealed class HeroesRepository", "HeroesRepository", "public")]
    [InlineData("sealed class HeroesReadRepository", "HeroesReadRepository", "public")]
    [InlineData("internal sealed record HeroReadDbModel", "HeroReadDbModel", "public")]
    [InlineData("public static partial class HeroMapper", "HeroMapper", "internal")]
    [InlineData("public sealed class HeroMapper<T>", "HeroMapper", "internal")]
    [InlineData("public class Outer { private sealed class HeroMapper; }", "HeroMapper", "internal")]
    public async Task FeatureVisibility(string declaration, string name, string accessibility)
    {
        var source = $"namespace {FeaturesNamespace}.Heroes.Write; {declaration};";

        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Model.cs", source)]);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("PEF027", diagnostic.Id);
        Assert.Contains(accessibility, diagnostic.GetMessage());
        Assert.Equal(name, source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length));
    }

    [Fact(DisplayName = "Feature visibility accepts the intended classes and ignores other types")]
    public async Task ValidFeatureVisibility()
    {
        const string source = """
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read;
            public sealed class HeroesRepository;
            public sealed class HeroesReadRepository;
            public sealed record HeroReadDbModel;
            internal static partial class HeroMapper;
            internal interface IHeroesRepository;
            internal readonly record struct OtherReadDbModel;
            public sealed class HeroMapperOptions;
            """;

        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Model.cs", source)]);

        Assert.Empty(diagnostics);
    }

    [Theory(DisplayName = "Feature visibility only applies to authored classes in the module's persistence feature namespaces")]
    [InlineData("Sample.Game.Application", FeaturesNamespace, "Model.cs")]
    [InlineData(PersistenceWorkspace.Infrastructure, "Sample.Game.Infrastructure.Persistence.Core", "Model.cs")]
    [InlineData(PersistenceWorkspace.Infrastructure, FeaturesNamespace + "Extra", "Model.cs")]
    [InlineData(PersistenceWorkspace.Infrastructure, "Sample.Game.Presentation.Features", "Model.cs")]
    [InlineData(PersistenceWorkspace.Infrastructure, FeaturesNamespace, "Model.g.cs")]
    public async Task FeatureVisibilityScope(string assembly, string target, string file)
    {
        var source = $"namespace {target}; public static class HeroMapper;";

        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([(file, source)], assembly);

        Assert.Empty(diagnostics);
    }

    [Fact(DisplayName = "A partial mapper produces one visibility warning on an authored declaration")]
    public async Task PartialFeatureVisibility()
    {
        const string source = $"namespace {FeaturesNamespace}; public static partial class HeroMapper;";

        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([
            ("HeroMapper.g.cs", source), ("HeroMapper.cs", source), ("HeroMapper.Extra.cs", source)]);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("PEF027", diagnostic.Id);
        Assert.DoesNotContain(".g.cs", diagnostic.Location.SourceTree!.FilePath);
    }
}
