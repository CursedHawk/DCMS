using Dcms.PluginSdk.Abstractions;
using Dcms.Shared.Data.Notifications;
using Dcms.Shared.Data.Tenancy;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Dcms.Shared.Data.Rls;

using Dcms.Shared.Data;
namespace Dcms.AdminApi.Notifications;

/// <param name="RequiredPermission">
/// The permission a member must hold to receive this. Always the key that already gates the
/// underlying feature, so a notification cannot reveal something its recipient could not open.
/// </param>
/// <param name="DedupeKey">
/// Identifies the underlying <b>fact</b>, and is unique per tenant.
///
/// <para>Not the source event's id, which is the mistake this comment exists to prevent. An
/// event id identifies a <i>publish</i>, and a producer that announces the same fact twice
/// mints a fresh one each time — so keying on it deduplicates redelivery and nothing else.
/// That is precisely what happened: a site build outlived its JetStream ack deadline, ran
/// three times, published <c>site.published</c> three times with three event ids, and put
/// three identical rows in one admin's bell.</para>
///
/// <para>Key on the thing the notification is <i>about</i> — the build id, the asset id, the
/// item plus the moment it was published. The test is: if this arrived twice, would the
/// recipient consider it the same piece of news?</para>
/// </param>
/// <param name="ExtraUserIds">
/// Recipients to include regardless of permission, for notifications with a specific
/// addressee (the inviter, when their invitation is accepted).
/// </param>
public sealed record NotificationRequest(
    Guid TenantId,
    string Kind,
    NotificationSeverity Severity,
    string RequiredPermission,
    string TitleKey,
    string BodyKey,
    string DedupeKey,
    object? Params = null,
    string? LinkPath = null,
    string? ResourceType = null,
    Guid? ResourceId = null,
    Guid? ActorUserId = null,
    IReadOnlyCollection<Guid>? ExtraUserIds = null);

