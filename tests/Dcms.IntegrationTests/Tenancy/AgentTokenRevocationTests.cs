using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dcms.IntegrationTests.Cms;
using Dcms.IntegrationTests.DynamicApps;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Contracts.Messaging;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.IntegrationTests.Tenancy;

/// <summary>
/// When identity ends a person's sessions, jobs-worker revokes the agent tokens those sessions
/// minted — even one minted after the revocation by an access token issued before it — and keeps
/// one minted from a sign-in after it, and anyone else's.
/// </summary>
[Collection(ContentFlowCollection.Name)]
public sealed class AgentTokenRevocationTests(ContentFlowFixture fixture)
{
    [DockerFact]
    public async Task Ending_sessions_revokes_the_tokens_they_minted_and_keeps_later_ones()
    {
        var ct = TestContext.Current.CancellationToken;
        _ = fixture.Worker.Services; // the consumer runs in jobs-worker
        var owner = Guid.NewGuid();
        var slug = "agt-" + Guid.NewGuid().ToString("N")[..8];
        var made = await fixture.Admin.CreateClient().SendAsync(AppHarness.Req(HttpMethod.Post, "/api/admin/tenants", Guid.NewGuid(), "", "SuperAdmin",
            new { slug, name = slug, ownerUserId = owner, ownerEmail = $"{owner:N}@dcms.test" }), ct);
        made.StatusCode.Should().Be(HttpStatusCode.Created);
        var tenantId = (await made.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("tenantId").GetGuid();

        var revokedAt = DateTimeOffset.UtcNow;
        AgentToken Token(string name, Guid user, DateTimeOffset created, DateTimeOffset? iat) => new()
        {
            Id = Guid.CreateVersion7(), TenantId = tenantId, UserId = user, Name = name,
            TokenHash = Guid.NewGuid().ToString("N"), CreatedAt = created, ExpiresAt = created.AddDays(30),
            MintedWithTokenIssuedAt = iat,
        };
        var someoneElse = Guid.NewGuid();
        using (RlsScope.Platform())
        {
            await using var scope = fixture.Admin.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
            db.AgentTokens.AddRange(
                Token("before", owner, revokedAt.AddDays(-1), revokedAt.AddDays(-1)),
                // Minted after the sweep, by an access token the attacker still held.
                Token("stolen-session", owner, revokedAt.AddMinutes(5), revokedAt.AddMinutes(-3)),
                Token("signed-in-again", owner, revokedAt.AddMinutes(10), revokedAt.AddMinutes(8)),
                Token("legacy-row", owner, revokedAt.AddDays(-2), null),
                Token("not-theirs", someoneElse, revokedAt.AddDays(-1), revokedAt.AddDays(-1)));
            await db.SaveChangesAsync(ct);
        }

        await fixture.Admin.Services.GetRequiredService<IEventPublisher>().PublishAsync(Subjects.UserSessionsRevoked,
            new UserSessionsRevoked(Guid.NewGuid(), DateTimeOffset.UtcNow, owner, revokedAt), ct);

        Dictionary<string, bool> revoked = [];
        for (var deadline = DateTime.UtcNow.AddSeconds(30); DateTime.UtcNow < deadline; await Task.Delay(250, ct))
        {
            using (RlsScope.Platform())
            {
                await using var scope = fixture.Admin.Services.CreateAsyncScope();
                revoked = await scope.ServiceProvider.GetRequiredService<TenancyDbContext>().AgentTokens.IgnoreTenantFilter().AsNoTracking()
                    .Where(t => t.TenantId == tenantId).ToDictionaryAsync(t => t.Name, t => t.RevokedAt != null, ct);
            }
            if (revoked.GetValueOrDefault("before")) break;
        }
        revoked.Should().BeEquivalentTo(new Dictionary<string, bool>
        {
            ["before"] = true, ["stolen-session"] = true, ["legacy-row"] = true,
            ["signed-in-again"] = false, ["not-theirs"] = false,
        });
    }
}
