namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.SourceGenerators.UnitTests.Read.Sorting;

public sealed partial class SortingGeneratorTests
{
    [Fact(DisplayName = "Sorting generator emits typed nullable nested selectors and ignores unsupported members")]
    public void Generate_EmitsTypedPropertyPaths()
    {
        var source = """
            public class BaseModel { public int Inherited { get; init; } }
            public class Model : BaseModel
            {
                public string Name { get; init; } = "";
                public Department? Department { get; init; }
                public Detail? Detail { get; init; }
                public Department Other { get; init; } = new();
                public List<string> Collection { get; init; } = [];
                public string[] Array { get; init; } = [];
                public object Object { get; init; } = new();
                public System.Type Type { get; init; } = typeof(object);
                public IntPtr Pointer { get; init; }
                public string this[int index] => "";
                public static string Static => "";
                public string WriteOnly { set { } }
                public string Private { private get; set; } = "";
            }
            public class Department
            {
                public string Name { get; init; } = "";
                public int Rank { get; init; }
                public Model? Parent { get; init; }
            }
            public record struct Detail(DateTimeOffset Date);
            public partial class Sorting : IReadModelSorting<Model>
            {
                public static SortingParameters DefaultSorting { get; } = SortingParameters.None;
            }
            public partial class Sorting : IReadModelSorting<Model> { }
            """;

        var result = Generate(source);

        var generated = result.GeneratedSources.Should().ContainSingle().Subject.SourceText.ToString();
        generated.Should().ContainAll("item.@Department.@Name", "item.@Department == null", "default(int?)", "item.@Detail.Value.@Date", "item.@Other.@Rank", "item.@Inherited");
        generated.Should().NotContain("item.@Collection").And.NotContain("item.@Array").And.NotContain("item.@Object")
            .And.NotContain("item.@Type")
            .And.NotContain("item.@Pointer")
            .And.NotContain("item.@Static").And.NotContain("item.@Private").And.NotContain("item.@WriteOnly").And.NotContain(".@Parent.@Department");
        generated.Should().ContainAll("item.@Department.@Parent.@Name", "item.@Other.@Parent.@Inherited");
        generated.Should().NotContain("System.Reflection").And.NotContain("MakeGenericMethod").And.NotContain(".Compile(");
    }

    [Fact(DisplayName = "Sorting generator includes scalar fields at recursive boundaries and stops further descent")]
    public void Generate_WhenPropertiesAreRecursive_StopsAtRepeatedTypeDefinitions()
    {
        var result = Generate("""
            public record Node(string Name, Node? Parent);
            public record Recursive<T>(string Name, Recursive<List<T>>? Next);
            public record Model(string Name, Model? Parent, Model? Other, Node Node, Recursive<int> Recursive);
            public partial class Sorting : IReadModelSorting<Model>
            {
                public static SortingParameters DefaultSorting { get; } = SortingParameters.None;
            }
            """);

        var generated = result.GeneratedSources.Should().ContainSingle().Subject.SourceText.ToString();
        generated.Should().ContainAll("\"Parent.Name\"", "\"Other.Name\"", "\"Node.Parent.Name\"", "\"Recursive.Next.Name\"",
            "item.@Parent == null ? default(string?) : item.@Parent.@Name");
        generated.Should().NotContain("\"Parent.Parent.Name\"").And.NotContain("\"Other.Parent.Name\"")
            .And.NotContain("\"Node.Parent.Parent.Name\"").And.NotContain("\"Recursive.Next.Next.Name\"");
    }

    [Theory(DisplayName = "Sorting generator supports scalar types")]
    [InlineData("string")]
    [InlineData("bool")]
    [InlineData("int")]
    [InlineData("decimal")]
    [InlineData("double")]
    [InlineData("Guid")]
    [InlineData("DateTime")]
    [InlineData("DateTimeOffset")]
    [InlineData("DateOnly")]
    [InlineData("TimeOnly")]
    [InlineData("TimeSpan")]
    [InlineData("DayOfWeek")]
    public void Generate_SupportsScalarTypes(string type)
    {
        var result = Generate($$"""
            public record Model({{type}} Value, {{type}}? Optional);
            public partial class Sorting : IReadModelSorting<Model>
            {
                public static SortingParameters DefaultSorting { get; } = SortingParameters.None;
            }
            """);

        result.GeneratedSources.Should().ContainSingle().Subject.SourceText.ToString().Should().ContainAll("item.@Value", "item.@Optional");
    }

