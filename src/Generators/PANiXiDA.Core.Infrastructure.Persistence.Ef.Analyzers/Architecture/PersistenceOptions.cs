using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Conventions;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture;

internal sealed class PersistenceOptions(AnalyzerConfigOptionsProvider provider)
{
    private const string ProjectDirectoryOption = "build_property.ProjectDir";
    private const string GeneratedCodeOption = "generated_code";
    private const string GeneratedDirectory = "Generated";
    internal const string GeneratedFileSuffix = ".g.cs";
    private const string IntermediateOutputDirectory = "obj";
    private const string BuildOutputDirectory = "bin";

    internal string? ProjectDirectory => provider.GlobalOptions.TryGetValue(
        ProjectDirectoryOption, out var value) ? value : null;

    internal bool IsAuthorSource(SyntaxTree tree) => ConfiguredAuthorSource(tree) ?? IsAuthorPath(tree.FilePath);

    internal bool? ConfiguredAuthorSource(SyntaxTree tree)
    {
        var options = provider.GetOptions(tree);
        if (options.TryGetValue(GeneratedCodeOption, out var generated) && bool.TryParse(generated, out var isGenerated))
        {
            return !isGenerated;
        }

        return null;
    }

    internal static bool IsAuthorPath(string path)
    {
        var parts = SplitPath(path);
        return !parts.Any(part => IsGeneratedDirectory(part)
                || part.Equals(PersistenceConventions.MigrationsDirectory, StringComparison.OrdinalIgnoreCase))
            && parts.LastOrDefault()?.EndsWith(GeneratedFileSuffix, StringComparison.OrdinalIgnoreCase) != true;
    }

    internal static bool IsGeneratedDirectory(string segment) =>
        segment.Equals(GeneratedDirectory, StringComparison.OrdinalIgnoreCase) || IsBuildOutputSegment(segment);

    internal static bool IsBuildOutputSegment(string segment) => segment.Equals(IntermediateOutputDirectory, StringComparison.OrdinalIgnoreCase)
        || segment.Equals(BuildOutputDirectory, StringComparison.OrdinalIgnoreCase);

    internal static string[] SplitPath(string path)
    {
        return path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
    }

    internal string[]? RelativeDirectory(string filePath)
    {
        if (string.IsNullOrEmpty(ProjectDirectory))
        {
            return null;
        }

        var root = ProjectDirectory!.Replace('\\', '/').TrimEnd('/') + "/";
        var file = filePath.Replace('\\', '/');
        if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var segments = SplitPath(file.Substring(root.Length));
        return [.. segments.Take(segments.Length - 1)];
    }
}
