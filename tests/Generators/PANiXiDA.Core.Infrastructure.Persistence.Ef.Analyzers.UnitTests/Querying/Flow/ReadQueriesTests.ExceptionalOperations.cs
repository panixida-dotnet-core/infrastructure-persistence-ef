namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Caught exceptions expose model mutations from synchronous language operations")]
    [InlineData("_ = items[0] + choice;", "PEF021")]
    [InlineData("_ = (int)items[0];", "PEF021")]
    [InlineData("_ = -items[0];", "PEF021")]
    [InlineData("var item = items[0]; item += choice;", "PEF021")]
    [InlineData("var item = items[0]; item++;", "PEF021")]
    [InlineData("items[0].MayThrow = choice;", "PEF021")]
    [InlineData("items[0].Rank++;", "PEF021")]
    [InlineData("items[0].Rank += 1;", "PEF021")]
    [InlineData("items[0].IgnoredRank--;", "")]
    [InlineData("items[0].Changed += () => { };", "PEF021")]
    [InlineData("var (_, _) = items[0];", "PEF021")]
    [InlineData("_ = items[0] is (0, 0);", "PEF021")]
    [InlineData("_ = items[0] with { };", "PEF021")]
    [InlineData("using (items[0]) { }", "PEF021")]
    [InlineData("_ = (long)items[0];", "")]
    public async Task LanguageOperationExceptionalPaths(string operation, string expected)
    {
        await AnalyzeAsync($$"""
            public List<HeroReadModel> Read(bool choice)
            {
                var items = {{Sorted}}.ToList();
                HeroReadModel.Choice = choice;
                try { {{operation}} } catch { }
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel : IDisposable
            {
                public HeroReadModel() { }
                private HeroReadModel(HeroReadModel source) => source.Change(Choice);
                public int SortKey { get; set; }
                public static bool Choice { get; set; }
                public bool MayThrow { set => Change(value); }
                public int Rank { get => 0; set => Change(Choice); }
                public int IgnoredRank { get => 0; set => _ = value; }
                public event Action Changed { add => Change(Choice); remove { } }
                public void Deconstruct(out int first, out int second) { Change(Choice); first = second = 0; }
                public void Dispose() => Change(Choice);
                public static explicit operator int(HeroReadModel model) { model.Change(Choice); return 0; }
                public static explicit operator long(HeroReadModel model) => model.SortKey;
                public static int operator -(HeroReadModel model) { model.Change(Choice); return 0; }
                public static HeroReadModel operator +(HeroReadModel model, bool choice) { model.Change(choice); return model; }
                public static HeroReadModel operator ++(HeroReadModel model) { model.Change(Choice); return model; }
                private void Change(bool choice)
                {
                    if (choice)
                    {
                        SortKey = int.MaxValue;
                        throw new Exception();
                    }
                }
            }
            """);
    }

    [Theory(DisplayName = "Dynamic operator binding can leave a different query on the caught path")]
    [InlineData("_ = unknown + 0;", "PEF021")]
    [InlineData("_ = 0 + unknown;", "PEF021")]
    [InlineData("_ = ~unknown;", "PEF021")]
    [InlineData("_ = null + unknown;", "PEF021")]
    [InlineData("unknown++;", "PEF021")]
    [InlineData("_ = unchecked(number + 1);", "")]
    public async Task DynamicArithmeticExceptionalPaths(string statement, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(dynamic unknown, int number)
            {
                var sorted = {{Sorted}};
                var unsorted = {{Project}};
                var current = sorted;
                void Update()
                {
                    current = unsorted;
                    {{statement}}
                    current = sorted;
                }
                try { Update(); } catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
                return current.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Reading storage on the containing instance cannot reach a null-receiver catch path")]
    [InlineData("_marker", "")]
    [InlineData("this._marker", "")]
    [InlineData("other!._marker", "PEF021")]
    [InlineData("Marker", "")]
    [InlineData("this.Marker", "")]
    [InlineData("other!.Marker", "PEF021")]
    [InlineData("CustomMarker", "PEF021")]
    [InlineData("FieldBackedMarker", "PEF021")]
    [InlineData("PartialMarker", "PEF021")]
    [InlineData("WritableMarker", "PEF021")]
    public async Task MemberReadExceptionalPaths(string member, string expected)
    {
        await AnalyzeAsync($$"""
            private readonly int _marker = 1;
            private int Marker { get; } = 1;
            private static int CustomMarker => throw new NullReferenceException();
            private int FieldBackedMarker
            {
                get
                {
                    if (Environment.TickCount > 0) throw new NullReferenceException();
                    return field;
                }
            } = 1;
            private partial int PartialMarker { get; }
            private partial int PartialMarker { get => throw new NullReferenceException(); }
            private int WritableMarker { get => throw new NullReferenceException(); set { } }

            public HeroReadModel[] Read(Adapter? other)
            {
                var sorted = {{Sorted}};
                var unsorted = {{Project}};
                var current = sorted;
                void Update()
                {
                    current = unsorted;
                    _ = {{member}};
                    current = sorted;
                }
                try { Update(); } catch (NullReferenceException) { }
                return current.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Potentially failing casts preserve exceptional helper state without treating safe casts as throws")]
    [InlineData("_ = (string)value;", "InvalidCastException", "", "PEF021")]
    [InlineData("_ = (IComparable)value;", "InvalidCastException", "", "PEF021")]
    [InlineData("_ = (string[])value;", "InvalidCastException", "", "PEF021")]
    [InlineData("static T Convert<T>(object input) => (T)input; _ = Convert<string>(value);", "InvalidCastException", "", "PEF021")]
    [InlineData("static T Convert<T>(object input) where T : struct => (T)input; _ = Convert<int>(value);", "InvalidCastException", "", "PEF021")]
    [InlineData("_ = (string)(dynamic)value;", "Exception", "", "PEF021")]
    [InlineData("_ = (dynamic)value;", "InvalidCastException", "", "")]
    [InlineData("_ = (object)(dynamic)value;", "InvalidCastException", "", "")]
    [InlineData("_ = (int)value;", "InvalidCastException", "", "PEF021")]
    [InlineData("_ = (int?)value;", "InvalidCastException", "", "PEF021")]
    [InlineData("_ = (int)optional;", "InvalidOperationException", "", "PEF021")]
    [InlineData("_ = (int)(object?)null!;", "NullReferenceException", "", "PEF021")]
    [InlineData("_ = value as string;", "InvalidCastException", "", "")]
    [InlineData("_ = value is string;", "InvalidCastException", "", "")]
    [InlineData("_ = (object)text;", "InvalidCastException", "", "")]
    [InlineData("_ = (object)optional;", "InvalidCastException", "", "")]
    [InlineData("_ = (string)(object?)null!;", "InvalidCastException", "", "")]
    [InlineData("_ = (string)value;", "InvalidCastException", "query = sorted;", "")]
    public async Task BuiltInCastExceptionalPaths(string statement, string catchType, string handler, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(object value, int? optional, string text)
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
                try { Change(); } catch ({{catchType}}) { {{handler}} }
                return query.ToArray();
            }
            """, expected);
    }

    [Theory(DisplayName = "Compound integral division and remainder expose exceptional paths through helpers")]
    [InlineData("number /= divisor;", "", "PEF021")]
    [InlineData("number %= divisor;", "", "PEF021")]
    [InlineData("unchecked { number /= divisor; }", "", "PEF021")]
    [InlineData("unchecked { number %= divisor; }", "", "PEF021")]
    [InlineData("optional /= nullableDivisor;", "", "PEF021")]
    [InlineData("optional /= default(int?);", "", "")]
    [InlineData("_ = optional % (int?)null;", "", "")]
    [InlineData("_ = (int?)null / nullableDivisor;", "", "")]
    [InlineData("decimalNumber %= decimalDivisor;", "", "PEF021")]
    [InlineData("_ = number / divisor;", "", "PEF021")]
    [InlineData("_ = number % divisor;", "", "PEF021")]
    [InlineData("_ = 12 / 3;", "", "")]
    [InlineData("_ = 13 % 3;", "", "")]
    [InlineData("floating /= fraction;", "", "")]
    [InlineData("floating %= fraction;", "", "")]
    [InlineData("_ = floating / fraction;", "", "")]
    [InlineData("number /= divisor;", "query = sorted;", "")]
    public async Task CompoundDivisionExceptionalPaths(string statement, string handler, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(int divisor, double fraction, decimal decimalDivisor, int? nullableDivisor)
            {
                var sorted = {{Sorted}};
                var candidate = {{Project}};
                var query = sorted;
                void Change()
                {
                    var number = 1;
                    var floating = 1d;
                    var decimalNumber = 1m;
                    int? optional = 1;
                    query = candidate;
                    {{statement}}
                    query = sorted;
                }
                try { Change(); } catch (DivideByZeroException) { {{handler}} }
                return query.ToArray();
            }
            """, expected);
    }
}
