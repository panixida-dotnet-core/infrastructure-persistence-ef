using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Modules;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class LayoutTests
{
    [Theory(DisplayName = "A common Application model uses Read Common and sorters require a colocated matching mapper")]
    [InlineData("Common", false, false, "")]
    [InlineData("Common", true, false, "PEF008")]
    [InlineData("Details", false, false, "PEF007,PEF007")]
    [InlineData("Common", false, true, "")]
    [InlineData("Common", true, true, "PEF008")]
    [InlineData("Details", false, true, "PEF007,PEF007")]
    public async Task Components(string folder, bool wrongMapper, bool twoSources, string expected)
    {
        var application = PersistenceWorkspace.CompileReference("Sample.Game.Application", """
            namespace Sample.Game.Application.Heroes.Common.ReadModels;
            public sealed record HeroReadModel : PANiXiDA.Core.Application.Querying.IReadModel;
            public sealed record OtherReadModel : PANiXiDA.Core.Application.Querying.IReadModel;
            """);
        var mapperModel = wrongMapper ? "OtherReadModel" : "HeroReadModel";
        var additionalSource = twoSources ? ".IWithSource<HeroReadDbModel>" : "";
        var additionalParameter = twoSources ? ", IQueryable<HeroReadDbModel> extra" : "";
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [
                ($"Persistence/Features/Heroes/Read/{folder}/{mapperModel}Mapper.cs", $$"""
                    using System.Linq;
                    using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
                    using Sample.Game.Application.Heroes.Common.ReadModels;
                    namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.{{folder}};
                    internal sealed class HeroReadDbModel : PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models.ReadDbModel<int>;
                    internal sealed class {{mapperModel}}Mapper : IReadModelMapper<int, HeroReadDbModel, {{mapperModel}}>{{additionalSource}}
                    {
                        public static IQueryable<{{mapperModel}}> ProjectTo(IQueryable<HeroReadDbModel> query{{additionalParameter}}) => throw new System.Exception();
                    }
                    """),
                ($"Persistence/Features/Heroes/Read/{folder}/HeroReadModelSorting.cs", $$"""
                    using System.Linq;
                    using PANiXiDA.Core.Application.Querying.Sorting;
                    using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;
                    using Sample.Game.Application.Heroes.Common.ReadModels;
                    namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.{{folder}};
                    internal sealed class HeroReadModelSorting : IReadModelSorting<HeroReadModel>
                    {
                        public static SortingParameters DefaultSorting => SortingParameters.None;
                        public static IQueryable<HeroReadModel> ApplySorting(IQueryable<HeroReadModel> query, SortingParameters sorting) => query;
                    }
                    """)
            ], references: [application, s_domain.Value]);
        Assert.Equal(expected, string.Join(",", diagnostics.Where(diagnostic => diagnostic.Id != "PEF010").Select(diagnostic => diagnostic.Id)));
        Assert.Single(diagnostics, diagnostic => diagnostic.Id == "PEF010");
    }

    [Theory(DisplayName = "A partial sorter shares its mapper directory if any declaration is colocated")]
    [InlineData("Details", 0)]
    [InlineData("Elsewhere", 1)]
    public async Task PartialSorterColocation(string mapperFolder, int expected)
    {
        var application = PersistenceWorkspace.CompileReference("Sample.Game.Application", """
            namespace Sample.Game.Application.Heroes.Read.Details;
            public sealed record HeroReadModel : PANiXiDA.Core.Application.Querying.IReadModel;
            """);
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [
                ($"Persistence/Features/Heroes/Read/{mapperFolder}/HeroReadModelMapper.cs", """
                    using System.Linq;
                    using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
                    using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
                    using Sample.Game.Application.Heroes.Read.Details;
                    namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.Details;
                    internal sealed class HeroReadDbModel : ReadDbModel<int>;
                    internal sealed class HeroReadModelMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>
                    {
                        public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> query) => throw new System.Exception();
                    }
                    """),
                ("Persistence/Features/Heroes/Read/Details/HeroReadModelSorting.cs", """
                    using System.Linq;
                    using PANiXiDA.Core.Application.Querying.Sorting;
                    using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;
                    using Sample.Game.Application.Heroes.Read.Details;
                    namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.Details;
                    internal sealed partial class HeroReadModelSorting : IReadModelSorting<HeroReadModel>
                    {
                        public static SortingParameters DefaultSorting => SortingParameters.None;
                        public static IQueryable<HeroReadModel> ApplySorting(IQueryable<HeroReadModel> query, SortingParameters sorting) => query;
                    }
                    """),
                ("Persistence/Features/Heroes/Read/Other/HeroReadModelSorting.cs", """
                    namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.Details;
                    internal sealed partial class HeroReadModelSorting { }
                    """)
            ], references: application);

        Assert.Equal(expected, diagnostics.Count(diagnostic => diagnostic.Id == "PEF008"));
        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "PEF007"
            && diagnostic.Location.SourceTree!.FilePath.Contains("/Other/", StringComparison.Ordinal));
    }

    [Theory(DisplayName = "Colocation uses the directories available in compiler input paths")]
    [InlineData("HeroReadModelMapper.cs", "HeroReadModelSorting.cs", true)]
    [InlineData("Different/HeroReadModelMapper.cs", "HeroReadModelSorting.cs", false)]
    [InlineData("Read\\Details\\HeroReadModelMapper.cs", "Read/Details/HeroReadModelSorting.cs", true)]
    [InlineData("Read/Details/HeroReadModelMapper.cs", "read/details/HeroReadModelSorting.cs", true)]
    [InlineData("Generated/HeroReadModelMapper.cs", "Generated/HeroReadModelSorting.cs", true)]
    [InlineData("obj/HeroReadModelMapper.cs", "obj/HeroReadModelSorting.cs", false)]
    [InlineData("bin/HeroReadModelMapper.cs", "bin/HeroReadModelSorting.cs", false)]
    public void ComponentsWithCompilerPaths(string mapperPath, string sortingPath, bool colocated)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Mapper.cs", """
            using System.Linq;
            using PANiXiDA.Core.Application.Querying;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
            internal sealed record HeroReadModel : IReadModel;
            internal sealed class HeroReadDbModel : ReadDbModel<int>;
            internal sealed class HeroReadModelMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>
            {
                public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> query) => throw new System.Exception();
            }
            """), ("Sorting.cs", """
            using System.Linq;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
            internal sealed class HeroReadModelSorting;
            internal abstract class AbstractMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>
            {
                public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> query) => throw new System.Exception();
            }
            internal readonly struct ValueMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>
            {
                public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> query) => throw new System.Exception();
            }
                internal static class OtherComponents
                {
                    internal sealed record OtherReadModel : PANiXiDA.Core.Application.Querying.IReadModel;
                    internal sealed class OtherReadModelMapper : IReadModelMapper<int, HeroReadDbModel, OtherReadModel>
                    {
                        public static IQueryable<OtherReadModel> ProjectTo(IQueryable<HeroReadDbModel> query) => throw new System.Exception();
                    }
                }
            """)]);
        var trees = compilation.SyntaxTrees.ToArray();
        compilation = compilation.RemoveAllSyntaxTrees().AddSyntaxTrees(trees[0].WithFilePath(mapperPath), trees[1].WithFilePath(sortingPath));
        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var options = new PersistenceOptions(new PersistenceWorkspace.Configuration(includeProjectDirectory: false));
        var module = new PersistenceModule(compilation, options);
        var sorter = compilation.GetTypeByMetadataName("HeroReadModelSorting")!;
        var model = compilation.GetTypeByMetadataName("HeroReadModel")!;

        Assert.Equal(colocated, module.HasColocatedMapper(sorter, model));
    }

    [Fact(DisplayName = "Nullable struct sorters use the underlying mapper and Application slice")]
    public async Task NullableSorterLayout()
    {
        var application = PersistenceWorkspace.CompileReference("Sample.Game.Application", """
            namespace Sample.Game.Application.Heroes.Read.Details;
            public readonly record struct HeroReadModel : PANiXiDA.Core.Application.Querying.IReadModel;
            """);
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [
                ("Persistence/Features/Heroes/Read/Details/HeroReadModelMapper.cs", """
                    using System.Linq;
                    using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
                    using Sample.Game.Application.Heroes.Read.Details;
                    namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.Details;
                    internal sealed class HeroReadDbModel : PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models.ReadDbModel<int>;
                    internal sealed class HeroReadModelMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>
                    {
                        public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> input) => throw new System.Exception();
                    }
                    """),
                ("Persistence/Features/Heroes/Read/Details/HeroReadModelSorting.cs", """
                    using System.Linq;
                    using PANiXiDA.Core.Application.Querying.Sorting;
                    using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;
                    using Sample.Game.Application.Heroes.Read.Details;
                    namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.Details;
                    internal sealed class HeroReadModelSorting : IReadModelSorting<HeroReadModel?>
                    {
                        public static SortingParameters DefaultSorting => SortingParameters.None;
                        public static IQueryable<HeroReadModel?> ApplySorting(IQueryable<HeroReadModel?> query, SortingParameters sorting) => query;
                    }
                    """)
            ], references: application);
        Assert.Empty(diagnostics);
    }

    [Theory(DisplayName = "Invalid component declarations are diagnosed even when they are non-concrete")]
    [InlineData("internal abstract class", "PEF006")]
    [InlineData("internal readonly struct", "PEF006")]
    [InlineData("internal class", "PEF006")]
    public async Task ComponentShape(string declaration, string expected)
    {
        var application = PersistenceWorkspace.CompileReference("Sample.Game.Application", """
            namespace Sample.Game.Application.Heroes.Read.Details;
            public sealed record HeroReadModel : PANiXiDA.Core.Application.Querying.IReadModel;
            """);
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [("Persistence/Features/Heroes/Read/Details/HeroReadModelMapper.cs", $$"""
                using System.Linq;
                using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
                using Sample.Game.Application.Heroes.Read.Details;
                namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.Details;
                internal sealed class HeroReadDbModel : PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models.ReadDbModel<int>;
                {{declaration}} HeroReadModelMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>
                {
                    public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> input) => throw new System.Exception();
                }
                """)], references: [application]);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Theory(DisplayName = "Mapper placement checks the Application model and mapped database aggregate")]
    [InlineData("Sample.Game.Application.Heroes.Read.Details", "HeroReadDbModel", "")]
    [InlineData("Sample.Game.Application.Heroes.Read.Browse.Details", "HeroReadDbModel", "")]
    [InlineData("Sample.Game.Application", "HeroReadDbModel", "PEF007")]
    [InlineData("Sample.Game.Application.Heroes", "HeroReadDbModel", "PEF007")]
    [InlineData("Sample.Game.Application.Heroes.Read", "HeroReadDbModel", "PEF007")]
    [InlineData("Sample.Game.Application.Heroes.Write.Details", "HeroReadDbModel", "PEF007")]
    [InlineData("Sample.Game.Application.Heroes.Common.Views", "HeroReadDbModel", "PEF007")]
    [InlineData("Sample.Game.Features.Heroes.Read.Details", "HeroReadDbModel", "PEF007")]
    [InlineData("Sample.Game.Application.Heroes.Read.Details", "OrphanReadDbModel", "PEF007")]
    [InlineData("Sample.Game.Application.Heroes.Read.Details", "ChildReadDbModel", "PEF007")]
    public async Task MapperSliceAndAggregate(string modelNamespace, string databaseType, string expected)
    {
        var application = PersistenceWorkspace.CompileReference("Sample.Game.Application", $$"""
            namespace {{modelNamespace}};
            public sealed record HeroReadModel : PANiXiDA.Core.Application.Querying.IReadModel;
            """);
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [("Persistence/Features/Heroes/Read/Details/HeroReadModelMapper.cs", $$"""
                using System.Linq;
                using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
                using {{modelNamespace}};
                namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.Details;
                internal sealed class {{databaseType}} : PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models.ReadDbModel<int>;
                internal sealed class HeroReadModelMapper : IReadModelMapper<int, {{databaseType}}, HeroReadModel>
                {
                    public static IQueryable<HeroReadModel> ProjectTo(IQueryable<{{databaseType}}> input) => throw new System.Exception();
                }
                """)], references: [application, s_domain.Value]);
        Assert.Equal(expected, string.Join(",", diagnostics.Where(diagnostic => diagnostic.Id != "PEF010").Select(diagnostic => diagnostic.Id)));
    }

    [Theory(DisplayName = "A model with a matching namespace must also belong to the sibling Application assembly")]
    [InlineData("Sample.Game.Application", "")]
    [InlineData("Sample.Other.Application", "PEF007")]
    public async Task MapperModelAssembly(string assembly, string expected)
    {
        var application = PersistenceWorkspace.CompileReference(assembly, """
            namespace Sample.Game.Application.Heroes.Read.Details;
            public sealed record HeroReadModel : PANiXiDA.Core.Application.Querying.IReadModel;
            """);
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [("Persistence/Features/Heroes/Read/Details/HeroReadModelMapper.cs", """
                using System.Linq;
                using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
                using Sample.Game.Application.Heroes.Read.Details;
                namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.Details;
                internal sealed class HeroReadDbModel : PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models.ReadDbModel<int>;
                internal sealed class HeroReadModelMapper : IReadModelMapper<int, HeroReadDbModel, HeroReadModel>
                {
                    public static IQueryable<HeroReadModel> ProjectTo(IQueryable<HeroReadDbModel> input) => throw new System.Exception();
                }
                """)], references: [application]);
        Assert.Equal(expected, string.Join(",", diagnostics.Select(diagnostic => diagnostic.Id)));
    }

    [Theory(DisplayName = "An incomplete mapper declaration still identifies an invalid Application payload")]
    [InlineData("HeroReadModel", ";")]
    [InlineData("HeroReadModel[]", " : PANiXiDA.Core.Application.Querying.IReadModel;")]
    public async Task InvalidMapperPayload(string payload, string modelDeclaration)
    {
        var application = PersistenceWorkspace.CompileReference("Sample.Game.Application", $$"""
            namespace Sample.Game.Application.Heroes.Read.Details;
            public sealed record HeroReadModel{{modelDeclaration}}
            """);
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [("Persistence/Features/Heroes/Read/Details/HeroReadModelMapper.cs", $$"""
                using System.Linq;
                using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
                using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
                using Sample.Game.Application.Heroes.Read.Details;
                namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.Details;
                internal sealed class HeroReadDbModel : ReadDbModel<int>;
                internal sealed class HeroReadModelMapper : IReadModelMapper<int, HeroReadDbModel, {{payload}}>
                {
                    public static IQueryable<{{payload}}> ProjectTo(IQueryable<HeroReadDbModel> query) => throw new System.Exception();
                }
                """)], compile: false, references: application);

        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "PEF007");
    }
}
