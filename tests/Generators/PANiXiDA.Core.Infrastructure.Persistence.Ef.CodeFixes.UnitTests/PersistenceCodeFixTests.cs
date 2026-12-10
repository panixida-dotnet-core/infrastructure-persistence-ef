using System.Collections.Immutable;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Host;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.VisualBasic;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.CodeFixes.UnitTests;

public sealed class PersistenceCodeFixTests
{
    private const string ReadRepository = """
        using System.Threading;
        using System.Threading.Tasks;
        using PANiXiDA.Core.Application.Persistence;
        namespace Sample.Game.Infrastructure;
        internal class Adapter : IReadRepository<int>
        {
            public Task<bool> ExistsByIdAsync(int id, CancellationToken token) => Task.FromResult(false);
            public Task<bool> AnyAsync(CancellationToken token) => Task.FromResult(false);
        }
        """;

    private const string WriteRepository = """
        using System.Threading;
        using System.Threading.Tasks;
        using PANiXiDA.Core.Domain.Abstractions;
        using PANiXiDA.Core.Domain.AggregateRoots;
        using PANiXiDA.Core.Domain.Identifiers;
        namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
        public readonly record struct HeroId(System.Guid Value) : IStronglyTypedId;
        public sealed class Hero() : AggregateRoot<HeroId>(default);
        internal class OldRepository : IRepository<HeroId, Hero>
        {
            public Task<Hero?> GetByIdAsync(HeroId id, CancellationToken token) => Task.FromResult<Hero?>(null);
            public void Add(Hero entity) { }
            public void Update(Hero entity) { }
            public void Delete(Hero entity) { }
        }
        """;

    private const string ILike = """
        using Microsoft.EntityFrameworkCore;
        namespace Sample.Search.Infrastructure;
        internal static class Search
        {
            internal static bool Matches(string value) => EF.Functions.ILike(value, $"%{value.Trim()}%");
        }
        """;

