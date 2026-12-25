using Dcms.Shared.Audit.Redaction;
using Dcms.Shared.Data.Audit;
using Dcms.Shared.Kernel.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.Shared.Data.Community;

// The Chat plugin's data (ADR 0038): members talking to each other in channels, direct messages
// and threads. Its own "community" schema, apart from Live Chat's support conversations ("chat").

public enum CommunityParticipantKind
{
    /// <summary>A signed-in site user or visitor (User Authentication or Visitor Authentication).</summary>
    User = 0,

    /// <summary>Someone who joined with a nickname only, where the app lets guests in.</summary>
    Guest = 1,

    /// <summary>A console member writing as the tenant's team.</summary>
    Team = 2,
}

public enum CommunityChannelKind
{
    Public = 0,
    Private = 1,
    Direct = 2,
}

public enum CommunityMemberRole
{
    Member = 0,
    Moderator = 1,
    Owner = 2,
}

public enum CommunityPostPolicy
{
    Everyone = 0,

    /// <summary>An announcements channel: only moderators and the team write.</summary>
    Moderators = 1,
}

/// <summary>
/// Someone's chat identity in one environment: a site user or visitor (<see cref="SubjectId"/> is
/// their id), a guest (a server-issued id) or a console member writing as the team.
/// </summary>
public sealed class CommunityParticipant : EnvironmentEntity
{
    public Guid SubjectId { get; set; }
    public CommunityParticipantKind Kind { get; set; }
    public string DisplayName { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? BannedUntil { get; set; }
    public string? BanReason { get; set; }
}

public sealed class CommunityChannel : EnvironmentEntity
{
    public CommunityChannelKind Kind { get; set; }

    /// <summary>Empty for a direct conversation, which is named after its members.</summary>
    public string Name { get; set; } = "";
    public string? Topic { get; set; }
    public CommunityPostPolicy PostPolicy { get; set; }
    public bool AllowGuests { get; set; }

    /// <summary>Seconds a member waits between messages; 0 for none. Moderators are exempt.</summary>
    public int SlowModeSeconds { get; set; }

    /// <summary>A direct conversation's members (<see cref="CommunityDirectKey"/>): one conversation per set of people.</summary>
    public string? DirectKey { get; set; }
    public Guid? CreatedById { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastMessageAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ArchivedAt { get; set; }
}

public sealed class CommunityMember : EnvironmentEntity
{
    public Guid ChannelId { get; set; }
    public Guid ParticipantId { get; set; }
    public CommunityMemberRole Role { get; set; }
    public DateTimeOffset JoinedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastReadAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Set by a moderator: the member reads but may not write until then.</summary>
    public DateTimeOffset? MutedUntil { get; set; }

    /// <summary>
    /// Set when they left or were removed while muted: the row stays so the mute does. Every query leaves
    /// it out (<see cref="CommunityDbContext.LeftFilter"/>); joining again clears it.
    /// </summary>
    public DateTimeOffset? LeftAt { get; set; }
}

// The chat's own record: an audit entry per line would only repeat that one was written (its text is never kept there).
[AuditIgnore]
public sealed class CommunityMessage : EnvironmentEntity
{
    public Guid ChannelId { get; set; }
    public Guid AuthorId { get; set; }
    public string Body { get; set; } = "";

    /// <summary>The thread's first message, for a reply.</summary>
    public Guid? ParentId { get; set; }
    public int ReplyCount { get; set; }
    public DateTimeOffset? LastReplyAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EditedAt { get; set; }

