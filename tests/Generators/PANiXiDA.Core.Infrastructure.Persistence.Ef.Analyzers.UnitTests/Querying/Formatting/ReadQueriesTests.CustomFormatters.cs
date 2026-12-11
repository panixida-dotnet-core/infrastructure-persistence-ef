using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class ReadQueriesTests
{
    [Theory(DisplayName = "A source custom formatter controls whether formatting falls back to the value")]
    [InlineData("return \"custom\";", "")]
    [InlineData("if (arg is HeroReadModel model) model.SortKey++; return \"custom\";", "PEF021")]
    [InlineData("return null!;", "PEF021")]
    [InlineData("return Environment.TickCount >= 0 ? \"custom\" : null!;", "PEF021")]
    [InlineData("throw new InvalidOperationException();", "")]
    [InlineData("return \"custom\";", "PEF021", "_model.SortKey++; throw new InvalidOperationException();")]
    [InlineData("return \"custom\";", "", "throw new InvalidOperationException();")]
    [InlineData("return \"custom\";", "", "if (Environment.TickCount < 0) _ = string.Format(this, \"{0}\", 42); return new CustomFormatter();")]
    public async Task SeparateCustomFormatter(string format, string expected, string getFormat = "return new CustomFormatter();")
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                try { _ = string.Format(new FormatProvider(items[0]), "{0}", items[0]); }
                catch (InvalidOperationException) { }
                return items;
            }
            """, expected, $$"""
            internal sealed partial record HeroReadModel : IFormattable
            {
                public int SortKey { get; set; }
                string IFormattable.ToString(string? format, IFormatProvider? provider) { SortKey++; return "value"; }
            }
            internal sealed class FormatProvider(HeroReadModel model) : IFormatProvider
            {
                private readonly HeroReadModel _model = model;
                public object? GetFormat(Type? formatType) { {{getFormat}} }
            }
            internal sealed class CustomFormatter : ICustomFormatter
            {
                public string Format(string? format, object? arg, IFormatProvider? provider) { {{format}} }
            }
            """);
    }

    [Theory(DisplayName = "An opaque formatter result can fall back to the actual supplied model")]
    [InlineData("items[0]", "PEF021")]
    [InlineData("new HeroReadModel()", "")]
    public async Task FormatterResultFromMetadata(string value, string expected)
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            using System;
            namespace Sample.External;
            public static class Formats
            {
                public static void Choose(ref string? output) => output = Environment.TickCount < 0 ? null : "custom";
            }
            """);
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = string.Format(new Formatter(), "{0}", {{value}});
                return items;
            }
            """, expected, """
            internal sealed class Formatter : IFormatProvider, ICustomFormatter
            {
                public object GetFormat(Type? formatType) => this;
                public string Format(string? format, object? argument, IFormatProvider? provider)
                {
                    string? output = "custom";
                    Sample.External.Formats.Choose(ref output);
                    return output!;
                }
            }
            internal sealed partial record HeroReadModel
            {
                public int SortKey { get; set; }
                public override string ToString() { SortKey++; return "hero"; }
            }
            """, references: reference);
    }

    [Theory(DisplayName = "An opaque custom formatter may change a shared element passed to it")]
    [InlineData("items[0]", "PEF021")]
    [InlineData("new HeroReadModel()", "")]
    public async Task OpaqueCustomFormatter(string argument, string expected)
    {
        await AnalyzeAsync($$"""
            public HeroReadModel[] Read(ICustomFormatter formatter)
            {
                var items = {{Sorted}}.ToArray();
                _ = string.Format(new FormatProvider(formatter), "{0}", {{argument}});
                return items;
            }
            """, expected, """
            internal sealed partial record HeroReadModel { public int SortKey { get; set; } }
            internal sealed class FormatProvider(ICustomFormatter formatter) : IFormatProvider
            {
                public object? GetFormat(Type? formatType) => formatter;
            }
            """);
    }

    [Theory(DisplayName = "Referenced custom providers and formatters cannot establish query evidence")]
    [InlineData("new Sample.External.ExternalProvider()", "items[0]", "PEF021")]
    [InlineData("new Sample.External.ExternalProvider()", "new HeroReadModel()", "")]
    [InlineData("new SourceProvider()", "items[0]", "PEF021")]
    [InlineData("new SourceProvider()", "new HeroReadModel()", "")]
    public async Task ReferencedFormattingCallbacks(string provider, string argument, string expected)
    {
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            using System;
            namespace Sample.External;
            public sealed class ExternalProvider : IFormatProvider
            {
                public object? GetFormat(Type? formatType) => new ExternalFormatter();
            }
            public sealed class ExternalFormatter : ICustomFormatter
            {
                public string Format(string? format, object? arg, IFormatProvider? provider) => string.Empty;
            }
            """);

        await AnalyzeAsync($$"""
            public HeroReadModel[] Read()
            {
                var items = {{Sorted}}.ToArray();
                _ = string.Format({{provider}}, "{0}", {{argument}});
                return items;
            }
            """, expected, """
            internal sealed class SourceProvider : IFormatProvider
            {
                public object? GetFormat(Type? formatType) => new Sample.External.ExternalFormatter();
            }
            """, references: reference);
    }
}
