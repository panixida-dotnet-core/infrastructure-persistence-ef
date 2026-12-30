using Microsoft.EntityFrameworkCore;

using PANiXiDA.Core.Infrastructure.Persistence.Ef.DbContexts;
using PANiXiDA.Core.Infrastructure.Persistence.Ef.IntegrationTests.ReadModels;

namespace PANiXiDA.Core.Infrastructure.Persistence.Ef.IntegrationTests.DbContexts;

internal sealed class WritableReadDbContext(
    DbContextOptions<WritableReadDbContext> options)
    : ReadDbContext<WritableReadDbContext>(options)
{
    protected override bool ExcludeReadModelsFromMigrations => false;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<DepartmentReadDbModel>().Property(department => department.Status).HasConversion<int>();
    }
}
