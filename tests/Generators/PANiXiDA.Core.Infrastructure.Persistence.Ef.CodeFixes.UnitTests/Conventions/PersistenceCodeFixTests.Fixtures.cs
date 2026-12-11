using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Host;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.CodeFixes.UnitTests;

public sealed partial class PersistenceCodeFixTests
{
    private sealed class GeneratedPartialFixture : IDisposable
    {
        private readonly DirectoryInfo _directory;

        internal AnalyzerReference Reference { get; }

        internal GeneratedPartialFixture(string source = """
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
            internal partial class OldRepository;
            """)
        {
            var code = Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(source, quote: true);
            var compilation = PersistenceWorkspace.Create("GeneratedPartial", [("Generator.cs", $$"""
                using Microsoft.CodeAnalysis;

                [Generator(LanguageNames.CSharp)]
                public sealed class GeneratedPartial : IIncrementalGenerator
                {
                    public void Initialize(IncrementalGeneratorInitializationContext context) =>
                        context.RegisterPostInitializationOutput(static output => output.AddSource("HeroesRepository.cs", {{code}}));
                }
                """)]);
            using var stream = new MemoryStream();
            var emitted = compilation.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));

            _directory = Directory.CreateTempSubdirectory("GeneratedPartial");
            var path = Path.Combine(_directory.FullName, "GeneratedPartial.dll");
            File.WriteAllBytes(path, stream.ToArray());
            Reference = new AnalyzerFileReference(path, new TestAnalyzerAssemblyLoader());
        }

        public void Dispose() => _directory.Delete(recursive: true);

        private sealed class TestAnalyzerAssemblyLoader : IAnalyzerAssemblyLoader
        {
            public void AddDependencyLocation(string fullPath) { }

            public System.Reflection.Assembly LoadFromPath(string fullPath) => System.Reflection.Assembly.Load(File.ReadAllBytes(fullPath));
        }
    }

    private sealed class HostWithoutCompilation(HostWorkspaceServices fallback, string language) : HostServices
    {
        internal const string PlainText = "PlainText";

        protected override HostWorkspaceServices CreateWorkspaceServices(Workspace workspace) => new WorkspaceServices(this, workspace, fallback, language);

        private sealed class WorkspaceServices(HostWithoutCompilation host, Workspace workspace, HostWorkspaceServices fallback, string language) : HostWorkspaceServices
        {
            public override HostServices HostServices => host;
            public override Workspace Workspace => workspace;
            public override IEnumerable<string> SupportedLanguages => fallback.SupportedLanguages.Append(language).Distinct();
            public override bool IsSupported(string languageName) => languageName == language || fallback.IsSupported(languageName);
            public override HostLanguageServices GetLanguageServices(string languageName) => languageName == language
                ? new LanguageServices(this, languageName, fallback.IsSupported(languageName) ? fallback.GetLanguageServices(languageName) : null)
                : fallback.GetLanguageServices(languageName);
            public override TWorkspaceService? GetService<TWorkspaceService>() where TWorkspaceService : default => fallback.GetService<TWorkspaceService>();
            public override IEnumerable<TLanguageService> FindLanguageServices<TLanguageService>(MetadataFilter filter) => [];
        }

        private sealed class LanguageServices(HostWorkspaceServices workspace, string language, HostLanguageServices? fallback) : HostLanguageServices
        {
            public override HostWorkspaceServices WorkspaceServices => workspace;
            public override string Language => language;
            public override TLanguageService? GetService<TLanguageService>() where TLanguageService : default =>
                fallback is not null && typeof(TLanguageService).Name != "ICompilationFactoryService" ? fallback.GetService<TLanguageService>() : default;
        }
    }
}
