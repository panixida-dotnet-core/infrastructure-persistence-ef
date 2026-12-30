using System.ComponentModel.DataAnnotations;

using PANiXiDA.Core.Application.Querying.Sorting;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Sorting;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.SourceGenerators.UnitTests.Read.Sorting;

public sealed partial class EnumSortingTests
{
    [Theory(DisplayName = "Display order, label and member name precede defaults for nested nullable enums")]
    [InlineData(SortDirection.Asc, "6,3,5,4,2,1,7,8,9")]
    [InlineData(SortDirection.Desc, "4,3,5,6,1,2,9,7,8")]
    public void ApplySorting_OrdersNestedEnumAndPreservesDefaults(SortDirection direction, string expected)
    {
        Projection[] items =
        [
            new(1, new(Status.Last)), new(2, new(Status.First)), new(3, new(Status.A)),
            new(4, new(Status.Z)), new(5, new(Status.A)), new(6, new(Status.Early)),
            new(7, null), new(8, new(null)), new(9, new((Status)99))
        ];
        var criteria = SortingParameters.Of(new SortField("detail.status", direction));

        var sorted = ProjectionSorting.ApplySorting(items.AsQueryable(), criteria);

        sorted.Select(item => item.Id).AsEnumerable().Should().Equal(expected.Split(',').Select(int.Parse));
    }

    [Theory(DisplayName = "Enum selectors guard nullable struct projections in both directions")]
    [InlineData(SortDirection.Asc, Status.First, Status.Last)]
    [InlineData(SortDirection.Desc, Status.Last, Status.First)]
    public void ApplySorting_GuardsNullableStructs(SortDirection direction, Status first, Status second)
    {
        Detail?[] items = [null, new(Status.Last), new(Status.First)];
        var criteria = SortingParameters.Of(new SortField("Status", direction));

        var sorted = DetailSorting.ApplySorting(items.AsQueryable(), criteria);

        sorted.Should().Equal(new Detail(first), new Detail(second), null);
    }

    [Fact(DisplayName = "Enums without Display keep their underlying sort order")]
    public void ApplySorting_LeavesPlainEnumsUnchanged()
    {
        Projection[] items = [new(1, null, Plain.A), new(2, null, Plain.Z)];

        var sorted = ProjectionSorting.ApplySorting(items.AsQueryable(), SortingParameters.Ascending("plain"));

        sorted.Select(item => item.Id).AsEnumerable().Should().Equal(2, 1);
    }

    public enum Status
    {
        [Display(Name = "Zulu")]
        Last,
        [Display(Order = 0, Name = "alpha")]
        Z,
        First,
        [Display(Name = "Alpha", Order = 0)]
        A,
        [Display(Order = -1, Description = "First by rank")]
        Early
    }

    private enum Plain { Z, A }

    private sealed record Projection(int Id, Detail? Detail, Plain Plain = Plain.Z);

    private readonly record struct Detail(Status? Status);

    private sealed partial class ProjectionSorting : IReadModelSorting<Projection>
    {
        public static SortingParameters DefaultSorting => SortingParameters.Ascending(nameof(Projection.Id));
    }

    private sealed partial class DetailSorting : IReadModelSorting<Detail?>
    {
        public static SortingParameters DefaultSorting => SortingParameters.None;
    }
}
