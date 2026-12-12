using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class QueryValueTests
{
    [Theory(DisplayName = "Only an untyped catch or the CLR exception type covers every exception")]
    [InlineData("", true)]
    [InlineData("(System.Exception)", true)]
    [InlineData("(System.InvalidOperationException)", false)]
    [InlineData("(LocalException)", false)]
    public void CatchType(string exceptionType, bool expected)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Exceptions.cs", $$"""
            internal sealed class LocalException : System.Exception;
            internal static class Handler
            {
                internal static void Read() { try { throw new System.Exception(); } catch {{exceptionType}} { } }
            }
            """)]);
        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var tree = Assert.Single(compilation.SyntaxTrees);
        var syntax = Assert.Single(tree.GetRoot(cancellation).DescendantNodes().OfType<CatchClauseSyntax>());
        var operation = Assert.IsType<ICatchClauseOperation>(compilation.GetSemanticModel(tree).GetOperation(syntax, cancellation), exactMatch: false);

        Assert.Equal(expected, CreateEvaluator(compilation).CatchesAllExceptions(operation.ExceptionType));
    }

    [Theory(DisplayName = "Enum conversions honor the checked context and the range of the underlying types")]
    [InlineData("(byte)code", false, false)]
    [InlineData("(byte)code", true, true)]
    [InlineData("checked((byte)code)", false, true)]
    [InlineData("unchecked((byte)code)", true, false)]
    [InlineData("(long)code", true, false)]
    [InlineData("(Code)length", true, false)]
    [InlineData("checked((Code)distance)", false, true)]
    public void EnumConversionContexts(string expression, bool defaultChecked, bool expected)
    {
        var (evaluator, operation) = BindExpression(expression, checkOverflow: defaultChecked);
        var actual = Assert.IsType<IConversionOperation>(operation, exactMatch: false);

        Assert.Equal(expected, evaluator.CanOverflowLiftedOrEnumConversion(actual, actual.Operand.Type, actual.Type));
    }

    [Theory(DisplayName = "Constructed methods substitute the enclosing and nested type arguments of their source symbols")]
    [InlineData("Envelope<T>", "Envelope<int>")]
    [InlineData("Envelope<T>.Plain", "Envelope<int>.Plain")]
    [InlineData("Envelope<long>.Item<T[]>", "Envelope<long>.Item<int[]>")]
    [InlineData("Envelope<T>.Item<T[,]>", "Envelope<int>.Item<int[,]>")]
    [InlineData("Envelope<T>.Item<long[]>", "Envelope<int>.Item<long[]>")]
    [InlineData("Envelope<long>.Item<byte>", "Envelope<long>.Item<byte>")]
    [InlineData("Envelope<>", "Envelope<>")]
    [InlineData("int", "int")]
    public void BoundGenericType(string source, string expected)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Envelope.cs", $$"""
            internal static class Program
            {
                internal static System.Type Read<T>() => typeof({{source}});
                internal static System.Type Expected() => typeof({{expected}});
            }
            internal class Envelope<T>
            {
                internal class Plain;
                internal class Item<TElement>;
            }
            """)]);
        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var tree = Assert.Single(compilation.SyntaxTrees);
        var root = tree.GetRoot(cancellation);
        var model = compilation.GetSemanticModel(tree);
        var declarations = root.DescendantNodes().OfType<MethodDeclarationSyntax>().ToDictionary(syntax => syntax.Identifier.ValueText);
        var method = Assert.IsType<IMethodSymbol>(model.GetDeclaredSymbol(declarations["Read"], cancellation), exactMatch: false);
        var type = DeclaredType(declarations["Read"]);
        var expectedType = DeclaredType(declarations["Expected"]);
        var evaluator = CreateEvaluator(compilation).WithMethodBinding(method.Construct(compilation.GetSpecialType(SpecialType.System_Int32)));

        Assert.True(SymbolEqualityComparer.Default.Equals(expectedType, evaluator.ResolveBoundNamedType(type)));

        INamedTypeSymbol DeclaredType(MethodDeclarationSyntax declaration)
        {
            var expression = Assert.IsType<TypeOfExpressionSyntax>(declaration.ExpressionBody!.Expression);
            return Assert.IsType<INamedTypeSymbol>(model.GetTypeInfo(expression.Type, cancellation).Type, exactMatch: false);
        }
    }

    [Fact(DisplayName = "Static members bind to the actual enclosing generic type")]
    public void BoundStaticMember()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Envelope.cs", """
            internal class Envelope<T>
            {
                internal static T Member = default!;
                internal static T Read() => Member;
            }
            """)]);
        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var type = compilation.GetTypeByMetadataName("Envelope`1")!;
        var constructed = type.Construct(compilation.GetSpecialType(SpecialType.System_Int32));
        var method = Assert.Single(constructed.GetMembers("Read").OfType<IMethodSymbol>());
        var member = Assert.Single(type.GetMembers("Member"));
        var evaluator = CreateEvaluator(compilation).WithMethodBinding(method);

        var bound = Assert.IsType<IFieldSymbol>(evaluator.ResolveStaticMember(member), exactMatch: false);

        Assert.Equal(SpecialType.System_Int32, bound.Type.SpecialType);
        Assert.True(SymbolEqualityComparer.Default.Equals(constructed, bound.ContainingType));
        Assert.Same(bound, evaluator.ResolveStaticMember(bound));
    }
}