    [Fact(DisplayName = "Sorting generator preserves nullable projection annotations and guards root values")]
    public void Generate_PreservesNullableProjection()
    {
        var result = Generate("""
            public record Model(string Name, int Rank, Department? Department);
            public record Department(int Rank);
            public partial class Sorting : IReadModelSorting<Model?>
            {
                public static SortingParameters DefaultSorting { get; } = SortingParameters.None;
            }
            """);

        var generated = result.GeneratedSources.Should().ContainSingle().Subject.SourceText.ToString();
        generated.Should().ContainAll("IQueryable<global::Model?>", "IReadModelSorting<global::Model?>",
            "item == null ? default(int?) : item.@Rank", "item == null || item.@Department == null");
    }

    [Fact(DisplayName = "Sorting generator unwraps nullable value type projections and guards root values")]
    public void Generate_SupportsNullableValueTypeProjection()
    {
        var result = Generate("""
            public readonly record struct Model(int Rank, Department? Department);
            public readonly record struct Department(int Rank);
            public partial class Sorting : IReadModelSorting<Model?>
            {
                public static SortingParameters DefaultSorting { get; } = SortingParameters.None;
            }
            """);

        var generated = result.GeneratedSources.Should().ContainSingle().Subject.SourceText.ToString();
        generated.Should().ContainAll("IQueryable<global::Model?>", "IReadModelSorting<global::Model?>",
            "!item.HasValue ? default(int?) : item.Value.@Rank",
            "!item.HasValue || item.Value.@Department == null", "new global::Model(");
        generated.Should().NotContain("\"HasValue\"").And.NotContain("\"Value.Rank\"");
    }

    [Fact(DisplayName = "Sorting generator supports non-nullable value type projections")]
    public void Generate_SupportsValueTypeProjection()
    {
        var result = Generate("""
            public readonly record struct Model(int Rank);
            public partial class Sorting : IReadModelSorting<Model>
            {
                public static SortingParameters DefaultSorting { get; } = SortingParameters.None;
            }
            """);

        result.GeneratedSources.Should().ContainSingle().Subject.SourceText.ToString()
            .Should().Contain("item.@Rank").And.NotContain("item == null");
    }

    [Fact(DisplayName = "Sorting generator maps positional constructors using typed expressions without runtime discovery")]
    public void Generate_MapsPositionalConstructors()
    {
        var result = Generate("""
            public record Base { public required int Field; }
            public record Model(string? Name, Detail? Detail) : Base
            {
                public required string Other { get; init; }
                public Model(int number) : this(number.ToString(), null) { }
            }
            public readonly record struct Detail(int Rank);
            public partial class Sorting : IReadModelSorting<Model>
            {
                public static SortingParameters DefaultSorting { get; } = SortingParameters.None;
            }
            """);

        var generated = result.GeneratedSources.Should().ContainSingle().Subject.SourceText.ToString();
        generated.Should().ContainAll("SortingProjectionRewriter", "new global::Model(", "new global::Detail(", "@Other = default!", "@Field = default!");
        generated.Should().NotContain("GetProperty").And.NotContain("GetParameters").And.NotContain("GetConstructor")
            .And.NotContain("System.Reflection").And.NotContain("MakeGenericMethod").And.NotContain(".Compile(");
        generated.Should().Contain("DynamicDependency(global::System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicProperties");
    }

    [Theory(DisplayName = "Sorting generator does not map customized positional properties to constructor arguments")]
    [InlineData("record")]
    [InlineData("record struct")]
    public void Generate_SkipsCustomizedPositionalProperties(string kind)
    {
        var result = Generate($$"""
            public {{kind}} Model(int Rank)
            {
                public int Rank { get; init; } = -Rank;
            }
            public partial class Sorting : IReadModelSorting<Model>
            {
                public static SortingParameters DefaultSorting { get; } = SortingParameters.None;
            }
            """);

        result.GeneratedSources.Should().ContainSingle().Subject.SourceText.ToString()
            .Should().Contain("item.@Rank").And.NotContain("SortingProjectionRewriter");
    }

    [Fact(DisplayName = "Sorting generator does not map inherited positional properties to derived constructor arguments")]
    public void Generate_SkipsInheritedPositionalProperties()
    {
        var result = Generate("""
            public record Base(int Rank);
            public record Model(int Rank) : Base(-Rank);
            public partial class Sorting : IReadModelSorting<Model>
            {
                public static SortingParameters DefaultSorting { get; } = SortingParameters.None;
            }
            """);

        result.GeneratedSources.Should().ContainSingle().Subject.SourceText.ToString()
            .Should().Contain("item.@Rank").And.NotContain("SortingProjectionRewriter");
    }
}
