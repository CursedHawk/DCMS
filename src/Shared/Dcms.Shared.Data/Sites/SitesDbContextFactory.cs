using Dcms.Shared.Kernel.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Dcms.Shared.Data.Sites;

public sealed class SitesDbContextFactory : IDesignTimeDbContextFactory<SitesDbContext>
{
    public SitesDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<SitesDbContext>()
            .UseNpgsql(
                DesignTimeConnection.String,
                npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history", SitesDbContext.Schema))
            .Options;

        return new SitesDbContext(options).WithTenant(new NullTenantContext());
    }

    private sealed class NullTenantContext : ITenantContext
    {
        public Guid? TenantId => null;
        public string? TenantSlug => null;
    }
}
