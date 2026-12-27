using Dcms.Shared.Kernel.Abstractions;
using Dcms.Shared.Data.Audit;
using Microsoft.EntityFrameworkCore;

namespace Dcms.Shared.Data.Tenancy;

/// <summary>
/// Owns the "tenancy" schema. Tenant isolation is enforced here (not via
/// Finbuckle's string-keyed filters) with EF global query filters on the Guid
/// TenantId plus automatic stamping on insert, keyed off <see cref="ITenantContext"/>.
/// Finbuckle is used only for resolving the ambient tenant. Cross-tenant reads
/// (SuperAdmin, "my tenants") must call <c>IgnoreQueryFilters()</c>.
/// </summary>
public class TenancyDbContext(DbContextOptions<TenancyDbContext> options)
    : ScopedDbContext(options)
{

    public const string Schema = "tenancy";

    // Read live (not captured) because the same scoped context may be used by
    // Finbuckle's store during resolution (no tenant yet) and then by request
    // handlers (tenant set). EF re-evaluates instance members in query filters
    // per query, so isolation tracks the resolved tenant.
    private Guid CurrentTenantId => TenantContext?.TenantId ?? Guid.Empty;

    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<Domain> Domains => Set<Domain>();
    public DbSet<TenantMembership> Memberships => Set<TenantMembership>();
    public DbSet<TenantRole> TenantRoles => Set<TenantRole>();
    public DbSet<TenantRolePermission> TenantRolePermissions => Set<TenantRolePermission>();
    public DbSet<MemberRole> MemberRoles => Set<MemberRole>();
    public DbSet<Invitation> Invitations => Set<Invitation>();
    public DbSet<TenantUsage> Usage => Set<TenantUsage>();
    public DbSet<TableView> TableViews => Set<TableView>();
    public DbSet<TableViewShare> TableViewShares => Set<TableViewShare>();
    public DbSet<TableViewDefault> TableViewDefaults => Set<TableViewDefault>();
    public DbSet<MenuLayout> MenuLayouts => Set<MenuLayout>();
    public DbSet<EnvironmentMigration> EnvironmentMigrations => Set<EnvironmentMigration>();
    public DbSet<EnvironmentBaseline> EnvironmentBaselines => Set<EnvironmentBaseline>();
    public DbSet<EnvironmentPolicy> EnvironmentPolicies => Set<EnvironmentPolicy>();
    public DbSet<Publisher> Publishers => Set<Publisher>();
    public DbSet<Solution> Solutions => Set<Solution>();
    public DbSet<SolutionEnvironment> SolutionEnvironments => Set<SolutionEnvironment>();
    public DbSet<SolutionComponent> SolutionComponents => Set<SolutionComponent>();
    public DbSet<SolutionVersion> SolutionVersions => Set<SolutionVersion>();
    public DbSet<EnvironmentVariable> EnvironmentVariables => Set<EnvironmentVariable>();
    public DbSet<ConfigBinding> ConfigBindings => Set<ConfigBinding>();
    public DbSet<EnvironmentLink> EnvironmentLinks => Set<EnvironmentLink>();
    public DbSet<TenantEnvironment> Environments => Set<TenantEnvironment>();
    public DbSet<EnvironmentLane> EnvironmentLanes => Set<EnvironmentLane>();
    public DbSet<AgentToken> AgentTokens => Set<AgentToken>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        // Audit records are written by the same SaveChanges as the change they describe.
        builder.MapAuditOutbox();
        builder.HasDefaultSchema(Schema);

        builder.Entity<Tenant>(e =>
        {
            e.ToTable("tenants");
            e.HasKey(t => t.Id);
            e.Property(t => t.Id).HasMaxLength(36);
            e.Property(t => t.Identifier).HasMaxLength(64).IsRequired();
            e.HasIndex(t => t.Identifier).IsUnique();
            e.Property(t => t.Name).HasMaxLength(256);
            e.Property(t => t.Status).HasConversion<string>().HasMaxLength(32);
            e.Property(t => t.LimitsJson).HasColumnName("Limits").HasColumnType("jsonb");
            e.Property(t => t.FeaturesJson).HasColumnName("Features").HasColumnType("jsonb");
            e.Property(t => t.ConfigRepoFullName).HasMaxLength(200);
        });

        builder.Entity<Domain>(e =>
        {
            e.ToTable("domains");
            e.HasKey(d => d.Id);
            e.Property(d => d.Hostname).HasMaxLength(253).IsRequired();
            e.Property(d => d.Branch).HasMaxLength(256);
            e.HasIndex(d => d.Hostname).IsUnique();
            e.HasIndex(d => new { d.TenantId, d.IsPrimary });
            e.HasQueryFilter(QueryFilters.Tenant, d => d.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, d => CurrentEnvironmentId == null || d.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<AgentToken>(e =>
        {
            e.ToTable("agent_tokens");
            e.HasKey(t => t.Id);
            e.Property(t => t.Name).HasMaxLength(100).IsRequired();
            e.Property(t => t.TokenHash).HasMaxLength(64).IsRequired();
            e.Property(t => t.Hint).HasMaxLength(16).IsRequired();
            // Looked up by hash on every agent request, before any tenant is known.
            e.HasIndex(t => t.TokenHash).IsUnique();
            e.HasIndex(t => new { t.TenantId, t.UserId });
            e.HasQueryFilter(QueryFilters.Tenant, t => t.TenantId == CurrentTenantId);
        });

        builder.Entity<TenantMembership>(e =>
        {
            e.ToTable("tenant_memberships");
            e.HasKey(m => m.Id);
            e.Property(m => m.Email).HasMaxLength(256).IsRequired();
            e.HasIndex(m => new { m.TenantId, m.UserId }).IsUnique();
            e.HasMany(m => m.Roles).WithOne(r => r.Membership!).HasForeignKey(r => r.MembershipId);
            e.HasQueryFilter(QueryFilters.Tenant, m => m.TenantId == CurrentTenantId);
        });

        builder.Entity<TenantRole>(e =>
        {
            e.ToTable("tenant_roles");
            e.HasKey(r => r.Id);
            e.Property(r => r.Name).HasMaxLength(128).IsRequired();
            e.HasIndex(r => new { r.TenantId, r.EnvironmentId, r.Name }).IsUnique();
            e.HasMany(r => r.Permissions).WithOne().HasForeignKey(p => p.TenantRoleId);
            e.HasMany(r => r.Members).WithOne(m => m.Role!).HasForeignKey(m => m.TenantRoleId);
            e.HasQueryFilter(QueryFilters.Tenant, r => r.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, r => CurrentEnvironmentId == null || r.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<TenantRolePermission>(e =>
        {
            e.ToTable("tenant_role_permissions");
            e.HasKey(p => p.Id);
            e.Property(p => p.Permission).HasMaxLength(128).IsRequired();
            e.HasIndex(p => new { p.TenantRoleId, p.Permission }).IsUnique();
            e.HasQueryFilter(QueryFilters.Tenant, p => p.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, p => CurrentEnvironmentId == null || p.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<MemberRole>(e =>
        {
            e.ToTable("member_roles");
            e.HasKey(mr => mr.Id);
            e.HasIndex(mr => new { mr.MembershipId, mr.TenantRoleId }).IsUnique();
            e.HasQueryFilter(QueryFilters.Tenant, mr => mr.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, mr => CurrentEnvironmentId == null || mr.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<Invitation>(e =>
        {
            e.ToTable("invitations");
            e.HasKey(i => i.Id);
            e.Property(i => i.Email).HasMaxLength(256).IsRequired();
            e.Property(i => i.TokenHash).HasMaxLength(128).IsRequired();
            e.HasIndex(i => i.TokenHash);
            e.HasIndex(i => new { i.TenantId, i.Email });
            // The expiry sweeper's claim query: unaccepted, past expiry, not yet reported.
            // Cross-tenant by design, so this index deliberately does not lead with TenantId.
            e.HasIndex(i => new { i.AcceptedAt, i.ExpiredNotifiedAt, i.ExpiresAt });
            e.HasQueryFilter(QueryFilters.Tenant, i => i.TenantId == CurrentTenantId);
        });

        builder.Entity<TenantUsage>(e =>
        {
            e.ToTable("tenant_usage");
            e.HasKey(u => u.TenantId);
            e.Property(u => u.CategoriesJson).HasColumnName("Categories").HasColumnType("jsonb");
            e.HasQueryFilter(QueryFilters.Tenant, u => u.TenantId == CurrentTenantId);
        });

        builder.Entity<TableView>(e =>
        {
            e.ToTable("table_views");
            e.HasKey(v => v.Id);
            e.Property(v => v.TableKey).HasMaxLength(300).IsRequired();
            e.Property(v => v.Name).HasMaxLength(128).IsRequired();
            e.Property(v => v.DefinitionJson).HasColumnName("Definition").HasColumnType("jsonb");
            e.HasIndex(v => new { v.TenantId, v.TableKey });
            e.HasMany(v => v.Shares).WithOne().HasForeignKey(s => s.ViewId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(QueryFilters.Tenant, v => v.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, v => CurrentEnvironmentId == null || v.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<TableViewShare>(e =>
        {
            e.ToTable("table_view_shares");
            e.HasKey(s => s.Id);
            e.HasIndex(s => s.ViewId);
            e.HasQueryFilter(QueryFilters.Tenant, s => s.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, s => CurrentEnvironmentId == null || s.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<MenuLayout>(e =>
        {
            e.ToTable("menu_layouts");
            e.HasKey(m => m.Id);
            e.HasIndex(m => new { m.TenantId, m.UserId }).IsUnique();
            e.HasQueryFilter(QueryFilters.Tenant, m => m.TenantId == CurrentTenantId);
        });

        builder.Entity<TableViewDefault>(e =>
        {
            e.ToTable("table_view_defaults");
            e.HasKey(d => d.Id);
            e.Property(d => d.TableKey).HasMaxLength(300).IsRequired();
            e.Property(d => d.ViewKey).HasMaxLength(100).IsRequired();
            e.HasIndex(d => new { d.TenantId, d.EnvironmentId, d.UserId, d.TableKey }).IsUnique();
            e.HasQueryFilter(QueryFilters.Tenant, d => d.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, d => CurrentEnvironmentId == null || d.EnvironmentId == CurrentEnvironmentId);
        });

        // Environments (ADR 0026). Read across the workspace's tenants by naming each one, so
        // the filters are the usual tenant ones.
        builder.Entity<EnvironmentMigration>(e =>
        {
            e.Property(m => m.CommitSha).HasMaxLength(64);
            e.ToTable("environment_migrations");
            e.HasKey(m => m.Id);
            e.Property(m => m.OriginEnvironmentId).HasColumnName("OriginTenantId");
            e.Property(m => m.Name).HasMaxLength(200).IsRequired();
            e.Property(m => m.Description).HasMaxLength(2000);
            e.Property(m => m.AuthorEmail).HasMaxLength(256);
            e.Property(m => m.ChangesJson).HasColumnType("jsonb");
            e.Property(m => m.ResolutionsJson).HasColumnType("jsonb");
            e.HasIndex(m => new { m.TenantId, m.EnvironmentId, m.Order }).IsUnique();
            e.HasIndex(m => new { m.TenantId, m.MigrationId });
            e.HasIndex(m => new { m.TenantId, m.EnvironmentId, m.SolutionId });
            e.HasQueryFilter(QueryFilters.Tenant, m => m.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, m => CurrentEnvironmentId == null || m.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<EnvironmentVariable>(e =>
        {
            e.ToTable("environment_variables");
            e.HasKey(v => v.Id);
            e.Property(v => v.Name).HasMaxLength(64);
            e.HasIndex(v => new { v.TenantId, v.EnvironmentId, v.Name }).IsUnique();
            e.HasQueryFilter(QueryFilters.Tenant, v => v.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, v => CurrentEnvironmentId == null || v.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<ConfigBinding>(e =>
        {
            e.ToTable("config_bindings");
            e.HasKey(b => b.Id);
            e.HasIndex(b => new { b.TenantId, b.EnvironmentId, b.Kind, b.Key, b.Path }).IsUnique();
            e.HasQueryFilter(QueryFilters.Tenant, b => b.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, b => CurrentEnvironmentId == null || b.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<EnvironmentBaseline>(e =>
        {
            e.ToTable("environment_baselines");
            e.HasKey(b => b.Id);
            e.Property(b => b.ItemsJson).HasColumnType("jsonb");
            e.Property(b => b.IdsJson).HasColumnType("jsonb").HasDefaultValueSql("'{}'::jsonb");
            e.Property(b => b.CommitSha).HasMaxLength(64);
            e.HasIndex(b => new { b.TenantId, b.EnvironmentId, b.SolutionId }).IsUnique().AreNullsDistinct(false);
            e.HasQueryFilter(QueryFilters.Tenant, b => b.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, b => CurrentEnvironmentId == null || b.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<EnvironmentLink>(e =>
        {
            e.ToTable("environment_links");
            e.HasKey(l => l.Id);
            e.Property(l => l.Kind).HasMaxLength(32).IsRequired();
            e.Property(l => l.TargetKey).HasMaxLength(256);
            e.Property(l => l.Access).HasConversion<string>().HasMaxLength(16);
            e.HasIndex(l => new { l.TenantId, l.EnvironmentId, l.Kind, l.TargetKey }).IsUnique().AreNullsDistinct(false);
            e.HasIndex(l => l.TargetEnvironmentId);
            e.Property(l => l.TargetEnvironmentId).HasColumnName("TargetTenantId");
            e.Property(l => l.Grants).HasDefaultValueSql("'{}'::text[]");
            e.HasQueryFilter(QueryFilters.Tenant, l => l.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, l => CurrentEnvironmentId == null || l.EnvironmentId == CurrentEnvironmentId);
        });

        // The tenant's environments (ADR 0028), production's id being the tenant's.
        builder.Entity<TenantEnvironment>(e =>
        {
            e.ToTable("environments");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(32).IsRequired();
            e.Property(x => x.Purpose).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.PromotesFrom).HasDefaultValueSql("'{}'::uuid[]");
            e.Ignore(x => x.IsProduction);
            e.Ignore(x => x.IsReady);
            e.Ignore(x => x.BranchName);
            e.Ignore(x => x.Solution);
            e.Ignore(x => x.Lane);
            // A lane with environments in it is not deleted (ADR 0046).
            e.HasOne<EnvironmentLane>().WithMany().HasForeignKey(x => x.LaneId).OnDelete(DeleteBehavior.Restrict);
            e.Property(x => x.SetupJson).HasColumnType("jsonb");
            e.Property(x => x.LinkReferencesJson).HasColumnType("jsonb");
            e.Property(x => x.Branch).HasMaxLength(200);
            e.Property(x => x.CodeBranch).HasMaxLength(200);
            e.Property(x => x.HeadCommit).HasMaxLength(64);
            e.Property(x => x.ForkCommit).HasMaxLength(64);
            e.HasIndex(x => new { x.TenantId, x.Branch }).IsUnique().HasFilter("\"Branch\" IS NOT NULL");
            e.HasIndex(x => new { x.TenantId, x.Name }).IsUnique();
            e.HasQueryFilter(QueryFilters.Tenant, x => x.TenantId == CurrentTenantId);
        });

        builder.Entity<EnvironmentLane>(e =>
        {
            e.ToTable("environment_lanes");
            e.HasKey(x => x.Id);
            e.Ignore(x => x.IsMain);
            e.Property(x => x.Name).HasMaxLength(64).IsRequired();
            e.Property(x => x.Color).HasMaxLength(16).IsRequired();
            e.Property(x => x.RepoFullName).HasMaxLength(200);
            e.HasIndex(x => new { x.TenantId, x.Name }).IsUnique();
            e.HasQueryFilter(QueryFilters.Tenant, x => x.TenantId == CurrentTenantId);
        });

        // ADR 0045: solutions, their publishers, where each environment holds them, and what they own.
        builder.Entity<Publisher>(e =>
        {
            e.ToTable("publishers");
            e.HasKey(p => p.Id);
            e.Property(p => p.UniqueName).HasMaxLength(64).IsRequired();
            e.Property(p => p.DisplayName).HasMaxLength(200);
            e.Property(p => p.Prefix).HasMaxLength(16);
            e.HasIndex(p => new { p.TenantId, p.UniqueName }).IsUnique();
            e.HasQueryFilter(QueryFilters.Tenant, p => p.TenantId == CurrentTenantId);
        });

        builder.Entity<Solution>(e =>
        {
            e.ToTable("solutions");
            e.HasKey(x => x.Id);
            e.Property(x => x.UniqueName).HasMaxLength(64).IsRequired();
            e.Property(x => x.DisplayName).HasMaxLength(200);
            e.Property(x => x.Description).HasMaxLength(2000);
            e.Property(x => x.RepoFullName).HasMaxLength(256);
            e.Ignore(x => x.IsMain);
            e.HasIndex(x => new { x.TenantId, x.UniqueName }).IsUnique();
            e.HasQueryFilter(QueryFilters.Tenant, x => x.TenantId == CurrentTenantId);
        });

        builder.Entity<SolutionEnvironment>(e =>
        {
            e.ToTable("solution_environments");
            e.HasKey(x => x.Id);
            e.Property(x => x.Branch).HasMaxLength(200);
            e.Property(x => x.HeadCommit).HasMaxLength(64);
            e.Property(x => x.ForkCommit).HasMaxLength(64);
            e.Property(x => x.Version).HasMaxLength(32);
            e.Property(x => x.PromotesFrom).HasDefaultValueSql("'{}'::uuid[]");
            e.HasIndex(x => new { x.TenantId, x.EnvironmentId, x.SolutionId }).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.SolutionId, x.Branch }).IsUnique().HasFilter("\"Branch\" IS NOT NULL");
            e.HasQueryFilter(QueryFilters.Tenant, x => x.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, x => CurrentEnvironmentId == null || x.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<SolutionComponent>(e =>
        {
            e.ToTable("solution_components");
            e.HasKey(x => x.Id);
            e.Property(x => x.Kind).HasMaxLength(64).IsRequired();
            e.Property(x => x.Key).HasMaxLength(256).IsRequired();
            e.HasIndex(x => new { x.TenantId, x.EnvironmentId, x.Kind, x.Key }).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.EnvironmentId, x.SolutionId });
            e.HasQueryFilter(QueryFilters.Tenant, x => x.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, x => CurrentEnvironmentId == null || x.EnvironmentId == CurrentEnvironmentId);
        });

        builder.Entity<SolutionVersion>(e =>
        {
            e.ToTable("solution_versions");
            e.HasKey(x => x.Id);
            e.Property(x => x.Version).HasMaxLength(32).IsRequired();
            e.Property(x => x.CommitSha).HasMaxLength(64).IsRequired();
            e.Property(x => x.Notes).HasMaxLength(10000);
            e.Property(x => x.Source).HasMaxLength(16).IsRequired();
            e.Property(x => x.PackageKey).HasMaxLength(512);
            e.Property(x => x.Sha256).HasMaxLength(64);
            e.HasIndex(x => new { x.TenantId, x.SolutionId, x.Version }).IsUnique();
            e.HasQueryFilter(QueryFilters.Tenant, x => x.TenantId == CurrentTenantId);
        });

        builder.Entity<EnvironmentPolicy>(e =>
        {
            e.ToTable("environment_policies");
            e.HasKey(p => p.Id);
            e.Property(p => p.Kind).HasMaxLength(64).IsRequired();
            e.Property(p => p.ItemKey).HasMaxLength(256);
            e.Property(p => p.Mode).HasConversion<string>().HasMaxLength(16);
            e.HasIndex(p => new { p.TenantId, p.EnvironmentId, p.Kind, p.ItemKey }).IsUnique().AreNullsDistinct(false);
            e.HasQueryFilter(QueryFilters.Tenant, p => p.TenantId == CurrentTenantId)
                .HasQueryFilter(QueryFilters.Environment, p => CurrentEnvironmentId == null || p.EnvironmentId == CurrentEnvironmentId);
        });
    }

    public override int SaveChanges()
    {
        StampTenant();
        return base.SaveChanges();
    }

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        StampTenant();
        return base.SaveChangesAsync(cancellationToken);
    }

    // Stamp the ambient tenant on newly-added tenant-scoped entities that didn't
    // set it explicitly (e.g. accepting an invitation under the invited tenant).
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
