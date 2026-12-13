using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class LayoutTests
{
    private const string HeroKey = "public int HeroId => 0;";
    private const string HeroReference = "public HeroReadDbModel? Hero => null;";
    private const string ChildCollection = "public ICollection<ChildReadDbModel> Children { get; } = [];";

    [Theory(DisplayName = "Public foreign keys use CLR property names and the declaring module's aggregates")]
    [InlineData("public static int HeroId => 0;", 1)]
    [InlineData("""[IndexerName("HeroId")] public int this[int i] => i;""", 1)]
    [InlineData("public static int ForeignId => 0;", 0)]
    [InlineData("public static int HeroID => 0;", 0)]
    [InlineData("public new static int HeroId => 0;", 1, HeroKey)]
    [InlineData("internal static int HeroId => 0;", 0)]
    [InlineData("public static int Extra => 0;", 0, "public static int HeroId => 0;")]
    [InlineData("public new string HeroId => string.Empty;", 1, HeroKey)]
    [InlineData("public static int Extra => 0;", 1, HeroKey)]
    [InlineData("public int this[int i] => i;", 1, HeroKey)]
    public async Task NavigationKeys(string members, int expected, string inherited = "")
    {
        await CheckRelationship(members, ChildCollection, inherited, expected);
    }

    [Theory(DisplayName = "Hidden properties with distinct signatures remain visible to navigation checks")]
    [InlineData("public new string Hero => string.Empty;", HeroReference, 0)]
    [InlineData("public new HeroReadDbModel? Hero => null;", HeroReference, 0)]
    [InlineData("public new HeroReadDbModel Hero => null!;", HeroReference, 1)]
    [InlineData("private new HeroReadDbModel? Hero => null;", HeroReference, 1)]
    [InlineData("public override HeroReadDbModel? Hero => null;", "public virtual HeroReadDbModel? Hero => null;", 0)]
    [InlineData("public static HeroReadDbModel? OtherHero => null;", HeroReference, 1)]
    [InlineData("public HeroReadDbModel? this[int i] => null;", HeroReference, 1)]
    [InlineData("public int this[int i] => i;", HeroReference, 0)]
    [InlineData("public ref HeroReadDbModel? Hero => throw new System.Exception();", HeroReference, 0)]
    [InlineData("public ref HeroReadDbModel? Hero => throw new System.Exception();", "", 1)]
    [InlineData("public HeroReadDbModel? this[string s] => null;", "public HeroReadDbModel? this[int i] => null;", 1)]
    public async Task HiddenNavigationProperties(string members, string inherited, int expected)
    {
        await CheckRelationship(HeroKey + members, ChildCollection, inherited, expected);
    }

    [Theory(DisplayName = "The reference read state accounts for nullability annotations and getter attributes")]
    [InlineData("[NotNull] public HeroReadDbModel? Hero => null!;", 1)]
    [InlineData("[MaybeNull] public HeroReadDbModel Hero => null;", 0)]
    [InlineData("public HeroReadDbModel Hero { [return: MaybeNull] get => null; }", 0)]
    [InlineData("public HeroReadDbModel? Hero { [return: NotNull] get => null!; }", 1)]
    [InlineData("public HeroReadDbModel? Hero { set { } }", 1)]
    [InlineData("public HeroReadDbModel? Hero { private get; set; }", 0)]
    [InlineData("public HeroReadDbModel? Hero { get; private set; }", 0)]
    public async Task NavigationReadState(string reference, int expected)
    {
        await CheckRelationship("public static int Extra => 0;" + HeroKey + reference, ChildCollection, "", expected);
    }

    [Theory(DisplayName = "The inverse collection must implement ICollection of the exact dependent model")]
    [InlineData(ChildCollection, 0)]
    [InlineData("public ChildReadDbModel[] Children => [];", 0)]
    [InlineData("public HashSet<ChildReadDbModel> Children => [];", 0)]
    [InlineData("public IReadOnlyCollection<ChildReadDbModel> Children => [];", 1)]
    [InlineData("public ICollection<Base> Children => [];", 1)]
    [InlineData("internal ICollection<ChildReadDbModel> Children => [];", 1)]
    [InlineData("public ref ICollection<ChildReadDbModel> Children => throw new System.Exception();", 1)]
    [InlineData("public static ICollection<ChildReadDbModel> Children => [];", 1)]
    [InlineData("public ICollection<ChildReadDbModel> this[int i] => [];", 1)]
    [InlineData("public new string Children => string.Empty;", 0, ChildCollection)]
    public async Task NavigationCollection(string members, int expected, string inherited = "")
    {
        await CheckRelationship("public static int Extra => 0;" + HeroKey + HeroReference, members, "", expected, inherited);
    }

    [Fact(DisplayName = "Foreign aggregates and foreign read models cannot complete a local relationship")]
    public async Task ForeignNavigationModels()
    {
        var foreignDomain = PersistenceWorkspace.CompileReference("Sample.Foreign.Domain", """
            using PANiXiDA.Core.Domain.AggregateRoots;
            using PANiXiDA.Core.Domain.Identifiers;
            namespace Sample.Foreign.Domain;
            public readonly record struct RemoteId(System.Guid Value) : IStronglyTypedId;
            public sealed class Remote() : AggregateRoot<RemoteId>(default);
            """);
        var foreignModels = PersistenceWorkspace.CompileReference("Sample.Foreign.Infrastructure", """
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
            namespace Sample.Foreign.Infrastructure;
            public sealed class HeroReadDbModel : ReadDbModel<int>;
            """);

        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Persistence/Features/Children/Read/DbModels/ChildReadDbModel.cs", """
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
            namespace Sample.Game.Infrastructure.Persistence.Features.Children.Read.DbModels;
            internal sealed class ChildReadDbModel : ReadDbModel<int>
            {
                public static int HeroId => 1;
                public static int RemoteId => 2;
                public Sample.Foreign.Infrastructure.HeroReadDbModel? Hero => null;
            }
            """)], references: [s_domain.Value, foreignDomain, foreignModels]);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("PEF020", diagnostic.Id);
        Assert.Contains("ChildReadDbModel.HeroId", diagnostic.GetMessage());
    }

    private static async Task CheckRelationship(string dependent, string principal, string inherited, int expected, string parent = "")
    {
        var diagnostics = await PersistenceWorkspace.AnalyzeAsync([("Persistence/Features/Heroes/Read/DbModels/Models.cs", $$"""
            using System.Collections.Generic;
            using System.Diagnostics.CodeAnalysis;
            using System.Runtime.CompilerServices;
            using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
            namespace Sample.Game.Infrastructure.Persistence.Features.Heroes.Read.DbModels;
            internal abstract class Base : AuditableReadDbModel<int> { {{inherited}} }
            internal sealed class ChildReadDbModel : Base { {{dependent}} }
            internal abstract class Parent : ReadDbModel<int> { {{parent}} }
            internal sealed class HeroReadDbModel : Parent { {{principal}} }
            """)], references: s_domain.Value);

        Assert.Equal(expected, diagnostics.Length);
        Assert.All(diagnostics, diagnostic => Assert.Equal("PEF020", diagnostic.Id));
    }
}
