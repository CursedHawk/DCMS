using Dcms.Shared.Data.Rls;
using System.Text.Json;
using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Abstractions.Contracts;
using Dcms.Shared.Audit.Http;
using Dcms.Shared.Caching;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Contracts.Messaging;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Kernel.Abstractions;
using Dcms.Shared.Messaging;
using Dcms.Shared.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Dcms.Plugins.Analytics;

/// <summary>
/// The anonymous analytics beacon. Events are fire-and-forget onto the ANALYTICS stream; the
/// admin-plane <see cref="AnalyticsConsumer"/> persists them and updates the rollups.
/// </summary>
internal static class AnalyticsIngestEndpoints
{
    /// <summary>
    /// Any origin may POST events (no credentials), so externally hosted sites can use the
    /// documented collect API. Registered by the plugin on the site plane.
    /// </summary>
    public const string CollectCorsPolicy = "analytics-collect";

    private const string NotAnAction =
        "Visitor telemetry, not an action on tenant state. Recorded in analytics.events, which has its own retention and is tenant-purgeable — audit is neither.";

    private const string Anonymous = "Anonymous by design: the site's own visitors send page views.";

    /// <summary>
    /// Far above any beacon (its props are dropped past <see cref="MaxPropsChars"/>), and far below the
    /// server's 30 MB: any origin may post here.
    /// </summary>
    private static readonly RequestSizeLimitAttribute BeaconLimit = new(64 * 1024);

    /// <summary><c>POST /api/{slug}/collect</c> — slug-addressed, for an explicit analytics instance.</summary>
    public static void MapInstanceRoutes(IPluginEndpointBuilder endpoints)
    {
        endpoints.MapPost("/collect", async (
            CollectRequest body, HttpContext http, IPluginContext context,
            IEventPublisher events, HeaderGeoIpResolver geo, CancellationToken ct) =>
        {
            // A site preview: swallow the beacon so the site's analytics stay the visitors'.
            if (!http.Request.Headers.ContainsKey(PreviewRequest.Header))
            {
                await PublishAsync(events, context.TenantId, body, http, geo, ct);
            }
            return Results.Accepted();
        }).WithMetadata(BeaconLimit).RequireCors(CollectCorsPolicy).AuditExempt(NotAnAction).PermissionExempt(Anonymous);
    }

    /// <summary>The slug-less beacon and the status probe, for sites that do not know the slug.</summary>
    public static void MapHostRoutes(IEndpointRouteBuilder app)
    {
        // Fired by the published-site runtime (hydrate.js), which doesn't know the analytics
        // instance slug. Returns 202 even when analytics is disabled so the beacon never logs a
        // client-side error.
        app.MapPost("/api/collect", async (
            HttpContext http, ITenantContext tenant,
            CmsDbContext cms, ICacheService cache, IEventPublisher events, HeaderGeoIpResolver geo, CancellationToken ct) =>
        {
            if (tenant.TenantId is not { } tenantId)
            {
                return Results.NotFound();
            }
            // Cached like the status route: uncached, every page view on every site cost Postgres
            // a round trip before the beacon could answer (load test 2026-10-21, finding 4).
            if (http.Request.Headers.ContainsKey(PreviewRequest.Header) || !await CachedEnabledAsync(tenantId, cms, cache, ct))
            {
                return Results.Accepted();
            }
            // Read only now, not bound as a parameter: that would parse it for tenants without analytics.
            CollectRequest? body;
            try
            {
                body = http.Request.HasJsonContentType() ? await http.Request.ReadFromJsonAsync<CollectRequest>(ct) : null;
            }
            catch (JsonException)
            {
                body = null;
            }
            catch (BadHttpRequestException e)
            {
                return Results.StatusCode(e.StatusCode);
            }
            if (body is null)
            {
                return Results.BadRequest();
            }
            await PublishAsync(events, tenantId, body, http, geo, ct);
            return Results.Accepted();
        }).Accepts<CollectRequest>("application/json").WithMetadata(BeaconLimit).RequireCors(CollectCorsPolicy).AuditExempt(NotAnAction).PermissionExempt(Anonymous);

        // Whether this tenant records anything, for a site that has to decide whether to *ask*.
        //
        // A prerendered Mode A page is told at publish time (the assembler stamps it into the
        // document), but a Mode B React app is built once and served from static files — it has
        // no publish-time hook and no way to know. Left guessing it would show a cookie banner on
        // a tenant that stores nothing, which is the exact theatre the consent work set out to
        // avoid. Cached briefly: it changes only when a plugin is toggled.
        app.MapGet("/api/analytics/status", async (
            ITenantContext tenant, CmsDbContext cms, ICacheService cache, CancellationToken ct) =>
        {
            if (tenant.TenantId is not { } tenantId)
            {
                return Results.NotFound();
            }
            return Results.Ok(new { enabled = await CachedEnabledAsync(tenantId, cms, cache, ct) });
        }).RequireCors(CollectCorsPolicy).AuditExempt(NotAnAction).PermissionExempt(Anonymous);
    }

