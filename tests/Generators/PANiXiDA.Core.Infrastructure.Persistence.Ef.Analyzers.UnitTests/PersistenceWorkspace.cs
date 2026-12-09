using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Tests;

internal static class PersistenceWorkspace
{
    internal const string Module = "Sample.Game";
    internal const string Infrastructure = Module + ".Infrastructure";
    internal const string Root = "/workspace/" + Infrastructure + "/";

    internal static readonly ImmutableArray<MetadataReference> References =
    [
        .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path))
    ];

    internal static readonly CSharpCompilationOptions CompilationOptions = new(OutputKind.DynamicallyLinkedLibrary,
        nullableContextOptions: NullableContextOptions.Enable);

    internal static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview);

    internal static Task<Diagnostic[]> AnalyzeAsync((string Path, string Source)[] sources, string[] options,
        string assemblyName = Infrastructure, bool compile = true, params MetadataReference[] references) =>
        AnalyzeConfiguredAsync(sources, new Configuration(options), assemblyName, compile, references);

    internal static Task<Diagnostic[]> AnalyzeConfiguredAsync((string Path, string Source)[] sources,
        Configuration configuration, string assemblyName = Infrastructure, bool compile = true, params MetadataReference[] references) =>
        AnalyzeCompilationAsync(Create(assemblyName, sources).AddReferences(references), configuration, compile);

    internal static async Task<Diagnostic[]> AnalyzeCompilationAsync(CSharpCompilation compilation, Configuration configuration, bool compile)
    {
        if (compile)
        {
            Assert.Empty(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        }

        var diagnostics = await compilation.WithAnalyzers([new PersistenceArchitectureAnalyzer(), new PersistenceMigrationAnalyzer()],
            new AnalyzerOptions([], configuration)).GetAnalyzerDiagnosticsAsync();
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "AD0001");
        return [.. diagnostics.OrderBy(diagnostic => diagnostic.Id).ThenBy(diagnostic => diagnostic.Location.SourceSpan.Start)];
    }

    internal static CSharpCompilation Create(string? assemblyName, (string Path, string Source)[] sources)
    {
        var trees = sources.Select(source => CSharpSyntaxTree.ParseText(source.Source, ParseOptions,
            Path.IsPathRooted(source.Path) ? source.Path : Root + source.Path));
        return CSharpCompilation.Create(assemblyName, trees, References, CompilationOptions);
    }

    internal static MetadataReference CompileReference(string assembly, string source)
    {
        using var stream = new MemoryStream();
        var result = Create(assembly, [("Reference.cs", source)]).Emit(stream);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    internal sealed class Configuration(string[] groups, bool includeProjectDirectory = true,
        Dictionary<string, string>? forSource = null) : AnalyzerConfigOptionsProvider
    {
        private readonly Options _global = new(groups.ToDictionary(group => "panixida_ef." + group, _ => "true")
            .Concat(includeProjectDirectory ? [new KeyValuePair<string, string>("build_property.MSBuildProjectDirectory", Root)] : [])
            .ToDictionary());

        public override AnalyzerConfigOptions GlobalOptions => _global;

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) =>
            tree.FilePath.Contains("/Migrations/", StringComparison.Ordinal)
                ? new Options(new Dictionary<string, string> { ["generated_code"] = "true" })
                : new Options(forSource ?? []);

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => new Options([]);
    }

    private sealed class Options(Dictionary<string, string> values) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value) => values.TryGetValue(key, out value!);
    }
}
