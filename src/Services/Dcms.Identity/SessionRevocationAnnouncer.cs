using Dcms.Identity.Data;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Contracts.Messaging;
using Dcms.Shared.Messaging;
using Microsoft.EntityFrameworkCore;

namespace Dcms.Identity;

/// <summary>
/// Tells the admin plane that a user's sessions were ended (<see cref="Domain.DcmsUser.SessionsRevokedAt"/>),
/// so jobs-worker revokes their desktop agent tokens. Twice: at once, and again once every access
/// token issued before the revocation has expired, because such a token could still mint an agent
/// token after the first sweep. The intent is a column saved with the lock or reset, so an
/// unreachable broker only delays this; each replica may send it, and handling is idempotent.
/// </summary>
public sealed class SessionRevocationAnnouncer(
    IServiceScopeFactory scopes,
    IEventPublisher events,
    TimeProvider clock,
    ILogger<SessionRevocationAnnouncer> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await AnnounceDueAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Announcing session revocations failed; retrying.");
            }
            await Task.Delay(PollInterval, clock, stoppingToken);
        }
    }

    internal async Task AnnounceDueAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var secondDue = clock.GetUtcNow() - UserSessionsRevoked.OldTokensOutlive;
        var due = await db.Users.AsNoTracking()
            .Where(u => u.SessionsRevokedAt != null
                        && (u.SessionsRevokedAnnounced == 0 || (u.SessionsRevokedAnnounced == 1 && u.SessionsRevokedAt <= secondDue)))
            .Select(u => new { u.Id, RevokedAt = u.SessionsRevokedAt!.Value, u.SessionsRevokedAnnounced })
            .Take(100)
            .ToListAsync(ct);

        foreach (var user in due)
        {
            await events.PublishAsync(Subjects.UserSessionsRevoked,
                new UserSessionsRevoked(Guid.NewGuid(), clock.GetUtcNow(), user.Id, user.RevokedAt), ct);
            // Only if nothing changed meanwhile: a newer revocation starts its own two announcements.
            // Bookkeeping of the lock or reset, which records itself (AuditScope: no per-statement record).
            await db.Users
                .Where(u => u.Id == user.Id && u.SessionsRevokedAt == user.RevokedAt && u.SessionsRevokedAnnounced == user.SessionsRevokedAnnounced)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.SessionsRevokedAnnounced, user.SessionsRevokedAnnounced + 1), ct);
        }
    }
}
