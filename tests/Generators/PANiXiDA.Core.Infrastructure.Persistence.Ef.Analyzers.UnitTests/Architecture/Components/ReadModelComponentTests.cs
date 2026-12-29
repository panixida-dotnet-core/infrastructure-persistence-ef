using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Architecture.Components;

public sealed partial class ReadModelComponentTests
{
    private const string Application = "Sample.Game.Application";
    private const string ModelNamespace = Application + ".Heroes.Read.List";
    private const string Models = """
        public sealed record Hero : PANiXiDA.Core.Application.Querying.IReadModel;
        """;

    private const string Mapper = """
        internal sealed class HeroReadDbModel : PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models.ReadDbModel<int>;
        internal sealed class HeroMapper : PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping.IReadModelMapper<int, HeroReadDbModel, Hero>
        {
            public static IQueryable<Hero> ProjectTo(IQueryable<HeroReadDbModel> query) => throw new System.NotSupportedException();
        }
        """;

    private const string Sorting = """
        internal sealed partial class HeroSorting : PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting.IReadModelSorting<Hero>
        {
            public static SortingParameters DefaultSorting => SortingParameters.None;
            public static IQueryable<Hero> ApplySorting(IQueryable<Hero> query, SortingParameters sorting) => query;
        }
        """;

    [Theory(DisplayName = "Mapper and sorting use the sibling Application namespace and the final read segment")]
    [InlineData("Heroes.Read.List", "Heroes.Read.List", true)]
    [InlineData("Heroes.Read.Browse.List", "Heroes.Read.List", true)]
    [InlineData("Heroes.Read.Browse.List", "Heroes.Read.Browse", false)]
    [InlineData("Heroes.Common.ReadModels", "Heroes.Read.Common", true)]
    [InlineData("Heroes.Common.ReadModels.Shared", "Heroes.Read.Common", true)]
    [InlineData("Heroes.Common.ReadModels.Shared", "Heroes.Read.Shared", false)]
    [InlineData("Heroes.Read.@class", "Heroes.Read.@class", true)]
    [InlineData("Heroes.Read.List", "Heroes.Read.list", false)]
    [InlineData("Heroes.Read.List", "Heroes.Read.List.More", false)]
    [InlineData("Heroes.Read.List", "Units.Read.List", false)]
    [InlineData("Heroes.Write.List", "Heroes.Read.List", false)]
    public async Task ComponentNamespaces(string source, string target, bool valid)
    {
        var modelNamespace = Application + "." + source;
        var reference = PersistenceWorkspace.CompileReference(Application, $"namespace {modelNamespace};\n" + Models);
        var directory = "Persistence/Features/" + target.Replace(".", "/", StringComparison.Ordinal).Replace("@", "", StringComparison.Ordinal);
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure,
            [($"{directory}/HeroMapper.cs", Component(target, Mapper, modelNamespace)),
             ($"{directory}/HeroSorting.cs", Component(target, Sorting, modelNamespace))]).AddReferences(reference);

        var diagnostics = await Analyze(compilation);