    /// <summary>Removed by its author or a moderator: the row stays so replies keep their thread; the text goes.</summary>
    public DateTimeOffset? DeletedAt { get; set; }
}

[AuditIgnore]
public sealed class CommunityReaction : EnvironmentEntity
{
    public Guid MessageId { get; set; }
    public Guid ChannelId { get; set; }
    public Guid ParticipantId { get; set; }
    public string Emoji { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A file posted to a channel, in object storage under <see cref="StorageKey"/>.</summary>
[AuditIgnore]
public sealed class CommunityAttachment : EnvironmentEntity
{
    public Guid ChannelId { get; set; }

    /// <summary>Null until the message it was uploaded for is sent.</summary>
    public Guid? MessageId { get; set; }
    public Guid UploaderId { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long Size { get; set; }
    public string StorageKey { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class CommunityReport : EnvironmentEntity
{
    public Guid MessageId { get; set; }
    public Guid ChannelId { get; set; }
    public Guid ReporterId { get; set; }
    public string Reason { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ResolvedAt { get; set; }

    /// <summary><c>dismissed</c>, <c>removed</c> (the message) or <c>banned</c> (its author).</summary>
    public string? Resolution { get; set; }
}

/// <summary>A direct conversation's identity: its members' participant ids, sorted, so a set of people has one.</summary>
public static class CommunityDirectKey
{
    /// <summary>The most people in one direct conversation, the caller included (keeps the key within its column).</summary>
    public const int MaxMembers = 20;

    public static string Of(IEnumerable<Guid> participantIds) =>
        string.Join(':', participantIds.Distinct().Select(id => id.ToString("N")).Order(StringComparer.Ordinal));

    public static string Remap(string key, Func<Guid, Guid> map) =>
        Of(key.Split(':', StringSplitOptions.RemoveEmptyEntries).Select(part => map(Guid.Parse(part))));
}

/// <summary>Owns the "community" schema. Read/written by content-api (members' routes) and the admin plane (console).</summary>
public class CommunityDbContext(DbContextOptions<CommunityDbContext> options) : ScopedDbContext(options)
{
    public const string Schema = "community";

    /// <summary>A message's longest body.</summary>
    public const int MaxMessage = 4000;

    /// <summary>The query filter that hides members who left while muted.</summary>
    public const string LeftFilter = "left";

    private Guid CurrentTenantId => TenantContext?.TenantId ?? Guid.Empty;

    public DbSet<CommunityParticipant> Participants => Set<CommunityParticipant>();
    public DbSet<CommunityChannel> Channels => Set<CommunityChannel>();
    public DbSet<CommunityMember> Members => Set<CommunityMember>();
    public DbSet<CommunityMessage> Messages => Set<CommunityMessage>();
    public DbSet<CommunityReaction> Reactions => Set<CommunityReaction>();
    public DbSet<CommunityAttachment> Attachments => Set<CommunityAttachment>();
    public DbSet<CommunityReport> Reports => Set<CommunityReport>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        // Audit records are written by the same SaveChanges as the change they describe.
        builder.MapAuditOutbox();
        builder.HasDefaultSchema(Schema);

        builder.Entity<CommunityParticipant>(e =>
        {
            e.ToTable("participants");
            e.HasKey(p => p.Id);
            e.Property(p => p.Kind).HasConversion<int>();
            e.Property(p => p.DisplayName).HasMaxLength(100).IsRequired();
            e.Property(p => p.BanReason).HasMaxLength(500);
            e.HasIndex(p => new { p.TenantId, p.EnvironmentId, p.Kind, p.SubjectId }).IsUnique();
            Scoped(e);
        });

        builder.Entity<CommunityChannel>(e =>
        {
            e.ToTable("channels");
            e.HasKey(c => c.Id);
            e.Property(c => c.Kind).HasConversion<int>();
            e.Property(c => c.PostPolicy).HasConversion<int>();
            e.Property(c => c.Name).HasMaxLength(80).IsRequired();
            e.Property(c => c.Topic).HasMaxLength(500);
            e.Property(c => c.DirectKey).HasMaxLength(800);
            e.HasIndex(c => new { c.TenantId, c.EnvironmentId, c.DirectKey }).IsUnique().HasFilter("\"DirectKey\" IS NOT NULL");
            e.HasIndex(c => new { c.TenantId, c.EnvironmentId, c.Kind, c.LastMessageAt });
            Scoped(e);
        });

        builder.Entity<CommunityMember>(e =>
        {
            e.ToTable("channel_members");
            e.HasKey(m => m.Id);
            e.Property(m => m.Role).HasConversion<int>();
            e.HasIndex(m => new { m.ChannelId, m.ParticipantId }).IsUnique();
            e.HasIndex(m => new { m.TenantId, m.ParticipantId });
            Scoped(e);
            e.HasQueryFilter(LeftFilter, m => m.LeftAt == null);
        });

        builder.Entity<CommunityMessage>(e =>
        {
            e.ToTable("messages");
            e.HasKey(m => m.Id);
            e.Property(m => m.Body).HasMaxLength(MaxMessage).IsRequired();
            e.HasIndex(m => new { m.ChannelId, m.ParentId, m.CreatedAt });
            e.HasIndex(m => new { m.TenantId, m.AuthorId, m.CreatedAt });
            Scoped(e);
        });

        builder.Entity<CommunityReaction>(e =>
        {
            e.ToTable("reactions");
            e.HasKey(r => r.Id);
            e.Property(r => r.Emoji).HasMaxLength(32).IsRequired();
            e.HasIndex(r => new { r.MessageId, r.ParticipantId, r.Emoji }).IsUnique();
            e.HasIndex(r => new { r.ChannelId, r.MessageId });
            Scoped(e);
        });

        builder.Entity<CommunityAttachment>(e =>
        {
            e.ToTable("attachments");
            e.HasKey(a => a.Id);
            e.Property(a => a.FileName).HasMaxLength(200).IsRequired();
            e.Property(a => a.ContentType).HasMaxLength(100).IsRequired();
            e.Property(a => a.StorageKey).HasMaxLength(300).IsRequired();
            e.HasIndex(a => new { a.ChannelId, a.MessageId });
            e.HasIndex(a => new { a.TenantId, a.CreatedAt });
            Scoped(e);
        });

        builder.Entity<CommunityReport>(e =>
        {
            e.ToTable("reports");
            e.HasKey(r => r.Id);
            e.Property(r => r.Reason).HasMaxLength(500).IsRequired();
            e.Property(r => r.Resolution).HasMaxLength(32);
            e.HasIndex(r => new { r.TenantId, r.EnvironmentId, r.ResolvedAt, r.CreatedAt });
            Scoped(e);
        });
    }

    /// <summary>The tenant and environment filters every table here carries.</summary>
    private void Scoped<T>(EntityTypeBuilder<T> e) where T : EnvironmentEntity =>
        e.HasQueryFilter(QueryFilters.Tenant, x => x.TenantId == CurrentTenantId)
            .HasQueryFilter(QueryFilters.Environment, x => CurrentEnvironmentId == null || x.EnvironmentId == CurrentEnvironmentId);

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        Stamp();
        return base.SaveChangesAsync(cancellationToken);
    }

    public override int SaveChanges()
    {
        Stamp();
        return base.SaveChanges();
    }

    private void Stamp()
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

public sealed class CommunityDbContextFactory : IDesignTimeDbContextFactory<CommunityDbContext>
{
    public CommunityDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<CommunityDbContext>()
            .UseNpgsql(
                DesignTimeConnection.String,
                npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history", CommunityDbContext.Schema))
            .Options;
        return new CommunityDbContext(options).WithTenant(new NullTenantContext());
    }

    private sealed class NullTenantContext : ITenantContext
    {
        public Guid? TenantId => null;
        public string? TenantSlug => null;
    }
}

public static class CommunityServiceCollectionExtensions
{
    public static IServiceCollection AddDcmsCommunityData(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Postgres")
                               ?? "Host=localhost;Port=5432;Database=dcms;Username=dcms;Password=dcms-dev";
        services.AddDcmsDbContext<CommunityDbContext>(connectionString, CommunityDbContext.Schema);
        return services;
    }
}
