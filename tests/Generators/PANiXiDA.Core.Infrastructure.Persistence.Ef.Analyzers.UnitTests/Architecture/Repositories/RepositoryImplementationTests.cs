using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Emit;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Architecture.Repositories;

public sealed partial class RepositoryImplementationTests
{
    private const string Application = PersistenceWorkspace.Module + ".Application";
    private const string Domain = PersistenceWorkspace.Module + ".Domain";
    private const string ReadContract = """
        namespace Contracts;
        public interface IReaders : PANiXiDA.Core.Application.Persistence.IReadRepository<int>;
        """;
    private const string WriteContract = """
        using PANiXiDA.Core.Domain.Abstractions;
        using PANiXiDA.Core.Domain.AggregateRoots;
        using PANiXiDA.Core.Domain.Identifiers;
        namespace Contracts;
        public readonly record struct Id(System.Guid Value) : IStronglyTypedId;
        public sealed class Hero() : AggregateRoot<Id>(default);
        public interface IWriters : IRepository<Id, Hero>;
        """;
    private const string Reader = """
        public abstract class Reader : Contracts.IReaders
        {
            public System.Threading.Tasks.Task<bool> AnyAsync(System.Threading.CancellationToken token) => throw new System.Exception();
            public System.Threading.Tasks.Task<bool> ExistsByIdAsync(int id, System.Threading.CancellationToken token) => throw new System.Exception();
        }
        """;
    private const string Writer = """
        public abstract class Writer : Contracts.IWriters
        {
            public void Add(Contracts.Hero hero) { }
            public void Update(Contracts.Hero hero) { }
            public void Delete(Contracts.Hero hero) { }
            public System.Threading.Tasks.Task<Contracts.Hero?> GetByIdAsync(Contracts.Id id, System.Threading.CancellationToken token) => throw new System.Exception();
        }
        """;

    [Theory(DisplayName = "Each sibling contract requires exactly one concrete implementation in Infrastructure")]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task ImplementationCount(bool read, int count)
    {
        var contract = read ? "Contracts.IReaders" : "Contracts.IWriters";
        var assembly = read ? Application : Domain;
        var reference = Reference(assembly, read ? ReadContract : WriteContract);
        var baseType = read ? "Reader" : "Writer";
        var declarations = Enumerable.Range(0, count).Select(index => $"sealed class Implementation{index} : {baseType};");
        var source = (read ? Reader : Writer) + Environment.NewLine + string.Join(Environment.NewLine, declarations);

        var diagnostics = await AnalyzeAsync(source, reference);

        if (count == 1)
        {
            Assert.Empty(diagnostics);
            return;
        }

        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains(contract, diagnostic.GetMessage());
        Assert.Contains($"found {count}", diagnostic.GetMessage());
        Assert.EndsWith("Module.cs", diagnostic.Location.SourceTree!.FilePath);
        if (count == 2)
        {
            Assert.Contains("Implementation0, Implementation1", diagnostic.GetMessage());
        }
    }

    [Theory(DisplayName = "Reference assemblies expose nested and internal repository contracts with or without friend access")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NonPublicContracts(bool friend)
    {
        var attribute = friend ? "[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"Sample.Game.Infrastructure\")]" : "";
        var reference = Reference(Application, $$"""
            {{attribute}}
            {{ReadContract}}
            internal interface IInternal : IReaders;
            public class Outer { private interface IPrivate : IReaders; }
            """);

        var diagnostics = await AnalyzeAsync(Reader + " sealed class Concrete : Reader;", reference);

        Assert.Equal(2, diagnostics.Length);
        Assert.Contains(diagnostics, item => item.GetMessage().Contains("Contracts.IInternal", StringComparison.Ordinal));
        Assert.Contains(diagnostics, item => item.GetMessage().Contains("Contracts.Outer.IPrivate", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "A nested partial implementation through an inherited interface satisfies both contracts once")]
    public async Task InheritedAndGenerated()
    {
        var application = Reference(Application, ReadContract + " public interface ILeaf : IReaders;");
        var sources = new (string, string)[]
        {
            ("Module.cs", Reader + " partial class Container { private sealed partial class Adapter; }"),
            ("Generated/Adapter.g.cs", "partial class Container { private sealed partial class Adapter : Reader, Contracts.ILeaf; }")
        };

        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(sources, references: application);

        Assert.DoesNotContain(diagnostics, item => item.Id == "PEF025");
    }

    [Theory(DisplayName = "Generated concrete types participate even when no implementation is authored")]
    [InlineData("sealed class First : Reader;", 0)]
    [InlineData("sealed class First : Reader; sealed class Second : Reader;", 1)]
    public async Task GeneratedImplementations(string declarations, int violations)
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [("Module.cs", Reader), ("Adapter.g.cs", declarations)], references: Reference(Application, ReadContract));

        Assert.Equal(violations, diagnostics.Count(diagnostic => diagnostic.Id == "PEF025"));
    }

    private static async Task<Diagnostic[]> AnalyzeAsync(string source, params MetadataReference[] references)
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Module.cs", source)], references: references);
        return [.. diagnostics.Where(diagnostic => diagnostic.Id == "PEF025")];
    }

    private static PortableExecutableReference Reference(string assembly, string source)
    {
        var compilation = PersistenceWorkspace.Create(assembly, [("Contracts.g.cs", source)]);
        using var output = new MemoryStream();
        var result = compilation.Emit(output, options: new EmitOptions(metadataOnly: true, includePrivateMembers: false));
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return MetadataReference.CreateFromImage(output.ToArray());
    }
}
