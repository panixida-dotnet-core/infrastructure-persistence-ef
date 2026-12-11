using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Generators.Read.Sorting;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.SourceGenerators.UnitTests.Read.Sorting;

public sealed partial class SortingGeneratorTests
{
    private static readonly ImmutableArray<MetadataReference> References =
    [
        .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path))
    ];

    private static GeneratorRunResult Generate(string source, string? expectedDiagnostic = null,
        MetadataReference? additionalReference = null, string? expectedCompilationError = null)
    {
        var syntax = CSharpSyntaxTree.ParseText("""
            using System;
            using System.Linq;
            using System.Collections.Generic;
            using PANiXiDA.Core.Application.Querying.Sorting;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;

            """ + source);
        var references = additionalReference is null ? References : References.Add(additionalReference);
        var compilation = CSharpCompilation.Create("SortingConsumer", [syntax], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new SortingGenerator());

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);

        if (expectedDiagnostic is null)
        {
            diagnostics.Should().BeEmpty();
            var errors = output.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
            if (expectedCompilationError is null)
            {
                errors.Should().BeEmpty();
                output.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning).Should().BeEmpty();
            }
            else
            {
                errors.Should().ContainSingle(diagnostic => diagnostic.Id == expectedCompilationError);
            }
        }
        else
        {
            var diagnostic = diagnostics.Should().ContainSingle(item => item.Id == expectedDiagnostic).Subject;
            diagnostic.Descriptor.Category.Should().Be("PEf");
            diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        }

        return driver.GetRunResult().Results.Single();
    }
}
