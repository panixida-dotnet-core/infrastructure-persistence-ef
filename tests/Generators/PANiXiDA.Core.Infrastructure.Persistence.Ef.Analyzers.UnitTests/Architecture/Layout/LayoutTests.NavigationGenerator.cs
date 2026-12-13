using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class LayoutTests
{
    [Theory(DisplayName = "Incremental generator output participates in reference and inverse navigation checks")]
    [InlineData("", "", 2)]
    [InlineData(HeroReference, ChildCollection, 0)]
    [InlineData("public HeroReadDbModel Hero => null!;", ChildCollection, 1)]
    [InlineData(HeroReference, "public ICollection<Base> Children => [];", 1)]
    [InlineData(HeroReference, "public ChildReadDbModel[] Children => [];", 0)]
    [InlineData("public static HeroReadDbModel? Hero => null;", "public static ICollection<ChildReadDbModel> Children => [];", 0)]
    [InlineData("public HeroReadDbModel? this[int i] => null;", "public ICollection<ChildReadDbModel> this[int i] => [];", 0)]
    public async Task GeneratedNavigationOutput(string reference, string collection, int expected)
    {
        var source = DependentModel(ExtraProperty + HeroKey + reference)
            + $$"""

            internal sealed class HeroReadDbModel : ReadDbModel<int> { {{collection}} }
            """;
        var diagnostics = await GenerateModels(source, []);

        Assert.Equal(expected, diagnostics.Length);
        Assert.All(diagnostics, diagnostic =>
        {
            Assert.Equal("PEF020", diagnostic.Id);
            Assert.EndsWith(GeneratedModel, diagnostic.Location.SourceTree!.FilePath);
        });
    }

    [Fact(DisplayName = "Generated models without additional properties stay outside the navigation rule")]
    public async Task GeneratedNavigationWithoutAdditionalProperties()
    {
        var diagnostics = await GenerateModels(DependentModel(HeroKey), []);

        Assert.Empty(diagnostics);
    }

    [Fact(DisplayName = "An incremental generator can add foreign keys to an authored partial model")]
    public async Task GeneratedNavigationOnAuthoredPart()
    {
        const string path = ModelDirectory + "ChildReadDbModel.cs";
        var diagnostics = await GenerateModels(DependentModel(HeroKey), [(path, """
            namespace Sample.Game.Infrastructure.Persistence.Features.Children.Read.DbModels;
            internal sealed partial class ChildReadDbModel;
            """)]);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("PEF020", diagnostic.Id);
        Assert.EndsWith(path, diagnostic.Location.SourceTree!.FilePath);
    }

    private static async Task<Diagnostic[]> GenerateModels(string source, (string Path, string Source)[] authored)
    {
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, authored).AddReferences(s_domain.Value);
        var driver = CSharpGeneratorDriver.Create([new ModelGenerator(source).AsSourceGenerator()], parseOptions: PersistenceWorkspace.ParseOptions);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var result, out var diagnostics);
        Assert.Empty(diagnostics);
        return await PersistenceWorkspace.AnalyzeCompilationAsync((CSharpCompilation)result, new PersistenceWorkspace.Configuration(), compile: true);
    }

    private sealed class ModelGenerator(string source) : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context) =>
            context.RegisterSourceOutput(context.CompilationProvider, (output, _) => output.AddSource(GeneratedModel, source));
    }
}
