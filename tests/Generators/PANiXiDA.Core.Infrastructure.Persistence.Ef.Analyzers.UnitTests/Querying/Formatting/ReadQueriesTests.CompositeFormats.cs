namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "Composite formatting follows the model arguments selected by the format")]
    [InlineData("""_ = string.Format("{0}", items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Format("{1}", new HeroReadModel(), items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Format(arg1: items[0], format: "{1}", arg0: new HeroReadModel());""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Format("{1}", items[0], new HeroReadModel());""", "SortKey++;", "")]
    [InlineData("""_ = string.Format("{{0}}", items[0]);""", "SortKey++;", "")]
    [InlineData("""_ = string.Format("literal", items[0]);""", "SortKey++;", "")]
    [InlineData("""_ = string.Format(pattern, items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""try { _ = string.Format((string)null!, items[0]); } catch (ArgumentNullException) { }""", "SortKey++;", "")]
    [InlineData("""_ = string.Format("{0}", items[0]);""", "_ = SortKey;", "")]
    [InlineData("""_ = string.Format("{1}", new object?[] { null, items[0] });""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Format("{0}", new object?[1]);""", "SortKey++;", "")]
    [InlineData("""string format = "{0}"; _ = string.Format(format, items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""string format = pattern.Length > 0 ? "{1}" : "{0}"; _ = string.Format(format, items[0], new HeroReadModel());""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Format("{{{0}}}", items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""var format = System.Text.CompositeFormat.Parse(pattern); _ = string.Format(null, format, items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""try { var format = (System.Text.CompositeFormat)null!; _ = string.Format(null, format, items[0]); } catch (ArgumentNullException) { }""", "SortKey++;", "")]
    [InlineData("""object value = items[0]; object[] arguments = [value]; value = new HeroReadModel(); _ = string.Format("{0}", arguments);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0}", items[0]);""", "_ = SortKey;", "")]
    [InlineData("""_ = string.Format(new System.Globalization.CultureInfo("en-US"), "{0}", items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Format((IFormatProvider?)null, "{0}", items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Format("{0}", (object?)null);""", "SortKey++;", "")]
    [InlineData("""object?[] args = [.. items]; _ = string.Format("{0}", args);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Format(null, System.Text.CompositeFormat.Parse("{0}"), items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""try { _ = string.Format("{1}", items[0]); } catch (FormatException) { }""", "SortKey++;", "")]
    [InlineData("""_ = new System.Text.StringBuilder().Append((object)items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = new System.Text.StringBuilder().Insert(0, (object)items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = new System.Text.StringBuilder().AppendJoin(", ", new object[] { items[0] });""", "SortKey++;", "PEF021")]
    [InlineData("""_ = new System.Text.StringBuilder().Append($"hero {items[0]}");""", "SortKey++;", "PEF021")]
    [InlineData("""Console.Write((object)items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""Console.WriteLine("{0}", items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""System.IO.TextWriter writer = new System.IO.StringWriter(); writer.Write((object)items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""System.IO.TextWriter writer = System.IO.TextWriter.Null; writer.Write((object)items[0]);""", "SortKey++;", "")]
    [InlineData("""System.IO.TextWriter writer = System.IO.TextWriter.Null; writer.WriteLine("{0}", items[0]);""", "SortKey++;", "")]
    [InlineData("""System.IO.TextWriter writer = new System.IO.StringWriter(); writer.Write(items[0].SortKey);""", "SortKey++;", "")]
    [InlineData("""_ = string.Concat((object)items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Concat<object>([items[0], null!]);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = string.Join<HeroReadModel>(", ", items);""", "SortKey++;", "PEF021")]
    [InlineData("""_ = new System.Text.StringBuilder().AppendJoin<HeroReadModel>(", ", items);""", "SortKey++;", "PEF021")]
    [InlineData("""Func<HeroReadModel[], string> print = string.Concat<HeroReadModel>; _ = print(items);""", "SortKey++;", "PEF021")]
    [InlineData("""Func<HeroReadModel[], string> print = string.Concat<HeroReadModel>; _ = print(items);""", "_ = SortKey;", "")]
    [InlineData("""Func<HeroReadModel, System.Text.StringBuilder> append = new System.Text.StringBuilder().Append; _ = append(items[0]);""", "SortKey++;", "PEF021")]
    [InlineData("""Func<HeroReadModel, System.Text.StringBuilder> append = new System.Text.StringBuilder().Append; _ = append(items[0]);""", "_ = SortKey;", "")]
    public async Task CompositeFormattingEffects(string operation, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(string pattern)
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

    [Theory(DisplayName = "Composite formatting chooses the applicable span or string interface")]
    [InlineData("{0}", "", "SortKey++;", "PEF021")]
    [InlineData("{0,8:X}", "", "SortKey++;", "")]
    [InlineData("{0,-8:X}", "", "SortKey++;", "PEF021")]
    [InlineData("{0,8:X}", "SortKey++;", "", "PEF021")]
    public async Task CompositeFormattingInterfaces(string format, string textEffect, string spanEffect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = string.Format("{{format}}", items[0]);
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : ISpanFormattable
            {
                public int SortKey { get; set; }
                string IFormattable.ToString(string? format, IFormatProvider? provider) { {{textEffect}} return "hero"; }
                bool ISpanFormattable.TryFormat(Span<char> destination, out int written, ReadOnlySpan<char> format, IFormatProvider? provider)
                {
                    {{spanEffect}}
                    written = 0;
                    return true;
                }
            }
            """);
    }

    [Theory(DisplayName = "Composite formatting observes callbacks on the actual provider and formatter")]
    [InlineData("_ = string.Format(items[0], \"{0}\", 0);", "SortKey = int.MaxValue; return null;", "", "PEF021")]
    [InlineData("_ = string.Format(items[0], \"literal\", 0);", "SortKey++; return null;", "", "PEF021")]
    [InlineData("_ = string.Format(items[0], \"{0}\", 0);", "return this;", "SortKey++;", "PEF021")]
    [InlineData("_ = string.Format(items[0], \"literal\", 0);", "return this;", "SortKey++;", "")]
    [InlineData("_ = string.Format(items[0], \"{0}\", 0);", "return this;", "_ = SortKey;", "")]
    [InlineData("_ = string.Format(items[0], \"{0}\", 0);", "return null;", "SortKey++;", "")]
    [InlineData("try { _ = string.Format(items[0], \"{0}\", items[0]); } catch (InvalidCastException) { }", "return new object();", "SortKey++;", "")]
    [InlineData("_ = string.Format(items[0], \"{0}\", items[0]);", "return new object();", "SortKey++;", "")]
    [InlineData("try { _ = string.Format(items[0], \"{0}\", items[0]); } catch (InvalidCastException) { }", "SortKey++; return new object();", "", "PEF021")]
    [InlineData("try { _ = string.Format(items[0], \"{0}\", 0); } catch (InvalidCastException) { }", "return formatType;", "", "")]
    [InlineData("try { _ = string.Format(items[0], \"{0}\", 0); } catch (InvalidCastException) { }", "SortKey++; return formatType;", "", "PEF021")]
    [InlineData("_ = string.Format(new HeroReadModel(), \"{0}\", items[0]);", "return this;", "if (arg is HeroReadModel model) model.SortKey++;", "PEF021")]
    [InlineData("_ = string.Format(new HeroReadModel(), \"{0}\", items[0]);", "return this;", "_ = arg;", "")]
    [InlineData("_ = string.Format(new HeroReadModel(), \"{0}\", items[0]);", "return null;", "", "")]
    [InlineData("_ = string.Format(items[0], \"{0}\", 0);", "return this;", "SortKey++; return null!;", "PEF021")]
    [InlineData("try { _ = string.Format(items[0], \"{0}\", 0); } catch (InvalidOperationException) { }",
        "SortKey++; throw new InvalidOperationException();", "", "PEF021")]
    [InlineData("try { _ = string.Format(items[0], \"{0}\", 0); } catch (InvalidOperationException) { }",
        "return this;", "SortKey++; throw new InvalidOperationException();", "PEF021")]
    [InlineData("_ = string.Format(items[0], \"{0}\", items[0]);", "return formatType == typeof(ICustomFormatter) ? this : null;",
        "if (arg is HeroReadModel model) model.SortKey++;", "PEF021")]
    [InlineData("_ = new System.Text.StringBuilder().AppendFormat(items[0], \"{0}\", 0);", "SortKey++; return null;", "", "PEF021")]
    [InlineData("IFormatProvider provider = Environment.TickCount < 0 ? items[0] : new System.Globalization.CultureInfo(\"en-US\"); _ = string.Format(provider, \"{0}\", items[0]);",
        "SortKey++; return null;", "", "PEF021")]
    [InlineData("try { _ = string.Format(items[0], (string)null!, 0); } catch { }", "SortKey++; return null;", "", "")]
    [InlineData("try { _ = string.Format(items[0], \"{0}\", 0); } catch { }",
        "if (Environment.TickCount != 0) { SortKey++; throw new Exception(); } return null;", "", "PEF021")]
    public async Task CompositeFormattingProvider(string operation, string getFormat, string format, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : IFormatProvider, ICustomFormatter
            {
                public int SortKey { get; set; }
                object? IFormatProvider.GetFormat(Type? formatType) { {{getFormat}} }
                string ICustomFormatter.Format(string? format, object? arg, IFormatProvider? provider) { {{format}} return "hero"; }
            }
            """);
    }

    [Theory(DisplayName = "Fallback formatting callbacks receive the explicit format provider")]
    [InlineData("_ = string.Format(items[0], \"{0}\", new Formatter());", "return null;", "if (provider is HeroReadModel model) model.SortKey = int.MaxValue;", "PEF021")]
    [InlineData("try { _ = string.Format(items[0], \"{0}\", new Formatter()); } catch (InvalidCastException) { }", "return new object();",
        "if (provider is HeroReadModel model) model.SortKey++;", "")]
    [InlineData("_ = new System.Text.StringBuilder().AppendFormat(items[0], \"{0}\", new Formatter());", "return null;",
        "if (provider is HeroReadModel model) model.SortKey++;", "PEF021")]
    [InlineData("_ = string.Format(new HeroReadModel(), \"{0}\", new Formatter());", "return null;",
        "if (provider is HeroReadModel model) model.SortKey++;", "")]
    [InlineData("_ = string.Format(\"{0}\", new Formatter());", "return null;", "if (provider is HeroReadModel model) model.SortKey++;", "")]
    [InlineData("_ = string.Format(items[0], \"{0}\", new Formatter());", "return this;",
        "if (provider is HeroReadModel model) model.SortKey++;", "")]
    [InlineData("try { _ = string.Format(items[0], \"{0}\", new Formatter()); } catch (InvalidOperationException) { }", "return null;",
        "if (provider is HeroReadModel model) { model.SortKey++; throw new InvalidOperationException(); }", "PEF021")]
    [InlineData("try { _ = string.Format(items[0], \"{0}\", new Formatter()); } catch (InvalidOperationException) { }",
        "throw new InvalidOperationException();", "if (provider is HeroReadModel model) model.SortKey++;", "")]
    public async Task FallbackFormattingProviderEffects(string operation, string getFormat, string effect, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                {{operation}}
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : IFormatProvider, ICustomFormatter
            {
                public int SortKey { get; set; }
                object? IFormatProvider.GetFormat(Type? formatType) { {{getFormat}} }
                string ICustomFormatter.Format(string? format, object? arg, IFormatProvider? provider) => "custom";
            }
            internal sealed class Formatter : IFormattable
            {
                string IFormattable.ToString(string? format, IFormatProvider? provider) { {{effect}} return "value"; }
            }
            """);
    }

    [Theory(DisplayName = "Console and TextWriter observe the formatting of the actual written values")]
    [InlineData("Console.WriteLine(items[0]);", "SortKey = int.MaxValue;", "PEF021")]
    [InlineData("Console.Write(value: items[0]);", "SortKey++;", "PEF021")]
    [InlineData("Action<object?> print = Console.WriteLine; print(items[0]);", "SortKey++;", "PEF021")]
    [InlineData("Console.WriteLine(new HeroReadModel());", "SortKey++;", "")]
    [InlineData("Console.WriteLine(items[0]);", "_ = SortKey;", "")]
    [InlineData("Console.WriteLine(\"{0}\", items[0]);", "SortKey++;", "PEF021")]
    [InlineData("Console.WriteLine(\"literal\", items[0]);", "SortKey++;", "")]
    [InlineData("new System.IO.StringWriter().WriteLine(items[0]);", "SortKey++;", "PEF021")]
    [InlineData("System.IO.TextWriter writer = new System.IO.StringWriter(); writer.Write(\"{1}\", new object?[] { 0, items[0] });", "SortKey++;", "PEF021")]
    [InlineData("var writer = System.IO.TextWriter.Null; writer.WriteLine(items[0]);", "SortKey++;", "")]
    [InlineData("try { Console.WriteLine(items[0]); } catch { }", "if (Environment.TickCount != 0) { SortKey++; throw new Exception(); }", "PEF021")]
    public async Task TextOutputFormatting(string operation, string effect, string expected)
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

    [Fact(DisplayName = "An object write uses IFormattable without span formatting")]
    public async Task TextOutputFormattable()
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                Console.WriteLine(items[0]);
                return items;
            }
            """, "PEF021", """
            internal sealed partial record HeroReadModel : ISpanFormattable
            {
                public int SortKey { get; set; }
                public override string ToString() => "hero";
                string IFormattable.ToString(string? format, IFormatProvider? provider) { SortKey++; return "hero"; }
                bool ISpanFormattable.TryFormat(Span<char> destination, out int written, ReadOnlySpan<char> format, IFormatProvider? provider)
                { written = 0; return false; }
            }
            """);
    }
}
