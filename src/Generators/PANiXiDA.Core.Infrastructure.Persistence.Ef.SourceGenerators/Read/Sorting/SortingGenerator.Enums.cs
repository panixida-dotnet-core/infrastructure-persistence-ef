using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Generators.Read.Sorting;

public sealed partial class SortingGenerator
{
    private const string DisplayAttribute = "System.ComponentModel.DataAnnotations.DisplayAttribute";

    private static string GetEnumOrdering(ITypeSymbol type, string selector, INamedTypeSymbol? displayAttribute)
    {
        if (type.TypeKind != TypeKind.Enum)
        {
            return "ordered";
        }

        var members = type.GetMembers().OfType<IFieldSymbol>()
            .Where(field => field.HasConstantValue)
            .Select(field => ReadEnumMember(field, displayAttribute))
            .ToArray();
        if (!members.Any(member => member.HasDisplay))
        {
            return "ordered";
        }

        var sorted = members.GroupBy(member => member.Field.ConstantValue)
            .Select(group => group.OrderByDescending(member => member.HasDisplay)
                .ThenBy(member => member.Field.Name, StringComparer.Ordinal).First())
            .OrderBy(member => member.Order)
            .ThenBy(member => member.Label ?? member.Field.Name, StringComparer.InvariantCultureIgnoreCase)
            .ThenBy(member => member.Field.Name, StringComparer.Ordinal)
            .ToArray();

        var ascending = PositionSelector(sorted, selector);
        var descending = PositionSelector(Enumerable.Reverse(sorted), selector);
        return $"Order<int>(query, ordered, field.Order == {DirectionType}.Desc ? {descending} : {ascending}, {DirectionType}.Asc)";
    }

    private static EnumMember ReadEnumMember(IFieldSymbol field, INamedTypeSymbol? displayAttribute)
    {
        var arguments = field.GetAttributes()
            .Where(attribute => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, displayAttribute))
            .SelectMany(attribute => attribute.NamedArguments);
        string? label = null;
        int? order = null;
        foreach (var argument in arguments)
        {
            if (argument.Key == "Name")
            {
                label = argument.Value.Value as string;
            }
            else if (argument.Key == "Order")
            {
                order = argument.Value.Value as int?;
            }
        }

        return new EnumMember(field, label, order);
    }

    private static string PositionSelector(IEnumerable<EnumMember> members, string selector)
    {
        var source = new StringBuilder("item => ");
        var position = 0;
        foreach (var field in members.OrderBy(member => member.Order is null).Select(member => member.Field))
        {
            var type = field.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var value = SymbolDisplay.FormatPrimitive(field.ConstantValue!, quoteStrings: false, useHexadecimalNumbers: false);
            source.Append("global::System.Object.Equals(").Append(selector).Append(", (").Append(type).Append(")(").Append(value)
                .Append(")) ? ").Append(position.ToString(CultureInfo.InvariantCulture)).Append(" : ");
            position++;
        }

        return source.Append(position.ToString(CultureInfo.InvariantCulture)).ToString();
    }

    private sealed class EnumMember(IFieldSymbol field, string? label, int? order)
    {
        public IFieldSymbol Field { get; } = field;
        public string? Label { get; } = label;
        public int? Order { get; } = order;
        public bool HasDisplay => Label is not null || Order.HasValue;
    }
}