public sealed class NotificationPublisher(
    NotificationsDbContext db,
    TenancyDbContext tenancy,
    IHubContext<NotificationHub> hub,
    ResourceChangePublisher resources,
    ILogger<NotificationPublisher> logger)
{
    /// <summary>
    /// Resolves recipients, persists the notification, and pushes it to whoever is connected.
    /// Returns the number of recipients, or 0 when the notification was a duplicate or had
    /// no audience. Never throws for an ordinary failure — callers raise notifications
    /// alongside business writes that must not be lost to a notification problem.
    /// </summary>
    /// <summary>The environment in force for the tenant where the notification is raised: production (its own id) outside one.</summary>
    public static Guid EnvironmentOf(Guid tenantId) => RlsScope.EnvironmentFor(tenantId) ?? tenantId;

    public async Task<int> RaiseAsync(NotificationRequest request, CancellationToken ct = default)
    {
        // Recipients are resolved and rows written for exactly this tenant, whoever calls -- a
        // consumer, a sweep, or a request in another tenant's context (ADR 0015).
        using var rls = RlsScope.Tenant(request.TenantId);
        try
        {
            return await RaiseCoreAsync(request, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A notification is a courtesy on top of a change that has already happened.
            // Letting this bubble would roll back or fail the caller's real work.
            logger.LogWarning(ex, "Raising notification {Kind} for tenant {Tenant} failed.",
                request.Kind, request.TenantId);
            // Or the row that failed is saved again, and fails again, with every one raised after it.
            db.ChangeTracker.Clear();
            return 0;
        }
    }

    /// <summary>The addresses of the members a notification reaches, for a producer that also mails it.</summary>
    public async Task<IReadOnlyList<string>> RecipientEmailsAsync(NotificationRequest request, CancellationToken ct = default)
    {
        using var rls = RlsScope.Tenant(request.TenantId);
        var users = await ResolveRecipientsAsync(request, ct);
        return await tenancy.Memberships.AsNoTracking().IgnoreTenantFilter()
            .Where(m => m.TenantId == request.TenantId && users.Contains(m.UserId) && m.Email != "")
            .Select(m => m.Email)
            .Distinct()
            .ToListAsync(ct);
    }

    private async Task<int> RaiseCoreAsync(NotificationRequest request, CancellationToken ct)
    {
        /*
         * The refetch hint goes out first, and unconditionally.
         *
         * Deliberately ahead of both the audience check and the dedupe index, because it
         * answers a different question. "Did the media library change" does not depend on
         * whether anyone in this tenant holds `media:write` — a colleague sitting on the media
         * page with read-only access still needs the new row to appear. And a redelivered
         * JetStream message re-publishing a hint costs one idempotent refetch, where skipping
         * it would leave a table stale until the next navigation.
         */
        await PublishResourceChangeAsync(request, ct);

        var recipients = await ResolveRecipientsAsync(request, ct);
        if (recipients.Count == 0)
        {
            // Not an error: a tenant can legitimately have nobody holding the gating
            // permission. Recorded at Debug so a "why did nobody get told" question is
            // answerable without turning the log into noise.
            logger.LogDebug("Notification {Kind} for tenant {Tenant} has no recipients.",
                request.Kind, request.TenantId);
            return 0;
        }

        var notification = new Notification
        {
            Id = Guid.NewGuid(),
            TenantId = request.TenantId,
            Kind = request.Kind,
            Severity = request.Severity,
            TitleKey = request.TitleKey,
            BodyKey = request.BodyKey,
            ParamsJson = SerializeParams(request.Params),
            LinkPath = request.LinkPath,
            ResourceType = request.ResourceType,
            ResourceId = request.ResourceId,
            ActorUserId = request.ActorUserId,
            DedupeKey = request.DedupeKey,
            EnvironmentId = EnvironmentOf(request.TenantId),
            CreatedAt = DateTimeOffset.UtcNow,
        };

        var rows = recipients.Select(userId => new NotificationRecipient
        {
            Id = Guid.NewGuid(),
            TenantId = request.TenantId,
            NotificationId = notification.Id,
            UserId = userId,
            CreatedAt = notification.CreatedAt,
        }).ToList();

        db.Notifications.Add(notification);
        db.Recipients.AddRange(rows);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // The (TenantId, DedupeKey) index fired: this occurrence was already notified,
            // by a redelivery of the same JetStream message or a racing replica. Both are
            // expected under at-least-once delivery, so this is a success, not a failure.
            db.ChangeTracker.Clear();
            logger.LogDebug("Notification {Kind} for tenant {Tenant} already raised ({Key}).",
                request.Kind, request.TenantId, request.DedupeKey);
            return 0;
        }

        await PushAsync(notification, rows, ct);
        return rows.Count;
    }

    /// <summary>
    /// Members of the tenant whose roles grant <c>RequiredPermission</c>, plus any explicit
    /// extras. This is the inverse of <see cref="Tenancy.TenancyPermissionResolver"/>'s
    /// query, and it runs with <c>IgnoreQueryFilters</c> naming the tenant explicitly because
    /// the usual caller is a background consumer with no ambient tenant.
    /// </summary>
    private async Task<List<Guid>> ResolveRecipientsAsync(NotificationRequest request, CancellationToken ct)
    {
        var tenantId = request.TenantId;

        var permissions = tenancy.TenantRolePermissions.IgnoreTenantFilter().Where(p => p.TenantId == tenantId);
        // A plugin-wide key (plugin:{id}:{action}) reaches whoever holds the action on any instance.
        permissions = PluginPermissions.TryParse(request.RequiredPermission, out var pluginId, out var slug, out var action) && slug is null
            ? permissions.Where(p => p.Permission.StartsWith($"plugin:{pluginId}:") && p.Permission.EndsWith($":{action}"))
            : permissions.Where(p => p.Permission == request.RequiredPermission);
        var roleIds = permissions.Select(p => p.TenantRoleId);

        var permitted = await tenancy.Memberships.AsNoTracking().IgnoreTenantFilter()
            .Where(m => m.TenantId == tenantId && m.Roles.Any(mr => roleIds.Contains(mr.TenantRoleId)))
            .Select(m => m.UserId)
            .ToListAsync(ct);

        if (request.ExtraUserIds is { Count: > 0 })
        {
            // Extras still have to be members — an addressee who has since left the tenant
            // must not keep receiving its notifications.
            var extras = request.ExtraUserIds.Distinct().ToArray();
            var stillMembers = await tenancy.Memberships.AsNoTracking().IgnoreTenantFilter()
                .Where(m => m.TenantId == tenantId && extras.Contains(m.UserId))
                .Select(m => m.UserId)
                .ToListAsync(ct);
            permitted.AddRange(stillMembers);
        }

        return permitted.Distinct().ToList();
    }

    /// <summary>
    /// The refetch hint that goes with a notification.
    ///
    /// <para>Deliberately separate from <see cref="PushAsync"/> and separately addressed. A
    /// notification reaches the people it was raised for; the hint reaches every console open
    /// on the tenant, because a colleague watching the media library needs the row to appear
    /// whether or not the notification was addressed to them.</para>
    /// </summary>
    private async Task PublishResourceChangeAsync(NotificationRequest request, CancellationToken ct)
    {
        var tag = ResourceTags.ForKind(request.Kind);
        if (tag is null) return;
        await resources.PublishAsync(request.TenantId, tag, request.ResourceId?.ToString(), ct);
    }

    /// <summary>
    /// Tells each recipient that a notification they already have changed (a publish burst grew),
    /// as "NotificationUpdated": the bell refreshes and nothing toasts again.
    /// </summary>
    public Task PushUpdatedAsync(Notification notification, List<NotificationRecipient> rows, CancellationToken ct) =>
        PushAsync(notification, rows, ct, "NotificationUpdated");

    private async Task PushAsync(
        Notification notification, List<NotificationRecipient> rows, CancellationToken ct, string method = "Notification")
    {
        foreach (var row in rows)
        {
            var dto = NotificationDto.From(notification, row);
            try
            {
                await hub.Clients
                    .Group(NotificationHub.UserGroup(notification.TenantId, row.UserId))
                    .SendAsync(method, dto, ct);
            }
            catch (Exception ex)
            {
                // The row is committed; the badge corrects itself on the next fetch or
                // reconnect. Losing the live push is not worth losing the notification.
                logger.LogWarning(ex, "Pushing notification {Id} to user {User} failed.",
                    notification.Id, row.UserId);
            }
        }
    }

    private static string SerializeParams(object? value) => value switch
    {
        null => "{}",
        // Already JSON, from an inbound notify.raise. Round-tripping it would reorder keys
        // and silently drop anything the sender's shape does not model here.
        RawJson raw => raw.Json,
        _ => System.Text.Json.JsonSerializer.Serialize(value),
    };

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
}

/// <summary>
/// Carries already-serialised JSON through <c>NotificationRequest.Params</c> without a
/// deserialise/reserialise round trip that would reorder keys and reject anything the
/// sender's shape does not model.
/// </summary>
public sealed class RawJson(string json)
{
    public string Json { get; } = string.IsNullOrWhiteSpace(json) ? "{}" : json;
}
