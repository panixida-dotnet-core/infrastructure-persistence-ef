using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class QueryValueTests
{
    [Theory(DisplayName = "Immediate string interpolation differs from a deferred formatting object")]
    [InlineData("$\"{values[0]}\"", true)]
    [InlineData("(object)$\"{values[0]}\"", true)]
    [InlineData("(IFormattable)$\"{values[0]}\"", false)]
    [InlineData("(FormattableString)$\"{values[0]}\"", false)]
    public void InterpolatedStringFormatting(string expression, bool expected)
    {
        var (evaluator, operation) = BindExpression(expression);
        var interpolation = Assert.Single(operation.DescendantsAndSelf().OfType<IInterpolationOperation>());

        Assert.Equal(expected, evaluator.FormatsInterpolation(interpolation));
    }

    [Theory(DisplayName = "Only the exact default culture implementations exclude a custom formatter")]
    [InlineData("(IFormatProvider?)null", false)]
    [InlineData("System.Globalization.CultureInfo.InvariantCulture", false)]
    [InlineData("new System.Globalization.CultureInfo(\"en-US\")", false)]
    [InlineData("Lookup.InvariantCulture", true)]
    [InlineData("new FormattingCulture()", true)]
    public void FormattingProviderBinding(string expression, bool custom)
    {
        var (evaluator, operation) = BindExpression(expression);

        Assert.Equal(custom, evaluator.MayUseCustomFormatter(operation, new QueryState()));
    }

    [Theory(DisplayName = "Composite formatting tracks referenced slots, alignment, and invalid formats")]
    [InlineData("""string.Format("{2,8:X}{0,-3}", 1, 2, 3)""", "2:False,0:True", false)]
    [InlineData("""string.Format("{{0}}", 1)""", "", false)]
    [InlineData("""string.Format("{", 1)""", null, false)]
    [InlineData("""string.Format("}", 1)""", null, false)]
    [InlineData("""string.Format("{0", 1)""", null, false)]
    [InlineData("""string.Format("{0,", 1)""", null, false)]
    [InlineData("""string.Format("{0:", 1)""", null, false)]
    [InlineData("""string.Format("{0:{x}}", 1)""", null, false)]
    [InlineData("""string.Format("{0, -2147483648 }", 1)""", "0:True", false)]
    [InlineData("""string.Format("{2147483648}", 1)""", null, false)]
    [InlineData("""string.Format("{0,2147483648}", 1)""", null, false)]
    [InlineData("""string.Format((string)null!, 1)""", "", true)]
    [InlineData("string.Format(pattern, 1)", null, false)]
    [InlineData("string.Format(null, composite, 1)", null, false)]
    [InlineData("""string.Format(null, System.Text.CompositeFormat.Parse("{0,8:X}"), 1)""", "0:True", false)]
    [InlineData("""string.Format(null, Lookup.Parse("{0,8:X}"), 1)""", null, false)]
    [InlineData("""Console.WriteLine("plain text")""", null, false)]
    public void CompositeFormatItems(string expression, string? expected, bool missing)
    {
        var (evaluator, operation) = BindExpression(expression, discardResult: false);
        var invocation = new QueryValue.InvocationTarget(Assert.IsType<IInvocationOperation>(operation, exactMatch: false));

        var format = evaluator.FormatItems(invocation, new QueryState());

        Assert.Equal(missing, format.IsNull);
        Assert.Equal(expected, format.IsKnown ? string.Join(",", format.Items.Select(item => $"{item.Index}:{item.AllowsSpan}")) : null);
    }

    [Theory(DisplayName = "Text formatting uses the bound console or writer symbol")]
    [InlineData("Console.WriteLine(new Element())", true)]
    [InlineData("new System.IO.StringWriter().WriteLine(new Element())", true)]
    [InlineData("System.IO.TextWriter.Null.WriteLine(new Element())", false)]
    [InlineData("Lookup.Null.WriteLine(new Element())", true)]
    [InlineData("Lookup.WriteLine(new Element())", false)]
    [InlineData("new System.IO.BinaryWriter(System.IO.Stream.Null).Write(1)", false)]
    public void TextWriterBinding(string expression, bool expected)
    {
        var (evaluator, operation) = BindExpression(expression, discardResult: false);
        var call = new QueryValue.InvocationTarget(Assert.IsType<IInvocationOperation>(operation, exactMatch: false));

        Assert.Equal(expected, evaluator.WritesFormattedText(call, new QueryState()));
    }

    [Theory(DisplayName = "Object conversion formatting is bound only to the object overloads of System.Convert")]
    [InlineData("Convert.ToString((object)new Element())", true)]
    [InlineData("Convert.ToString((object)new Element(), null)", true)]
    [InlineData("Convert.ToString(1)", false)]
    [InlineData("Lookup.ToString()", false)]
    public void ObjectConversionFormatting(string expression, bool expected)
    {
        var (evaluator, operation) = BindExpression(expression);
        var call = Assert.IsType<IInvocationOperation>(operation, exactMatch: false);

        Assert.Equal(expected, evaluator.ConvertsObjectToString(call.TargetMethod));
    }
}
