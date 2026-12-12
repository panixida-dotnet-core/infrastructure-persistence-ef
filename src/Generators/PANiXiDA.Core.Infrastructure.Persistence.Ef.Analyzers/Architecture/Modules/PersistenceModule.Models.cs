using System.Collections.Immutable;

using Microsoft.CodeAnalysis;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Modules;

internal sealed partial class PersistenceModule
{
    private readonly Lazy<ImmutableArray<INamedTypeSymbol>> _types;

    internal IEnumerable<INamedTypeSymbol> ReadDatabaseModels => _types.Value.Where(type =>
        BaseType(type, PersistenceMetadataNames.ReadDbModel) is not null);

    internal IEnumerable<(ITypeSymbol Source, ITypeSymbol Model)> MapperModels(ITypeSymbol type) =>
        Contracts(type, PersistenceMetadataNames.Mapper)
            .Concat(Contracts(type, PersistenceMetadataNames.TwoSourceMapper))
            .Select(contract => (contract.TypeArguments[1], contract.TypeArguments[contract.Arity - 1]))
            .Distinct();

    internal bool HasColocatedMapper(INamedTypeSymbol sorter, ITypeSymbol model)
    {
        var folders = new HashSet<string>(SourceDirectories(sorter), StringComparer.OrdinalIgnoreCase);
        return _types.Value.Any(mapper =>
            PersistenceSymbols.Equal(mapper.ContainingNamespace, sorter.ContainingNamespace)
            && MapperModels(mapper).Any(mapping => PersistenceSymbols.Equal(mapping.Model, model))
            && SourceDirectories(mapper).Any(folders.Contains));
    }

    private ImmutableArray<INamedTypeSymbol> FindConcreteTypes() =>
        [.. PersistenceSymbols.Types(Compilation.Assembly.GlobalNamespace).Where(type =>
            type.TypeKind == TypeKind.Class && !type.IsAbstract)];

    private static IEnumerable<string> SourceDirectories(INamedTypeSymbol type) => type.DeclaringSyntaxReferences
        .Select(reference => reference.SyntaxTree.FilePath)
        .Where(path => !PersistenceOptions.SplitPath(path).Any(PersistenceOptions.IsBuildOutputSegment))
        .Select(GetDirectory);

    private static string GetDirectory(string path)
    {
        var normalized = path.Replace('\\', '/');
        var separator = normalized.LastIndexOf('/');
        return separator < 0 ? string.Empty : normalized.Substring(0, separator);
    }
}
