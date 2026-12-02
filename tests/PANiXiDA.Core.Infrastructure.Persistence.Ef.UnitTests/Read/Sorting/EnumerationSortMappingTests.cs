using PANiXiDA.Core.Domain.Enumerations;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.UnitTests.Read.Sorting;

public sealed partial class EnumerationSortMappingTests
{
    [Fact(DisplayName = "Enumeration mappings reject a null selector")]
    public void Constructor_RejectsNullSelector()
    {
        var create = () => new EnumerationSortMapping<Projection, Status>(null!);

        create.Should().Throw<ArgumentNullException>().WithParameterName("field");
    }

    [Fact(DisplayName = "Enumeration mappings require a direct property selector")]
    public void Constructor_RejectsComputedSelector()
    {
        var create = () => new EnumerationSortMapping<Projection, Status>(item => item.Code!.ToUpper());

        create.Should().Throw<ArgumentException>().WithParameterName("field");
    }

    [Fact(DisplayName = "Enumeration mapping orders unranked codes by display name and handles null reference projections")]
    public void CreateSortKeys_OrdersByDisplayNameAndGuardsNullReference()
    {
        var mapping = new EnumerationSortMapping<Projection?, Status>(item => item!.Code);
        Projection?[] projections = [new("Unknown"), new("A"), null, new("Z"), new(null)];

        var keys = mapping.CreateSortKeys([Status.A, Status.Z], status => status.DisplayName, nullableProjection: true);
        var sorted = projections.AsQueryable().OrderBy(keys.Ascending).ThenBy(keys.Code).ToArray();

        mapping.FieldName.Should().Be(nameof(Projection.Code));
        sorted.Should().Equal(new Projection("Z"), new Projection("A"), null, new Projection(null), new Projection("Unknown"));
    }

    [Fact(DisplayName = "Enumeration mapping handles null value projections")]
    public void CreateSortKeys_GuardsNullValueProjection()
    {
        var mapping = new EnumerationSortMapping<ValueProjection?, Status>(item => item!.Value.Code);
        ValueProjection?[] projections = [null, new("Z"), new("A")];

        var keys = mapping.CreateSortKeys([Status.A, Status.Z], status => status.DisplayName, nullableProjection: true);
        var sorted = projections.AsQueryable().OrderBy(keys.Descending).ThenByDescending(keys.Code).ToArray();

        sorted.Should().Equal(new ValueProjection("A"), new ValueProjection("Z"), null);
    }

    [Fact(DisplayName = "Enumeration mapping rejects null guards for non-nullable value projections")]
    public void CreateSortKeys_RejectsGuardForNonNullableValueProjection()
    {
        var mapping = new EnumerationSortMapping<ValueProjection, Status>(item => item.Code);

        var create = () => mapping.CreateSortKeys([Status.A], status => status.DisplayName, nullableProjection: true);

        create.Should().Throw<ArgumentException>().WithParameterName("nullableProjection");
    }

    private sealed record Projection(string? Code);

    private readonly record struct ValueProjection(string? Code);

    private sealed partial class Status(int id, string name, string displayName) : Enumeration<Status>(id, name)
    {
        public static readonly Status A = new(1, "A", "Zulu");
        public static readonly Status Z = new(2, "Z", "Alpha");

        public string DisplayName { get; } = displayName;
    }
}
