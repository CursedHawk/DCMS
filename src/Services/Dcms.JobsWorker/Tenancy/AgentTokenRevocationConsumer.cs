using Dcms.Shared.Audit;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Contracts.Messaging;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Microsoft.EntityFrameworkCore;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace Dcms.AdminApi.Tenancy;

/// <summary>
/// Revokes a person's desktop agent tokens, in every workspace, when identity ends their sessions
/// (<see cref="UserSessionsRevoked"/>: lock, password reset or change, sign-out everywhere).
/// Before this a token minted with a stolen password kept working after the owner reset it.
/// </summary>
public sealed class AgentTokenRevocationConsumer(
    INatsJSContext jetStream,
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<AgentTokenRevocationConsumer> logger) : BackgroundService
{
    private const string DurableName = "jobs-worker-agent-token-revocation";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var consumer = await jetStream.CreateOrUpdateConsumerAsync(
                    Streams.Tenancy,
                    new ConsumerConfig(DurableName)
                    {
                        FilterSubject = Subjects.UserSessionsRevoked,
                        AckPolicy = ConsumerConfigAckPolicy.Explicit,
                    },
                    stoppingToken);

                await foreach (var msg in consumer.ConsumeAsync<UserSessionsRevoked>(cancellationToken: stoppingToken))
                {
                    try
                    {
                        if (msg.Data is { } evt)
                        {
                            // An announcement from before RevokedAt existed: it was sent when the revocation happened.
                            await RevokeAsync(evt.UserId, evt.RevokedAt == default ? evt.OccurredAt : evt.RevokedAt, stoppingToken);
                        }
                        await msg.AckAsync(cancellationToken: stoppingToken);
                    }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "Failed revoking agent tokens; will redeliver.");
                        await msg.NakAsync(delay: TimeSpan.FromSeconds(5), cancellationToken: stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Agent-token revocation consumer unavailable; retrying in 5s.");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    /// <summary>
    /// Every token minted from a session issued no later than <paramref name="revokedAt"/>: those
    /// from before it, and those an access token from before it minted afterwards (identity
    /// announces again once all of those have expired). A token minted from a sign-in after the
    /// revocation stays. One with no recorded issue time counts as old while one could have minted it.
    /// </summary>
    // shortcut: admin-api caches a token's grant per process for 30s, so a revoke bites within that.
    internal async Task<int> RevokeAsync(Guid userId, DateTimeOffset revokedAt, CancellationToken ct)
    {
        // The person's tokens across every tenant (ADR 0015), as the account-deletion path does.
        using var rls = RlsScope.Platform();
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
        var audit = scope.ServiceProvider.GetRequiredService<IAuditRecorder>();
        var now = clock.GetUtcNow();
        var unknownUntil = revokedAt + UserSessionsRevoked.OldTokensOutlive;
        var targets = await db.AgentTokens.IgnoreTenantFilter().AsNoTracking()
            .Where(t => t.UserId == userId && t.RevokedAt == null
                        && (t.MintedWithTokenIssuedAt != null ? t.MintedWithTokenIssuedAt <= revokedAt : t.CreatedAt <= unknownUntil))
            .Select(t => new { t.Id, t.TenantId, t.Name })
            .ToListAsync(ct);
        if (targets.Count == 0)
        {
            return 0;
        }

        var ids = targets.Select(t => t.Id).ToList();
        var revoked = await db.AgentTokens.IgnoreTenantFilter()
            .Where(t => ids.Contains(t.Id) && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), ct);
        // One record per token, in its own workspace's log, like a revoke from the console.
        foreach (var token in targets)
        {
            audit.Record(AuditActions.AgentTokenRevoked)
                .InTenant(token.TenantId)
                .For("agent_token", token.Id, token.Name)
                .About(userId)
                .As(AuditCategory.Auth)
                .With("reason", "sessions-ended");
        }
        await audit.FlushAsync(ct);
        return revoked;
    }
}
