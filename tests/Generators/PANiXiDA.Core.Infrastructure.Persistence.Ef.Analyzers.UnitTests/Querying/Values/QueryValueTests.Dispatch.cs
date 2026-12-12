using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying.State;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.Querying;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class QueryValueTests
{
    [Fact(DisplayName = "The implicit constructor of a source root type preserves an independent result")]
    public void SourceRootConstruction()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Root.cs", """
            namespace System
            {
                public class Object { }
                public struct Void { }
                public struct Boolean { }
                public struct Int32 { }
                public class ValueType { }
            }

            internal static class Reader
            {
                internal static object Read(object result)
                {
                    _ = new object();
                    return result;
                }
            }
            """)]).RemoveAllReferences();
        var tree = Assert.Single(compilation.SyntaxTrees);
        var declaration = Assert.Single(tree.GetRoot(cancellation).DescendantNodes().OfType<MethodDeclarationSyntax>());
        var model = compilation.GetSemanticModel(tree);
        var method = Assert.IsType<IMethodSymbol>(model.GetDeclaredSymbol(declaration, cancellation), exactMatch: false);
        var body = Assert.IsType<IMethodBodyOperation>(model.GetOperation(declaration, cancellation), exactMatch: false);
        var constructor = Assert.Single(body.Descendants().OfType<IObjectCreationOperation>()).Constructor;
        Assert.NotNull(constructor);
        Assert.True(constructor.IsImplicitlyDeclared);
        Assert.Null(constructor.ContainingType.BaseType);
        var state = new QueryState();
        state.Assign(Assert.Single(method.Parameters), QueryGuarantees.Both, []);

        var evidence = QueryFlow.Analyze(ControlFlowGraph.Create(body, cancellation), method, CreateEvaluator(compilation), cancellation, state);

        Assert.Equal(QueryGuarantees.Both, evidence);
    }

    [Theory(DisplayName = "Dynamic member resolution follows public instance state and derived hiding")]
    [InlineData("PublicField", "ReceiverBase")]
    [InlineData("PublicProperty", "Receiver")]
    [InlineData("Hidden", null)]
    [InlineData("Static", null)]
    [InlineData("PrivateGetter", null)]
    [InlineData("WriteOnly", null)]
    [InlineData("Item", null)]
    [InlineData("Missing", null)]
    public void PublicDynamicMembers(string name, string? declaringType)
    {
        var (evaluator, receiver) = BindExpression("(dynamic)new Receiver()");

        var member = evaluator.DynamicInstanceMember(receiver, name, new QueryState());

        Assert.Equal(declaringType, member?.ContainingType.Name);
    }

    [Theory(DisplayName = "Source helper resolution uses authored declarations and known dispatch")]
    [InlineData("SourceBase", "Run", false, true)]
    [InlineData("SourceBase", "Read", false, false)]
    [InlineData("SourceBase", "Read", true, true)]
    [InlineData("SourceBase", "Build", true, false)]
    [InlineData("SourceBase", "External", false, false)]
    [InlineData("SourceBase", ".ctor", false, true)]
    [InlineData("SourceDerived", "Read", false, true)]
    [InlineData("SourceDerived", "Build", false, true)]
    [InlineData("SourcePartial", "InSource", false, true)]
    [InlineData("SourcePartial", "InGeneratedSource", false, false)]
    public void SourceHelperResolution(string typeName, string member, bool dispatchResolved, bool expected)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure,
        [
            ("Sources.cs", """
                internal abstract class SourceBase
                {
                    internal static int Run() => 0;
                    internal virtual int Read() => 0;
                    internal abstract int Build();
                    [System.Runtime.InteropServices.DllImport("native")]
                    internal static extern int External();
                }
                internal class SourceDerived : SourceBase
                {
                    internal sealed override int Read() => 0;
                    internal sealed override int Build() => 0;
                }
                internal static partial class SourcePartial
                {
                    internal static partial int InSource();
                    internal static partial int InGeneratedSource();
                }
                """),
            ("Implementations.cs", """
                internal static partial class SourcePartial
                {
                    internal static partial int InSource() => 1;
                }
                """),
            ("Generated/Implementations.cs", """
                internal static partial class SourcePartial
                {
                    internal static partial int InGeneratedSource() => 2;
                }
                """)
        ]);
        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var type = compilation.GetTypeByMetadataName(typeName)!;
        var symbol = Assert.Single(type.GetMembers(member).OfType<IMethodSymbol>());
        var evaluator = CreateEvaluator(compilation);

        var helper = evaluator.SourceHelper(symbol, dispatchResolved);

        Assert.Equal(expected, helper is not null);
    }

    [Theory(DisplayName = "Method bodies and member initializers come from the owning compilation")]
    [InlineData(true)]
    [InlineData(false)]
    public void SourceGraphsStayInTheirCompilation(bool ownSource)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var declaration = ("Helper.cs", """
            namespace Sample.Helpers;
            public static class Helper
            {
                public static readonly int Count = 42;
                public static int Limit { get; } = 4;
                public static int Read() => Count;
            }
            """);
        var project = PersistenceWorkspace.Create("Sample.Helpers", [declaration]);
        var compilation = ownSource
            ? project
            : PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, []).AddReferences(project.ToMetadataReference());
        var evaluator = CreateEvaluator(compilation);
        var helper = compilation.GetTypeByMetadataName("Sample.Helpers.Helper")!;
        var read = Assert.Single(helper.GetMembers("Read").OfType<IMethodSymbol>());

        var body = evaluator.SourceHelperGraph(read, cancellation);
        var initializers = evaluator.MemberInitializers(helper, isStatic: true, cancellation).ToArray();

        Assert.Equal(ownSource, body is not null);
        Assert.Equal(ownSource ? 2 : 0, initializers.Length);
    }

    [Fact(DisplayName = "An unresolved field initializer retains its own control-flow graph")]
    public void IncompleteMemberInitializers()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Helper.cs", """
            internal static class Helper
            {
                internal static readonly int Count = Missing();
                internal static int Limit { get; } = 4;
            }
            """)]);
        Assert.Contains(compilation.GetDiagnostics(cancellation), diagnostic => diagnostic.Id == "CS0103");
        var evaluator = CreateEvaluator(compilation);
        var helper = compilation.GetTypeByMetadataName("Helper")!;

        var initializers = evaluator.MemberInitializers(helper, isStatic: true, cancellation).ToArray();

        Assert.Collection(initializers,
            field => Assert.IsType<IFieldInitializerOperation>(field.OriginalOperation, exactMatch: false),
            property => Assert.IsType<IPropertyInitializerOperation>(property.OriginalOperation, exactMatch: false));
    }

    [Theory(DisplayName = "Virtual methods resolve to the matching override or interface implementation")]
    [InlineData("Query", "Run", "UsesDefault", "Query")]
    [InlineData("Query", "Run", "Explicit", "Explicit")]
    [InlineData("Query", "Run", "Implicit", "Implicit")]
    [InlineData("Query", "Convert", "Explicit", "Explicit")]
    [InlineData("Base", "Run", "Replacement", "Replacement")]
    [InlineData("Base", "Run", "Hiding", "Base")]
    [InlineData("Base", "Run", "Unrelated", null)]
    [InlineData("Query", "Run", "Unrelated", null)]
    [InlineData("Query", "Missing", "Explicit", null)]
    public void VirtualMethodBinding(string contract, string member, string receiver, string? expected)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = PersistenceWorkspace.Create(PersistenceWorkspace.Infrastructure, [("Consumers.cs", """
            internal interface Query
            {
                int Run() => 1;
                T Convert<T>() => default!;
            }
            internal sealed class UsesDefault : Query;
            internal sealed class Implicit : Query { public int Run() => 2; }
            internal sealed class Explicit : Query { int Query.Run() => 3; T Query.Convert<T>() => default!; }
            internal class Base { public virtual int Run() => 1; }
            internal sealed class Replacement : Base { public override int Run() => 2; }
            internal sealed class Hiding : Base { public new int Run() => 3; }
            internal sealed class Unrelated { public int Run() => 4; }
            """)]);
        Assert.Empty(compilation.GetDiagnostics(cancellation).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var type = compilation.GetTypeByMetadataName(receiver)!;
        var method = compilation.GetTypeByMetadataName(contract)!.GetMembers(member).OfType<IMethodSymbol>().SingleOrDefault();
        if (method is { IsGenericMethod: true })
        {
            method = method.Construct(compilation.GetSpecialType(SpecialType.System_Int32));
        }

        var resolved = QueryValue.VirtualImplementation(type, method);

        Assert.Equal(expected, resolved?.ContainingType.Name);
        if (resolved is { IsGenericMethod: true })
        {
            Assert.Equal(SpecialType.System_Int32, Assert.Single(resolved.TypeArguments).SpecialType);
        }
    }
}
