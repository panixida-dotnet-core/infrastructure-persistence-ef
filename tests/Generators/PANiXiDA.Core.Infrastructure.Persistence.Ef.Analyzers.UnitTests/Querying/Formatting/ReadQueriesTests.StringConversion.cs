namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "String concatenation observes the implicit source ToString on its operands")]
    [InlineData("""_ = "model: " + items[0];""", "SortKey++;", "PEF021")]
    [InlineData("""_ = items[0] + " model";""", "SortKey++;", "PEF021")]
    [InlineData("""object value = items[0]; _ = "model: " + value;""", "SortKey++;", "PEF021")]
    [InlineData("""object value = items[0]; _ = value + (value = new object()).ToString();""", "SortKey++;", "PEF021")]
    [InlineData("""var text = "model: "; text += items[0];""", "SortKey++;", "PEF021")]
    [InlineData("""_ = "model: " + items[0];""", "_ = SortKey;", "")]
    [InlineData("""_ = "model: " + new HeroReadModel();""", "SortKey++;", "")]
    [InlineData("""_ = "model: " + items[0].SortKey;""", "SortKey++;", "")]
    public async Task StringConcatenationEffects(string operation, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override string ToString() { {{effect}} return "hero"; }
            }
            """);
    }

    [Theory(DisplayName = "Eager interpolated strings follow the source formatting receiver")]
    [InlineData("""string text = $"model: {items[0]}";""", "SortKey++;", "PEF021")]
    [InlineData("""object text = $"model: {items[0]}";""", "SortKey++;", "PEF021")]
    [InlineData("""_ = $"{(object)items[0],8:X}";""", "SortKey++;", "PEF021")]
    [InlineData("""_ = $"{items[0]}";""", "_ = SortKey;", "")]
    [InlineData("""_ = $"{new HeroReadModel()}";""", "SortKey++;", "")]
    [InlineData("""_ = $"{items[0].SortKey}";""", "SortKey++;", "")]
    [InlineData("""FormattableString text = $"model: {items[0]}";""", "SortKey++;", "")]
    [InlineData("""IFormattable text = $"model: {items[0]}";""", "SortKey++;", "")]
    public async Task StringInterpolationEffects(string operation, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override string ToString() { {{effect}} return "hero"; }
            }
            """);
    }

    [Theory(DisplayName = "Interpolated formatting uses the bound formatting interface")]
    [InlineData("IFormattable", """string IFormattable.ToString(string? format, IFormatProvider? provider) { SortKey++; return "hero"; }""")]
    [InlineData("ISpanFormattable", """string IFormattable.ToString(string? format, IFormatProvider? provider) => "hero"; bool ISpanFormattable.TryFormat(Span<char> destination, out int written, ReadOnlySpan<char> format, IFormatProvider? provider) { SortKey++; written = 0; return true; }""")]
    public async Task InterpolationFormattingInterfaces(string contract, string implementation)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = $"{items[0]:X}";
                return items;
            }
            """, "PEF021", $$"""
            internal sealed partial record HeroReadModel : {{contract}}
            {
                public int SortKey { get; set; }
                {{implementation}}
            }
            """);
    }

    [Theory(DisplayName = "Formatting value tuples follows the actual component values")]
    [InlineData("_ = $\"{(items[0], 0)}\";", "SortKey++;", "PEF021")]
    [InlineData("_ = $\"{((items[0], 0), 1)}\";", "SortKey++;", "PEF021")]
    [InlineData("var value = (items[0], 0); _ = $\"{value}\";", "SortKey++;", "PEF021")]
    [InlineData("_ = $\"{opaque}\";", "SortKey++;", "")]
    [InlineData("object value = (items[0], 0); _ = $\"{value}\";", "SortKey++;", "PEF021")]
    [InlineData("(IEnumerable<HeroReadModel>, int) value = (items, 0); _ = $\"{value}\";", "SortKey++;", "")]
    [InlineData("_ = $\"{(Array: (Array)items, Number: 0)}\";", "SortKey++;", "")]
    [InlineData("(HeroReadModel, int)? value = (items[0], 0); _ = $\"{value}\";", "SortKey++;", "PEF021")]
    [InlineData("(HeroReadModel, int)? value = (new HeroReadModel(), 0); _ = $\"{value}\";", "SortKey++;", "")]
    [InlineData("(HeroReadModel, int)? value = null; _ = $\"{value}\";", "SortKey++;", "")]
    [InlineData("_ = string.Concat(\"tuple\", (items[0], 0));", "SortKey++;", "PEF021")]
    [InlineData("_ = string.Format(\"{0}\", (items[0], 0));", "SortKey++;", "PEF021")]
    [InlineData("""_ = "hero: " + (items[0], 0);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = "hero: " + (new HeroReadModel(), 0);""", "SortKey++;", "")]
    [InlineData("""_ = string.Join<(HeroReadModel, int)>(",", new[] { (items[0], 0) });""", "SortKey = int.MaxValue;", "PEF021")]
    [InlineData("_ = string.Concat(new[] { (items[0], 0) });", "SortKey++;", "PEF021")]
    [InlineData("""var values = new[] { ((items[0], 0), 1) }; _ = string.Join(',', values);""", "SortKey++;", "PEF021")]
    [InlineData("""var values = items.Zip(new[] { 0 }); _ = string.Join(',', values);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Join(',', new[] { (new HeroReadModel(), 0) });""", "SortKey++;", "")]
    [InlineData("""_ = string.Join(',', Array.Empty<(HeroReadModel, int)>());""", "SortKey++;", "")]
    [InlineData("""_ = string.Join(',', new[] { (items[0], 0) });""", "_ = SortKey;", "")]
    [InlineData("""try { _ = string.Join(',', new[] { (items[0], 0) }); } catch (InvalidOperationException) { }""",
        "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    [InlineData("_ = $\"{(new HeroReadModel(), 0)}\";", "SortKey++;", "")]
    [InlineData("_ = $\"{(items[0], 0)}\";", "_ = SortKey;", "")]
    [InlineData("try { _ = $\"{(items[0], 0)}\"; } catch (InvalidOperationException) { }", "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    public async Task ValueTupleFormattingEffects(string operation, string formatter, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read((HeroReadModel, int) opaque)
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override string ToString() { {{formatter}} return "hero"; }
            }
            """);
    }

    [Theory(DisplayName = "Convert.ToString follows the actual object's formatting callback")]
    [InlineData("_ = Convert.ToString(items[0]);", "SortKey++;", "", "PEF021")]
    [InlineData("_ = Convert.ToString(provider: null, value: items[0]);", "SortKey++;", "", "PEF021")]
    [InlineData("Func<object?, string?> convert = Convert.ToString; _ = convert(items[0]);", "SortKey++;", "", "PEF021")]
    [InlineData("_ = Convert.ToString(items[0], null);", "", "SortKey++;", "PEF021")]
    [InlineData("_ = Convert.ToString(items[0]);", "SortKey++;", "_ = SortKey;", "")]
    [InlineData("_ = Convert.ToString(new HeroReadModel());", "SortKey++;", "", "")]
    [InlineData("_ = Convert.ToString((object?)null);", "SortKey++;", "", "")]
    [InlineData("try { _ = Convert.ToString(items[0]); } catch (InvalidOperationException) { }", "if (SortKey >= 0) { SortKey++; throw new InvalidOperationException(); }", "", "PEF021")]
    [InlineData("try { _ = Convert.ToString(items[0]); } catch (InvalidOperationException) { }", "", "throw new InvalidOperationException();", "")]
    public async Task ConvertObjectStringEffects(string operation, string formatter, string formattable, string expected)
    {
        var contract = formattable.Length == 0 ? "" : ": IFormattable";
        var formattingMethod = formattable.Length == 0 ? ""
            : $"string IFormattable.ToString(string? format, IFormatProvider? provider) {{ {formattable} return \"hero\"; }}";
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel {{contract}}
            {
                public int SortKey { get; set; }
                public override string ToString() { {{formatter}} return "hero"; }
                {{formattingMethod}}
            }
            """);
    }

    [Fact(DisplayName = "Convert.ToString prefers the applicable IConvertible callback")]
    public async Task ConvertObjectConvertibleEffects()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = Convert.ToString(new Convertible(items[0]));
                return items;
            }
            """, "PEF021", """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed class Convertible(HeroReadModel model) : IConvertible, IFormattable
            {
                private readonly HeroReadModel _model = model;
                public string ToString(IFormatProvider? provider) { _model.SortKey++; return "hero"; }
                public string ToString(string? format, IFormatProvider? provider) => "hero";
                public TypeCode GetTypeCode() => TypeCode.Object;
                public bool ToBoolean(IFormatProvider? provider) => throw new InvalidCastException();
                public byte ToByte(IFormatProvider? provider) => throw new InvalidCastException();
                public char ToChar(IFormatProvider? provider) => throw new InvalidCastException();
                public DateTime ToDateTime(IFormatProvider? provider) => throw new InvalidCastException();
                public decimal ToDecimal(IFormatProvider? provider) => throw new InvalidCastException();
                public double ToDouble(IFormatProvider? provider) => throw new InvalidCastException();
                public short ToInt16(IFormatProvider? provider) => throw new InvalidCastException();
                public int ToInt32(IFormatProvider? provider) => throw new InvalidCastException();
                public long ToInt64(IFormatProvider? provider) => throw new InvalidCastException();
                public sbyte ToSByte(IFormatProvider? provider) => throw new InvalidCastException();
                public float ToSingle(IFormatProvider? provider) => throw new InvalidCastException();
                public object ToType(Type conversionType, IFormatProvider? provider) => throw new InvalidCastException();
                public ushort ToUInt16(IFormatProvider? provider) => throw new InvalidCastException();
                public uint ToUInt32(IFormatProvider? provider) => throw new InvalidCastException();
                public ulong ToUInt64(IFormatProvider? provider) => throw new InvalidCastException();
            }
            """);
    }

    [Theory(DisplayName = "Formatting preserves the effects that occur before a source converter throws")]
    [InlineData("_ = $\"{items[0]}\";", "", "")]
    [InlineData("_ = $\"{items[0]}\";", "SortKey++;", "PEF021")]
    [InlineData("_ = string.Format(\"{0}\", items[0]);", "", "")]
    [InlineData("_ = string.Concat((object)items[0]);", "SortKey++;", "PEF021")]
    public async Task ThrowingTextConversion(string statement, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                try { {{statement}} }
                catch (InvalidOperationException) { }
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override string ToString() { {{effect}} throw new InvalidOperationException(); }
            }
            """);
    }

    [Theory(DisplayName = "String creation invokes the buffer action at most once with the supplied state")]
    [InlineData(Sorted, "_ = string.Create(1, 0, (buffer, _) => { query = " + Project + "; buffer[0] = 'x'; });", "PEF021")]
    [InlineData(Sorted, "_ = string.Create(action: (buffer, value) => { query = value; buffer[0] = 'x'; }, state: " + Project
        + ", length: 1);", "PEF021")]
    [InlineData(Sorted, "_ = string.Create(0, 0, (_, _) => query = " + Project + ");", "")]
    [InlineData(Sorted, "try { _ = string.Create(-1, 0, (_, _) => query = " + Project + "); } catch (ArgumentOutOfRangeException) { }", "")]
    [InlineData(Project, "_ = string.Create(length, " + Sorted + ", (buffer, value) => { query = value; buffer[0] = 'x'; });", "PEF021")]
    [InlineData(Sorted, "var next = query; _ = string.Create(length, 0, (buffer, _) => { query = next; next = "
        + Project + "; buffer[0] = 'x'; });", "")]
    [InlineData(Sorted, "try { _ = string.Create(1, 0, (_, _) => { query = " + Project
        + "; throw new InvalidOperationException(); }); } catch (InvalidOperationException) { return query.ToArray(); } query = " + Sorted
        + ";", "PEF021")]
    [InlineData(Sorted, "Func<int, int, System.Buffers.SpanAction<char, int>, string> create = string.Create; _ = create(1, 0, (buffer, _) => { query = "
        + Project + "; buffer[0] = 'x'; });", "PEF021")]
    [InlineData(Sorted, "_ = string.Create(null, $\"{length}\");", "")]
    public async Task StringCreationCallback(string initial, string statements, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(int length)
            {
                var query = {{initial}};
                {{statements}}
                return query.ToArray();
            }
            """, expected);
    }
}
