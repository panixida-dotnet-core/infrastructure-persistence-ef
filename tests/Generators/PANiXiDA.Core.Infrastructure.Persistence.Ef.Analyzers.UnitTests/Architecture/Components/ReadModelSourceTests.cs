using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Architecture.Components;

public sealed class ReadModelSourceTests
{
    private const string Application = "Sample.Game.Application";
    private const string ModelId = "T:Unrelated.Hero";
    private const string Prefix = "PANiXiDA.Core.Application.ReadModelSource.v1:";
    private const string Models = """
        namespace Unrelated;
        public sealed record Hero : PANiXiDA.Core.Application.Querying.IReadModel;
        public sealed record Other;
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

    [Theory(DisplayName = "Both contracts use physical source metadata even when the model namespace is unrelated")]
    [InlineData("Heroes/List", "Heroes.Read.List", false)]
    [InlineData("Heroes/Common", "Heroes.Read.Common", false)]
    [InlineData("Heroes/List", "Heroes.Read.List", true)]
    [InlineData("Heroes/class", "Heroes.Read.@class", true)]
    [InlineData("Heroes/Common", "Heroes.Read.Common", true)]
    public async Task MatchingComponents(string source, string target, bool projectReference)
    {
        var compilation = PersistenceWorkspace.Create(Application, [("Model.cs", Metadata(source) + Models)]);
        MetadataReference reference = projectReference ? compilation.ToMetadataReference() : Emit(compilation);

        var diagnostics = await Analyze(reference, Component(target, Mapper + Sorting));

        Assert.Empty(diagnostics);
    }

    [Theory(DisplayName = "Layout and source diagnostics agree on the physical slice of authored components")]
    [InlineData("Heroes/Details", "Details", "Details", "")]
    [InlineData("Heroes/Common", "Common", "Common", "")]
    [InlineData("Heroes/class", "@class", "class", "")]
    [InlineData("Heroes/Details", "List", "List", "PEF007,PEF007,PEF026,PEF026")]
    [InlineData("Heroes/Details", "Details", "List", "PEF007,PEF007")]
    [InlineData(null, "List", "List", "PEF026,PEF026")]
    [InlineData(null, "Details", "Details", "PEF007,PEF007,PEF026,PEF026")]
    public async Task ComponentLayout(string? location, string componentSlice, string folder, string expected)
    {
        const string modelNamespace = Application + ".Heroes.Read.List";
        var source = Metadata(location, "T:" + modelNamespace + ".Hero") + Models.Replace("Unrelated", modelNamespace, StringComparison.Ordinal);
        var reference = PersistenceWorkspace.CompileReference(Application, source);
        var directory = $"Persistence/Features/Heroes/Read/{folder}/";
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure,
            [(directory + "HeroMapper.cs", InSlice(Mapper)), (directory + "HeroSorting.cs", InSlice(Sorting))]).AddReferences(reference);
        var token = TestContext.Current.CancellationToken;
        Assert.Empty(compilation.GetDiagnostics(token).Where(item => item.Severity == DiagnosticSeverity.Error));

        var diagnostics = await compilation.WithAnalyzers([new PersistenceArchitectureAnalyzer(), new ReadModelSourceAnalyzer()],
            new AnalyzerOptions([], new PersistenceWorkspace.Configuration())).GetAnalyzerDiagnosticsAsync(token);

        Assert.Equal(expected, string.Join(",", diagnostics.Select(item => item.Id).Order()));

        string InSlice(string body) => Component("Heroes.Read." + componentSlice, body).Replace("Unrelated", modelNamespace, StringComparison.Ordinal);
    }

    [Theory(DisplayName = "Nullable struct sorters resolve the underlying Application model before checking the source path")]
    [InlineData("Heroes/List", true)]
    [InlineData("Heroes/Other", false)]
    [InlineData(null, false)]
    public async Task NullableSorter(string? location, bool valid)
    {
        var models = Models.Replace("sealed record Hero", "readonly record struct Hero", StringComparison.Ordinal);
        var reference = PersistenceWorkspace.CompileReference(Application, Metadata(location) + models);
        var sorting = Sorting.Replace("Hero>", "Hero?>", StringComparison.Ordinal);

        var diagnostics = await Analyze(reference, Component("Heroes.Read.List", sorting));

        if (valid)
        {
            Assert.Empty(diagnostics);
        }
        else
        {
            Assert.Contains(location is null ? "missing" : "Heroes.Read.Other", Assert.Single(diagnostics).GetMessage());
        }
    }

    [Theory(DisplayName = "A moved model reports both concrete components against the final Application slice")]
    [InlineData("Heroes/Details", "Heroes.Read.Details")]
    [InlineData("Units/List", "Units.Read.List")]
    [InlineData("Heroes/Common", "Heroes.Read.Common")]
    public async Task MovedModel(string source, string expected)
    {
        var reference = PersistenceWorkspace.CompileReference(Application, Metadata(source) + Models);

        var diagnostics = await Analyze(reference, Component("Heroes.Read.List", Mapper + Sorting));

        Assert.Equal(2, diagnostics.Length);
        Assert.All(diagnostics, diagnostic => Assert.Contains("Sample.Game.Infrastructure.Persistence.Features." + expected, diagnostic.GetMessage()));
        Assert.Equal(["HeroMapper", "HeroSorting"], diagnostics.Select(Identifier).Order());
    }

    [Theory(DisplayName = "Missing, invalid or conflicting model metadata never falls back to the namespace")]
    [InlineData(null, null, "missing")]
    [InlineData("", null, "invalid")]
    [InlineData("Heroes", null, "invalid")]
    [InlineData("/List", null, "invalid")]
    [InlineData("Heroes/", null, "invalid")]
    [InlineData("Heroes/Browse/List", null, "invalid")]
    [InlineData("!", null, "conflicting")]
    [InlineData("Heroes/List", "Units/List", "conflicting")]
    [InlineData("Heroes/List", "", "conflicting")]
    public async Task InconsistentSource(string? first, string? second, string reason)
    {
        const string id = "T:Sample.Game.Application.Heroes.Read.List.Hero";
        var source = """
            [assembly: System.Reflection.AssemblyMetadata(null, "ignored")]
            [assembly: System.Reflection.AssemblyMetadata("Unrelated", "ignored")]
            """ + Metadata(first, id) + Metadata(second, id) + Metadata("Heroes/List")
            + Metadata("Heroes/List", "T:Other.Hero") + Models.Replace("Unrelated", "Sample.Game.Application.Heroes.Read.List", StringComparison.Ordinal);
        var reference = PersistenceWorkspace.CompileReference(Application, source);
        var component = Component("Heroes.Read.List", Sorting).Replace("Unrelated", "Sample.Game.Application.Heroes.Read.List", StringComparison.Ordinal);

        var diagnostics = await Analyze(reference, component);

        Assert.Contains(reason, Assert.Single(diagnostics).GetMessage());
    }

    [Fact(DisplayName = "Unresolved read model types during editing produce no analyzer exceptions")]
    public async Task MissingModelType()
    {
        var source = Component("Heroes.Read.List", Sorting.Replace("Hero>", "Missing>", StringComparison.Ordinal));
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Component.cs", source)]);

        var diagnostics = await compilation.WithAnalyzers([new ReadModelSourceAnalyzer()])
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);

        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "AD0001");
    }

    [Fact(DisplayName = "An incomplete Application reference does not cause an analyzer exception")]
    public async Task IncompleteMetadata()
    {
        var assembly = PersistenceWorkspace.Create(Application,
            [("Model.cs", "[assembly: System.Reflection.AssemblyMetadata(\"incomplete\")]" + Models)]);
        var reference = assembly.ToMetadataReference();

        var diagnostics = await Analyze(reference, Component("Heroes.Read.List", Mapper));

        Assert.Contains("missing", Assert.Single(diagnostics).GetMessage());
    }

    [Fact(DisplayName = "Repeated matching metadata is harmless and a null value cannot certify a location")]
    public async Task RepeatedMetadata()
    {
        var same = PersistenceWorkspace.CompileReference(Application, Metadata("Heroes/List") + Metadata("Heroes/List") + Models);
        var invalid = PersistenceWorkspace.CompileReference(Application, $"[assembly: System.Reflection.AssemblyMetadata(\"{Prefix}{ModelId}\", null)]" + Models);
        var source = Component("Heroes.Read.List", Mapper);

        Assert.Empty(await Analyze(same, source));
        Assert.Contains("invalid", Assert.Single(await Analyze(invalid, source)).GetMessage());
    }

    [Theory(DisplayName = "A model must implement the marker in the matching module even with plausible metadata")]
    [InlineData("Sample.Other.Application", "Hero")]
    [InlineData(Application, "Other")]
    [InlineData(Application, "Hero[]")]
    public async Task WrongModuleOrMarker(string assembly, string type)
    {
        var reference = PersistenceWorkspace.CompileReference(assembly, Metadata("Heroes/List") + Metadata("Heroes/List", "T:Unrelated.Other") + Models);
        var sorting = Sorting.Replace("Hero>", type + ">", StringComparison.Ordinal);

        var diagnostics = await Analyze(reference, Component("Heroes.Read.List", sorting));

        Assert.Contains(Application, Assert.Single(diagnostics).GetMessage());
    }

    [Theory(DisplayName = "A generated component produces a source diagnostic at the identifier even without an authored part")]
    [InlineData(true, "HeroSorting.cs")]
    [InlineData(false, "Sorting.g.cs")]
    public async Task GeneratedSorting(bool hasAuthorPart, string file)
    {
        var reference = PersistenceWorkspace.CompileReference(Application, Models);
        var source = Component("Heroes.Read.List", hasAuthorPart ? "internal sealed partial class HeroSorting;" : "");
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("HeroSorting.cs", source)]).AddReferences(reference);
        var driver = CSharpGeneratorDriver.Create([new GeneratedSortingSource().AsSourceGenerator()], parseOptions: PersistenceWorkspace.ParseOptions);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var updated, out var errors, TestContext.Current.CancellationToken);
        Assert.Empty(errors);

        var diagnostic = Assert.Single(await Analyze(updated));

        Assert.Equal("HeroSorting", Identifier(diagnostic));
        Assert.EndsWith(file, diagnostic.Location.SourceTree!.FilePath);
    }

    [Fact(DisplayName = "Only concrete Infrastructure classes with real EF contracts are checked, including inherited contracts")]
    public async Task Scope()
    {
        var reference = PersistenceWorkspace.CompileReference(Application, Models);
        var body = Sorting.Replace("sealed partial", "abstract", StringComparison.Ordinal)
            + """
              internal sealed class Inherited : HeroSorting;
              internal interface IReadModelSorting<T>;
              internal sealed class Lookalike : IReadModelSorting<Hero>;
              internal sealed class UnrelatedComponent;
              """;
        var source = Component("Heroes.Read.List", body);

        Assert.Equal("Inherited", Identifier(Assert.Single(await Analyze(reference, source))));
        Assert.Empty(await Analyze(reference, source, "Sample.Game.Presentation"));
    }

    private static string Component(string target, string body) => $$"""
        using System.Linq;
        using PANiXiDA.Core.Application.Querying.Sorting;
        using Unrelated;
        namespace Sample.Game.Infrastructure.Persistence.Features.{{target}};
        {{body}}
        """;

    private static string Metadata(string? value, string model = ModelId) =>
        value is null ? "" : $"[assembly: System.Reflection.AssemblyMetadata(\"{Prefix}{model}\", \"{value}\")]\n";

    private static string Identifier(Diagnostic diagnostic) =>
        diagnostic.Location.SourceTree!.GetText(TestContext.Current.CancellationToken).ToString(diagnostic.Location.SourceSpan);

    private static PortableExecutableReference Emit(Compilation compilation)
    {
        using var stream = new MemoryStream();
        Assert.True(compilation.Emit(stream, cancellationToken: TestContext.Current.CancellationToken).Success);
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    private static Task<Diagnostic[]> Analyze(MetadataReference reference, string source, string assembly = PersistenceWorkspace.Infrastructure) =>
        Analyze(PersistenceWorkspace.Create(assembly, [("Component.cs", source)]).AddReferences(reference));

    private static async Task<Diagnostic[]> Analyze(Compilation compilation)
    {
        var token = TestContext.Current.CancellationToken;
        Assert.Empty(compilation.GetDiagnostics(token).Where(item => item.Severity == DiagnosticSeverity.Error));
        var diagnostics = await compilation.WithAnalyzers([new ReadModelSourceAnalyzer()],
            new AnalyzerOptions([], new PersistenceWorkspace.Configuration())).GetAnalyzerDiagnosticsAsync(token);
        Assert.All(diagnostics, item => Assert.Equal("PEF026", item.Id));
        return [.. diagnostics];
    }

    private sealed class GeneratedSortingSource : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context) =>
            context.RegisterPostInitializationOutput(output => output.AddSource("Sorting.g.cs", Component("Heroes.Read.List", Sorting)));
    }
}
