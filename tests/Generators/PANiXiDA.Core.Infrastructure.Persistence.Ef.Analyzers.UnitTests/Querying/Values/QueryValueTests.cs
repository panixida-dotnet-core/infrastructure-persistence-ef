using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture.Modules;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Architecture;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Shared.Symbols;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class QueryValueTests
{
    private static (QueryValue Evaluator, IOperation Expression) BindExpression(string expression, bool discardResult = true, bool checkOverflow = false)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var statement = discardResult ? "_ = " + expression : expression;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Values.cs", $$"""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading.Tasks;

            using Microsoft.EntityFrameworkCore;

            internal static class Values
            {
                internal static void Read(int length, int[] values, LinkedList<int> linked, LinkedListNode<int> node, Code code, double distance,
                    string pattern, System.Text.CompositeFormat composite)
                {
                    {{statement}};
                }
            }
            internal enum Code : long { None }
            internal sealed class VariableArguments
            {
                internal VariableArguments(__arglist) { }
            }
            internal sealed class Element : IComparable, IComparable<Element>, IEquatable<Element>
            {
                public int CompareTo(object? other) => 0;
                public int CompareTo(Element? other) => 0;
                public bool Equals(Element? other) => false;
                public override int GetHashCode() => 0;
            }
            internal readonly struct ValueElement : IComparable<ValueElement>, IEquatable<ValueElement>
            {
                public static explicit operator int(ValueElement value) => 0;
                public int CompareTo(ValueElement other) => 0;
                public bool Equals(ValueElement other) => true;
                public override int GetHashCode() => 0;
            }
            internal class ShadowEqualityBase
            {
                public new virtual bool Equals(object? other) => false;
                public new virtual int GetHashCode() => 0;
            }
            internal sealed class ShadowEquality : ShadowEqualityBase
            {
                public override bool Equals(object? other) => true;
                public override int GetHashCode() => 1;
            }
            internal class ObjectEquality
            {
                public override bool Equals(object? other) => false;
                public override int GetHashCode() => 0;
            }
            internal sealed class InheritedEquality : ObjectEquality;
            internal sealed class FormattingCulture() : System.Globalization.CultureInfo("en-US");
            internal sealed record DefaultRecord(int Value);
            internal sealed record CustomRecord(int Value)
            {
                public bool Equals(CustomRecord? other) => other?.Value == Value;
                public override int GetHashCode() => Value;
            }
            internal sealed class Lookup
            {
                internal Lookup() { }
                internal Lookup(int number, string text) { }
                internal bool TryGetValue(int key, out string? value) { value = null; return false; }
                internal bool TryPeek(out string? value) => TryGetValue(0, out value);
                internal bool TryDequeue(out string? value) => TryGetValue(0, out value);
                internal bool TryPop(out string? value) => TryGetValue(0, out value);
                internal bool Remove(int key, out string? value) => TryGetValue(key, out value);
                internal bool Fetch(out string? value) => TryGetValue(0, out value);
                internal int Compare(Element first, Element second) => 0;
                internal static Comparer<Element> CaseComparer => Comparer<Element>.Create(static (_, _) => 0);
                internal static readonly System.Collections.IComparer Default = Comparer<Element>.Create(static (_, _) => 0);
                internal static readonly System.Collections.IComparer OtherComparer = Default;
                internal readonly System.Collections.IComparer DefaultInvariant = Default;
                internal static readonly System.IO.TextWriter Null = new System.IO.StringWriter();
                internal static IFormatProvider InvariantCulture => new FormattingCulture();
                internal static void WriteLine(object? value) { }
                internal static System.Text.CompositeFormat Parse(string value) => System.Text.CompositeFormat.Parse(value);
                internal static T[] Empty<T>() => [];
                internal static IEnumerable<T> Repeat<T>(T value, int count) => [];
                internal static Span<int> EmptySpan => [];
                internal static IEnumerable<int> AsEnumerable(int[] values) => values;
                internal static Span<int> AsSpan(int[] values) => values.AsSpan();
                internal static T Identity<T>(T value) => value;
                internal static T[] Select<T>(T[] source, Func<T, T> selector) => source;
                internal static T[] ConvertAll<T>(T[] source, Converter<T, T> converter) => source;
                internal static Task ForEachAsync<T>(T[] source, Action<T> action) => Task.CompletedTask;
                internal static void ForEach<T>(T[] source, Action<T> action) { }
                internal bool MoveNext() => false;
                internal ValueTask<bool> MoveNextAsync() => ValueTask.FromResult(false);
                internal static int For(int fromInclusive, int toExclusive, Action<int> body) => 0;
                internal static int Combine<T>(T first, T second) => 0;
                internal int Combine<T>(T value) => 0;
                internal void Add<T>(T value) { }
                internal void Add(int value) { }
                internal static int SequenceCompareTo(int[] source, int[] other, IComparer<int> comparer) => 0;
                internal static void Vararg(int[] first, __arglist) { }
                internal int[] ToArray() => [];
                internal int[] FindAll(Predicate<int> predicate) => [];
                internal void CopyTo(int[] array) { }
                internal bool TryCopyTo(int[] array) => false;
                internal static ref int GetReference(int[] values) => ref values[0];
                internal static ref TValue GetValueRefOrNullRef<TKey, TValue>(Dictionary<TKey, TValue> dictionary, TKey key) where TKey : notnull =>
                    ref System.Runtime.CompilerServices.Unsafe.NullRef<TValue>();
                internal static ref TValue GetValueRefOrThrow<TKey, TValue>(Dictionary<TKey, TValue> dictionary, TKey key) where TKey : notnull =>
                    throw new KeyNotFoundException();
                internal static ref TValue GetValueRefOrAddDefault<TValue>(Dictionary<int, TValue> dictionary, int key) =>
                    ref System.Runtime.CompilerServices.Unsafe.NullRef<TValue>();
                internal static TValue? GetValueRefOrAddDefault<TKey, TValue>(Dictionary<TKey, TValue> dictionary, TKey key, out bool exists)
                    where TKey : notnull
                {
                    exists = dictionary.TryGetValue(key, out var value);
                    return value;
                }
                internal static int[] GetSubArray(int[] source, Range range) => [];
                internal static T[] CreateRange<T>(T[] source) => [];
                internal static T[] CreateRange<T>(T[] source, int count) => [];
                internal static new string ToString() => "lookup";
                internal static T[] ToDictionary<T>(T[] source) => source;
                internal static T[] ToDictionary<T, TValue>(T[] source) => source;
                internal static KeyValuePair<int, string> Create(int key, string value) => new(key, value);
                internal int Count => 0;
                internal int this[int index] => index;
            }
            internal class ReceiverBase
            {
                public int PublicField = 0;
                public int Hidden => 0;
            }
            internal sealed class Receiver : ReceiverBase
            {
                public int PublicProperty => 0;
                private new int Hidden => 0;
                public static int Static => 0;
                public int PrivateGetter { private get; set; }
                public int WriteOnly { set { } }
                public int this[int index] => 0;
            }
            """)]).WithOptions(PersistenceWorkspace.CompilationOptions.WithOverflowChecks(checkOverflow));
        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var tree = Assert.Single(compilation.SyntaxTrees);
        var declaration = tree.GetRoot(cancellation).DescendantNodes().OfType<MethodDeclarationSyntax>().Single(method => method.Identifier.ValueText == "Read");
        var syntax = Assert.IsType<ExpressionStatementSyntax>(Assert.Single(declaration.Body!.Statements)).Expression;
        var value = syntax is AssignmentExpressionSyntax assignment ? assignment.Right : syntax;
        var target = value is CheckedExpressionSyntax checkedExpression ? checkedExpression.Expression : value;
        var operation = compilation.GetSemanticModel(tree).GetOperation(target, cancellation)!;
        return (CreateEvaluator(compilation), operation);
    }

    private static QueryValue CreateEvaluator(Compilation compilation)
    {
        var module = new PersistenceModule(compilation, new PersistenceOptions(new PersistenceWorkspace.Configuration([])));
        return new QueryValue(module, compilation.GetSpecialType(SpecialType.System_Object), sortModel: null, repository: null,
            QueryGuarantees.None, QueryGuarantees.None);
    }

    [Theory(DisplayName = "Argument evaluation looks through implicit storage views and retains user-defined conversions")]
    [InlineData("Task.FromResult((object?)null)", OperationKind.Literal, true)]
    [InlineData("Task.FromResult((object)new Element())", OperationKind.ObjectCreation, false)]
    [InlineData("Task.FromResult((int)new ValueElement())", OperationKind.Conversion, false)]
    public void ArgumentValueOrigins(string expression, OperationKind kind, bool vacuous)
    {
        var (evaluator, operation) = BindExpression(expression);
        var argument = Assert.Single(Assert.IsType<IInvocationOperation>(operation, exactMatch: false).Arguments);
        var state = new QueryState();

        var origins = evaluator.Origins(argument, state);
        var evidence = evaluator.Evaluate(argument, state);

        Assert.Equal(kind, Assert.Single(origins).Kind);
        Assert.Equal(vacuous ? QueryGuarantees.Both : QueryGuarantees.None, evidence);
    }

    [Fact(DisplayName = "Roslyn distinguishes a typeless null from a nullable value type or a delegate")]
    public void TypelessNullDoesNotClassifyAsNullableOrDelegate()
    {
        var (_, expression) = BindExpression("(object?)null");
        var literal = Assert.IsType<IConversionOperation>(expression, exactMatch: false).Operand;
        Assert.Null(literal.Type);

        Assert.True(PersistenceOperations.IsNullConstant(literal));
        Assert.False(PersistenceSymbols.IsNullable(literal.Type));
        Assert.False(PersistenceSymbols.IsDelegate(literal.Type));
    }

    [Fact(DisplayName = "Generic callback bindings compare the original type parameter symbols and assigned types")]
    public void MethodBindingsCompareSymbolsAndArguments()
    {
        var (evaluator, operation) = BindExpression("Lookup.Identity(1)");
        var method = Assert.IsType<IInvocationOperation>(operation, exactMatch: false).TargetMethod;
        var original = method.OriginalDefinition;
        var otherMethod = Assert.Single(original.ContainingType.GetMembers("Empty").OfType<IMethodSymbol>());
        var secondType = original.ContainingAssembly.GetTypeByMetadataName("Receiver")!;
        var first = evaluator.WithMethodBinding(method);

        Assert.True(first.SameMethodBindings(evaluator.WithMethodBinding(original.Construct(method.TypeArguments[0]))));
        Assert.False(first.SameMethodBindings(evaluator.WithMethodBinding(original.Construct(secondType))));
        Assert.False(first.SameMethodBindings(evaluator.WithMethodBinding(otherMethod.Construct(method.TypeArguments[0]))));
        Assert.False(first.SameMethodBindings(evaluator));
    }
}
