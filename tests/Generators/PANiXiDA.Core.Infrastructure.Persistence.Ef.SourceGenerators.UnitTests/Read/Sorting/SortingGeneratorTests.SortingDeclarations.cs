using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Generators.Read.Sorting;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.SourceGenerators.UnitTests.Read.Sorting;

public sealed partial class SortingGeneratorTests
{
    [Theory(DisplayName = "Sorting generator reports unsupported sorting type declarations")]
    [InlineData("public class Sorting", "Model", "PEF101")]
    [InlineData("public partial class Sorting<T>", "T", "PEF102")]
    [InlineData("file partial class Sorting", "Model", "PEF101")]
    public void Generate_ReportsInvalidSorting(string declaration, string projection, string diagnostic)
    {
        var result = Generate($$"""
            public record Model(string Name);
            {{declaration}} : IReadModelSorting<{{projection}}>
            {
                public static SortingParameters DefaultSorting { get; } = SortingParameters.None;
            }
            """, diagnostic);

        result.GeneratedSources.Should().BeEmpty();
    }

    [Fact(DisplayName = "Sorting generator detects case-insensitive path collisions")]
    public void Generate_RejectsAmbiguousFields()
    {
        Generate("""
            public record Model(string Name, string name);
            public partial class Sorting : IReadModelSorting<Model>
            {
                public static SortingParameters DefaultSorting { get; } = SortingParameters.None;
            }
            """, "PEF103");
    }

    [Fact(DisplayName = "Sorting generator permits a custom sorting implementation without partial")]
    public void Generate_PreservesCustomSorting()
    {
        var result = Generate("""
            public record Model(string Name);
            public class Sorting : IReadModelSorting<Model>
            {
                public static SortingParameters DefaultSorting { get; } = SortingParameters.None;
                public static IQueryable<Model> ApplySorting(IQueryable<Model> query, SortingParameters sortingParameters) => query;
            }
            """);

        result.GeneratedSources.Should().BeEmpty();
    }

    [Theory(DisplayName = "Sorting generator supports nested sorting classes and records")]
    [InlineData("class")]
    [InlineData("struct")]
    [InlineData("record class")]
    [InlineData("record struct")]
    public void Generate_SupportsNestedSortingTypes(string kind)
    {
        var result = Generate($$"""
            namespace Example;
            public record Model(int @event);
            public partial class Outer<T>
            {
                public partial {{kind}} Sorting : IReadModelSorting<Model>
                {
                    public static SortingParameters DefaultSorting { get; } = SortingParameters.None;
                }
            }
            """);

        result.GeneratedSources.Should().ContainSingle().Subject.SourceText.ToString().Should().Contain("item.@event");
    }

    [Fact(DisplayName = "Sorting generator accepts a model without sortable fields")]
    public void Generate_SupportsEmptyModels()
    {
        Generate("""
            public record Model;
            public partial class Sorting : IReadModelSorting<Model>
            {
                public static SortingParameters DefaultSorting { get; } = SortingParameters.None;
            }
            """);
    }

