using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Generators.Read.Sorting;

/// <summary>
/// Generates typed sorting selectors for the projected models of read model sorting classes.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class SortingGenerator : IIncrementalGenerator
{
    private const string DiagnosticCategory = "Sorting";

    private static readonly DiagnosticDescriptor PartialSorting = new(
        "PANEFSG001", "Sorting requires a partial sorting class",
        "Sorting type '{0}' and its containing types must be partial to generate sorting",
        DiagnosticCategory, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor ConcreteModel = new(
        "PANEFSG002", "Sorting requires a concrete projection",
        "Sorting type '{0}' must implement exactly one IReadModelSorting contract with a concrete projected model",
        DiagnosticCategory, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor FieldCollision = new(
        "PANEFSG003", "Sorting field names are ambiguous",
        "Projected model '{0}' contains sorting paths that differ only by case: '{1}'",
        DiagnosticCategory, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor InvalidEnumerationMapping = new(
        "PANEFSG008", "Invalid enumeration sorting mapping",
        "Enumeration mapping '{0}' must be a static readonly field for '{1}' initialized with a lambda that selects a public string property directly; the concrete enumeration type must expose a public string DisplayName",
        DiagnosticCategory, DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor DuplicateEnumerationMapping = new(
        "PANEFSG009", "Duplicate enumeration sorting mapping",
        "Enumeration mappings '{0}' and '{1}' both select the property '{2}'",
        DiagnosticCategory, DiagnosticSeverity.Error, true);

    /// <summary>
    /// Registers generation for read model sorting classes declared in the consuming project.
    /// </summary>
    /// <param name="context">The generator initialization context.</param>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var sortingTypes = context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is TypeDeclarationSyntax { BaseList: not null },
                static (syntax, token) => syntax.SemanticModel.GetDeclaredSymbol((TypeDeclarationSyntax)syntax.Node, token))
            .Collect()
            .Combine(context.CompilationProvider);

        context.RegisterSourceOutput(sortingTypes, static (output, input) => Generate(output, input.Left, input.Right));
    }

    private static void Generate(SourceProductionContext context, ImmutableArray<INamedTypeSymbol?> candidates, Compilation compilation)
    {
        var contract = compilation.GetTypeByMetadataName("PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting.IReadModelSorting`1");
        if (contract is null)
        {
            return;
        }

        var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var sortingType in candidates.OfType<INamedTypeSymbol>())
        {
            if (sortingType.IsAbstract || !seen.Add(sortingType))
            {
                continue;
            }

            GenerateSorting(context, compilation, sortingType, contract);
        }
    }

    private static void GenerateSorting(SourceProductionContext context, Compilation compilation, INamedTypeSymbol sortingType, INamedTypeSymbol contract)
    {
        var contracts = sortingType.AllInterfaces.Where(type => SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, contract)).ToArray();
        if (contracts.Length == 0)
        {
            return;
        }

        if (contracts.Length == 1 && sortingType.FindImplementationForInterfaceMember(contracts[0].GetMembers("ApplySorting").Single()) is not null)
        {
            return;
        }

        if (contracts.Length != 1 || contracts[0].TypeArguments[0] is not INamedTypeSymbol model || ContainsTypeParameter(model))
        {
            context.ReportDiagnostic(Diagnostic.Create(ConcreteModel, sortingType.Locations[0], sortingType.ToDisplayString()));
            return;
        }

        var containers = ContainingTypes(sortingType).Reverse().ToArray();
        if (containers.Any(type => type.DeclaringSyntaxReferences.Any(reference =>
            reference.GetSyntax(context.CancellationToken) is not TypeDeclarationSyntax declaration
            || !declaration.Modifiers.Any(SyntaxKind.PartialKeyword) || declaration.Modifiers.Any(SyntaxKind.FileKeyword))))
        {
            context.ReportDiagnostic(Diagnostic.Create(PartialSorting, sortingType.Locations[0], sortingType.ToDisplayString()));
            return;
        }

        var paths = new List<(string Path, string Selector)>();
        var models = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        List<string> guards = model.IsReferenceType && model.NullableAnnotation == NullableAnnotation.Annotated ? ["item == null"] : [];
        var projectionModel = model;
        var access = "item";
        if (model.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
        {
            projectionModel = (INamedTypeSymbol)model.TypeArguments[0];
            access = "item.Value";
            guards.Add("!item.HasValue");
        }

        CollectPaths(projectionModel, "", access, guards, new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default), (models, paths), context.CancellationToken);
        var collision = paths.GroupBy(path => path.Path, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1);
        if (collision is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(FieldCollision, sortingType.Locations[0], model.ToDisplayString(), string.Join(", ", collision.Select(path => path.Path))));
            return;
        }

        var mappings = GetEnumerationMappings(context, compilation, sortingType, model, contract, access, guards);
        if (mappings is null)
        {
            return;
        }

        var source = BuildSource(sortingType, model, containers, paths, ConstructorProjection.Build(models), mappings);
        var hintName = (sortingType.ContainingNamespace.IsGlobalNamespace ? "" : sortingType.ContainingNamespace.ToDisplayString() + ".")
            + string.Join("_", containers.Select(type => type.MetadataName)) + ".Sorting.g.cs";
        context.AddSource(hintName, SourceText.From(source, Encoding.UTF8));
    }

    private static Dictionary<string, EnumerationMapping>? GetEnumerationMappings(SourceProductionContext context,
        Compilation compilation, INamedTypeSymbol sortingType, INamedTypeSymbol model, INamedTypeSymbol contract,
        string access, List<string> guards)
    {
        var mappings = new Dictionary<string, EnumerationMapping>(StringComparer.Ordinal);
        var mappingType = contract.ContainingNamespace.GetTypeMembers("EnumerationSortMapping", 2).SingleOrDefault();

        var invalid = false;
        foreach (var field in sortingType.GetMembers().OfType<IFieldSymbol>())
        {
            if (field.IsImplicitlyDeclared || field.Type is not INamedTypeSymbol type
                || !SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, mappingType))
            {
                continue;
            }

            if (field is not { IsStatic: true, IsReadOnly: true }
                || !SymbolEqualityComparer.IncludeNullability.Equals(type.TypeArguments[0], model)
                || type.TypeArguments[1] is not INamedTypeSymbol { IsAbstract: false } enumeration
                || ContainsTypeParameter(enumeration)
                || !Properties(enumeration).Any(property => property is
                {
                    Name: "DisplayName",
                    IsIndexer: false,
                    IsStatic: false,
                    GetMethod.DeclaredAccessibility: Accessibility.Public,
                    Type.SpecialType: SpecialType.System_String,
                    NullableAnnotation: not NullableAnnotation.Annotated
                })
                || GetMappedProperty(compilation, field, context.CancellationToken) is not { } property)
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidEnumerationMapping, field.Locations[0],
                    field.Name, model.ToDisplayString()));
                invalid = true;
                continue;
            }

            if (mappings.TryGetValue(property.Name, out var existing))
            {
                context.ReportDiagnostic(Diagnostic.Create(DuplicateEnumerationMapping, field.Locations[0],
                    existing.Field.Name, field.Name, property.Name));
                invalid = true;
                continue;
            }

            mappings.Add(property.Name, new EnumerationMapping(field, enumeration, GuardSelector(access + ".@" + property.Name, "string", guards)));
        }

        return invalid ? null : mappings;
    }

    private static IPropertySymbol? GetMappedProperty(Compilation compilation, IFieldSymbol field, CancellationToken cancellationToken)
    {
        var declaration = (VariableDeclaratorSyntax)field.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken);
        if (declaration.Initializer is not { Value: var initializer })
        {
            return null;
        }

        var semanticModel = compilation.GetSemanticModel(initializer.SyntaxTree);
        if (semanticModel.GetOperation(initializer, cancellationToken) is not IObjectCreationOperation { Arguments.Length: 1 } creation
            || creation.Arguments[0].Value is not IDelegateCreationOperation { Target: IAnonymousFunctionOperation lambda }
            || lambda.Syntax is not LambdaExpressionSyntax { Body: ExpressionSyntax }
            || lambda.Body.Operations.Length != 1
            || lambda.Body.Operations[0] is not IReturnOperation { ReturnedValue: IPropertyReferenceOperation reference }
            || reference.Property is not
            {
                IsStatic: false,
                IsIndexer: false,
                ReturnsByRef: false,
                ReturnsByRefReadonly: false,
                GetMethod.DeclaredAccessibility: Accessibility.Public,
                Type.SpecialType: SpecialType.System_String
            })
        {
            return null;
        }

        var receiver = reference.Instance;
        if (receiver is IPropertyReferenceOperation
            {
                Property: { Name: "Value", ContainingType.OriginalDefinition.SpecialType: SpecialType.System_Nullable_T },
                Instance: var nullableReceiver
            })
        {
            receiver = nullableReceiver;
        }

        return receiver is IParameterReferenceOperation parameter
            && SymbolEqualityComparer.Default.Equals(parameter.Parameter, lambda.Symbol.Parameters[0])
            ? reference.Property
            : null;
    }

    private sealed class EnumerationMapping(IFieldSymbol field, INamedTypeSymbol enumeration, string selector)
    {
        public IFieldSymbol Field { get; } = field;
        public INamedTypeSymbol Enumeration { get; } = enumeration;
        public string Selector { get; } = selector;
    }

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

    private static string GetEnumerationCacheName(INamedTypeSymbol sortingType)
    {
        var name = new StringBuilder("EnumerationSortKeys");
        var memberNames = new HashSet<string>(BaseTypes(sortingType).SelectMany(type => type.GetMembers()).Select(member => member.Name));
        var candidate = name.ToString();
        while (memberNames.Contains(candidate))
        {
            candidate = name.Append('_').ToString();
        }

        return candidate;
    }

    private static void AppendEnumerationCache(StringBuilder source, string keysType, string sortingTypeName, string cacheName,
        IEnumerable<EnumerationMapping> mappings)
    {
        source.Append("private static class ").AppendLine(cacheName)
            .AppendLine("{");

        foreach (var mapping in mappings.OrderBy(mapping => mapping.Field.Name, StringComparer.Ordinal))
        {
            source.Append("internal static readonly ").Append(keysType).Append(" @").Append(mapping.Field.Name)
                .Append(" = ").Append(sortingTypeName).Append(".@").Append(mapping.Field.Name)
                .Append(".CreateSortKeys(static item => ").Append(mapping.Selector).Append(", ")
                .Append(mapping.Enumeration.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
                .AppendLine(".GetAll(), static value => value.DisplayName);");
        }

        source.AppendLine("}");
    }

    private static void CollectPaths(INamedTypeSymbol model, string prefix, string access, List<string> guards,
        HashSet<INamedTypeSymbol> ancestors, (HashSet<INamedTypeSymbol> Models, List<(string Path, string Selector)> Paths) projection, CancellationToken cancellationToken)
    {
        var canDescend = ancestors.Add(model.OriginalDefinition);

        projection.Models.Add(model);
        foreach (var property in Properties(model))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (property.IsStatic || property.IsIndexer || property.GetMethod?.DeclaredAccessibility != Accessibility.Public)
            {
                continue;
            }

            CollectPropertyPath(property, prefix, access, guards, (ancestors, canDescend), projection, cancellationToken);
        }

        if (canDescend)
        {
            ancestors.Remove(model.OriginalDefinition);
        }
    }

    private static void CollectPropertyPath(IPropertySymbol property, string prefix, string access, List<string> guards,
        (HashSet<INamedTypeSymbol> Ancestors, bool CanDescend) traversal,
        (HashSet<INamedTypeSymbol> Models, List<(string Path, string Selector)> Paths) projection, CancellationToken cancellationToken)
    {
        var type = property.Type;
        var nullable = type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };
        if (nullable)
        {
            type = ((INamedTypeSymbol)type).TypeArguments[0];
        }

        var path = prefix + property.Name;
        var propertyAccess = access + ".@" + property.Name;
        if (IsScalar(type))
        {
            var resultType = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            projection.Paths.Add((path, GuardSelector(propertyAccess, resultType, guards)));
            return;
        }

        if (!traversal.CanDescend || type is not INamedTypeSymbol nested)
        {
            return;
        }

        var ns = nested.ContainingNamespace.ToDisplayString();
        if (nested.SpecialType != SpecialType.System_Collections_IEnumerable
            && !nested.AllInterfaces.Any(contract => contract.SpecialType == SpecialType.System_Collections_IEnumerable)
            && ns != "System" && !ns.StartsWith("System.", StringComparison.Ordinal))
        {
            var nestedGuards = new List<string>(guards);
            if (type.IsReferenceType || nullable)
            {
                nestedGuards.Add(propertyAccess + " == null");
            }

            CollectPaths(nested, path + ".", propertyAccess + (nullable ? ".Value" : ""), nestedGuards, traversal.Ancestors, projection, cancellationToken);
        }
    }

    private static string GuardSelector(string access, string resultType, List<string> guards)
    {
        return guards.Count == 0 ? access : string.Join(" || ", guards) + " ? default(" + resultType + "?) : " + access;
    }

    internal static IEnumerable<IPropertySymbol> Properties(INamedTypeSymbol model)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var types = model.TypeKind == TypeKind.Interface ? new[] { model }.Concat(model.AllInterfaces) : BaseTypes(model);
        foreach (var type in types)
        {
            foreach (var member in type.GetMembers())
            {
                if (seen.Add(member.Name) && member is IPropertySymbol property)
                {
                    yield return property;
                }
            }
        }
    }

    internal static IEnumerable<INamedTypeSymbol> BaseTypes(INamedTypeSymbol model)
    {
        for (var type = model; type is not null; type = type.BaseType)
        {
            yield return type;
        }
    }

    private static IEnumerable<INamedTypeSymbol> ContainingTypes(INamedTypeSymbol model)
    {
        for (var type = model; type is not null; type = type.ContainingType)
        {
            yield return type;
        }
    }

    private static bool ContainsTypeParameter(ITypeSymbol type)
    {
        return type switch
        {
            INamedTypeSymbol named => named.TypeArguments.Any(ContainsTypeParameter)
                || named.ContainingType is not null && ContainsTypeParameter(named.ContainingType),
            IArrayTypeSymbol array => ContainsTypeParameter(array.ElementType),
            _ => true
        };
    }

    private static bool IsScalar(ITypeSymbol type)
    {
        return type.TypeKind == TypeKind.Enum
            || type.SpecialType is >= SpecialType.System_Boolean and <= SpecialType.System_Double
                or SpecialType.System_String or SpecialType.System_DateTime
            || type.ToDisplayString() is "System.Guid" or "System.DateTimeOffset" or "System.DateOnly" or "System.TimeOnly" or "System.TimeSpan";
    }
}