    private static async Task<bool> CachedEnabledAsync(Guid tenantId, CmsDbContext cms, ICacheService cache, CancellationToken ct)
    {
        var key = $"t:{RlsScope.EnvironmentFor(tenantId) ?? tenantId}:analytics:enabled";
        if (await cache.GetAsync<bool?>(key, ct) is { } cached)
        {
            return cached;
        }
        var enabled = await cms.PluginInstances.AsNoTracking().AnyAsync(p => p.PluginId == AnalyticsPlugin.PluginId && p.Enabled, ct);
        await cache.SetAsync(key, (bool?)enabled, TimeSpan.FromMinutes(5), ct);
        return enabled;
    }

    private static ValueTask PublishAsync(
        IEventPublisher events, Guid tenantId, CollectRequest body, HttpContext http, HeaderGeoIpResolver geo, CancellationToken ct)
    {
        // Device/browser/OS and country are derived from the request, not read from the
        // payload: a page can claim to be anything, and it cannot see its own IP.
        var facts = UserAgentFacts.Parse(http.Request.Headers.UserAgent.ToString(), geo.ResolveCountry(http));

        // Crawlers are dropped here rather than stored and filtered: they inflated every total
        // and rollup, and the rollups cannot be filtered after the fact.
        if (facts.Device == UserAgentFacts.Bot)
        {
            return ValueTask.CompletedTask;
        }

        // Set by site-host from the Host it resolved (the edge scrubs any client copy). Absent for
        // an externally hosted site, whose hits stay unattributed.
        var site = Guid.TryParse(http.Request.Headers[SiteHeader], out var siteId) ? siteId : (Guid?)null;
        var host = http.Request.Headers[SiteHostHeader].ToString() is { Length: > 0 and <= 253 } h ? h : null;

        return Publish(events, tenantId, body.Type, body.Path, ReferrerFacts.IsSelfReferral(body.Referrer, host) ? null : body.Referrer,
            body.SessionId, body.Props, facts, ct, site, host);
    }

    private const string SiteHeader = "X-Dcms-Site";
    private const string SiteHostHeader = "X-Dcms-Site-Host";

    /// <summary>Queues one event; shared by the beacon and the <c>analytics.tracking@1</c> contract.</summary>
    public static ValueTask Publish(
        IEventPublisher events, Guid tenantId, string? type, string? path, string? referrer, string? sessionId,
        JsonElement? props, RequestFacts facts, CancellationToken ct, Guid? siteId = null, string? hostname = null)
    {
        // Anonymous input, cut to its columns here: an oversized beacon filled the shared JetStream
        // store, and one the database refuses was redelivered forever, holding a consumer slot.
        type = Fit(type, 64);
        path = Fit(path, 1024);
        referrer = Fit(referrer, 1024);
        sessionId = Fit(sessionId, 128);
        if (props is { } p && p.GetRawText() is var raw && (raw.Length > MaxPropsChars || raw.Contains("\\u0000")))
        {
            props = null;
        }

        var utm = UtmFacts.FromPath(path);
        var evt = new AnalyticsEvent(
            DateTimeOffset.UtcNow,
            string.IsNullOrWhiteSpace(type) ? "pageview" : type,
            path ?? "/",
            referrer,
            sessionId,
            Hash(sessionId),
            props,
            facts.Device,
            facts.Browser,
            facts.Os,
            facts.Country,
            utm.Source,
            utm.Medium,
            utm.Campaign,
            siteId,
            hostname);

        // The batch id is the message id: JetStream drops a republish of it within the stream's
        // duplicate window, and the consumer stores it so a redelivery is skipped as well.
        var batch = new AnalyticsEventBatch(Guid.NewGuid(), DateTimeOffset.UtcNow, tenantId, [evt]);
        return events.PublishAsync(Subjects.AnalyticsEvents, batch, ct, batch.EventId.ToString());
    }

    private static string? Hash(string? sessionId)
        => string.IsNullOrEmpty(sessionId)
            ? null
            : Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(sessionId)))[..16];

    internal const int MaxPropsChars = 4096;

    /// <summary>At most <paramref name="max"/> characters, without NULs (Postgres text refuses them).</summary>
    internal static string? Fit(string? value, int max)
    {
        if (value is null) return null;
        if (value.Contains('\0')) value = value.Replace("\0", string.Empty);
        return value.Length > max ? value[..max] : value;
    }

    private sealed record CollectRequest(string? Type, string? Path, string? Referrer, string? SessionId, JsonElement? Props);
}
