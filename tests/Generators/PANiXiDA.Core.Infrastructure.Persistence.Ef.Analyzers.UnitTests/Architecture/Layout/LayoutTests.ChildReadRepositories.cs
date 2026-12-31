using PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests.Workspace;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.Analyzers.UnitTests;

public sealed partial class LayoutTests
{
    [Theory(DisplayName = "Typed child repositories and mappers follow the owning aggregate read slice")]
    [InlineData("Products", "ProductVariants", "Variant", false, false)]
    [InlineData("Products", "ProductAlternateVariants", "Variant", false, false)]
    [InlineData("Products", "ProductLabels", "Variant", true, false)]
    [InlineData("OtherProducts", "ProductVariants", "Variant", false, true)]
    [InlineData("Products", "ProductVariants", "Orphan", true, true)]
    [InlineData("Products", "ProductAbstractVariants", "AbstractVariant", true, true)]
    public async Task ChildReadRepositoryLayout(string feature, string repository, string entity, bool naming, bool mapper)
    {
        var domain = PersistenceWorkspace.CompileReference("Sample.Game.Domain", """
            using System.Collections.Generic;
            using PANiXiDA.Core.Domain.AggregateRoots;
            using PANiXiDA.Core.Domain.Entities;
            using PANiXiDA.Core.Domain.Identifiers;
            namespace Sample.Game.Domain.Products;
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
                private IReadOnlyCollection<Orphan> HiddenVariants => [];
            }
            public sealed class Variant() : Entity<Id>(default);
            public sealed class Orphan() : Entity<Id>(default);
            public abstract class AbstractVariant() : Entity<Id>(default);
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

        var diagnostics = await PersistenceWorkspace.AnalyzeAsync(
            [
                ($"Persistence/Features/{feature}/Read/{repository}ReadRepository.cs", $$"""
                    using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read;
                    using Sample.Game.Application.Products.Abstractions;
                    namespace Sample.Game.Infrastructure.Persistence.Features.{{feature}}.Read;
                    public sealed class {{repository}}ReadRepository(Core.GameReadDbContext context)
                        : EfReadRepository<Core.GameReadDbContext, int, DbModels.{{entity}}ReadDbModel>(context), I{{repository}}ReadRepository;
                    """),
                ("Persistence/Core/GameReadDbContext.cs", """
                    using Microsoft.EntityFrameworkCore;
                    using PANiXiDA.Core.Infrastructure.Persistence.Ef.DbContexts;
                    namespace Sample.Game.Infrastructure.Persistence.Core;
                    public sealed class GameReadDbContext(DbContextOptions<GameReadDbContext> options)
                        : ReadDbContext<GameReadDbContext>(options);
                    """),
                ($"Persistence/Features/{feature}/Read/DbModels/{entity}ReadDbModel.cs", $$"""
                    using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Models;
                    namespace Sample.Game.Infrastructure.Persistence.Features.{{feature}}.Read.DbModels;
                    public sealed class {{entity}}ReadDbModel : ReadDbModel<int>;
                    """),
                ($"Persistence/Features/{feature}/Read/Details/DetailsReadModelMapper.cs", $$"""
                    using System.Linq;
                    using PANiXiDA.Core.Infrastructure.Persistence.Ef.Read.Mapping;
                    using Sample.Game.Application.{{feature}}.Read.Details;
                    namespace Sample.Game.Infrastructure.Persistence.Features.{{feature}}.Read.Details;
                    internal sealed class DetailsReadModelMapper : IReadModelMapper<int, DbModels.{{entity}}ReadDbModel, DetailsReadModel>
                    {
                        public static IQueryable<DetailsReadModel> ProjectTo(IQueryable<DbModels.{{entity}}ReadDbModel> input) => throw new System.Exception();
                    }
                    """),
            ], references: [application, domain]);

        Assert.Equal(naming, diagnostics.Any(diagnostic => diagnostic.Id == "PEF002"));
        Assert.Equal(feature != "Products" && !naming, diagnostics.Any(diagnostic => diagnostic.Id == "PEF004"));
        Assert.Equal(mapper, diagnostics.Any(diagnostic => diagnostic.Id == "PEF007"));
    }
}