    [Fact(DisplayName = "Sorting generator maps plain positional records and nested record structs from a referenced assembly")]
    public void Generate_ReadsReferencedModels()
    {
        var models = CSharpCompilation.Create("ExternalModels", [CSharpSyntaxTree.ParseText("""
            namespace External;
            public interface IBase { int Rank { get; } }
            public interface IDepartment : IBase { string Name { get; } }
            public record struct Detail(int Rank)
            {
                public string WriteOnly { set { } }
                public Detail(string Rank) : this(int.Parse(Rank)) { }
                public Detail(string WriteOnly, int unused) : this(0) { }
            }
            public class Container<T>
            {
                public record Model(T Value, IDepartment Department, Detail Detail);
            }
            """, cancellationToken: TestContext.Current.CancellationToken)], References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        models.Emit(stream, cancellationToken: TestContext.Current.CancellationToken).Success.Should().BeTrue();

        var result = Generate("""
            public partial class Sorting : IReadModelSorting<External.Container<int>.Model>
            {
                public static SortingParameters DefaultSorting { get; } = SortingParameters.None;
            }
            """, additionalReference: MetadataReference.CreateFromImage(stream.ToArray()));

        result.GeneratedSources.Should().ContainSingle().Subject.SourceText.ToString().Should().ContainAll(
            "item.@Value", "item.@Department.@Rank", "item.@Department.@Name", "item.@Detail.@Rank",
            "new global::External.Container<int>.Model", "new global::External.Detail");
        result.GeneratedSources[0].SourceText.ToString().Should().NotContain("new global::External.Detail(default(string)");
    }

    [Theory(DisplayName = "Sorting generator rejects open generic projections")]
    [InlineData("Model<T>")]
    [InlineData("Model<T[]>")]
    [InlineData("Container<T>.Model")]
    public void Generate_RejectsOpenGenericProjection(string projection)
    {
        Generate($$"""
            public record Model<T>(T Value);
            public class Container<T> { public record Model(T Value); }
            public partial class Sorting<T> : IReadModelSorting<{{projection}}>
            {
                public static SortingParameters DefaultSorting { get; } = SortingParameters.None;
            }
            """, "PEF102");
    }

    [Fact(DisplayName = "Sorting generator ignores abstract sorting types and unrelated contracts")]
    public void Generate_IgnoresUnrelatedTypes()
    {
        var result = Generate("""
            public interface IOther { }
            public class Other : IOther { }
            public interface IMore : IOther { }
            public record Model : PANiXiDA.Core.Application.Querying.IReadModel;
            public class DbModel : PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models.ReadDbModel<int> { }
            public class Mapper : IReadModelMapper<int, DbModel, Model>
            {
                public static IQueryable<Model> ProjectTo(IQueryable<DbModel> query) => throw new NotImplementedException();
            }
            public abstract class Sorting : IReadModelSorting<Model>
            {
                public static SortingParameters DefaultSorting { get; } = SortingParameters.None;
                public static IQueryable<Model> ApplySorting(IQueryable<Model> query, SortingParameters sortingParameters) => query;
            }
            """);

        result.GeneratedSources.Should().BeEmpty();
    }

    [Fact(DisplayName = "Sorting generator ignores projects without the EF sorting type contract")]
    public void Generate_IgnoresProjectsWithoutEf()
    {
        var references = References.Where(reference => !reference.Display!.EndsWith("PANiXiDA.Core.Infrastructure.Persistence.Ef.dll", StringComparison.OrdinalIgnoreCase));
        var compilation = CSharpCompilation.Create("NoEf", [CSharpSyntaxTree.ParseText("public class Model : object { }", cancellationToken: TestContext.Current.CancellationToken)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var driver = CSharpGeneratorDriver.Create(new SortingGenerator()).RunGenerators(compilation, TestContext.Current.CancellationToken);

        driver.GetRunResult().GeneratedTrees.Should().BeEmpty();
        driver.GetRunResult().Diagnostics.Should().BeEmpty();
    }

    [Fact(DisplayName = "Sorting generator reports multiple projection contracts on one sorting type")]
    public void Generate_RejectsMultipleContracts()
    {
        Generate("""
            public record Model;
            public record Other;
            public partial class Sorting : IReadModelSorting<Model>, IReadModelSorting<Other> { }
            """, "PEF102");
    }

    [Fact(DisplayName = "Sorting requires the consumer to implement DefaultSorting")]
    public void Generate_RequiresDefaultSorting()
    {
        Generate("""
            public record Model(string Name);
            public partial class Sorting : IReadModelSorting<Model> { }
            """, expectedCompilationError: "CS0535");
    }

    [Fact(DisplayName = "Generated sorting supports explicitly implemented default criteria")]
    public void Generate_SupportsExplicitDefaults()
    {
        Generate("""
            public record Model(string Name);
            public partial class Sorting : IReadModelSorting<Model>
            {
                static SortingParameters IReadModelSorting<Model>.DefaultSorting { get; } = SortingParameters.Ascending(nameof(Model.Name));
            }
            """);
    }
}
