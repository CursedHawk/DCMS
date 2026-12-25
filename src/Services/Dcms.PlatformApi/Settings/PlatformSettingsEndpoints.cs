using System.Security.Claims;
using System.Text.Json;
using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Contracts.Messaging;
using Dcms.Shared.Data.Platform;
using Dcms.Shared.Messaging;
using Dcms.Shared.Security;
using Dcms.Shared.Security.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Dcms.PlatformApi.Settings;

/// <summary>
/// The platform's settings (ADR 0043): every one in <see cref="PlatformSettings"/> with its
/// default, kind, range and override. Served here rather than delegated to admin-api: the
/// <c>platform</c> schema is this service's, and so is the change it announces.
/// </summary>
public static class PlatformSettingsEndpoints
{
    /// <param name="Values">The keys to change; a null value resets that one to the default. Keys left out stay as they are.</param>
    public sealed record Update(Dictionary<string, JsonElement?> Values);

    public static IEndpointRouteBuilder MapPlatformSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/platform/settings");

        group.MapGet("", async (PlatformDbContext db, CancellationToken ct) =>
        {
            var stored = await db.Settings.AsNoTracking().ToDictionaryAsync(s => s.Key, ct);
            return Results.Ok(PlatformSettings.All.Select(s =>
            {
                var row = stored.GetValueOrDefault(s.Key);
                var value = row is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(row.Value);
                return new
                {
                    key = s.Key,
                    group = s.Group,
                    title = s.Title,
                    description = s.Description,
                    kind = s.Kind.ToString().ToLowerInvariant(),
                    @default = s.DefaultJson,
                    min = s.Min,
                    max = s.Max,
                    options = s.Options,
                    // A stored value the catalogue no longer accepts reads as the default everywhere.
                    value = value is { } v && PlatformSettings.Validate(s.Key, v) is null ? value : null,
                    updatedAt = row?.UpdatedAt,
                    updatedBy = row?.UpdatedBy,
                };
            }));
        })
        .RequirePlatformPermission(PlatformConsolePermissions.SettingsManage)
        .WithName("PlatformSettings");

        group.MapPut("", async (
            Update body, ClaimsPrincipal user, PlatformDbContext db, IEventPublisher events,
            IAuditRecorder audit, ILoggerFactory loggers, CancellationToken ct) =>
        {
            var values = body.Values ?? [];
            foreach (var (key, value) in values)
            {
                var error = value is { } v ? PlatformSettings.Validate(key, v) : PlatformSettings.Exists(key) ? null : $"There is no setting '{key}'.";
                if (error is not null) return Results.BadRequest(new { error });
            }
            if (values.Count == 0) return Results.NoContent();

            var keys = values.Keys.ToArray();
            var rows = await db.Settings.Where(s => keys.Contains(s.Key)).ToDictionaryAsync(s => s.Key, ct);
            var by = user.FindFirstValue("email") ?? user.FindFirstValue("sub") ?? user.FindFirstValue(ClaimTypes.NameIdentifier);
            var now = DateTimeOffset.UtcNow;
            var changes = new Dictionary<string, object?>();
            foreach (var (key, value) in values)
            {
                var was = rows.GetValueOrDefault(key);
                if (value is not { } v)
                {
                    if (was is null) continue;
                    db.Settings.Remove(was);
                    changes[key] = new { from = was.Value, to = (string?)null };
                    continue;
                }
                var json = v.GetRawText();
                if (was?.Value is { } old && JsonSerializer.Deserialize<JsonElement>(old).GetRawText() == json) continue;
                if (was is null) db.Settings.Add(new PlatformSetting { Key = key, Value = json, UpdatedAt = now, UpdatedBy = by });
                else (was.Value, was.UpdatedAt, was.UpdatedBy) = (json, now, by);
                changes[key] = new { from = was?.Value, to = json };
            }
            if (changes.Count == 0) return Results.NoContent();

            audit.Declared?
                .Platform()
                .As(AuditCategory.Security, AuditSeverity.Warning)
                .For("platform-settings", "platform", "Platform settings")
                .With("changes", changes);
            await db.SaveChangesAsync(ct);
            // Every process reloads now; one that misses this does within a minute.
            try
            {
                await events.PublishAsync(Subjects.PlatformSettingsChanged,
                    new PlatformSettingsChanged(Guid.NewGuid(), now, [.. changes.Keys]), ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Saved already: an error here would tell the operator it was not.
                loggers.CreateLogger(typeof(PlatformSettingsEndpoints)).LogWarning(ex, "Could not announce changed platform settings; processes pick them up within a minute.");
            }
            return Results.NoContent();
        })
        .RequirePlatformPermission(PlatformConsolePermissions.SettingsManage)
        .WithName("PlatformSetSettings")
        .WithAudit(AuditActions.PlatformSettingsChanged, "platform-settings");

        return app;
    }
}
