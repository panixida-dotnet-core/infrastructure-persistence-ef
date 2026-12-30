using Microsoft.CodeAnalysis;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Generators.Read.Sorting;

public sealed partial class SortingGenerator
{
    private const string SystemNamespace = "System";
    private const string SystemNamespacePrefix = SystemNamespace + ".";
    private const string GuidType = SystemNamespacePrefix + "Guid";
    private const string DateTimeOffsetType = SystemNamespacePrefix + "DateTimeOffset";
    private const string DateOnlyType = SystemNamespacePrefix + "DateOnly";
    private const string TimeOnlyType = SystemNamespacePrefix + "TimeOnly";
    private const string TimeSpanType = SystemNamespacePrefix + "TimeSpan";

    private static void CollectPaths(INamedTypeSymbol model, string prefix, string access, List<string> guards,
        HashSet<INamedTypeSymbol> ancestors, (HashSet<INamedTypeSymbol> Models, List<(string Path, string Selector, ITypeSymbol Type)> Paths) projection, CancellationToken cancellationToken)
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
        (HashSet<INamedTypeSymbol> Models, List<(string Path, string Selector, ITypeSymbol Type)> Paths) projection, CancellationToken cancellationToken)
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
            projection.Paths.Add((path, GuardSelector(propertyAccess, resultType, guards), type));
            return;
        }

        if (!traversal.CanDescend || type is not INamedTypeSymbol nested)
        {
            return;
        }

        var ns = nested.ContainingNamespace.ToDisplayString();
        if (nested.SpecialType != SpecialType.System_Collections_IEnumerable
            && !nested.AllInterfaces.Any(contract => contract.SpecialType == SpecialType.System_Collections_IEnumerable)
            && ns != SystemNamespace && !ns.StartsWith(SystemNamespacePrefix, StringComparison.Ordinal))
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
            || type.ToDisplayString() is GuidType or DateTimeOffsetType or DateOnlyType or TimeOnlyType or TimeSpanType;
    }
}
