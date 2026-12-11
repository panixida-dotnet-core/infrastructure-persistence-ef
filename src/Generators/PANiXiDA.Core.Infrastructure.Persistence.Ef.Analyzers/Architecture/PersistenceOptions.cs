using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Conventions;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture;

internal sealed class PersistenceOptions(AnalyzerConfigOptionsProvider provider)
{
    private const string ProjectDirectoryOption = "build_property.MSBuildProjectDirectory";
    private const string ConventionOptionPrefix = "panixida_ef.";
    private const string GeneratedCodeOption = "generated_code";
    private const string GeneratedDirectory = "Generated";
    private const string GeneratedFileSuffix = ".g.cs";
    private const string IntermediateOutputDirectory = "obj";
    private const string BuildOutputDirectory = "bin";

    internal const string Layout = "layout";
    internal const string Mapping = "ef_mapping";
    internal const string Query = "query";
    internal const string ILike = "ilike";

    internal string? ProjectDirectory => provider.GlobalOptions.TryGetValue(
        ProjectDirectoryOption, out var value) ? value : null;

    internal bool Enabled(SyntaxTree tree, string group)
    {
        var key = ConventionOptionPrefix + group;
        return (provider.GetOptions(tree).TryGetValue(key, out var value) || provider.GlobalOptions.TryGetValue(key, out value))
            && bool.TryParse(value, out var enabled) && enabled;
    }

    internal bool IsAuthorSource(SyntaxTree tree)
    {
        var options = provider.GetOptions(tree);
        if (options.TryGetValue(GeneratedCodeOption, out var generated) && bool.TryParse(generated, out var isGenerated))
        {
            return !isGenerated;
        }

        var parts = SplitPath(tree.FilePath);
        return !parts.Any(part => part.Equals(GeneratedDirectory, StringComparison.OrdinalIgnoreCase)
                || part.Equals(PersistenceConventions.MigrationsDirectory, StringComparison.OrdinalIgnoreCase)
                || IsBuildOutputSegment(part))
            && parts.LastOrDefault()?.EndsWith(GeneratedFileSuffix, StringComparison.OrdinalIgnoreCase) != true;
    }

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
