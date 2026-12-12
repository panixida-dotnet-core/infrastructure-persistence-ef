namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.SourceGenerators.UnitTests.Read.Sorting;

public sealed partial class SortingGeneratorTests
{
    [Fact(DisplayName = "Sorting generator rejects an enumeration mapping without a public display name")]
    public void Generate_RejectsEnumerationWithoutDisplayName()
    {
        var source = """
            using PANiXiDA.Core.Domain.Enumerations;

            public sealed class Status(int id, string name) : Enumeration<Status>(id, name);
            public record Model(string Status);
            public partial class Sorting : IReadModelSorting<Model>
            {
                private static readonly EnumerationSortMapping<Model, Status> StatusSort = new(item => item.Status);

                public static SortingParameters DefaultSorting { get; } = SortingParameters.None;
            }
            """;

        var result = Generate(source, expectedDiagnostic: "PEF108");

        result.GeneratedSources.Should().BeEmpty();
    }

    [Theory(DisplayName = "Sorting generator rejects invalid enumeration mapping declarations")]
    [InlineData("private static readonly", "new(item => item.Status.ToUpper())")]
    [InlineData("private static readonly", "new(item => item.Nested.Status)")]
    [InlineData("private static readonly", "new(item => item.Field)")]
    [InlineData("private static readonly", "new(item => item.Hidden)")]
    [InlineData("private static readonly", "new(item => ((Model)item).Status)")]
    [InlineData("private static readonly", "new(item => item[0])")]
    [InlineData("private static readonly", "null!")]
    [InlineData("private static", "new(item => item.Status)")]
    [InlineData("private readonly", "new(item => item.Status)")]
    public void Generate_RejectsInvalidEnumerationMapping(string modifiers, string initializer)
    {
        var result = Generate($$"""
            using PANiXiDA.Core.Domain.Enumerations;

            public sealed class Status(int id, string name) : Enumeration<Status>(id, name)
            {
                public string DisplayName => Name;
            }
            public record Model(string Status)
            {
                public Model Nested => this;
                public readonly string Field = "";
                public string this[int index] => Status;
                internal string Hidden => Status;
            }
            public partial class Sorting : IReadModelSorting<Model>
            {
                {{modifiers}} EnumerationSortMapping<Model, Status> StatusSort = {{initializer}};

                public static SortingParameters DefaultSorting { get; } = SortingParameters.None;
            }
            """, expectedDiagnostic: "PEF108");

        result.GeneratedSources.Should().BeEmpty();
    }

    [Fact(DisplayName = "Sorting generator requires enumeration mappings to have field initializers")]
    public void Generate_RejectsEnumerationMappingAssignedInStaticConstructor()
    {
        var result = Generate("""
            using PANiXiDA.Core.Domain.Enumerations;

            public sealed class Status(int id, string name) : Enumeration<Status>(id, name)
            {
                public string DisplayName => Name;
            }
            public record Model(string Status);
            public partial class Sorting : IReadModelSorting<Model>
            {
                private static readonly EnumerationSortMapping<Model, Status> StatusSort;

                static Sorting() => StatusSort = new(item => item.Status);

                public static SortingParameters DefaultSorting => SortingParameters.None;
            }
            """, expectedDiagnostic: "PEF108");

        result.GeneratedSources.Should().BeEmpty();
    }

    [Fact(DisplayName = "Sorting generator ignores synthesized fields and chooses an unused enumeration cache name")]
    public void Generate_IgnoresSynthesizedFieldsAndAvoidsEnumerationCacheNameCollisions()
    {
        var result = Generate("""
            using PANiXiDA.Core.Domain.Enumerations;

            public sealed class Status(int id, string name) : Enumeration<Status>(id, name)
            {
                public static IReadOnlyList<Status> GetAll() => [];
                public string DisplayName => Name;
            }
            public record Model(string Status);
            public partial class Sorting : IReadModelSorting<Model>
            {
                public static readonly int[] EnumerationSortKeys = [];
                private static readonly EnumerationSortMapping<Model, Status> StatusSort = new(item => item.Status);

                public static EnumerationSortMapping<Model, Status> Mapping { get; } = new(item => item.Status);
                public static SortingParameters DefaultSorting => SortingParameters.None;
            }
            """);

        var generated = result.GeneratedSources.Should().ContainSingle().Subject.SourceText.ToString();
        generated.Should().ContainAll("private static class EnumerationSortKeys_", "EnumerationSortKeys_.@StatusSort");
    }

    [Fact(DisplayName = "Sorting generator rejects two enumeration mappings for the same property")]
    public void Generate_RejectsDuplicateEnumerationMappings()
    {
        var result = Generate("""
            using PANiXiDA.Core.Domain.Enumerations;

            public sealed class Status(int id, string name) : Enumeration<Status>(id, name)
            {
                public string DisplayName => Name;
            }
            public record Model(string Status);
            public partial class Sorting : IReadModelSorting<Model>
            {
                private static readonly EnumerationSortMapping<Model, Status> First = new(item => item.Status);
                private static readonly EnumerationSortMapping<Model, Status> Second = new(item => item.Status);

                public static SortingParameters DefaultSorting { get; } = SortingParameters.None;
            }
            """, expectedDiagnostic: "PEF109");

        result.GeneratedSources.Should().BeEmpty();
    }

    [Theory(DisplayName = "Sorting generator emits typed enumeration selectors for the projection's nullability")]
    [InlineData("record", "Model", "item.Status", "item.@Status")]
    [InlineData("record", "Model?", "item!.Status", "item == null ? default(string?) : item.@Status")]
    [InlineData("record struct", "Model?", "item!.Value.Status", "!item.HasValue ? default(string?) : item.Value.@Status")]
    public void Generate_EmitsTypedEnumerationSelectors(string kind, string model, string property, string selector)
    {
        var result = Generate($$"""
            using PANiXiDA.Core.Domain.Enumerations;

            public sealed class Status(int id, string name) : Enumeration<Status>(id, name)
            {
                public static IReadOnlyList<Status> GetAll() => [];
                public string DisplayName => Name;
            }
            public {{kind}} Model(string? Status);
            public partial class Sorting : IReadModelSorting<{{model}}>
            {
                private static readonly EnumerationSortMapping<{{model}}, Status> StatusSort =
                    new EnumerationSortMapping<{{model}}, Status>(field: item => {{property}});

                public static SortingParameters DefaultSorting { get; } = SortingParameters.Ascending(nameof(Model.Status));
            }
            """);

        var generated = result.GeneratedSources.Should().ContainSingle().Subject.SourceText.ToString();
        generated.Should().ContainAll($"CreateSortKeys(static item => {selector}, global::Status.GetAll(), static value => value.DisplayName)",
            "String.Equals(name, \"Status\", global::System.StringComparison.OrdinalIgnoreCase) => OrderEnumeration");
    }
}
