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
                            await RevokeAsync(evt.UserId, stoppingToken);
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

    // shortcut: admin-api caches a token's grant per process for 30s, so a revoke bites within that.
    internal async Task<int> RevokeAsync(Guid userId, CancellationToken ct)
    {
        // The person's tokens across every tenant (ADR 0015), as the account-deletion path does.
        using var rls = RlsScope.Platform();
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
        var now = clock.GetUtcNow();
        return await db.AgentTokens.IgnoreTenantFilter()
            .Where(t => t.UserId == userId && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), ct);
    }
}
