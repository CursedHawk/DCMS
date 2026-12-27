using Dcms.Shared.Kernel.Abstractions;
using Dcms.Shared.Data.Audit;
using Dcms.Shared.Data.Rls;
using Microsoft.EntityFrameworkCore;

namespace Dcms.Shared.Data.Cms;

/// <summary>
/// Owns the "plugins" and "cms" schemas. Tenant isolation uses the same Guid
/// query-filter + insert-stamping pattern as <see cref="Tenancy.TenancyDbContext"/>,
/// keyed off <see cref="ITenantContext"/>. Owned/migrated by admin-api; read by
/// content-api for delivery.
/// </summary>
public class CmsDbContext(DbContextOptions<CmsDbContext> options)
    : ScopedDbContext(options)
{

    public const string PluginsSchema = "plugins";
    public const string CmsSchema = "cms";

    // An enclosing RlsScope.Tenant wins, exactly as it does for the app.tenant_id GUC
    // (TenantGucInterceptor), so a job or event handler acting for a tenant with no request
    // behind it gets that tenant's rows from the query filter and from RLS alike.
    private Guid CurrentTenantId => RlsScope.TenantOverride ?? TenantContext?.TenantId ?? Guid.Empty;

    public DbSet<PluginInstance> PluginInstances => Set<PluginInstance>();
    public DbSet<PluginDatum> PluginData => Set<PluginDatum>();
    public DbSet<PluginSecret> PluginSecrets => Set<PluginSecret>();
    public DbSet<ApiConnection> ApiConnections => Set<ApiConnection>();
    public DbSet<ApiSnapshot> ApiSnapshots => Set<ApiSnapshot>();
    public DbSet<ContentItem> ContentItems => Set<ContentItem>();
    public DbSet<ContentVersion> ContentVersions => Set<ContentVersion>();
    public DbSet<ContentOutboxMessage> Outbox => Set<ContentOutboxMessage>();
    public DbSet<ScheduledPublish> ScheduledPublishes => Set<ScheduledPublish>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        // Audit records are written by the same SaveChanges as the change they describe.
        builder.MapAuditOutbox();

        builder.Entity<PluginInstance>(e =>
        {
            e.ToTable("plugin_instances", PluginsSchema);
            e.HasKey(p => p.Id);
            e.Property(p => p.PluginId).HasMaxLength(64).IsRequired();
            e.Property(p => p.Slug).HasMaxLength(64).IsRequired();
            e.Property(p => p.Name).HasMaxLength(256);
            e.Property(p => p.ConfigJson).HasColumnType("jsonb");
            e.HasIndex(p => new { p.TenantId, p.EnvironmentId, p.Slug }).IsUnique();
            e.HasIndex(p => new { p.TenantId, p.PluginId });
            e.HasQueryFilter(QueryFilters.Tenant, p => p.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, p => CurrentEnvironmentId == null || p.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<PluginDatum>(e =>
        {
            e.ToTable("plugin_data", PluginsSchema);
            e.HasKey(d => d.Id);
            e.Property(d => d.PluginId).HasMaxLength(64).IsRequired();
            e.Property(d => d.Collection).HasMaxLength(64).IsRequired();
            e.Property(d => d.Key).HasMaxLength(256).IsRequired();
            e.Property(d => d.DataJson).HasColumnType("jsonb");
            e.Property(d => d.Version).IsConcurrencyToken();
            // NULLS NOT DISTINCT: plugin-wide documents (no instance) are unique per key too.
            e.HasIndex(d => new { d.TenantId, d.EnvironmentId, d.PluginId, d.InstanceId, d.Collection, d.Key })
                .IsUnique()
                .AreNullsDistinct(false);
            e.HasIndex(d => d.DataJson).HasMethod("gin").HasOperators("jsonb_path_ops");
            e.HasQueryFilter(QueryFilters.Tenant, d => d.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, d => CurrentEnvironmentId == null || d.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<PluginSecret>(e =>
        {
            e.ToTable("plugin_secrets", PluginsSchema);
            e.HasKey(s => s.Id);
            e.Property(s => s.PluginId).HasMaxLength(64).IsRequired();
            e.Property(s => s.Name).HasMaxLength(128).IsRequired();
            e.HasIndex(s => new { s.TenantId, s.EnvironmentId, s.InstanceId, s.Name }).IsUnique();
            e.HasQueryFilter(QueryFilters.Tenant, s => s.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, s => CurrentEnvironmentId == null || s.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<ApiConnection>(e =>
        {
            e.ToTable("api_connections", CmsSchema);
            e.HasKey(c => c.Id);
            e.Property(c => c.Slug).HasMaxLength(48).IsRequired();
            e.Property(c => c.Name).HasMaxLength(120).IsRequired();
            e.Property(c => c.BaseUrl).HasMaxLength(2048).IsRequired();
            e.Property(c => c.AuthKind).HasMaxLength(16).IsRequired();
            e.Property(c => c.AuthName).HasMaxLength(128);
            e.Property(c => c.LastError).HasMaxLength(2000);
            e.HasIndex(c => new { c.TenantId, c.EnvironmentId, c.Slug }).IsUnique();
            e.HasQueryFilter(QueryFilters.Tenant, c => c.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, c => CurrentEnvironmentId == null || c.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<ApiSnapshot>(e =>
        {
            e.ToTable("api_snapshots", CmsSchema);
            e.HasKey(s => s.Id);
            e.Property(s => s.Operation).HasMaxLength(512).IsRequired();
            e.Property(s => s.Body).HasColumnType("jsonb").IsRequired();
            e.Property(s => s.ItemsPath).HasMaxLength(256);
            e.HasOne<ApiConnection>().WithMany().HasForeignKey(s => s.ConnectionId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(s => new { s.ConnectionId, s.Operation }).IsUnique();
            e.HasQueryFilter(QueryFilters.Tenant, s => s.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, s => CurrentEnvironmentId == null || s.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<ContentItem>(e =>
        {
            e.ToTable("content_items", CmsSchema);
            e.HasKey(c => c.Id);
            e.Property(c => c.ContentType).HasMaxLength(64).IsRequired();
            e.Property(c => c.Slug).HasMaxLength(256).IsRequired();
            e.Property(c => c.Status).HasConversion<string>().HasMaxLength(32);
            e.HasIndex(c => new { c.TenantId, c.EnvironmentId, c.PluginInstanceId, c.ContentType, c.Slug }).IsUnique();
            // The console's collection list pages by (UpdatedAt, Id) descending
            // (ContentListQueries.PageAsync). Without this, every page sorted the whole
            // collection: 537 ms mean per page at 6,400 items in the 2026-09-26 load test.
            e.HasIndex(c => new { c.TenantId, c.PluginInstanceId, c.ContentType, c.UpdatedAt, c.Id })
                .IsDescending(false, false, false, true, true)
                .HasDatabaseName("ix_content_items_collection_recent");
            // Empty for every collection still newest first, which is what asking is for.
            e.HasIndex(c => new { c.PluginInstanceId, c.ContentType, c.Position })
                .HasFilter("\"Position\" IS NOT NULL")
                .HasDatabaseName("ix_content_items_collection_position");
            e.HasMany(c => c.Versions).WithOne().HasForeignKey(v => v.ItemId);
            e.HasQueryFilter(QueryFilters.Tenant, c => c.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, c => CurrentEnvironmentId == null || c.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<ContentVersion>(e =>
        {
            e.ToTable("content_versions", CmsSchema);
            e.HasKey(v => v.Id);
            e.Property(v => v.DataJson).HasColumnType("jsonb");
            e.HasIndex(v => new { v.ItemId, v.VersionNo }).IsUnique();
            e.HasQueryFilter(QueryFilters.Tenant, v => v.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, v => CurrentEnvironmentId == null || v.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<ContentOutboxMessage>(e =>
        {
            e.ToTable("content_outbox", CmsSchema);
            e.HasKey(o => o.Id);
            e.Property(o => o.Subject).HasMaxLength(128).IsRequired();
            e.Property(o => o.PayloadJson).HasColumnType("jsonb");
            e.Property(o => o.ContextJson).HasColumnType("jsonb");
            e.HasIndex(o => o.SentAt);
            // Not tenant-filtered: the dispatcher scans across tenants.
        });

        builder.Entity<ScheduledPublish>(e =>
        {
            e.ToTable("scheduled_publishes", CmsSchema);
            e.HasKey(s => s.Id);
            e.Property(s => s.Status).HasConversion<string>().HasMaxLength(16);
            e.HasIndex(s => new { s.Status, s.PublishAt });
            // Not tenant-filtered: the scheduler claims due rows across tenants.
        });
    }

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        StampTenant();
        return base.SaveChangesAsync(cancellationToken);
    }

    public override int SaveChanges()
    {
        StampTenant();
        return base.SaveChanges();
    }

    private void StampTenant()
    {
        var tenantId = CurrentTenantId;
        if (tenantId == Guid.Empty)
        {
            return;
        }
        foreach (var entry in ChangeTracker.Entries<TenantEntity>())
        {
            if (entry.State == EntityState.Added && entry.Entity.TenantId == Guid.Empty)
            {
                entry.Entity.TenantId = tenantId;
            }
        }
    }
}
