using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Generators.Read.Sorting;

public sealed partial class SortingGenerator
{
    private static string BuildSource(INamedTypeSymbol sortingType, INamedTypeSymbol model, INamedTypeSymbol[] containers,
        List<(string Path, string Selector)> paths, string projectionRewriter,
        Dictionary<string, EnumerationMapping> mappings)
    {
        var modelName = model.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
            SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier));
        var queryType = $"global::System.Linq.IQueryable<{modelName}>";
        var orderedType = $"global::System.Linq.IOrderedQueryable<{modelName}>";
        const string parametersType = "global::PANiXiDA.Core.Application.Querying.Sorting.SortingParameters";
        const string directionType = "global::PANiXiDA.Core.Application.Querying.Sorting.SortDirection";
        var sortingTypeName = sortingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var enumerationCache = mappings.Count > 0 ? GetEnumerationCacheName(sortingType) : "";
        var selectorType = $"global::System.Linq.Expressions.Expression<global::System.Func<{modelName}, ";
        var keysType = $"({selectorType}int>> Ascending, {selectorType}int>> Descending, {selectorType}string?>> Code)";
        var source = new StringBuilder("#nullable enable\n");
        AppendTypeDeclarations(source, sortingType.ContainingNamespace, containers);

        source.AppendLine("/// <summary>Applies sorting by the projected model's scalar property paths without runtime member discovery.</summary>")
            .AppendLine("/// <param name=\"query\">The projected query to sort.</param>")
            .AppendLine("/// <param name=\"sortingParameters\">Validated sorting criteria in their order of precedence.</param>")
            .AppendLine("/// <returns>The query ordered by client criteria and remaining defaults, or unchanged when both are empty.</returns>")
            .Append("public static ").Append(queryType).Append(" ApplySorting(").Append(queryType).Append(" query, ").Append(parametersType).AppendLine(" sortingParameters)")
            .AppendLine("{")
            .Append("var defaultSorting = GetDefaultSorting<").Append(sortingTypeName).AppendLine(">();")
            .AppendLine("var effectiveSorting = sortingParameters.WithDefault(defaultSorting);");

        if (projectionRewriter.Length > 0)
        {
            source.AppendLine("if (effectiveSorting.Fields.Length > 0)")
                .AppendLine("{")
                .AppendLine("var expression = new SortingProjectionRewriter().Visit(query.Expression);")
                .AppendLine("if (!global::System.Object.ReferenceEquals(expression, query.Expression))")
                .AppendLine("{")
                .Append("query = query.Provider.CreateQuery<").Append(modelName).AppendLine(">(expression);")
                .AppendLine("}\n}");
        }

        source.Append(orderedType).AppendLine("? ordered = null;")
            .AppendLine("foreach (var field in effectiveSorting.Fields)")
            .AppendLine("{")
            .Append("if (field.Order is not (").Append(directionType).Append(".Asc or ").Append(directionType).AppendLine(".Desc))")
            .AppendLine("{")
            .AppendLine("throw new global::System.ArgumentOutOfRangeException(nameof(sortingParameters), field.Order, \"Unsupported sorting direction.\");")
            .AppendLine("}");

        source.AppendLine("ordered = field.Field switch")
            .AppendLine("{");

        foreach (var path in paths.OrderBy(path => path.Path, StringComparer.Ordinal))
        {
            source.Append("var name when global::System.String.Equals(name, ").Append(SymbolDisplay.FormatLiteral(path.Path, true))
                .Append(", global::System.StringComparison.OrdinalIgnoreCase) => ");
            if (mappings.TryGetValue(path.Path, out var mapping))
            {
                source.Append("OrderEnumeration(query, ordered, ").Append(enumerationCache).Append(".@")
                    .Append(mapping.Field.Name).AppendLine(", field.Order),");
            }
            else
            {
                source.Append("Order(query, ordered, item => ").Append(path.Selector).AppendLine(", field.Order),");
            }
        }

        source.AppendLine("_ => throw new global::System.ArgumentException($\"Sorting field '{field.Field}' is not supported.\", nameof(sortingParameters))")
            .AppendLine("};\n}")
            .AppendLine("return ordered ?? query;")
            .Append("static ").Append(parametersType).AppendLine(" GetDefaultSorting<TSorting>()")
            .Append("where TSorting : global::PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting.IReadModelSorting<").Append(modelName).AppendLine(">")
            .AppendLine("{")
            .AppendLine("return TSorting.DefaultSorting;")
            .AppendLine("}");

        if (paths.Count > 0 || mappings.Count > 0)
        {
            source.Append("static ").Append(orderedType).Append(" Order<TKey>(").Append(queryType).Append(" source, ")
                .Append(orderedType).Append("? previous, global::System.Linq.Expressions.Expression<global::System.Func<")
                .Append(modelName).Append(", TKey>> selector, ").Append(directionType).AppendLine(" direction)")
                .AppendLine("{")
                .AppendLine("if (previous is null)")
                .AppendLine("{")
                .Append("return direction == ").Append(directionType).AppendLine(".Desc")
                .AppendLine("? global::System.Linq.Queryable.OrderByDescending(source, selector)")
                .AppendLine(": global::System.Linq.Queryable.OrderBy(source, selector);")
                .AppendLine("}")
                .Append("return direction == ").Append(directionType).AppendLine(".Desc")
                .AppendLine("? global::System.Linq.Queryable.ThenByDescending(previous, selector)")
                .AppendLine(": global::System.Linq.Queryable.ThenBy(previous, selector);")
                .AppendLine("}");
        }

        if (mappings.Count > 0)
        {
            source.Append("static ").Append(orderedType).Append(" OrderEnumeration(").Append(queryType).Append(" source, ")
                .Append(orderedType).Append("? previous, ").Append(keysType).Append(" keys, ").Append(directionType).AppendLine(" direction)")
                .AppendLine("{")
                .Append("var position = direction == ").Append(directionType).AppendLine(".Desc ? keys.Descending : keys.Ascending;")
                .Append("var byPosition = Order(source, previous, position, ").Append(directionType).AppendLine(".Asc);")
                .AppendLine("return Order(source, byPosition, keys.Code, direction);")
                .AppendLine("}");
        }

        source.AppendLine("}");
        if (mappings.Count > 0)
        {
            AppendEnumerationCache(source, keysType, sortingTypeName, enumerationCache, mappings.Values);
        }

        source.Append(projectionRewriter);
        foreach (var _ in containers)
        {
            source.AppendLine("}");
        }

        return source.ToString();
    }

    private static void AppendTypeDeclarations(StringBuilder source, INamespaceSymbol sortingNamespace, INamedTypeSymbol[] containers)
    {
        if (!sortingNamespace.IsGlobalNamespace)
        {
            source.Append("namespace ").Append(sortingNamespace.ToDisplayString()).AppendLine(";");
        }

        foreach (var type in containers)
        {
            source.Append("partial ").Append(type.IsRecord ? "record " : "")
                .Append(type.TypeKind == TypeKind.Struct ? "struct " : "class ").Append('@').Append(type.Name);
            if (type.TypeParameters.Length > 0)
            {
                source.Append('<').Append(string.Join(", ", type.TypeParameters.Select(parameter => "@" + parameter.Name))).Append('>');
            }

            source.AppendLine("\n{");
        }
    }
}
