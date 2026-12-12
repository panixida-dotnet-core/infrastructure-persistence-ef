using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Architecture.Repositories;

public sealed partial class RepositoryImplementationTests
{
    [Theory(DisplayName = "Repository analysis includes generator output from both module compilations")]
    [InlineData("class Marker;", 1)]
    [InlineData("sealed class GeneratedReader : Reader;", 0)]
    [InlineData("sealed class GeneratedReader : Reader; sealed class ExtraReader : Reader;", 1)]
    public async Task SourceGenerators(string generated, int violations)
    {
        var application = Generate(PersistenceWorkspace.Create(Application, []), ReadContract);
        var infrastructure = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Module.cs", Reader)])
            .AddReferences(application.ToMetadataReference());

        var diagnostics = await PersistenceWorkspace.AnalyzeCompilationAsync(
            Generate(infrastructure, generated), new PersistenceWorkspace.Configuration(), compile: true);

        Assert.Equal(violations, diagnostics.Length);
        Assert.All(diagnostics, diagnostic => Assert.Equal("PEF025", diagnostic.Id));
    }

    private static CSharpCompilation Generate(CSharpCompilation compilation, string source)
    {
        var driver = CSharpGeneratorDriver.Create([new RepositoryGenerator(source).AsSourceGenerator()],
            parseOptions: PersistenceWorkspace.ParseOptions);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var result, out var diagnostics);
        Assert.Empty(diagnostics);
        return (CSharpCompilation)result;
    }

    private sealed class RepositoryGenerator(string source) : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context) =>
            context.RegisterPostInitializationOutput(output => output.AddSource("Repository.g.cs", source));
    }
}
