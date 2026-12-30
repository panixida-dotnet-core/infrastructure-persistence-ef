using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.SourceGenerators.UnitTests.Read.Sorting;

public sealed partial class SortingGeneratorTests
{
    [Fact(DisplayName = "Sorting reads Display metadata from compiled Application enums without referencing Domain")]
    public void Generate_ReadsEnumMetadataFromReferencedAssembly()
    {
        var models = CSharpCompilation.Create("Shop.Application", [CSharpSyntaxTree.ParseText("""
            using System.ComponentModel.DataAnnotations;

            namespace Shop.Application;

            public enum Status : long
            {
                [System.Obsolete("Use Active", true)]
                Old = long.MinValue,
                [Display(Order = 0, Description = "Available")]
                Active = long.MinValue,
                [Display(Name = "In progress")]
                Pending = 2,
                [Display(Name = "Archived", Order = -1)]
                Archived = -1,
                Other = 3
            }

            public record Details(Status? State);
            public record Model(Status Status, Details Details);
            """, cancellationToken: TestContext.Current.CancellationToken)], References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        models.Emit(stream, cancellationToken: TestContext.Current.CancellationToken).Success.Should().BeTrue();

        var result = Generate("""
            public partial class Sorting : IReadModelSorting<Shop.Application.Model>
            {
                public static SortingParameters DefaultSorting => SortingParameters.None;
            }
            """, additionalReference: MetadataReference.CreateFromImage(stream.ToArray()));

        var generated = result.GeneratedSources.Should().ContainSingle().Subject.SourceText.ToString();
        generated.Should().ContainAll("Object.Equals(item.@Status,", "item.@Details.@State, (global::Shop.Application.Status)");
        generated.Should().NotContain("System.Reflection").And.NotContain("In progress").And.NotContain("Core.Domain");
    }
}
