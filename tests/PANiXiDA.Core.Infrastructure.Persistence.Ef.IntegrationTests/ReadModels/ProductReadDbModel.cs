using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.IntegrationTests.ReadModels;

internal sealed class ProductReadDbModel : ReadDbModel<int>
{
    public string Name { get; set; } = string.Empty;
    public ProductStatus Status { get; set; }
    public int Score { get; set; }
    public int? DepartmentId { get; set; }
    public DepartmentReadDbModel? Department { get; set; }
}