        if (valid)
        {
            Assert.Empty(diagnostics);
        }
        else
        {
            Assert.Equal(["HeroMapper", "HeroSorting"], diagnostics.Select(Identifier).Order());
        }
    }

    [Theory(DisplayName = "Generated components check namespaces without imposing a physical output folder")]
    [InlineData("Heroes.Read.List", true, true)]
    [InlineData("Heroes.Read.List", false, true)]
    [InlineData("Heroes.Read.Other", true, false)]
    [InlineData("Heroes.Read.Other", false, false)]
    [InlineData("Heroes.Read.Common", false, true, "Heroes.Common.ReadModels.Shared")]
    [InlineData("Heroes.Read.List", true, true, "Heroes.Read.Nested.List")]
    public async Task GeneratedComponents(string target, bool projectReference, bool valid, string source = "Heroes.Read.List")
    {
        var modelNamespace = Application + "." + source;
        var text = $"namespace {modelNamespace};\n" + Models;
        MetadataReference reference = projectReference
            ? PersistenceWorkspace.Create(Application, [("Hero.cs", text)]).ToMetadataReference()
            : PersistenceWorkspace.CompileReference(Application, text);
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, []).AddReferences(reference);
        var updated = Generate(compilation, Component(target, Mapper + Sorting, modelNamespace));

        var diagnostics = await Analyze(updated);

        if (valid)
        {
            Assert.Empty(diagnostics);
        }
        else
        {
            Assert.Equal(["HeroMapper", "HeroSorting"], diagnostics.Select(Identifier).Order());
            Assert.All(diagnostics, item => Assert.Contains("Heroes.Read.List", item.GetMessage()));
        }
    }

    [Theory(DisplayName = "The model must implement IReadModel and be declared by the matching Application module")]
    [InlineData("Sample.Other.Application", true)]
    [InlineData(Application, false)]
    public async Task WrongModel(string assembly, bool marker)
    {
        var reference = PersistenceWorkspace.CompileReference(assembly, $"namespace {ModelNamespace};\n" + (marker ? Models : "public sealed record Hero;"));
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, []).AddReferences(reference);
        var updated = Generate(compilation, Component("Heroes.Read.List", Sorting));

        var diagnostic = Assert.Single(await Analyze(updated));

        Assert.Contains(Application, diagnostic.GetMessage());
        Assert.Equal("HeroSorting", Identifier(diagnostic));
    }

    [Theory(DisplayName = "A mixed partial reports once on the authored declaration and a generated type at its identifier")]
    [InlineData(true, "HeroSorting.cs")]
    [InlineData(false, "Components.g.cs")]
    public async Task PartialComponent(bool authored, string expected)
    {
        var reference = PersistenceWorkspace.CompileReference(Application, $"namespace {ModelNamespace};\n" + Models);
        var part = Component("Heroes.Read.Other", "internal sealed partial class HeroSorting;");
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure,
            authored ? [("Persistence/Features/Heroes/Read/Other/HeroSorting.cs", part)] : []).AddReferences(reference);
        var updated = Generate(compilation, Component("Heroes.Read.Other", Sorting));

        var diagnostic = Assert.Single(await Analyze(updated));

        Assert.Equal("HeroSorting", Identifier(diagnostic));
        Assert.EndsWith(expected, diagnostic.Location.SourceTree!.FilePath);
    }

    [Fact(DisplayName = "Only concrete Infrastructure components with inherited EF contracts are checked")]
    public async Task Scope()
    {
        var reference = PersistenceWorkspace.CompileReference(Application, $"namespace {ModelNamespace};\n" + Models);
        var body = Sorting.Replace("sealed partial", "abstract", StringComparison.Ordinal)
            + """
              internal sealed class Inherited : HeroSorting;
              internal interface IReadModelSorting<T>;
              internal sealed class Lookalike : IReadModelSorting<Hero>;
              """;
        var text = Component("Heroes.Read.Other", body);

        Assert.Equal("Inherited", Identifier(Assert.Single(await Analyze(WithComponent(PersistenceWorkspace.Infrastructure)))));
        Assert.Empty(await Analyze(WithComponent("Sample.Game.Presentation")));

        Compilation WithComponent(string assembly) => Generate(PersistenceWorkspace.Create(assembly, []).AddReferences(reference), text);
    }

    [Fact(DisplayName = "Nullable struct sorters resolve the underlying Application model")]
    public async Task NullableSorter()
    {
        var models = Models.Replace("sealed record Hero", "readonly record struct Hero", StringComparison.Ordinal);
        var reference = PersistenceWorkspace.CompileReference(Application, $"namespace {ModelNamespace};\n" + models);
        var sorting = Sorting.Replace("Hero>", "Hero?>", StringComparison.Ordinal);
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, []).AddReferences(reference);

        Assert.Empty(await Analyze(Generate(compilation, Component("Heroes.Read.List", sorting))));
        Assert.Single(await Analyze(Generate(compilation, Component("Heroes.Read.Other", sorting))));
    }

    [Theory(DisplayName = "Generated output paths do not impose an Infrastructure source directory")]
    [InlineData("Generated/Components.cs")]
    [InlineData("obj/Release/Components.cs")]
    [InlineData("Components.g.cs")]
    public async Task GeneratedFiles(string file)
    {
        var reference = PersistenceWorkspace.CompileReference(Application, $"namespace {ModelNamespace};\n" + Models);
        var source = Component("Heroes.Read.List", Mapper + Sorting);

        var diagnostics = await Analyze(PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [(file, source)]).AddReferences(reference));

        Assert.Empty(diagnostics);
    }

    [Fact(DisplayName = "A type implementing both contracts receives one diagnostic for the same misplaced model")]
    public async Task BothContracts()
    {
        var reference = PersistenceWorkspace.CompileReference(Application, $"namespace {ModelNamespace};\n" + Models);
        var mapper = Mapper.Replace("class HeroMapper", "partial class HeroComponent", StringComparison.Ordinal);
        var sorting = Sorting.Replace("HeroSorting", "HeroComponent", StringComparison.Ordinal);
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, []).AddReferences(reference);

        var diagnostic = Assert.Single(await Analyze(Generate(compilation, Component("Heroes.Read.Other", mapper + sorting))));

        Assert.Equal("HeroComponent", Identifier(diagnostic));
    }

    [Fact(DisplayName = "An unresolved model does not raise an analyzer exception during editing")]
    public async Task MissingModelType()
    {
        var source = Component("Heroes.Read.List", Sorting.Replace("Hero>", "Missing>", StringComparison.Ordinal));
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Component.cs", source)]);

        var diagnostics = await compilation.WithAnalyzers([new ReadModelComponentAnalyzer()])
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);

        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "AD0001");
    }

    private static string Component(string target, string body, string modelNamespace = ModelNamespace) => $$"""
        using System.Linq;
        using PANiXiDA.Core.Application.Querying.Sorting;
        using {{modelNamespace}};
        namespace Sample.Game.Infrastructure.Persistence.Features.{{target}};
        {{body}}
        """;

    private static string Identifier(Diagnostic diagnostic) =>
        diagnostic.Location.SourceTree!.GetText(TestContext.Current.CancellationToken).ToString(diagnostic.Location.SourceSpan);

    private static Compilation Generate(Compilation compilation, string source)
    {
        var driver = CSharpGeneratorDriver.Create([new Components(source).AsSourceGenerator()], parseOptions: PersistenceWorkspace.ParseOptions);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var updated, out var errors, TestContext.Current.CancellationToken);
        Assert.Empty(errors);
        return updated;
    }

    private static async Task<Diagnostic[]> Analyze(Compilation compilation)
    {
        var token = TestContext.Current.CancellationToken;
        Assert.Empty(compilation.GetDiagnostics(token).Where(item => item.Severity == DiagnosticSeverity.Error));
        var diagnostics = await compilation.WithAnalyzers([new PersistenceArchitectureAnalyzer(), new ReadModelComponentAnalyzer()],
            new AnalyzerOptions([], new PersistenceWorkspace.Configuration())).GetAnalyzerDiagnosticsAsync(token);
        Assert.DoesNotContain(diagnostics, item => item.Id == "AD0001");
        return [.. diagnostics.Where(item => item.Id == "PEF007")];
    }

    private sealed class Components(string source) : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context) =>
            context.RegisterPostInitializationOutput(output => output.AddSource("Components.g.cs", source));
    }
}
