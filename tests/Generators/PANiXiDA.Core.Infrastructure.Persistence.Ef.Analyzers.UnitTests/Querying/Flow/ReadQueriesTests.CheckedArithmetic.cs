namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Checked built-in operations preserve state at a caught overflow")]
    [InlineData("_ = checked(value + 1);", "", "PEF021")]
    [InlineData("_ = checked(value - 1);", "", "PEF021")]
    [InlineData("_ = checked(value * 2);", "", "PEF021")]
    [InlineData("_ = checked(value / divisor);", "", "PEF021")]
    [InlineData("_ = checked(value / 2);", "", "")]
    [InlineData("_ = value / -2;", "", "")]
    [InlineData("_ = value % 2;", "", "")]
    [InlineData("_ = value / -1;", "", "PEF021")]
    [InlineData("_ = value % -1;", "", "PEF021")]
    [InlineData("_ = wide % -1L;", "", "PEF021")]
    [InlineData("_ = checked(wide / 2L);", "", "")]
    [InlineData("_ = checked(unsigned / 2u);", "", "")]
    [InlineData("_ = wideUnsigned % 2UL;", "", "")]
    [InlineData("_ = checked(optional / (int?)2);", "", "")]
    [InlineData("_ = optional / unchecked((int?)4294967295L);", "", "PEF021")]
    [InlineData("_ = optional / unchecked((int?)wideOptional);", "", "PEF021")]
    [InlineData("checked { value /= 2; }", "", "")]
    [InlineData("checked { value %= -1; }", "", "PEF021")]
    [InlineData("_ = checked(value >> divisor);", "", "")]
    [InlineData("_ = checked(value & divisor);", "", "")]
    [InlineData("_ = checked(-value);", "", "PEF021")]
    [InlineData("_ = checked(int.MaxValue - 1);", "", "")]
    [InlineData("_ = checked(-12);", "", "")]
    [InlineData("_ = checked(-default(int?));", "", "")]
    [InlineData("_ = checked((byte)value);", "", "PEF021")]
    [InlineData("_ = checked((byte?)optional);", "", "PEF021")]
    [InlineData("_ = checked((long?)optional);", "", "")]
    [InlineData("_ = checked((byte?)(int?)null);", "", "")]
    [InlineData("_ = unchecked((byte?)optional);", "", "")]
    [InlineData("_ = checked((DayOfWeek)value);", "", "")]
    [InlineData("_ = checked((byte)day);", "", "PEF021")]
    [InlineData("checked { _ = (byte)day; }", "", "PEF021")]
    [InlineData("unchecked { _ = (byte)day; }", "", "")]
    [InlineData("_ = unchecked((byte)day);", "", "")]
    [InlineData("_ = (byte)day;", "", "")]
    [InlineData("checked { _ = unchecked((byte)day); }", "", "")]
    [InlineData("_ = checked((DayOfWeek)(long)value);", "", "PEF021")]
    [InlineData("_ = checked((int)(dynamic)value);", "", "PEF021")]
    [InlineData("_ = checked((nuint)value);", "", "PEF021")]
    [InlineData("_ = checked((nint)value);", "", "")]
    [InlineData("_ = checked(+value);", "", "")]
    [InlineData("_ = checked(~value);", "", "")]
    [InlineData("checked { value++; }", "", "PEF021")]
    [InlineData("checked { value += 1; }", "", "PEF021")]
    [InlineData("_ = unchecked(value + 1);", "", "")]
    [InlineData("_ = checked(value == 1);", "", "")]
    [InlineData("_ = checked((long)value);", "", "")]
    [InlineData("_ = checked((double)value + 1);", "", "")]
    [InlineData("_ = checked(value + 1);", "query = sorted;", "")]
    [InlineData("_ = (byte)day;", "", "PEF021", true)]
    [InlineData("_ = (byte?)optional;", "", "PEF021", true)]
    [InlineData("unchecked { _ = (byte)day; }", "", "", true)]
    public async Task CheckedOverflowPaths(string statement, string handler, string expected, bool checkOverflow = false)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(int value, DayOfWeek day, int? optional, int divisor, long wide, long? wideOptional, uint unsigned, ulong wideUnsigned)
            {
                var sorted = {{Sorted}};
                var candidate = {{Project}};
                var query = sorted;
                void Change(int value)
                {
                    query = candidate;
                    {{statement}}
                    query = sorted;
                }
                try { Change(value); } catch (OverflowException) { {{handler}} }
                return query.ToArray();
            }
            """, expected, checkOverflow: checkOverflow);
    }

    [Theory(DisplayName = "Decimal arithmetic can overflow independently of the checked context")]
    [InlineData("_ = unchecked(value + 1m);", "", "PEF021")]
    [InlineData("_ = unchecked(value - 1m);", "", "PEF021")]
    [InlineData("_ = unchecked(value * 2m);", "", "PEF021")]
    [InlineData("_ = unchecked(optional + 1m);", "", "PEF021")]
    [InlineData("unchecked { value += 1m; }", "", "PEF021")]
    [InlineData("unchecked { value -= 1m; }", "", "PEF021")]
    [InlineData("unchecked { value *= 2m; }", "", "PEF021")]
    [InlineData("unchecked { value++; }", "", "PEF021")]
    [InlineData("unchecked { --optional; }", "", "PEF021")]
    [InlineData("_ = checked(value + 1m);", "", "PEF021")]
    [InlineData("_ = unchecked(-value);", "", "")]
    [InlineData("_ = checked(-value);", "", "")]
    [InlineData("_ = unchecked(value + 0m);", "", "")]
    [InlineData("_ = unchecked(0m - value);", "", "")]
    [InlineData("_ = unchecked(value * -1m);", "", "")]
    [InlineData("_ = unchecked(0.5m * value);", "", "")]
    [InlineData("_ = unchecked(value / 2m);", "", "")]
    [InlineData("_ = unchecked(optional / -1m);", "", "")]
    [InlineData("value /= -2m;", "", "")]
    [InlineData("_ = value % 0.25m;", "", "")]
    [InlineData("optional %= 0.25m;", "", "")]
    [InlineData("_ = value / value;", "", "PEF021")]
    [InlineData("_ = value % value;", "", "PEF021")]
    [InlineData("_ = value / 0.5m;", "", "PEF021")]
    [InlineData("_ = value / 0m;", "", "PEF021")]
    [InlineData("_ = value % 0m;", "", "PEF021")]
    [InlineData("_ = unchecked((decimal?)null * optional);", "", "")]
    [InlineData("_ = unchecked(optional * (decimal?)null);", "", "")]
    [InlineData("_ = unchecked(optional + (decimal?)null);", "", "")]
    [InlineData("_ = unchecked((decimal?)null - optional);", "", "")]
    [InlineData("_ = optional + default(decimal?);", "", "")]
    [InlineData("optional *= default(decimal?);", "", "")]
    [InlineData("_ = optional / (decimal?)null;", "", "")]
    [InlineData("value *= 0.5m;", "", "")]
    [InlineData("_ = unchecked(1m + 2m);", "", "")]
    [InlineData("_ = unchecked(value == 1m);", "", "")]
    [InlineData("_ = unchecked(value + 1m);", "query = sorted;", "")]
    public async Task DecimalArithmeticExceptionalPaths(string statement, string handler, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(decimal value, decimal? optional)
            {
                var sorted = {{Sorted}};
                var candidate = {{Project}};
                var query = sorted;
                void Change()
                {
                    query = candidate;
                    {{statement}}
                    query = sorted;
                }
                try { Change(); } catch (OverflowException) { {{handler}} }
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Decimal conversions can overflow independently of the checked context")]
    [InlineData("_ = unchecked((int)value);", "PEF021")]
    [InlineData("_ = (long)value;", "PEF021")]
    [InlineData("_ = unchecked((int?)optional);", "PEF021")]
    [InlineData("_ = unchecked((DayOfWeek)value);", "PEF021")]
    [InlineData("_ = unchecked((decimal)floating);", "PEF021")]
    [InlineData("_ = unchecked((decimal)(float)floating);", "PEF021")]
    [InlineData("_ = unchecked((decimal?)optional);", "")]
    [InlineData("_ = unchecked((decimal?)integer);", "")]
    [InlineData("_ = unchecked((long?)optional);", "PEF021")]
    [InlineData("_ = unchecked((double)value);", "")]
    [InlineData("_ = unchecked((float)value);", "")]
    [InlineData("_ = unchecked((decimal)integer);", "")]
    [InlineData("_ = (decimal?)value;", "")]
    public async Task DecimalConversionExceptionalPaths(string statement, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(decimal value, decimal? optional, double floating, long integer)
            {
                var sorted = {{Sorted}};
                var candidate = {{Project}};
                var query = sorted;
                void Change()
                {
                    query = candidate;
                    {{statement}}
                    query = sorted;
                }
                try { Change(); } catch (OverflowException) { }
                return query.ToArray();
            }
            """, expected);
    }
}
