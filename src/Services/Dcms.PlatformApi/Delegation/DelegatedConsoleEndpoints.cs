using Dcms.PlatformApi.Realtime;
using Microsoft.AspNetCore.SignalR;
using Dcms.Shared.Audit.Http;
using Dcms.Shared.Security;
using Dcms.Shared.Security.Authorization;

namespace Dcms.PlatformApi.Delegation;

/// <summary>
/// The console pages admin-api performs for us: certificates, the platform bell, tenant
/// lifecycle and storage limits, and the analytics prune.
///
/// <para><b>What this layer adds is the permission check.</b> On admin-api these endpoints are
/// gated on the SuperAdmin role, because the tenant permission model does not reach
/// platform-wide state and there was nothing finer to ask. Here each one names a
/// <see cref="PlatformConsolePermissions"/> key, which is what makes those keys mean something:
/// <c>CertificatesManage</c>, <c>NotificationsRead</c>, <c>TenantsLifecycle</c> and
/// <c>OpsAct</c> enforced nothing anywhere before this. A support operator can now be given the
/// bell without being given the tenant suspend button.</para>
///
/// <para><b>And what it deliberately does not add is a second copy of the contract.</b> Bodies
/// and responses pass through untouched — see <see cref="AdminApiProxy"/>.</para>
/// </summary>
public static class DelegatedConsoleEndpoints
{
    public static IEndpointRouteBuilder MapDelegatedConsoleEndpoints(this IEndpointRouteBuilder app)
    {
        // ---- The platform's own TLS certificates (edge schema, ADR 0011) ----

        var certificates = app.MapGroup("/api/platform/certificates");

        Delegate(certificates, HttpMethod.Get, "", "/api/admin/platform/certificates",
            PlatformConsolePermissions.CertificatesManage);
        Delegate(certificates, HttpMethod.Get, "/{id:guid}/attempts",
            "/api/admin/platform/certificates/{0}/attempts",
            PlatformConsolePermissions.CertificatesManage);
        Delegate(certificates, HttpMethod.Post, "", "/api/admin/platform/certificates",
            PlatformConsolePermissions.CertificatesManage);
        Delegate(certificates, HttpMethod.Put, "/{id:guid}", "/api/admin/platform/certificates/{0}",
            PlatformConsolePermissions.CertificatesManage);
        Delegate(certificates, HttpMethod.Delete, "/{id:guid}", "/api/admin/platform/certificates/{0}",
            PlatformConsolePermissions.CertificatesManage);
        Delegate(certificates, HttpMethod.Post, "/{id:guid}/reissue",
            "/api/admin/platform/certificates/{0}/reissue",
            PlatformConsolePermissions.CertificatesManage);

        // ---- The solution catalogue (ADR 0045 S6): packages every workspace can install ----

        var solutions = app.MapGroup("/api/platform/solutions");

        Delegate(solutions, HttpMethod.Get, "", "/api/admin/platform/solutions", PlatformConsolePermissions.TenantsRead);
        // shortcut: the proxy buffers the body, so a package is limited by this service's request size (~30 MB); stream it if packages grow.
        Delegate(solutions, HttpMethod.Post, "", "/api/admin/platform/solutions", PlatformConsolePermissions.TenantsWrite);
        Delegate(solutions, HttpMethod.Delete, "", "/api/admin/platform/solutions", PlatformConsolePermissions.TenantsWrite, forwardQuery: true);
        // Part 2: a workspace's kept versions, and publishing one straight from where it is kept (a job).
        Delegate(solutions, HttpMethod.Get, "/workspaces/{id:guid}", "/api/admin/platform/tenants/{0}/solution-versions", PlatformConsolePermissions.TenantsRead);
        Delegate(solutions, HttpMethod.Post, "/from-workspace", "/api/admin/platform/solutions/from-workspace", PlatformConsolePermissions.TenantsWrite);

        // ---- Rate-limit exemptions (edge schema; the edge reloads them live) ----

        var exemptions = app.MapGroup("/api/platform/rate-limit-exemptions");

        Delegate(exemptions, HttpMethod.Get, "", "/api/admin/platform/rate-limit-exemptions",
            PlatformConsolePermissions.RateLimitsManage);
        Delegate(exemptions, HttpMethod.Post, "", "/api/admin/platform/rate-limit-exemptions",
            PlatformConsolePermissions.RateLimitsManage);
        Delegate(exemptions, HttpMethod.Delete, "/{id:guid}", "/api/admin/platform/rate-limit-exemptions/{0}",
            PlatformConsolePermissions.RateLimitsManage);

        // ---- The console's bell (notifications schema) ----

        var notifications = app.MapGroup("/api/platform/notifications");

        Delegate(notifications, HttpMethod.Get, "", "/api/admin/platform/notifications",
            PlatformConsolePermissions.NotificationsRead, forwardQuery: true);
        Delegate(notifications, HttpMethod.Get, "/unread-count",
            "/api/admin/platform/notifications/unread-count",
            PlatformConsolePermissions.NotificationsRead);
        Delegate(notifications, HttpMethod.Post, "/{id:guid}/read",
            "/api/admin/platform/notifications/{0}/read",
            PlatformConsolePermissions.NotificationsRead, tellOperatorsTabs: true);
        Delegate(notifications, HttpMethod.Post, "/read-all",
            "/api/admin/platform/notifications/read-all",
            PlatformConsolePermissions.NotificationsRead, tellOperatorsTabs: true);
        Delegate(notifications, HttpMethod.Post, "/{id:guid}/dismiss",
            "/api/admin/platform/notifications/{0}/dismiss",
            PlatformConsolePermissions.NotificationsRead, tellOperatorsTabs: true);

        // ---- Background jobs (jobs schema; ADR 0024) ----

        var jobs = app.MapGroup("/api/platform/jobs");

        Delegate(jobs, HttpMethod.Get, "", "/api/admin/platform/jobs",
            PlatformConsolePermissions.JobsRead, forwardQuery: true);
        Delegate(jobs, HttpMethod.Get, "/overview", "/api/admin/platform/jobs/overview",
            PlatformConsolePermissions.JobsRead);
        Delegate(jobs, HttpMethod.Get, "/{id:guid}", "/api/admin/platform/jobs/{0}",
            PlatformConsolePermissions.JobsRead);
        Delegate(jobs, HttpMethod.Post, "/{id:guid}/cancel", "/api/admin/platform/jobs/{0}/cancel",
            PlatformConsolePermissions.JobsManage);
        Delegate(jobs, HttpMethod.Post, "/{id:guid}/retry", "/api/admin/platform/jobs/{0}/retry",
            PlatformConsolePermissions.JobsManage);

        // ---- Tenant lifecycle (tenancy schema + an event site-host depends on) ----

        var tenants = app.MapGroup("/api/platform/tenants");

        Delegate(tenants, HttpMethod.Post, "/{id:guid}/suspend", "/api/admin/tenants/{0}/suspend",
            PlatformConsolePermissions.TenantsLifecycle);
        Delegate(tenants, HttpMethod.Post, "/{id:guid}/resume", "/api/admin/tenants/{0}/resume",
            PlatformConsolePermissions.TenantsLifecycle);
        Delegate(tenants, HttpMethod.Put, "/{id:guid}/storage-quota", "/api/admin/tenants/{0}/storage-quota",
            PlatformConsolePermissions.TenantsWrite);
        // Lifecycle (ADR 0043). A rename is a write; creating, transferring, deleting (a scheduled
        // purge) and restoring decide whether a workspace exists and whose it is, as suspend does.
        Delegate(tenants, HttpMethod.Patch, "/{id:guid}", "/api/admin/tenants/{0}", PlatformConsolePermissions.TenantsWrite);
        Delegate(tenants, HttpMethod.Post, "", "/api/admin/platform/tenants", PlatformConsolePermissions.TenantsLifecycle);
        Delegate(tenants, HttpMethod.Post, "/{id:guid}/transfer", "/api/admin/tenants/{0}/transfer",
            PlatformConsolePermissions.TenantsLifecycle);
        Delegate(tenants, HttpMethod.Post, "/{id:guid}/schedule-deletion", "/api/admin/tenants/{0}/schedule-deletion",
            PlatformConsolePermissions.TenantsLifecycle);
        Delegate(tenants, HttpMethod.Post, "/{id:guid}/restore", "/api/admin/tenants/{0}/restore",
            PlatformConsolePermissions.TenantsLifecycle);
        // The tenant page: who and what the tenant has (emails live in admin-api, not in obs), and
        // a fresh usage snapshot. The snapshot itself is read from obs.v_tenant_usage.
        Delegate(tenants, HttpMethod.Get, "/{id:guid}/directory", "/api/admin/tenants/{0}/directory",
            PlatformConsolePermissions.TenantsRead, forwardQuery: true);
        Delegate(tenants, HttpMethod.Get, "/{id:guid}/environments", "/api/admin/tenants/{0}/environments",
            PlatformConsolePermissions.TenantsRead);
        // Limits (ADR 0042): every limit with its default and the tenant's override; the overrides replaced whole.
        Delegate(tenants, HttpMethod.Get, "/{id:guid}/limits", "/api/admin/tenants/{0}/limits",
            PlatformConsolePermissions.TenantsRead);
        Delegate(tenants, HttpMethod.Put, "/{id:guid}/limits", "/api/admin/tenants/{0}/limits",
            PlatformConsolePermissions.TenantsWrite);
        // Features (ADR 0043): what the workspace may use, over the platform's defaults.
        Delegate(tenants, HttpMethod.Get, "/{id:guid}/features", "/api/admin/tenants/{0}/features",
            PlatformConsolePermissions.TenantsRead);
        Delegate(tenants, HttpMethod.Put, "/{id:guid}/features", "/api/admin/tenants/{0}/features",
            PlatformConsolePermissions.TenantsWrite);
        // Domains: what each serves and why not, its certificate; DNS looked at now; a certificate asked for again.
        Delegate(tenants, HttpMethod.Get, "/{id:guid}/domains", "/api/admin/tenants/{0}/domains",
            PlatformConsolePermissions.TenantsRead, forwardQuery: true);
        Delegate(tenants, HttpMethod.Post, "/{id:guid}/domains/{itemId:guid}/dns-check", "/api/admin/tenants/{0}/domains/{1}/dns-check",
            PlatformConsolePermissions.TenantsRead);
        Delegate(tenants, HttpMethod.Post, "/{id:guid}/domains/{itemId:guid}/certificate/reissue",
            "/api/admin/tenants/{0}/domains/{1}/certificate/reissue", PlatformConsolePermissions.CertificatesManage);
        Delegate(tenants, HttpMethod.Post, "/{id:guid}/usage/recalculate", "/api/admin/tenants/{0}/usage/recalculate",
            PlatformConsolePermissions.TenantsWrite);
        // The tenant's AI agent policy: the site agents' turn limit and the system prompt overrides.
        Delegate(tenants, HttpMethod.Get, "/{id:guid}/ai-agent-policy", "/api/admin/tenants/{0}/ai-agent-policy",
            PlatformConsolePermissions.TenantsRead);
        Delegate(tenants, HttpMethod.Put, "/{id:guid}/ai-agent-policy", "/api/admin/tenants/{0}/ai-agent-policy",
            PlatformConsolePermissions.TenantsWrite);

        // ---- Retention (a batched delete on analytics.events) ----

        Delegate(app.MapGroup("/api/platform/ops"), HttpMethod.Post, "/analytics/prune",
            "/api/admin/analytics/prune", PlatformConsolePermissions.OpsAct);

        return app;
    }

