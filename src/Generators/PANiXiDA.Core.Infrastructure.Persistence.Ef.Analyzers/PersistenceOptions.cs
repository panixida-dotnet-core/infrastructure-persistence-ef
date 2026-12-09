using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;

internal sealed class PersistenceOptions(AnalyzerConfigOptionsProvider provider)
{
    internal const string Layout = "layout";
    internal const string Mapping = "ef_mapping";
    internal const string Query = "query";
    internal const string ILike = "ilike";

    internal string? ProjectDirectory => provider.GlobalOptions.TryGetValue(
        "build_property.MSBuildProjectDirectory", out var value) ? value : null;

    internal bool Enabled(SyntaxTree tree, string group)
    {
        var key = "panixida_ef." + group;
        return (provider.GetOptions(tree).TryGetValue(key, out var value) || provider.GlobalOptions.TryGetValue(key, out value))
            && bool.TryParse(value, out var enabled) && enabled;
    }

    internal bool IsAuthorSource(SyntaxTree tree)
    {
        var options = provider.GetOptions(tree);
        if (options.TryGetValue("generated_code", out var generated) && bool.TryParse(generated, out var isGenerated))
        {
            return !isGenerated;
        }

        var parts = SplitPath(tree.FilePath);
        return !parts.Any(part => part.Equals("Generated", StringComparison.OrdinalIgnoreCase)
                || part.Equals("Migrations", StringComparison.OrdinalIgnoreCase)
                || IsBuildOutputSegment(part))
            && parts.LastOrDefault()?.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) != true;
    }

    internal static bool IsBuildOutputSegment(string segment) => segment.Equals("obj", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("bin", StringComparison.OrdinalIgnoreCase);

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
        return segments.Take(segments.Length - 1).ToArray();
    }
}
