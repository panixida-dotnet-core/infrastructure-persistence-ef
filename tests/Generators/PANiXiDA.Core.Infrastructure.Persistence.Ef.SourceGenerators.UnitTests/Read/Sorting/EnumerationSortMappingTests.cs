using PANiXiDA.Core.Application.Querying.Sorting;
using PANiXiDA.Core.Domain.Enumerations;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.SourceGenerators.UnitTests.Read.Sorting;

public sealed partial class EnumerationSortMappingTests
{
    [Fact(DisplayName = "Enumeration mappings reject a null selector")]
    public void Constructor_RejectsNullSelector()
    {
        var create = () => new EnumerationSortMapping<Projection, Status>(null!);

        create.Should().Throw<ArgumentNullException>().WithParameterName("field");
    }

    [Fact(DisplayName = "Generated enumeration sorting orders unranked codes by display name and handles null reference projections")]
    public void ApplySorting_OrdersByDisplayNameAndGuardsNullReference()
    {
        Projection?[] projections = [new("Unknown"), new("A"), null, new("Z"), new(null)];

        var sorted = ReferenceSorting.ApplySorting(projections.AsQueryable(), SortingParameters.Ascending("code")).ToArray();

        sorted.Should().Equal(new Projection("Z"), new Projection("A"), null, new Projection(null), new Projection("Unknown"));
    }

    [Theory(DisplayName = "Generated enumeration sorting handles nullable struct projections in both directions")]
    [InlineData(SortDirection.Asc, "Z", "A")]
    [InlineData(SortDirection.Desc, "A", "Z")]
    public void ApplySorting_GuardsNullValueProjection(SortDirection direction, string first, string second)
    {
        ValueProjection?[] projections = [null, new("Z"), new("A")];
        var criteria = SortingParameters.Of(new SortField("code", direction));

        var sorted = ValueSorting.ApplySorting(projections.AsQueryable(), criteria).ToArray();

        sorted.Should().Equal(new ValueProjection(first), new ValueProjection(second), null);
    }

    [Fact(DisplayName = "Enumeration mappings reject a null generated code selector")]
    public void CreateSortKeys_RejectsNullCodeSelector()
    {
        var mapping = new EnumerationSortMapping<ValueProjection, Status>(item => item.Code);

        var create = () => mapping.CreateSortKeys(null!, [Status.A], status => status.DisplayName);

        create.Should().Throw<ArgumentNullException>().WithParameterName("code");
    }

    private sealed record Projection(string? Code);

    private readonly record struct ValueProjection(string? Code);

    private sealed partial class ReferenceSorting : IReadModelSorting<Projection?>
    {
        private static readonly EnumerationSortMapping<Projection?, Status> CodeSort = new(item => item!.Code);

        public static SortingParameters DefaultSorting => SortingParameters.None;
    }

    private sealed partial class ValueSorting : IReadModelSorting<ValueProjection?>
    {
        private static readonly EnumerationSortMapping<ValueProjection?, Status> CodeSort = new(item => item!.Value.Code);

        public static SortingParameters DefaultSorting => SortingParameters.None;
    }

    private sealed partial class Status(int id, string name, string displayName) : Enumeration<Status>(id, name)
    {
        public static readonly Status A = new(1, "A", "Zulu");
        public static readonly Status Z = new(2, "Z", "Alpha");

        public string DisplayName { get; } = displayName;
    }
}
