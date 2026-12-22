using Dcms.Shared.Kernel.Abstractions;
using Dcms.Shared.Data.Audit;
using Microsoft.EntityFrameworkCore;

namespace Dcms.Shared.Data.Sites;

/// <summary>
/// Owns the "sites" schema. Written by admin-api (editor) and site-builder
/// (builds); read by site-host (serving). Same tenant isolation pattern.
/// </summary>
public class SitesDbContext(DbContextOptions<SitesDbContext> options)
    : ScopedDbContext(options)
{

    public const string Schema = "sites";

    private Guid CurrentTenantId => TenantContext?.TenantId ?? Guid.Empty;

    public DbSet<Site> Sites => Set<Site>();
    public DbSet<SiteBuild> Builds => Set<SiteBuild>();
    public DbSet<SiteDraft> Drafts => Set<SiteDraft>();
    public DbSet<SiteAudit> Audits => Set<SiteAudit>();
    public DbSet<SitePublishBranch> PublishBranches => Set<SitePublishBranch>();
    public DbSet<RepoBinding> RepoBindings => Set<RepoBinding>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        // Audit records are written by the same SaveChanges as the change they describe.
        builder.MapAuditOutbox();
        builder.HasDefaultSchema(Schema);

        builder.Entity<Site>(e =>
        {
            e.ToTable("sites");
            e.HasKey(s => s.Id);
            e.Property(s => s.Name).HasMaxLength(256);
            e.Property(s => s.RenderMode).HasConversion<string>().HasMaxLength(32);
            e.Property(s => s.DraftDefinitionJson).HasColumnType("jsonb");
            e.Property(s => s.SearchSettingsJson).HasColumnType("jsonb");
            e.Property(s => s.StaticBundleKey).HasMaxLength(512);
            e.Property(s => s.StaticBundleName).HasMaxLength(512);
            e.Property(s => s.GitRepoFullName).HasMaxLength(512);
            e.Property(s => s.GitDefaultBranch).HasMaxLength(256);
            e.Property(s => s.GitReleaseBranch).HasMaxLength(256).HasDefaultValue("release");
            e.Property(s => s.EnvironmentKey).HasMaxLength(64);
            // ADR 0045 part 2: a key names one site in an environment; across environments, the same site.
            e.HasIndex(s => new { s.TenantId, s.EnvironmentId, s.EnvironmentKey }).IsUnique().HasFilter("\"EnvironmentKey\" IS NOT NULL");
            e.Ignore(s => s.KeyAcrossEnvironments);
            e.HasMany(s => s.Builds).WithOne().HasForeignKey(b => b.SiteId);
            e.HasQueryFilter(QueryFilters.Tenant, s => s.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, s => CurrentEnvironmentId == null || s.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<SiteAudit>(e =>
        {
            e.ToTable("site_audits");
            e.HasKey(a => a.Id);
            e.Property(a => a.Target).HasMaxLength(16);
            e.Property(a => a.Branch).HasMaxLength(256);
            e.Property(a => a.Url).HasMaxLength(2048);
            e.Property(a => a.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(a => a.MobileJson).HasColumnType("jsonb");
            e.Property(a => a.DesktopJson).HasColumnType("jsonb");
            e.Property(a => a.Error).HasMaxLength(2048);
            e.HasIndex(a => new { a.SiteId, a.CreatedAt });
            e.HasQueryFilter(QueryFilters.Tenant, a => a.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, a => CurrentEnvironmentId == null || a.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<SiteBuild>(e =>
        {
            e.ToTable("site_builds");
            e.HasKey(b => b.Id);
            e.Property(b => b.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(b => b.DefinitionSnapshotJson).HasColumnType("jsonb");
            e.Property(b => b.ArtifactPrefix).HasMaxLength(256);
            e.Property(b => b.LogObjectKey).HasMaxLength(256);
            e.Property(b => b.GitCommitSha).HasMaxLength(64);
            e.Property(b => b.ContentHash).HasMaxLength(64);
            e.HasIndex(b => new { b.TenantId, b.ContentHash }).HasFilter("\"ContentHash\" IS NOT NULL");
            e.Property(b => b.Branch).HasMaxLength(256);
            e.Property(b => b.AuditToken).HasMaxLength(64);
            e.HasIndex(b => b.AuditToken).IsUnique().HasFilter("\"AuditToken\" IS NOT NULL");
            e.Ignore(b => b.IsAudit);
            e.HasIndex(b => new { b.SiteId, b.CreatedAt });
            e.HasQueryFilter(QueryFilters.Tenant, b => b.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, b => CurrentEnvironmentId == null || b.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<RepoBinding>(e =>
        {
            e.ToTable("repo_bindings");
            e.HasKey(r => r.Id);
            e.Property(r => r.PluginId).HasMaxLength(64);
            e.Property(r => r.RepoFullName).HasMaxLength(256);
            e.Property(r => r.DefaultBranch).HasMaxLength(256);
            e.Property(r => r.ReleaseBranch).HasMaxLength(256).HasDefaultValue("release");
            e.Property(r => r.ReadPermission).HasMaxLength(128);
            e.Property(r => r.EditPermission).HasMaxLength(128);
            e.Property(r => r.PublishPermission).HasMaxLength(128);
            e.HasIndex(r => new { r.TenantId, r.EnvironmentId, r.InstanceId }).IsUnique();
            // The webhook finds a push's owners by repository, across tenants. Not unique: a Functions app's repository is one for every environment (ADR 0044 GC3.5),
            // each environment's binding naming it.
            e.HasIndex(r => r.RepoFullName);
            e.HasQueryFilter(QueryFilters.Tenant, r => r.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, r => CurrentEnvironmentId == null || r.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<SiteDraft>(e =>
        {
            e.ToTable("site_drafts");
            e.HasKey(d => d.Id);
            e.Property(d => d.Branch).HasMaxLength(256);
            e.Property(d => d.DefinitionJson).HasColumnType("jsonb");
            e.Property(d => d.BaseSha).HasMaxLength(64);
            e.Property(d => d.Version).IsConcurrencyToken();
            // One working draft per (site, user, branch); the IDE loads/saves by this key.
            e.HasIndex(d => new { d.TenantId, d.EnvironmentId, d.SiteId, d.UserId, d.Branch }).IsUnique();
            e.HasQueryFilter(QueryFilters.Tenant, d => d.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, d => CurrentEnvironmentId == null || d.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<SitePublishBranch>(e =>
        {
            e.ToTable("site_publish_branches");
            e.HasKey(b => b.Id);
            e.Property(b => b.Branch).HasMaxLength(256);
            e.HasIndex(b => new { b.SiteId, b.Branch }).IsUnique();
            e.HasOne<Site>().WithMany().HasForeignKey(b => b.SiteId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(QueryFilters.Tenant, b => b.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, b => CurrentEnvironmentId == null || b.EnvironmentId == CurrentEnvironmentId);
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
