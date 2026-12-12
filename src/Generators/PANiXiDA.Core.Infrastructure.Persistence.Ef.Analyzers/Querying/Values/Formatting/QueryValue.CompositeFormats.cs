using System.Collections.Immutable;
using System.Globalization;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.Symbols;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

internal sealed partial class QueryValue
{
    private const string ParseMember = "Parse";

    internal CompositeFormatPlan FormatItems(InvocationTarget call, QueryState state)
    {
        if (call.Argument(QueryParameterNames.Format) is not { } format)
        {
            return CompositeFormatPlan.Unknown;
        }

        var compositeType = module.Type(QueryMetadataNames.CompositeFormat);
        var parsed = PersistenceSymbols.IsDefinition(format.Value.Type, compositeType);
        var origins = InputOrigins(format, state);
        if (PersistenceOperations.IsNullConstant(format.Value) || (!origins.IsEmpty && origins.All(PersistenceOperations.IsNullConstant)))
        {
            return new CompositeFormatPlan([], isKnown: true, isNull: true);
        }

        var pattern = PersistenceOperations.ConstantValue(format.Value) as string;
        if (pattern is null && origins.Count == 1)
        {
            var origin = origins.Single();
            if (origin is IInvocationOperation { TargetMethod: { Name: ParseMember, IsStatic: true } parse, Arguments.Length: 1 } creation
                && PersistenceSymbols.IsDefinition(parse.ContainingType, compositeType))
            {
                origin = creation.Arguments[0].Value;
            }

            pattern = PersistenceOperations.ConstantValue(origin) as string;
        }

        return pattern is null ? CompositeFormatPlan.Unknown : ParseFormatItems(pattern, parsed);
    }

    private static CompositeFormatPlan ParseFormatItems(string pattern, bool parsed)
    {
        var items = ImmutableArray.CreateBuilder<(int Index, bool AllowsSpan)>();
        var index = 0;
        while (index < pattern.Length)
        {
            var character = pattern[index++];
            if (character is not ('{' or '}'))
            {
                continue;
            }

            if (index < pattern.Length && pattern[index] == character)
            {
                index++;
                continue;
            }

            if (character == '}' || !TryReadFormatItem(pattern, ref index, out var position, out var width))
            {
                return CompositeFormatPlan.Unknown;
            }

            items.Add((position, parsed || width <= 0));
            index++;
        }

        return new CompositeFormatPlan(items.ToImmutable(), isKnown: true, isNull: false);
    }

    private static bool TryReadFormatItem(string pattern, ref int index, out int position, out int width)
    {
        width = 0;
        if (!TryReadFormatNumber(pattern, ref index, signed: false, out position))
        {
            return false;
        }

        SkipFormatSpaces(pattern, ref index);
        if (index < pattern.Length && pattern[index] == ',')
        {
            index++;
            SkipFormatSpaces(pattern, ref index);
            if (!TryReadFormatNumber(pattern, ref index, signed: true, out width))
            {
                return false;
            }

            SkipFormatSpaces(pattern, ref index);
        }

        if (index < pattern.Length && pattern[index] == ':')
        {
            index++;
            while (index < pattern.Length && pattern[index] is not ('{' or '}'))
            {
                index++;
            }
        }

        return index < pattern.Length && pattern[index] == '}';
    }

    private static bool TryReadFormatNumber(string pattern, ref int index, bool signed, out int value)
    {
        var start = index;
        if (signed && index < pattern.Length && pattern[index] == '-')
        {
            index++;
        }

        while (index < pattern.Length && pattern[index] is >= '0' and <= '9')
        {
            index++;
        }

        var styles = signed ? NumberStyles.AllowLeadingSign : NumberStyles.None;
        return int.TryParse(pattern.Substring(start, index - start), styles, CultureInfo.InvariantCulture, out value);
    }

    private static void SkipFormatSpaces(string pattern, ref int index)
    {
        while (index < pattern.Length && pattern[index] == ' ')
        {
            index++;
        }
    }

    internal readonly struct CompositeFormatPlan(ImmutableArray<(int Index, bool AllowsSpan)> items, bool isKnown, bool isNull)
    {
        internal ImmutableArray<(int Index, bool AllowsSpan)> Items { get; } = items;
        internal bool IsKnown { get; } = isKnown;
        internal bool IsNull { get; } = isNull;
        internal static CompositeFormatPlan Unknown => new([], isKnown: false, isNull: false);
    }
}
