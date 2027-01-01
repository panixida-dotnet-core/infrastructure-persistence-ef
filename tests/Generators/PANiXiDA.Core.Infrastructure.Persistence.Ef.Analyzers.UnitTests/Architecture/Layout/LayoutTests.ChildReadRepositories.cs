using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class LayoutTests
{
    [Theory(DisplayName = "Typed child repositories and mappers follow the owning aggregate read slice")]
    [InlineData("Products", "Products", "ProductVariants", "Variant", false, false)]
    [InlineData("Products", "Products", "ProductAlternateVariants", "Variant", false, false)]
    [InlineData("Products", "Products", "ProductLabels", "Variant", true, false)]
    [InlineData("OtherProducts", "Products", "ProductVariants", "Variant", false, true)]
    [InlineData("Products", "Products", "ProductVariants", "Orphan", true, true)]
    [InlineData("Products", "Products", "ProductAbstractVariants", "AbstractVariant", true, true)]
    [InlineData("Products", "Products", "ProductCatalogVariants", "CatalogVariant", true, true)]
    [InlineData("Products", "Products", "ProductMisplacedVariants", "MisplacedVariant", true, true)]
    [InlineData("Products", "Products", "ProductGlobalVariants", "GlobalVariant", true, true)]
    [InlineData("Catalogs", "Catalogs", "CatalogVariants", "CatalogVariant", false, false)]
    [InlineData("Products", "Catalogs", "ProductVariants", "Variant", true, true)]
    [InlineData("Catalogs", "Catalogs", "CatalogVariantOptions", "Variant", false, false)]
    [InlineData("Catalogs", "Catalogs", "CatalogProducts", "Product", false, false)]
    [InlineData("Products", "Catalogs", "Products", "Product", true, true)]
    [InlineData("Products", "Products", "Products", "Product", false, false)]
    public async Task ChildReadRepositoryLayout(string feature, string databaseFeature, string repository, string entity, bool naming, bool mapper)
    {
        var domain = PersistenceWorkspace.CompileReference("Sample.Game.Domain", """
            using System.Collections.Generic;
            using PANiXiDA.Core.Domain.AggregateRoots;
            using PANiXiDA.Core.Domain.Entities;
            using PANiXiDA.Core.Domain.Identifiers;
            using Sample.Game.Domain.Catalogs.Entities.CatalogVariants;
            using Sample.Game.Domain.Products;
            using Sample.Game.Domain.Products.Entities.Variants;
            using CatalogItemVariant = Sample.Game.Domain.Catalogs.Entities.Variants.Variant;
            using CatalogItemProduct = Sample.Game.Domain.Catalogs.Entities.Products.Product;

            namespace Sample.Game.Domain.Products
            {
                public readonly record struct Id(System.Guid Value) : IStronglyTypedId;
                public sealed class Product() : AggregateRoot<Id>(default)
                {
                    public IReadOnlyCollection<Variant> Variants => [];
                    public Variant[] AlternateVariants => [];
                    public IReadOnlyCollection<string> Labels => [];
                    public IReadOnlyCollection<Product> ParentProducts => [];
                    public IReadOnlyCollection<AbstractVariant> AbstractVariants => [];
                    public IReadOnlyCollection<IEntity> UnknownVariants => [];
                    public IReadOnlyCollection<Orphan> this[int index] => [];
                    public IReadOnlyCollection<Orphan> WriteOnlyVariants { set { } }
                    public static IReadOnlyCollection<Orphan> StaticVariants => [];
                    public IReadOnlyCollection<CatalogVariant> CatalogVariants => [];
                    public IReadOnlyCollection<MisplacedVariant> MisplacedVariants => [];
                    public IReadOnlyCollection<GlobalVariant> GlobalVariants => [];
                    private IReadOnlyCollection<Orphan> HiddenVariants => [];
                }

                public sealed class MisplacedVariant() : Entity<Id>(default);
            }

            namespace Sample.Game.Domain.Products.Entities.Variants
            {
                public sealed class Variant() : Entity<Id>(default);
                public sealed class Orphan() : Entity<Id>(default);
                public abstract class AbstractVariant() : Entity<Id>(default);
            }

            namespace Sample.Game.Domain.Catalogs
            {
                public sealed class Catalog() : AggregateRoot<Id>(default)
                {
                    public IReadOnlyCollection<CatalogVariant> Variants => [];
                    public IReadOnlyCollection<CatalogItemVariant> VariantOptions => [];
                    public IReadOnlyCollection<CatalogItemProduct> Products => [];
                }
            }

            namespace Sample.Game.Domain.Catalogs.Entities.CatalogVariants
            {
                public sealed class CatalogVariant() : Entity<Id>(default);
            }

            namespace Sample.Game.Domain.Catalogs.Entities.Variants
            {
                public sealed class Variant() : Entity<Id>(default);
            }

            namespace Sample.Game.Domain.Catalogs.Entities.Products
            {
                public sealed class Product() : Entity<Id>(default);
            }

            public sealed class GlobalVariant() : Entity<Id>(default);
            """);
        var application = PersistenceWorkspace.CompileReference("Sample.Game.Application", $$"""
            namespace Sample.Game.Application.Products.Abstractions
            {
                public interface I{{repository}}ReadRepository : PANiXiDA.Core.Application.Persistence.IReadRepository<int>;
            }
            namespace Sample.Game.Application.{{feature}}.Read.Details
            {
                public sealed record DetailsReadModel : PANiXiDA.Core.Application.Querying.IReadModel;
            }
            """);
        var databaseNamespace = $"Sample.Game.Infrastructure.Persistence.Features.{databaseFeature}.Read.DbModels";

        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [
                ($"Persistence/Features/{feature}/Read/{repository}ReadRepository.cs", $$"""
                    using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read;
                    using Sample.Game.Application.Products.Abstractions;
                    using DatabaseModel = {{databaseNamespace}}.{{entity}}ReadDbModel;
                    namespace Sample.Game.Infrastructure.Persistence.Features.{{feature}}.Read;
                    public sealed class {{repository}}ReadRepository(Core.GameReadDbContext context)
                        : EfReadRepository<Core.GameReadDbContext, int, DatabaseModel>(context), I{{repository}}ReadRepository;
                    """),
                ("Persistence/Core/GameReadDbContext.cs", """
                    using Microsoft.EntityFrameworkCore;
                    using PANiXiDA.Core.Infrastructure.Persistence.Ef.DbContexts;
                    namespace Sample.Game.Infrastructure.Persistence.Core;
                    public sealed class GameReadDbContext(DbContextOptions<GameReadDbContext> options)
                        : ReadDbContext<GameReadDbContext>(options);
                    """),
                ($"Persistence/Features/{databaseFeature}/Read/DbModels/{entity}ReadDbModel.cs", $$"""
                    using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
                    namespace {{databaseNamespace}};
                    public sealed class {{entity}}ReadDbModel : ReadDbModel<int>;
                    """),
                ($"Persistence/Features/{feature}/Read/Details/DetailsReadModelMapper.cs", $$"""
                    using System.Linq;
                    using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
                    using Sample.Game.Application.{{feature}}.Read.Details;
                    using DatabaseModel = {{databaseNamespace}}.{{entity}}ReadDbModel;
                    namespace Sample.Game.Infrastructure.Persistence.Features.{{feature}}.Read.Details;
                    internal sealed class DetailsReadModelMapper : IReadModelMapper<int, DatabaseModel, DetailsReadModel>
                    {
                        public static IQueryable<DetailsReadModel> ProjectTo(IQueryable<DatabaseModel> input) => throw new System.Exception();
                    }
                    """),
            ], references: [application, domain]);

        Assert.Equal(naming, diagnostics.Any(diagnostic => diagnostic.Id == "PEF002"));
        Assert.Equal(feature == "OtherProducts", diagnostics.Any(diagnostic => diagnostic.Id == "PEF004"));
        Assert.Equal(mapper, diagnostics.Any(diagnostic => diagnostic.Id == "PEF007"));
    }
}
