using PANiXiDA.Core.Infrastructure.Persistence.Ef.IntegrationTests.ReadModels;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.IntegrationTests.Mappers;

internal sealed class ProductReadModelMapper
    : IReadModelMapper<int, ProductReadDbModel, ProductReadModel>,
        IReadModelMapper<int, ProductReadDbModel, ProductReadModel>.IWithSource<ProductAuditableReadDbModel>
{
    public static IQueryable<ProductReadModel> ProjectTo(IQueryable<ProductReadDbModel> query)
    {
        return query.Select(item => new ProductReadModel { Id = item.Id, Name = item.Name, Score = item.Score });
    }

    public static IQueryable<ProductReadModel> ProjectTo(
        IQueryable<ProductReadDbModel> query,
        IQueryable<ProductAuditableReadDbModel> additionalQuery)
    {
        var unscored = additionalQuery.Select(item => new ProductReadModel { Id = item.Id, Name = item.Name, Score = 0 });
        return ProjectTo(query).Concat(unscored);
    }
}