    [Fact(DisplayName = "A single sealing fix updates an internal repository")]
    public async Task SealsInternalRepository()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", ReadRepository);
        var action = Assert.Single(await GetActionsAsync(document, "PEFPERSISTENCE018"));
        var solution = await ApplyAsync(action);
        Assert.Contains("internal sealed class Adapter", (await solution.GetDocument(document.Id)!.GetTextAsync(TestContext.Current.CancellationToken)).ToString());
        Assert.DoesNotContain(await DiagnosticsAsync(solution.GetProject(document.Project.Id)!), diagnostic => diagnostic.Id == "PEFPERSISTENCE018");
    }

    [Fact(DisplayName = "An unresolved assembly attribute does not prevent sealing an independent declaration")]
    public async Task SealsWithAnUnresolvedAssemblyAttribute()
    {
        using var workspace = new AdhocWorkspace();
        var source = ReadRepository.Replace("namespace Sample", "[assembly: MissingAttribute]\nnamespace Sample", StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source);
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = (await document.Project.GetCompilationAsync(cancellation))!;
        Assert.Contains(compilation.GetDiagnostics(cancellation), diagnostic => diagnostic.Id == "CS0246");

        var solution = await ApplyAsync(Assert.Single(await GetActionsAsync(document, "PEFPERSISTENCE018")));
        var updated = await solution.GetDocument(document.Id)!.GetTextAsync(cancellation);

        Assert.Contains("internal sealed class Adapter", updated.ToString());
        Assert.Contains("[assembly: MissingAttribute]", updated.ToString());
    }

    [Fact(DisplayName = "An untitled source document supports sealing without a physical file")]
    public async Task SealsUntitledRepository()
    {
        using var workspace = new AdhocWorkspace();
        var original = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", ReadRepository);
        var document = original.Project.Solution.WithDocumentFilePath(original.Id, null).GetDocument(original.Id)!;
        var action = Assert.Single(await GetActionsAsync(document, "PEFPERSISTENCE018"));

        var solution = await ApplyAsync(action);

        Assert.Contains("internal sealed class Adapter",
            (await solution.GetDocument(document.Id)!.GetTextAsync(TestContext.Current.CancellationToken)).ToString());
    }

    [Theory(DisplayName = "Sealing and renaming decline public, derived, conflicting and misplaced declarations")]
    [InlineData("PEFPERSISTENCE018", "public ", "", "Adapter.cs")]
    [InlineData("PEFPERSISTENCE018", "internal ", "internal sealed class Derived : Adapter;", "Adapter.cs")]
    [InlineData("PEFPERSISTENCE001", "", "internal sealed class HeroesRepository;", "HeroesRepository.cs")]
    [InlineData("PEFPERSISTENCE001", "", "", "OldRepository.cs")]
    public async Task NoUnsafeFix(string id, string access, string extra, string fileName)
    {
        using var workspace = new AdhocWorkspace();
        var source = id == "PEFPERSISTENCE018" ? ReadRepository.Replace("internal class", access + "class", StringComparison.Ordinal) : WriteRepository;
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, fileName, source + "\n" + extra);
        Assert.Empty(await GetActionsAsync(document, id));
    }

    [Fact(DisplayName = "A single ILIKE fix preserves the receiver and argument order")]
    public async Task NamesStaticArguments()
    {
        using var workspace = new AdhocWorkspace();
        var source = ILike.Replace("EF.Functions.ILike(value,", "NpgsqlDbFunctionsExtensions.ILike(EF.Functions, value,", StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, "Sample.Search.Infrastructure", "Search.cs", source);
        var action = Assert.Single(await GetActionsAsync(document, "PEFPERSISTENCE023"));
        var solution = await ApplyAsync(action);
        var updated = await solution.GetDocument(document.Id)!.GetTextAsync(TestContext.Current.CancellationToken);
        Assert.Contains("ILike(EF.Functions, matchExpression: value, pattern:", updated.ToString());
        Assert.DoesNotContain(await DiagnosticsAsync(solution.GetProject(document.Project.Id)!), diagnostic => diagnostic.Id == "PEFPERSISTENCE023");
    }

    [Fact(DisplayName = "An ILIKE fix preserves an extern alias and the selected provider overload")]
    public async Task NamesArgumentsWithExternAlias()
    {
        using var workspace = new AdhocWorkspace();
        var source = "extern alias Pg;\n" + ILike.Replace("EF.Functions.ILike(value,",
            "Pg::Microsoft.EntityFrameworkCore.NpgsqlDbFunctionsExtensions.ILike(EF.Functions, value,", StringComparison.Ordinal);
        var original = AddProject(workspace.CurrentSolution, "Sample.Search.Infrastructure", "Search.cs", source);
        var provider = Assert.Single(original.Project.MetadataReferences, reference =>
            Path.GetFileName(reference.Display) == "Npgsql.EntityFrameworkCore.PostgreSQL.dll");
        var document = original.Project.RemoveMetadataReference(provider)
            .AddMetadataReference(provider.WithProperties(provider.Properties.WithAliases(["Pg"]))).GetDocument(original.Id)!;

        var solution = await ApplyAsync(Assert.Single(await GetActionsAsync(document, "PEFPERSISTENCE023")));

        var updated = await solution.GetDocument(document.Id)!.GetTextAsync(TestContext.Current.CancellationToken);
        Assert.Contains("Pg::Microsoft.EntityFrameworkCore.NpgsqlDbFunctionsExtensions.ILike(EF.Functions, matchExpression: value, pattern:", updated.ToString());
        Assert.DoesNotContain(await DiagnosticsAsync(solution.GetProject(document.Project.Id)!), diagnostic => diagnostic.Id == "PEFPERSISTENCE023");
    }

    [Theory(DisplayName = "Naming ILIKE arguments retains existing names, receiver and evaluation order")]
    [InlineData("""EF.Functions.ILike(matchExpression: value, $"%{value.Trim()}%")""")]
    [InlineData("""EF.Functions.ILike(value, pattern: $"%{value.Trim()}%")""")]
    [InlineData("""NpgsqlDbFunctionsExtensions.ILike(GetFunctions(), value, pattern: $"%{value.Trim()}%")""")]
    public async Task NamesOnlyPositionalArguments(string expression)
    {
        using var workspace = new AdhocWorkspace();
        var source = ILike.Replace("""EF.Functions.ILike(value, $"%{value.Trim()}%")""", expression, StringComparison.Ordinal);
        source = source.Replace("    internal static bool Matches", """
                private static DbFunctions GetFunctions() => EF.Functions;
                internal static bool Matches
            """, StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, "Sample.Search.Infrastructure", "Search.cs", source);
        var action = Assert.Single(await GetActionsAsync(document, "PEFPERSISTENCE023"));

        var solution = await ApplyAsync(action);
        var updated = await solution.GetDocument(document.Id)!.GetTextAsync(TestContext.Current.CancellationToken);

        var prefix = expression.Contains("NpgsqlDbFunctionsExtensions", StringComparison.Ordinal) ? "GetFunctions(), " : "";
        Assert.Contains($"ILike({prefix}matchExpression: value, pattern:", updated.ToString());
        Assert.DoesNotContain(await DiagnosticsAsync(solution.GetProject(document.Project.Id)!), diagnostic => diagnostic.Id == "PEFPERSISTENCE023");
    }

    [Theory(DisplayName = "Named ILIKE arguments are declined when they would select or ambiguously bind a nearer extension")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NamingArgumentsDoesNotRebindExtension(bool ambiguous)
    {
        using var workspace = new AdhocWorkspace();
        var source = ILike.Replace("ILike(value,", "ILike(matchExpression: value,", StringComparison.Ordinal) + """

            internal static class LocalExtensions
            {
                internal static bool ILike(this DbFunctions functions, string pattern, string matchExpression) => false;
            }
            """;
        if (ambiguous)
        {
            source = source.Replace("string matchExpression) => false;", """
                string matchExpression, int first = 0) => false;
                internal static bool ILike(this DbFunctions functions, string pattern, string matchExpression, long second = 0) => false;
                """, StringComparison.Ordinal);
        }
        var document = AddProject(workspace.CurrentSolution, "Sample.Search.Infrastructure", "Search.cs", source);
        var named = document.WithText(SourceText.From(source.Replace("$\"%{value.Trim()}%\"", "pattern: $\"%{value.Trim()}%\"",
            StringComparison.Ordinal)));
        var token = TestContext.Current.CancellationToken;
        var model = (await named.GetSemanticModelAsync(token))!;
        var root = (await named.GetSyntaxRootAsync(token))!;
        var invocation = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>()
            .First(node => node.Expression.ToString() == "EF.Functions.ILike");
        var target = model.GetSymbolInfo(invocation, token);

        if (ambiguous)
        {
            Assert.Equal(CandidateReason.OverloadResolutionFailure, target.CandidateReason);
            Assert.Equal(2, target.CandidateSymbols.Length);
        }
        else
        {
            Assert.Equal("LocalExtensions", Assert.IsType<IMethodSymbol>(target.Symbol, exactMatch: false).ContainingType.Name);
        }
        Assert.Empty(await GetActionsAsync(document, "PEFPERSISTENCE023"));
    }

    [Fact(DisplayName = "A partial repository is sealed without moving its partial modifier")]
    public async Task SealsAPartialRepository()
    {
        using var workspace = new AdhocWorkspace();
        var source = ReadRepository.Replace("internal class", "internal partial class", StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source);
        var action = Assert.Single(await GetActionsAsync(document, "PEFPERSISTENCE018"));
        var solution = await ApplyAsync(action);
        var updated = await solution.GetDocument(document.Id)!.GetTextAsync(TestContext.Current.CancellationToken);
        Assert.Contains("internal sealed partial class Adapter", updated.ToString());
    }

    [Fact(DisplayName = "Sealing considers declarations in every partial source document")]
    public async Task PartialRepositoryWithExtensionPoint()
    {
        using var workspace = new AdhocWorkspace();
        var source = ReadRepository.Replace("internal class", "internal partial class", StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source);
        var otherId = DocumentId.CreateNewId(document.Project.Id);
        var solution = document.Project.Solution.AddDocument(otherId, "Adapter.Extensions.cs", SourceText.From("""
            namespace Sample.Game.Infrastructure;
            internal partial class Adapter
            {
                protected internal virtual int Value => 0;
            }
            """), filePath: PersistenceWorkspace.Root + "Adapter.Extensions.cs");

        var diagnostics = await DiagnosticsAsync(solution.GetProject(document.Project.Id)!);
        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "PEFPERSISTENCE018");
        var actionProvider = new PersistenceConventionCodeFixProvider();
        foreach (var diagnostic in diagnostics.Where(diagnostic => diagnostic.Id == "PEFPERSISTENCE018"))
        {
            var part = solution.GetDocument(diagnostic.Location.SourceTree!)!;
            var actions = new List<CodeAction>();
            await actionProvider.RegisterCodeFixesAsync(new CodeFixContext(part, diagnostic, (action, _) => actions.Add(action),
                TestContext.Current.CancellationToken));
            Assert.Empty(actions);
        }
    }

    [Fact(DisplayName = "Sealing declines a repository when another partial declaration is linked")]
    public async Task LinkedPartialRepository()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs",
            ReadRepository.Replace("internal class Adapter", "internal partial class Adapter", StringComparison.Ordinal));
        const string partial = "namespace Sample.Game.Infrastructure; internal partial class Adapter;";
        const string fileName = "Adapter.Part.cs";
        var part = DocumentId.CreateNewId(document.Project.Id);
        var solution = document.Project.Solution.AddDocument(part, fileName, SourceText.From(partial),
            filePath: PersistenceWorkspace.Root + fileName);
        var other = AddProject(solution, "Sample.Other.Infrastructure", fileName, partial);

        Assert.Empty(await GetActionsAsync(other.Project.Solution.GetDocument(document.Id)!, "PEFPERSISTENCE018"));
    }

    [Fact(DisplayName = "Sealing preserves inherited overrides and existing unrelated compiler errors")]
    public async Task SealsOverrideWithExistingError()
    {
        using var workspace = new AdhocWorkspace();
        var source = ReadRepository.Replace("internal class Adapter : IReadRepository<int>", "internal class Adapter : Base, IReadRepository<int>",
            StringComparison.Ordinal).Replace("{\n    public Task<bool>", "{\n    protected override int Value => 1;\n    public Task<bool>", StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source + """

            internal abstract class Base { protected abstract int Value { get; } }
            internal class Incomplete { private MissingType? _value; }
            """);
        var action = Assert.Single(await GetActionsAsync(document, "PEFPERSISTENCE018"));

        var solution = await ApplyAsync(action);

        Assert.DoesNotContain(await DiagnosticsAsync(solution.GetProject(document.Project.Id)!), diagnostic => diagnostic.Id == "PEFPERSISTENCE018");
    }

    [Theory(DisplayName = "Sealing declines external friends and protected extension points")]
    [InlineData("friend")]
    [InlineData("protected")]
    [InlineData("protected internal")]
    [InlineData("private protected")]
    [InlineData("virtual")]
    public async Task DeclinesUnverifiedSealing(string scenario)
    {
        using var workspace = new AdhocWorkspace();
        var source = scenario switch
        {
            "friend" => ReadRepository.Replace("namespace Sample", """
                [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("External.Consumer")]
                namespace Sample
                """, StringComparison.Ordinal),
            "protected" or "protected internal" or "private protected" => ReadRepository.Replace("    public Task<bool> AnyAsync",
                $"    {scenario} int Value => 0;\n    public Task<bool> AnyAsync", StringComparison.Ordinal),
            _ => ReadRepository.Replace("    public Task<bool> AnyAsync", "    public virtual Task<bool> AnyAsync", StringComparison.Ordinal)
        };
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source);
        Assert.Empty(await GetActionsAsync(document, "PEFPERSISTENCE018"));
    }

    [Theory(DisplayName = "Sealing requires the friend assembly that the dependent project can actually reference")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task FriendAssemblyIdentity(bool signedFriend, bool verified)
    {
        using var workspace = new AdhocWorkspace();
        const string friend = "Sample.Dependent.Infrastructure";
        var publicKey = typeof(object).Assembly.GetName().GetPublicKey()!;
        var friendName = signedFriend ? friend + ", PublicKey=" + Convert.ToHexString(publicKey) : friend;
        var source = ReadRepository.Replace("namespace Sample", $$"""
            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("{{friendName}}")]
            namespace Sample
            """, StringComparison.Ordinal);
        var repository = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source);
        var consumer = AddProject(repository.Project.Solution, friend, "Consumer.cs", "internal sealed class Consumer;");
        if (signedFriend && verified)
        {
            consumer = consumer.Project.WithCompilationOptions(consumer.Project.CompilationOptions!.WithCryptoPublicKey([.. publicKey]))
                .GetDocument(consumer.Id)!;
        }

        var solution = signedFriend || verified
            ? consumer.Project.Solution.AddProjectReference(consumer.Project.Id, new ProjectReference(repository.Project.Id))
            : consumer.Project.Solution;

        var actions = await GetActionsAsync(solution.GetDocument(repository.Id)!, "PEFPERSISTENCE018");

        if (verified)
        {
            var updated = await ApplyAsync(Assert.Single(actions));
            Assert.DoesNotContain(await DiagnosticsAsync(updated.GetProject(repository.Project.Id)!), diagnostic => diagnostic.Id == "PEFPERSISTENCE018");
        }
        else
        {
            Assert.Empty(actions);
        }
    }

    [Theory(DisplayName = "Incomplete or invalid friend assembly declarations keep sealing unavailable")]
    [InlineData("null")]
    [InlineData("\"Sample.Dependent.Infrastructure, PublicKey=unexpected\"")]
    [InlineData("\"Sample.Dependent.Infrastructure, Version=1.0.0.0\"")]
    public async Task InvalidFriendAssemblyIdentity(string declaration)
    {
        using var workspace = new AdhocWorkspace();
        var source = ReadRepository.Replace("namespace Sample", $$"""
            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo({{declaration}})]
            namespace Sample
            """, StringComparison.Ordinal);
        var repository = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source);

        Assert.Empty(await GetActionsAsync(repository, "PEFPERSISTENCE018"));
    }

    [Fact(DisplayName = "A semantic rename updates a dependent project's reference to an internal repository")]
    public async Task RenamesReferencesAcrossProjects()
    {
        using var workspace = new AdhocWorkspace();
        var source = WriteRepository.Replace("namespace Sample", """
            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Sample.Dependent.Infrastructure")]
            namespace Sample
            """, StringComparison.Ordinal);
        var repository = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", source);
        var dependent = AddProject(repository.Project.Solution, "Sample.Dependent.Infrastructure", "Registration.cs", """
            using Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
            internal static class Registration
            {
                internal static System.Type Adapter => typeof(OldRepository);
            }
            """);
        var linked = dependent.Project.Solution.AddProjectReference(dependent.Project.Id, new ProjectReference(repository.Project.Id));
        var action = Assert.Single(await GetActionsAsync(linked.GetDocument(repository.Id)!, "PEFPERSISTENCE001"));
        var solution = await ApplyAsync(action);
        Assert.Contains("typeof(HeroesRepository)", (await solution.GetDocument(dependent.Id)!.GetTextAsync(TestContext.Current.CancellationToken)).ToString());
        Assert.Contains("class HeroesRepository", (await solution.GetDocument(repository.Id)!.GetTextAsync(TestContext.Current.CancellationToken)).ToString());
    }

    [Theory(DisplayName = "Renaming preserves the values of bound nameof expressions")]
    [InlineData("nameof(OldRepository)", false)]
    [InlineData("nameof(global::Sample.Game.Infrastructure.Persistence.Features.Heroes.Write.OldRepository)", false)]
    [InlineData("nameof(OldRepository.Update)", true)]
    [InlineData("nameof(OldRepository.Nested)", true)]
    [InlineData("nameof(RepositoryAlias)", true)]
    public async Task RenamePreservesNameExpressions(string expression, bool safe)
    {
        using var workspace = new AdhocWorkspace();
        var source = WriteRepository.Replace("public void Delete", "internal sealed class Nested;\n    public void Delete", StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", source);
        var usage = DocumentId.CreateNewId(document.Project.Id);
        var solution = document.Project.Solution.AddDocument(usage, "Contract.cs", SourceText.From($$"""
            using Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
            using RepositoryAlias = Sample.Game.Infrastructure.Persistence.Features.Heroes.Write.OldRepository;
            public static class Contract
            {
                public const string Adapter = {{expression}};
            }
            """));

        var actions = await GetActionsAsync(solution.GetDocument(document.Id)!, "PEFPERSISTENCE001");

        if (safe)
        {
            var changed = await ApplyAsync(Assert.Single(actions));
            var final = await changed.GetProject(document.Project.Id)!.GetCompilationAsync(TestContext.Current.CancellationToken);
            var field = Assert.IsType<IFieldSymbol>(Assert.Single(final!.GetTypeByMetadataName("Contract")!.GetMembers("Adapter")), exactMatch: false);
            Assert.Equal(expression switch
            {
                "nameof(RepositoryAlias)" => "RepositoryAlias",
                "nameof(OldRepository.Nested)" => "Nested",
                _ => "Update"
            }, field.ConstantValue);
        }
        else
        {
            Assert.Empty(actions);
        }
    }

    [Theory(DisplayName = "A referenced Visual Basic project keeps its bound NameOf constants")]
    [InlineData("NameOf(OldRepository)", null)]
    [InlineData("NameOf(Global.Sample.Game.Infrastructure.Persistence.Features.Heroes.Write.OldRepository)", null)]
    [InlineData("NameOf(OldRepository.Update)", "Update")]
    [InlineData("NameOf(RepositoryAlias)", "RepositoryAlias")]
    [InlineData("NameOf(OldRepository)", null, true)]
    public async Task RenamePreservesVisualBasicNameExpressions(string expression, string? retainedName, bool fixAll = false)
    {
        const string assembly = "Sample.Dependent.Infrastructure";
        var source = WriteRepository.Replace("namespace Sample", $$"""
            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("{{assembly}}")]
            namespace Sample
            """, StringComparison.Ordinal);
        using var workspace = new AdhocWorkspace();
        var repository = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", source);
        var project = ProjectId.CreateNewId();
        var usage = DocumentId.CreateNewId(project);
        var solution = repository.Project.Solution.AddProject(project, assembly, assembly, LanguageNames.VisualBasic)
            .WithProjectCompilationOptions(project, new VisualBasicCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .AddMetadataReferences(project, PersistenceWorkspace.References)
            .AddProjectReference(project, new ProjectReference(repository.Project.Id))
            .AddDocument(usage, "Contract.vb", SourceText.From($$"""
                Imports Sample.Game.Infrastructure.Persistence.Features.Heroes.Write
                Imports RepositoryAlias = Sample.Game.Infrastructure.Persistence.Features.Heroes.Write.OldRepository
                Public Module Contract
                    Public Const Adapter As String = {{expression}}
                End Module
                """));
        var cancellation = TestContext.Current.CancellationToken;
        var before = await solution.GetProject(project)!.GetCompilationAsync(cancellation);
        Assert.DoesNotContain(before!.GetDiagnostics(cancellation), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        var current = solution.GetDocument(repository.Id)!;

        if (fixAll)
        {
            var provider = new PersistenceConventionCodeFixProvider();
            var context = new FixAllContext(current.Project, provider, FixAllScope.Solution, null, provider.FixableDiagnosticIds,
                new DiagnosticProvider(), cancellation);
            var mixed = await ApplyAsync(Assert.IsType<CodeAction>(await provider.GetFixAllProvider().GetFixAsync(context), exactMatch: false));
            var diagnostics = await DiagnosticsAsync(mixed.GetProject(current.Project.Id)!);
            Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "PEFPERSISTENCE001");
            Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "PEFPERSISTENCE018");
            Assert.Equal((await solution.GetDocument(usage)!.GetTextAsync(cancellation)).ToString(),
                (await mixed.GetDocument(usage)!.GetTextAsync(cancellation)).ToString());
            return;
        }

        var actions = await GetActionsAsync(current, "PEFPERSISTENCE001");
        if (retainedName is null)
        {
            Assert.Empty(actions);
            return;
        }

        var changed = await ApplyAsync(Assert.Single(actions));
        var after = await changed.GetProject(project)!.GetCompilationAsync(cancellation);
        var field = Assert.IsType<IFieldSymbol>(Assert.Single(after!.GetTypeByMetadataName("Contract")!.GetMembers("Adapter")), exactMatch: false);
        Assert.Equal(retainedName, field.ConstantValue);
    }

    [Fact(DisplayName = "A rename declines references in source linked into multiple projects")]
    public async Task DeclinesLinkedReferences()
    {
        const string usage = """
            using Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
            internal static class Registration
            {
                internal static System.Type Adapter => typeof(OldRepository);
            }
            """;
        const string firstAssembly = "Sample.Dependent.Infrastructure";
        const string secondAssembly = "Sample.Other.Infrastructure";
        using var workspace = new AdhocWorkspace();
        var source = WriteRepository.Replace("namespace Sample", $$"""
            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("{{firstAssembly}}")]
            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("{{secondAssembly}}")]
            namespace Sample
            """, StringComparison.Ordinal);
        var repository = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", source);
        var first = AddProject(repository.Project.Solution, firstAssembly, "Registration.cs", usage);
        var second = AddProject(first.Project.Solution, secondAssembly, "Registration.cs", usage);
        var reference = new ProjectReference(repository.Project.Id);
        var linked = second.Project.Solution.AddProjectReference(first.Project.Id, reference).AddProjectReference(second.Project.Id, reference);

        Assert.Empty(await GetActionsAsync(linked.GetDocument(repository.Id)!, "PEFPERSISTENCE001"));
    }

    [Fact(DisplayName = "Solution Fix All applies safe edits across projects and leaves SQL and layout diagnostics")]
    public async Task FixAllAcrossProjects()
    {
        using var workspace = new AdhocWorkspace();
        var repository = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", WriteRepository);
        var search = AddProject(repository.Project.Solution, "Sample.Search.Infrastructure", "Search.cs", ILike + """

                internal static class Guarded
                {
                    internal static bool Matches(string? value) => value != null && EF.Functions.ILike(value, "fixed");
                }
                """);
        var provider = new PersistenceConventionCodeFixProvider();
        var document = search.Project.Solution.GetDocument(repository.Id)!;
        var action = Assert.Single(await GetActionsAsync(document, "PEFPERSISTENCE001"));
        var context = new FixAllContext(document.Project, provider, FixAllScope.Solution, action.EquivalenceKey,
            provider.FixableDiagnosticIds, new DiagnosticProvider(), TestContext.Current.CancellationToken);

        var fix = await provider.GetFixAllProvider().GetFixAsync(context);
        Assert.NotNull(fix);
        var solution = await ApplyAsync(fix);
        Assert.Contains("sealed class HeroesRepository", (await solution.GetDocument(repository.Id)!.GetTextAsync(TestContext.Current.CancellationToken)).ToString());
        var updatedSearch = (await solution.GetDocument(search.Id)!.GetTextAsync(TestContext.Current.CancellationToken)).ToString();
        Assert.Contains("ILike(matchExpression: value, pattern:", updatedSearch);
        Assert.Contains("value != null", updatedSearch);
        var diagnostics = (await Task.WhenAll(solution.Projects.Select(DiagnosticsAsync))).SelectMany(items => items).ToArray();
        Assert.Equal(["PEFPERSISTENCE003", "PEFPERSISTENCE023", "PEFPERSISTENCE024"], diagnostics.Select(diagnostic => diagnostic.Id).Order());
    }

    [Theory(DisplayName = "Document and project Fix All apply changes only within their selected scope")]
    [InlineData(FixAllScope.Document, false, false)]
    [InlineData(FixAllScope.Project, true, false)]
    [InlineData(FixAllScope.Solution, true, true)]
    public async Task FixAllScopes(FixAllScope scope, bool secondInSameProject, bool otherProject)
    {
        using var workspace = new AdhocWorkspace();
        var first = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", ReadRepository);
        var sameId = DocumentId.CreateNewId(first.Project.Id);
        var sameProject = first.Project.Solution.AddDocument(sameId, "OtherAdapter.cs",
            SourceText.From(ReadRepository.Replace("class Adapter", "class OtherAdapter", StringComparison.Ordinal)),
            filePath: PersistenceWorkspace.Root + "OtherAdapter.cs");
        var another = AddProject(sameProject, "Sample.Search.Infrastructure", "Search.cs", ILike);
        var document = another.Project.Solution.GetDocument(first.Id)!;
        var provider = new PersistenceConventionCodeFixProvider();
        var registration = Assert.Single(await GetActionsAsync(document, "PEFPERSISTENCE018"));
        var context = new FixAllContext(document, provider, scope, registration.EquivalenceKey,
            provider.FixableDiagnosticIds, new DiagnosticProvider(), TestContext.Current.CancellationToken);
        var fix = await provider.GetFixAllProvider().GetFixAsync(context);
        Assert.NotNull(fix);

        var solution = await ApplyAsync(fix);
        var updatedFirst = await solution.GetDocument(first.Id)!.GetTextAsync(TestContext.Current.CancellationToken);
        var updatedSecond = await solution.GetDocument(sameId)!.GetTextAsync(TestContext.Current.CancellationToken);
        var updatedOther = await solution.GetDocument(another.Id)!.GetTextAsync(TestContext.Current.CancellationToken);
        Assert.Contains("sealed class Adapter", updatedFirst.ToString());
        Assert.Equal(secondInSameProject, updatedSecond.ToString().Contains("sealed class OtherAdapter", StringComparison.Ordinal));
        Assert.Equal(otherProject, updatedOther.ToString().Contains("matchExpression: value", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Fix All declines an unrecognized equivalence key")]
    public async Task UnknownEquivalenceKey()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", ReadRepository);
        var provider = new PersistenceConventionCodeFixProvider();
        var context = new FixAllContext(document, provider, FixAllScope.Solution, "OtherProvider",
            provider.FixableDiagnosticIds, new DiagnosticProvider(), TestContext.Current.CancellationToken);
        Assert.Null(await provider.GetFixAllProvider().GetFixAsync(context));
    }

    [Fact(DisplayName = "Solution Fix All is unavailable when all reported changes are unsafe")]
    public async Task FixAllDeclinesUnsafeChanges()
    {
        using var workspace = new AdhocWorkspace();
        var source = ReadRepository.Replace("internal class", "public class", StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source);
        var provider = new PersistenceConventionCodeFixProvider();
        var context = new FixAllContext(document, provider, FixAllScope.Solution, null,
            provider.FixableDiagnosticIds, new DiagnosticProvider(), TestContext.Current.CancellationToken);

        Assert.Empty(await GetActionsAsync(document, "PEFPERSISTENCE018"));
        Assert.Null(await provider.GetFixAllProvider().GetFixAsync(context));
    }

    [Fact(DisplayName = "A linked source declaration is left for manual correction")]
    public async Task LinkedRepository()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", ReadRepository);
        var other = AddProject(document.Project.Solution, "Sample.Another.Infrastructure", "Adapter.cs", ReadRepository);
        Assert.Empty(await GetActionsAsync(other.Project.Solution.GetDocument(document.Id)!, "PEFPERSISTENCE018"));
    }

    [Fact(DisplayName = "A partial repository cannot be renamed when its declarations have different file names")]
    public async Task RenamePartialAcrossDifferentFiles()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs",
            WriteRepository.Replace("internal class OldRepository", "internal partial class OldRepository", StringComparison.Ordinal));
        var part = DocumentId.CreateNewId(document.Project.Id);
        var solution = document.Project.Solution.AddDocument(part, "RepositoryPart.cs", SourceText.From("""
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
            internal partial class OldRepository;
            """), filePath: PersistenceWorkspace.Root + "RepositoryPart.cs");

        Assert.Empty(await GetActionsAsync(solution.GetDocument(document.Id)!, "PEFPERSISTENCE001"));
    }

    [Fact(DisplayName = "Renaming leaves a partial declaration in generated source for manual correction")]
    public async Task RenameWithGeneratedPartialDeclaration()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var workspace = new AdhocWorkspace();
        var source = WriteRepository.Replace("internal class OldRepository", "internal partial class OldRepository", StringComparison.Ordinal);
        var original = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", source);
        using var generator = new GeneratedPartialFixture();
        var project = original.Project.AddAnalyzerReference(generator.Reference);
        var document = project.GetDocument(original.Id)!;

        var generated = Assert.Single(await project.GetSourceGeneratedDocumentsAsync(cancellation));
        Assert.Equal("HeroesRepository.cs", Path.GetFileName(generated.FilePath));
        Assert.Empty(await GetActionsAsync(document, "PEFPERSISTENCE001"));
    }

    [Fact(DisplayName = "A rename is declined when a source generator still refers to the original type name")]
    public async Task RenameWithGeneratedReference()
    {
        using var workspace = new AdhocWorkspace();
        var original = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", WriteRepository);
        using var generator = new GeneratedPartialFixture("""
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
            internal static class Registration
            {
                internal static System.Type Registered => typeof(OldRepository);
            }
            """);
        var project = original.Project.AddAnalyzerReference(generator.Reference);
        var document = project.GetDocument(original.Id)!;
        var cancellation = TestContext.Current.CancellationToken;
        var compilation = (await project.GetCompilationAsync(cancellation))!;
        Assert.DoesNotContain(compilation.GetDiagnostics(cancellation), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

        Assert.Empty(await GetActionsAsync(document, "PEFPERSISTENCE001"));
    }

    [Fact(DisplayName = "Sealing a handwritten partial declaration also seals the generated part in the compilation")]
    public async Task SealsWithGeneratedPartialDeclaration()
    {
        using var workspace = new AdhocWorkspace();
        var source = WriteRepository.Replace("internal class OldRepository", "internal partial class OldRepository", StringComparison.Ordinal);
        var original = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", source);
        using var generator = new GeneratedPartialFixture();
        var project = original.Project.AddAnalyzerReference(generator.Reference);
        var document = project.GetDocument(original.Id)!;
        var cancellation = TestContext.Current.CancellationToken;
        Assert.Single(await project.GetSourceGeneratedDocumentsAsync(cancellation));

        var solution = await ApplyAsync(Assert.Single(await GetActionsAsync(document, "PEFPERSISTENCE018")));
        var updated = solution.GetProject(project.Id)!;
        var compilation = (await updated.GetCompilationAsync(cancellation))!;

        Assert.True(compilation.GetTypeByMetadataName("Sample.Game.Infrastructure.Persistence.Features.Heroes.Write.OldRepository")!.IsSealed);
        Assert.DoesNotContain(await DiagnosticsAsync(updated), diagnostic => diagnostic.Id == "PEFPERSISTENCE018");
    }

    [Fact(DisplayName = "An untitled source document cannot satisfy the file convention through a rename")]
    public async Task RenameDeclinesUntitledRepository()
    {
        using var workspace = new AdhocWorkspace();
        var original = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", WriteRepository);
        var document = original.WithFilePath(null);

        Assert.Null(document.FilePath);
        Assert.Empty(await GetActionsAsync(document, "PEFPERSISTENCE001"));
    }

    [Fact(DisplayName = "A rename cannot introduce a type that collides with an existing namespace")]
    public async Task RenameNamespaceCollision()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", WriteRepository);
        var otherId = DocumentId.CreateNewId(document.Project.Id);
        var solution = document.Project.Solution.AddDocument(otherId, "Extension.cs", SourceText.From("""
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write.HeroesRepository;
            internal sealed class Extension;
            """), filePath: PersistenceWorkspace.Root + "Extension.cs");
        Assert.Empty(await GetActionsAsync(solution.GetDocument(document.Id)!, "PEFPERSISTENCE001"));
    }

    [Theory(DisplayName = "Renaming cannot take over an existing reference in the declaring or a dependent project")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenameReferencedTypeCollision(bool dependentProject)
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var workspace = new AdhocWorkspace();
        var reference = PersistenceWorkspace.CompileReference("Sample.External", """
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
            public sealed class HeroesRepository { public int Marker => 1; }
            """);
        const string use = """
            internal static class Use
            {
                internal static int Marker => new HeroesRepository().Marker;
            }
            """;
        var source = WriteRepository.Replace("    public void Update", "    public int Marker => 2;\n    public void Update", StringComparison.Ordinal);
        source = dependentProject
            ? source.Replace("namespace Sample.Game", "[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"Sample.Dependent\")]\nnamespace Sample.Game",
                StringComparison.Ordinal)
            : source + "\n" + use;
        var original = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", source);
        var usage = original.Project.AddMetadataReference(reference).GetDocument(original.Id)!;
        if (dependentProject)
        {
            var consumer = AddProject(original.Project.Solution, "Sample.Dependent", "Use.cs",
                "namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;\n" + use);
            usage = consumer.Project.AddMetadataReference(reference).AddProjectReference(new ProjectReference(original.Project.Id))
                .GetDocument(consumer.Id)!;
        }

        var model = await usage.GetSemanticModelAsync(cancellation);
        var root = await usage.GetSyntaxRootAsync(cancellation);
        var constructor = Assert.Single(root!.DescendantNodes().OfType<ObjectCreationExpressionSyntax>());
        Assert.Equal("Sample.External", model!.GetSymbolInfo(constructor, cancellation).Symbol?.ContainingAssembly.Name);

        var document = usage.Project.Solution.GetDocument(original.Id)!;
        Assert.Empty(await GetActionsAsync(document, "PEFPERSISTENCE001"));
    }

    [Theory(DisplayName = "Safe renaming matches metadata names for global and generic repository types")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RenameNonConflictingMetadataName(bool globalNamespace)
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var workspace = new AdhocWorkspace();
        var source = globalNamespace
            ? WriteRepository.Replace("namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;", "", StringComparison.Ordinal)
                + "\ninternal static class Use { internal static OldRepository Create() => new(); }"
            : WriteRepository.Replace("class OldRepository", "class OldRepository<T>", StringComparison.Ordinal) + "\n" + """
                internal sealed class HeroesRepository;
                internal static class Use { internal static OldRepository<int> Create() => new(); }
                """;
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", source);
        var action = Assert.Single(await GetActionsAsync(document, "PEFPERSISTENCE001"));

        var updated = (await ApplyAsync(action)).GetDocument(document.Id)!;
        var updatedText = (await updated.GetTextAsync(cancellation)).ToString();

        Assert.DoesNotContain("OldRepository", updatedText);
        Assert.Contains(globalNamespace ? "HeroesRepository Create()" : "HeroesRepository<int> Create()", updatedText);
        Assert.DoesNotContain(await DiagnosticsAsync(updated.Project), diagnostic => diagnostic.Id == "PEFPERSISTENCE001");
    }

    [Theory(DisplayName = "A rename cannot introduce another member with its enclosing type's name")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenameMemberCollision(bool existingError)
    {
        using var workspace = new AdhocWorkspace();
        var source = WriteRepository.Replace("    public void Update", "    public void HeroesRepository() { }\n    public void Update",
            StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", source);
        if (existingError)
        {
            var id = DocumentId.CreateNewId(document.Project.Id);
            var solution = document.Project.Solution.AddDocument(id, "ExistingError.cs", SourceText.From("""
                namespace Sample.Other;
                internal sealed class HeroesRepository
                {
                    public void HeroesRepository() { }
                }
                """), filePath: PersistenceWorkspace.Root + "ExistingError.cs");
            document = solution.GetDocument(document.Id)!;
        }

        Assert.Empty(await GetActionsAsync(document, "PEFPERSISTENCE001"));
    }

    [Fact(DisplayName = "Renaming a repository cannot collide with an existing child namespace")]
    public async Task RenameChildNamespaceCollision()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", WriteRepository + "\n" + """
            namespace HeroesRepository
            {
                internal sealed class Settings;
            }
            internal static class Use
            {
                internal static OldRepository Create() => new();
                internal static HeroesRepository.Settings ReadSettings() => new();
            }
            """);

        Assert.Empty(await GetActionsAsync(document, "PEFPERSISTENCE001"));
    }

    [Fact(DisplayName = "A semantic rename respects an unresolved conflict already marked by the workspace")]
    public async Task RenameWithWorkspaceConflict()
    {
        using var workspace = new AdhocWorkspace();
        var cancellation = TestContext.Current.CancellationToken;
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "HeroesRepository.cs", WriteRepository);
        var root = (await document.GetSyntaxRootAsync(cancellation))!;
        var marker = Assert.Single(root.DescendantNodes().OfType<ClassDeclarationSyntax>(), node => node.Identifier.ValueText == "Hero");
        var conflicting = document.WithSyntaxRoot(root.ReplaceNode(marker,
            marker.WithAdditionalAnnotations(ConflictAnnotation.Create("Unresolved workspace conflict"))));

        Assert.Empty(await GetActionsAsync(conflicting, "PEFPERSISTENCE001"));
    }

    [Fact(DisplayName = "File-local repositories are left for manual correction")]
    public async Task FileLocalRepository()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs",
            ReadRepository.Replace("internal class Adapter", "file class Adapter", StringComparison.Ordinal));
        Assert.Empty(await GetActionsAsync(document, "PEFPERSISTENCE018"));
    }

    [Fact(DisplayName = "A correct type name in the wrong file remains a path diagnostic")]
    public async Task FileOnlyViolation()
    {
        using var workspace = new AdhocWorkspace();
        var source = WriteRepository.Replace("class OldRepository", "class HeroesRepository", StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "OldRepository.cs", source);
        Assert.Empty(await GetActionsAsync(document, "PEFPERSISTENCE001"));
    }

    [Theory(DisplayName = "A stale ILIKE diagnostic does not edit a changed invocation")]
    [InlineData("""EF.Functions.ILike(matchExpression: value, pattern: $"%{value.Trim()}%")""")]
    [InlineData("""EF.Functions.ILike(value, $"%{value.Trim()}%", "!")""")]
    [InlineData("string.Equals(value, value)")]
    [InlineData("Unknown(value)")]
    public async Task StaleInvocation(string expression)
    {
        using var workspace = new AdhocWorkspace();
        var source = ILike.Replace("""EF.Functions.ILike(value, $"%{value.Trim()}%")""", expression, StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, "Sample.Search.Infrastructure", "Search.cs", source);
        var root = await document.GetSyntaxRootAsync(TestContext.Current.CancellationToken);
        var target = root!.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>().First();
        Assert.Empty(await GetActionsForStaleDiagnosticAsync(document, target.GetLocation(), "PEFPERSISTENCE023", "NameArguments", "true"));
    }

    [Fact(DisplayName = "A stale ILIKE diagnostic cannot edit a provider lookalike with a different signing identity")]
    public async Task DeclinesLookalikeProvider()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, "Npgsql.EntityFrameworkCore.PostgreSQL", "Search.cs", """
            namespace Microsoft.EntityFrameworkCore;
            internal static class NpgsqlDbFunctionsExtensions
            {
                internal static bool ILike(DbFunctions functions, string matchExpression, string pattern) => false;
            }
            internal static class Search
            {
                internal static bool Match(string value) => NpgsqlDbFunctionsExtensions.ILike(EF.Functions, value, "%");
            }
            """);
        var root = (await document.GetSyntaxRootAsync(TestContext.Current.CancellationToken))!;
        var target = Assert.Single(root.DescendantNodes().OfType<InvocationExpressionSyntax>());

        Assert.Empty(await GetActionsForStaleDiagnosticAsync(document, target.GetLocation(), "PEFPERSISTENCE023", "NameArguments", "true"));
    }

    [Theory(DisplayName = "A stale type diagnostic is checked against the current declaration")]
    [InlineData("PEFPERSISTENCE018", "SealType", "true")]
    [InlineData("PEFPERSISTENCE001", "ExpectedName", "Adapter")]
    [InlineData("PEFPERSISTENCE001", "ExpectedName", "Invalid Name")]
    public async Task StaleDeclaration(string id, string key, string value)
    {
        using var workspace = new AdhocWorkspace();
        var source = ReadRepository.Replace("internal class Adapter", "internal sealed class Adapter", StringComparison.Ordinal);
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source);
        var root = await document.GetSyntaxRootAsync(TestContext.Current.CancellationToken);
        var target = root!.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax>().Single();
        Assert.Empty(await GetActionsForStaleDiagnosticAsync(document, target.GetLocation(), id, key, value));
    }

    [Theory(DisplayName = "A stale sealing diagnostic declines a nested, abstract or value declaration")]
    [InlineData("internal abstract class Adapter;")]
    [InlineData("internal sealed class Container { internal class Adapter; }")]
    [InlineData("internal readonly struct Adapter;")]
    public async Task StaleSealingForUnsupportedDeclaration(string source)
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source);
        var root = (await document.GetSyntaxRootAsync(TestContext.Current.CancellationToken))!;
        var target = Assert.Single(root.DescendantNodes().OfType<TypeDeclarationSyntax>(), node => node.Identifier.ValueText == "Adapter");

        Assert.Empty(await GetActionsForStaleDiagnosticAsync(document, target.Identifier.GetLocation(), "PEFPERSISTENCE018", "SealType", "true"));
    }

    [Fact(DisplayName = "A stale ILIKE diagnostic cannot rename a type in place of a missing invocation")]
    public async Task StaleInvocationAfterReplacement()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, "Sample.Search.Infrastructure", "Search.cs", """
            internal sealed class Search
            {
                public bool Matches => true;
            }
            """);
        var root = await document.GetSyntaxRootAsync(TestContext.Current.CancellationToken);
        var condition = root!.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.LiteralExpressionSyntax>().Single();

        Assert.Empty(await GetActionsForStaleDiagnosticAsync(document, condition.GetLocation(), "PEFPERSISTENCE023", "NameArguments", "true"));
    }

    [Theory(DisplayName = "A stale declaration diagnostic ignores locations outside the declaration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleDiagnosticOutsideDeclaration(bool pastEnd)
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", ReadRepository);
        var root = (await document.GetSyntaxRootAsync(TestContext.Current.CancellationToken))!;
        var directive = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.UsingDirectiveSyntax>().First();
        var location = pastEnd ? Location.Create(root.SyntaxTree, new TextSpan(root.FullSpan.End + 1, 1)) : directive.GetLocation();

        Assert.Empty(await GetActionsForStaleDiagnosticAsync(document, location, "PEFPERSISTENCE018", "SealType", "true"));
    }

    [Fact(DisplayName = "Solution Fix All skips diagnostics from removed trees and stale locations alongside a valid edit")]
    public async Task FixAllSkipsStaleDiagnostics()
    {
        using var workspace = new AdhocWorkspace();
        var token = TestContext.Current.CancellationToken;
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", ReadRepository);
        var current = Assert.Single(await DiagnosticsAsync(document.Project), diagnostic => diagnostic.Id == "PEFPERSISTENCE018");
        var root = (await document.GetSyntaxRootAsync(token))!;
        var unrelated = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText("internal class Other;",
            path: PersistenceWorkspace.Root + "Deleted.cs", cancellationToken: token);
        var staleTree = Diagnostic.Create(current.Descriptor, unrelated.GetRoot(token).GetLocation(), current.Properties, "Other");
        var staleSpan = Diagnostic.Create(current.Descriptor, root.ChildNodes().First().GetLocation(), current.Properties, "Adapter");
        var provider = new PersistenceConventionCodeFixProvider();
        var context = new FixAllContext(document.Project, provider, FixAllScope.Solution, null, provider.FixableDiagnosticIds,
            new DiagnosticProvider([staleTree, staleSpan, current]), token);

        var solution = await ApplyAsync(Assert.IsType<CodeAction>(await provider.GetFixAllProvider().GetFixAsync(context), exactMatch: false));

        Assert.Contains("internal sealed class Adapter", (await solution.GetDocument(document.Id)!.GetTextAsync(token)).ToString());
    }

    [Fact(DisplayName = "A stale diagnostic on a text-only workspace document offers no code fix")]
    public async Task DeclinesDocumentWithoutSyntaxTree()
    {
        using var fallback = new AdhocWorkspace();
        using var workspace = new AdhocWorkspace(new HostWithoutCompilation(fallback.Services, HostWithoutCompilation.PlainText));
        var project = workspace.AddProject("Text project", HostWithoutCompilation.PlainText);
        var document = workspace.AddDocument(project.Id, "Input.txt", SourceText.From("Adapter"));
        var location = Location.Create(document.Name, new TextSpan(0, 7),
            new LinePositionSpan(new LinePosition(0, 0), new LinePosition(0, 7)));

        Assert.False(document.SupportsSyntaxTree);
        Assert.Empty(await GetActionsForStaleDiagnosticAsync(document, location, "PEFPERSISTENCE018", "SealType", "true"));
    }

    [Fact(DisplayName = "A stale fix requires a semantic model even when the source can be parsed")]
    public async Task DeclinesDocumentWithoutSemanticModel()
    {
        using var fallback = new AdhocWorkspace();
        using var workspace = new AdhocWorkspace(new HostWithoutCompilation(fallback.Services, LanguageNames.CSharp));
        var document = AddProject(workspace.CurrentSolution, PersistenceWorkspace.Infrastructure, "Adapter.cs", ReadRepository);
        var cancellation = TestContext.Current.CancellationToken;
        var root = await document.GetSyntaxRootAsync(cancellation);
        Assert.NotNull(root);
        var repository = Assert.Single(root.DescendantNodes().OfType<ClassDeclarationSyntax>());
        Assert.Null(await document.GetSemanticModelAsync(cancellation));

        Assert.Empty(await GetActionsForStaleDiagnosticAsync(document, repository.Identifier.GetLocation(), "PEFPERSISTENCE018", "SealType", "true"));
    }

    [Theory(DisplayName = "A source edit requires a compilable dependent project even without friend access")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeclinesUnvalidatedDependentProject(bool friend)
    {
        using var fallback = new AdhocWorkspace();
        using var workspace = new AdhocWorkspace(new HostWithoutCompilation(fallback.Services, HostWithoutCompilation.PlainText));
        var consumer = workspace.AddProject("Consumer", HostWithoutCompilation.PlainText);
        var source = friend ? ReadRepository.Replace("namespace Sample", """
            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Consumer")]
            namespace Sample
            """, StringComparison.Ordinal) : ReadRepository;
        var repository = AddProject(consumer.Solution, PersistenceWorkspace.Infrastructure, "Adapter.cs", source);
        var solution = repository.Project.Solution.AddProjectReference(consumer.Id, new ProjectReference(repository.Project.Id));
        var document = solution.GetDocument(repository.Id)!;
        var cancellation = TestContext.Current.CancellationToken;

        Assert.Null(await solution.GetProject(consumer.Id)!.GetCompilationAsync(cancellation));
        Assert.NotNull(await document.GetSemanticModelAsync(cancellation));
        Assert.Empty(await GetActionsAsync(document, "PEFPERSISTENCE018"));
    }

    private static async Task<List<CodeAction>> GetActionsForStaleDiagnosticAsync(Document document, Location location, string id,
        string property, string value)
    {
        var descriptor = new PersistenceArchitectureAnalyzer().SupportedDiagnostics.Single(rule => rule.Id == id);
        var diagnostic = Diagnostic.Create(descriptor, location, ImmutableDictionary<string, string?>.Empty.Add(property, value),
            "Stale diagnostic");
        var actions = new List<CodeAction>();
        var provider = new PersistenceConventionCodeFixProvider();
        await provider.RegisterCodeFixesAsync(new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), TestContext.Current.CancellationToken));
        return actions;
    }

    [Fact(DisplayName = "A substring violation with named arguments and a SQL null guard has no safe fix")]
    public async Task LeavesSqlBehaviorToTheAuthor()
    {
        using var workspace = new AdhocWorkspace();
        var document = AddProject(workspace.CurrentSolution, "Sample.Search.Infrastructure", "Search.cs",
            ILike.Replace("EF.Functions.ILike(value, $\"%{value.Trim()}%\")",
                "value != null && EF.Functions.ILike(matchExpression: value, pattern: value)", StringComparison.Ordinal));
        Assert.Empty(await GetActionsAsync(document, "PEFPERSISTENCE023"));
        Assert.Empty(await GetActionsAsync(document, "PEFPERSISTENCE024"));
    }

    private static Document AddProject(Solution solution, string name, string file, string source)
    {
        var projectId = ProjectId.CreateNewId();
        var documentId = DocumentId.CreateNewId(projectId);
        return solution.AddProject(ProjectInfo.Create(projectId, VersionStamp.Create(), name, name, LanguageNames.CSharp,
                compilationOptions: PersistenceWorkspace.CompilationOptions, parseOptions: PersistenceWorkspace.ParseOptions,
                metadataReferences: PersistenceWorkspace.References))
            .AddDocument(documentId, file, SourceText.From(source), filePath: PersistenceWorkspace.Root + file).GetDocument(documentId)!;
    }

    private static async Task<List<CodeAction>> GetActionsAsync(Document document, string id)
    {
        var tree = await document.GetSyntaxTreeAsync(TestContext.Current.CancellationToken);
        var diagnostic = Assert.Single(await DiagnosticsAsync(document.Project), item => item.Id == id && item.Location.SourceTree == tree);
        var actions = new List<CodeAction>();
        var provider = new PersistenceConventionCodeFixProvider();
        await provider.RegisterCodeFixesAsync(new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), TestContext.Current.CancellationToken));
        return actions;
    }

    private static async Task<Solution> ApplyAsync(CodeAction action) =>
        (await action.GetOperationsAsync(TestContext.Current.CancellationToken)).OfType<ApplyChangesOperation>().Single().ChangedSolution;

    private static async Task<ImmutableArray<Diagnostic>> DiagnosticsAsync(Project project)
    {
        var compilation = await project.GetCompilationAsync();
        return await compilation!.WithAnalyzers([new PersistenceArchitectureAnalyzer()],
            new AnalyzerOptions([], new PersistenceWorkspace.Configuration(["layout", "ilike"]))).GetAnalyzerDiagnosticsAsync();
    }

    private sealed class GeneratedPartialFixture : IDisposable
    {
        private readonly DirectoryInfo _directory;

        internal AnalyzerReference Reference { get; }

        internal GeneratedPartialFixture(string source = """
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Write;
            internal partial class OldRepository;
            """)
        {
            var code = Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(source, quote: true);
            var compilation = PersistenceWorkspace.Create("GeneratedPartial", [("Generator.cs", $$"""
                using Microsoft.CodeAnalysis;

                [Generator(LanguageNames.CSharp)]
                public sealed class GeneratedPartial : IIncrementalGenerator
                {
                    public void Initialize(IncrementalGeneratorInitializationContext context) =>
                        context.RegisterPostInitializationOutput(static output => output.AddSource("HeroesRepository.cs", {{code}}));
                }
                """)]);
            using var stream = new MemoryStream();
            var emitted = compilation.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));

            _directory = Directory.CreateTempSubdirectory("GeneratedPartial");
            var path = Path.Combine(_directory.FullName, "GeneratedPartial.dll");
            File.WriteAllBytes(path, stream.ToArray());
            Reference = new AnalyzerFileReference(path, new TestAnalyzerAssemblyLoader());
        }

        public void Dispose() => _directory.Delete(recursive: true);

        private sealed class TestAnalyzerAssemblyLoader : IAnalyzerAssemblyLoader
        {
            public void AddDependencyLocation(string fullPath) { }

            public System.Reflection.Assembly LoadFromPath(string fullPath) => System.Reflection.Assembly.Load(File.ReadAllBytes(fullPath));
        }
    }

    private sealed class HostWithoutCompilation(HostWorkspaceServices fallback, string language) : HostServices
    {
        internal const string PlainText = "PlainText";

        protected override HostWorkspaceServices CreateWorkspaceServices(Workspace workspace) => new WorkspaceServices(this, workspace, fallback, language);

        private sealed class WorkspaceServices(HostWithoutCompilation host, Workspace workspace, HostWorkspaceServices fallback, string language) : HostWorkspaceServices
        {
            public override HostServices HostServices => host;
            public override Workspace Workspace => workspace;
            public override IEnumerable<string> SupportedLanguages => fallback.SupportedLanguages.Append(language).Distinct();
            public override bool IsSupported(string languageName) => languageName == language || fallback.IsSupported(languageName);
            public override HostLanguageServices GetLanguageServices(string languageName) => languageName == language
                ? new LanguageServices(this, languageName, fallback.IsSupported(languageName) ? fallback.GetLanguageServices(languageName) : null)
                : fallback.GetLanguageServices(languageName);
            public override TWorkspaceService? GetService<TWorkspaceService>() where TWorkspaceService : default => fallback.GetService<TWorkspaceService>();
            public override IEnumerable<TLanguageService> FindLanguageServices<TLanguageService>(MetadataFilter filter) => [];
        }

        private sealed class LanguageServices(HostWorkspaceServices workspace, string language, HostLanguageServices? fallback) : HostLanguageServices
        {
            public override HostWorkspaceServices WorkspaceServices => workspace;
            public override string Language => language;
            public override TLanguageService? GetService<TLanguageService>() where TLanguageService : default =>
                fallback is not null && typeof(TLanguageService).Name != "ICompilationFactoryService" ? fallback.GetService<TLanguageService>() : default;
        }
    }

    private sealed class DiagnosticProvider(ImmutableArray<Diagnostic> snapshot = default) : FixAllContext.DiagnosticProvider
    {
        public override async Task<IEnumerable<Diagnostic>> GetDocumentDiagnosticsAsync(Document document, CancellationToken cancellationToken) =>
            (await DiagnosticsAsync(document.Project)).Where(diagnostic => diagnostic.Location.SourceTree?.FilePath == document.FilePath);

        public override Task<IEnumerable<Diagnostic>> GetProjectDiagnosticsAsync(Project project, CancellationToken cancellationToken) =>
            Task.FromResult(Enumerable.Empty<Diagnostic>());

        public override async Task<IEnumerable<Diagnostic>> GetAllDiagnosticsAsync(Project project, CancellationToken cancellationToken) =>
            snapshot.IsDefault ? await DiagnosticsAsync(project) : snapshot;
    }
}
