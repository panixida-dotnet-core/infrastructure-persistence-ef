using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Modules;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Conventions;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Diagnostics;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Declarations;

internal sealed partial class PersistenceDeclarations
{
    private const string DirectorySeparator = "/";

    private void CheckName(TypeDeclarationSyntax declaration, DiagnosticDescriptor rule, string expected, bool checkFile, bool canRename)
    {
        var path = PersistenceOptions.SplitPath(declaration.SyntaxTree.FilePath).LastOrDefault();
        var expectedFile = expected + PersistenceConventions.CSharpExtension;
        var wrongFile = checkFile && path is not null && path != expectedFile;
        if (_type.Name == expected && !wrongFile)
        {
            return;
        }

        var file = checkFile ? $" and be declared in '{expectedFile}'" : string.Empty;
        var properties = canRename && _type.Name != expected
            ? ImmutableDictionary<string, string?>.Empty.Add(PersistenceDiagnosticProperties.ExpectedName, expected)
            : null;
        Report(rule, declaration, $"'{_type.Name}' must be named '{expected}'{file}.", properties);
    }

    private void CheckAggregateLocation(TypeDeclarationSyntax declaration, DiagnosticDescriptor rule, params string[] suffix)
    {
        if (module.HasDomain)
        {
            string[][] candidates = [.. module.Aggregates.Select(type => Feature(PersistenceModule.Pluralize(type.Name), suffix))];
            CheckLocation(declaration, rule, candidates);
        }
    }

    private void CheckLocation(TypeDeclarationSyntax declaration, DiagnosticDescriptor rule, string[][] candidates, SymbolDisplayFormat? format = null)
    {
        var locations = candidates.Select(parts => (Directory: parts, Namespace: module.AssemblyName + PersistenceConventions.NamespaceSeparator
            + string.Join(PersistenceConventions.NamespaceSeparator, parts))).ToArray();
        var declaredNamespace = _type.ContainingNamespace.ToDisplayString(format);
        var directory = module.Options.RelativeDirectory(declaration.SyntaxTree.FilePath);
        if (!locations.Any(location => location.Namespace == declaredNamespace
            && (directory is null || location.Directory.SequenceEqual(directory, StringComparer.OrdinalIgnoreCase))))
        {
            var expected = locations.Length == 0
                ? "a feature for a concrete aggregate root in its module"
                : string.Join(", ", locations.Select(location => $"'{string.Join(DirectorySeparator, location.Directory)}' ({location.Namespace})"));
            Report(rule, declaration, $"'{_type.Name}' must use the directory and namespace for {expected}.");
        }
    }

    private static string[] Feature(string feature, params string[] suffix) => [PersistenceConventions.PersistenceDirectory, PersistenceConventions.FeaturesDirectory, feature, .. suffix];
}