    /// <summary>
    /// One delegated route: authorize the operator here, perform it there.
    /// </summary>
    /// <param name="upstream">
    /// The admin-api path, with <c>{0}</c> where the route's <c>id</c> goes. A format slot
    /// rather than string concatenation so the id is always the route-bound Guid — a caller
    /// cannot put a path into it, because the route constraint has already refused anything
    /// that is not a Guid.
    /// </param>
    /// <param name="forwardQuery">
    /// Carry the query string across. Only the two lists have one (notifications: cursor, limit,
    /// unreadOnly; jobs: status, tenantId, platformOnly, cursor, limit), and a tenant's directory and
    /// domains (environment); everywhere else forwarding it would pass parameters this console never
    /// documented straight into another service.
    /// </param>
    private static void Delegate(
        RouteGroupBuilder group,
        HttpMethod method,
        string pattern,
        string upstream,
        string permission,
        bool forwardQuery = false,
        bool tellOperatorsTabs = false)
    {
        var builder = group.MapMethods(
            pattern.Length == 0 ? "/" : pattern,
            [method.Method],
            async (HttpContext context, AdminApiProxy proxy, Guid? id, Guid? itemId, CancellationToken ct) =>
            {
                // {1}: a second id in the route ({itemId:guid}), a row of the tenant {0} names.
                var path = upstream.Contains("{0}", StringComparison.Ordinal)
                    ? string.Format(System.Globalization.CultureInfo.InvariantCulture, upstream, id, itemId)
                    : upstream;

                if (forwardQuery && context.Request.QueryString.HasValue)
                {
                    path += context.Request.QueryString.Value;
                }

                await proxy.ForwardAsync(method, path, context, ct);

                if (tellOperatorsTabs && context.Response.StatusCode is >= 200 and < 300)
                {
                    await TellOperatorsTabsAsync(context, ct);
                }
            });

        builder.RequirePlatformPermission(permission);

        // Audited where it happens, not here. admin-api records the action against this
        // operator -- the propagation headers are what make that true -- so a record written
        // here as well would double every certificate edit and every suspension in the log.
        builder.AuditExempt(
            "Delegated to admin-api, which records the action against the operator named in the "
            + "propagated actor headers. Recording here too would duplicate every entry.");
    }

    /// <summary>
    /// Read and dismissed are the operator's state, not one tab's: every console they have open
    /// refreshes its bell, as it does when a notification is raised. Never fails the request: a
    /// tab that misses it catches up when it is next shown.
    /// </summary>
    internal static async Task TellOperatorsTabsAsync(HttpContext context, CancellationToken ct)
    {
        if (context.User.FindFirst("sub")?.Value is not { Length: > 0 } subject)
        {
            return;
        }
        try
        {
            var hub = context.RequestServices.GetRequiredService<IHubContext<PlatformHub>>();
            await hub.Clients.Group(PlatformHub.UserGroup(subject))
                .SendAsync("ResourceChanged", new { tag = PlatformResourceTags.Notifications, id = (string?)null }, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // The read is saved; the other consoles catch up on their next fetch.
        }
    }
}
