using System.Net;
using System.Net.Sockets;
using Dcms.AdminApi.Sites.Git;
using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Kernel.Abstractions;
using Dcms.Shared.Security;
using Dcms.Shared.Security.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// ADR 0044 GC4.7: copies of the workspace's repositories kept at GitHub, GitLab or any git host,
/// as Forgejo push mirrors: pushed on every commit and on a schedule. The remote's token goes to
/// Forgejo, which keeps it; DCMS stores nothing and never shows it again. Only the workspace's own
/// repositories (its git organisation) can be mirrored.
/// </summary>
public static partial class ConfigMirrorEndpoints
{
    [System.Text.RegularExpressions.GeneratedRegex(@"^(\d{1,3}h)?(\d{1,4}m)?(\d{1,5}s)?$")]
    private static partial System.Text.RegularExpressions.Regex Interval();

    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z0-9._-]{1,100}$")]
    private static partial System.Text.RegularExpressions.Regex RepositoryName();

    public static IEndpointRouteBuilder MapConfigMirrorEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/admin/config/mirrors", async (
            string? repo, ITenantContext tenant, TenancyDbContext db, ForgejoClient forgejo, CancellationToken ct) =>
        {
            if (await RepoAsync(tenant, db, repo, ct) is not var (owner, name)) return Results.NotFound();
            var mirrors = await forgejo.ListPushMirrorsAsync(owner, name, ct);
            return Results.Ok(mirrors.Select(m => new
            {
                name = m.RemoteName, address = WithoutCredentials(m.RemoteAddress), lastUpdate = m.LastUpdate, lastError = m.LastError, interval = m.Interval,
            }));
        }).RequirePermission(PlatformPermissions.EnvironmentsManage)
          .Cli("config.mirrors", "Where the configuration repository (or ?repo= another of the workspace's) is mirrored, and how the last push went.", CliRisk.Read, crossEnvironment: true);

        app.MapPost("/api/admin/config/mirrors", async (
            MirrorRequest body, ITenantContext tenant, TenancyDbContext db, ForgejoClient forgejo, AuditScope audit, CancellationToken ct) =>
        {
            if (await RepoAsync(tenant, db, body.Repo, ct) is not var (owner, name)) return Results.NotFound();
            if ((Refused(body.Address) ?? await ResolvesPrivateAsync(body.Address, ct)) is { } why) return Results.BadRequest(new { error = why });
            var interval = body.Interval is { Length: > 0 } i ? i : "8h0m0s";
            if (!Interval().IsMatch(interval))
            {
                return Results.BadRequest(new { error = "The interval is like 8h0m0s." });
            }
            audit.Declared?.For("repository", null, $"{owner}/{name}").With("mirror", body.Address);
            var mirror = await forgejo.AddPushMirrorAsync(owner, name, body.Address, body.Username, body.Token, interval, ct);
            return Results.Ok(new { name = mirror?.RemoteName, address = WithoutCredentials(mirror?.RemoteAddress) });
        }).RequirePermission(PlatformPermissions.EnvironmentsManage).WithAudit(AuditActions.ConfigMirrorAdded, "repository")
          .Cli("config.add-mirror", "Mirrors the configuration repository (or another of the workspace's) to an https git remote; the token is kept by the git server, never shown again.", CliRisk.Dangerous, humanOnly: true, crossEnvironment: true);

        app.MapDelete("/api/admin/config/mirrors/{mirror}", async (
            string mirror, string? repo, ITenantContext tenant, TenancyDbContext db, ForgejoClient forgejo, AuditScope audit, CancellationToken ct) =>
        {
            if (await RepoAsync(tenant, db, repo, ct) is not var (owner, name)) return Results.NotFound();
            audit.Declared?.For("repository", null, $"{owner}/{name}").With("mirror", mirror);
            return await forgejo.DeletePushMirrorAsync(owner, name, mirror, ct) ? Results.NoContent() : Results.NotFound();
        }).RequirePermission(PlatformPermissions.EnvironmentsManage).WithAudit(AuditActions.ConfigMirrorRemoved, "repository")
          .Cli("config.remove-mirror", "Stops mirroring a repository to that remote.", CliRisk.Dangerous, crossEnvironment: true);

        app.MapPost("/api/admin/config/mirrors/sync", async (
            string? repo, ITenantContext tenant, TenancyDbContext db, ForgejoClient forgejo, CancellationToken ct) =>
        {
            if (await RepoAsync(tenant, db, repo, ct) is not var (owner, name)) return Results.NotFound();
            await forgejo.SyncPushMirrorsAsync(owner, name, ct);
            return Results.Accepted();
        }).RequirePermission(PlatformPermissions.EnvironmentsManage)
          .AuditExempt("Pushes what the repository already holds to remotes already set up; nothing changes.")
          .Cli("config.sync-mirrors", "Pushes the repository's mirrors now.", CliRisk.Safe, crossEnvironment: true);

        return app;
    }

    /// <summary>The configuration repository, or another repository of the workspace's own git organisation.</summary>
    private static async Task<(string Owner, string Name)?> RepoAsync(ITenantContext tenant, TenancyDbContext db, string? repo, CancellationToken ct)
    {
        if (tenant.TenantId is not { } tenantId) return null;
        string? config;
        using (RlsScope.Tenant(tenantId))
        {
            config = await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId.ToString()).Select(t => t.ConfigRepoFullName).FirstOrDefaultAsync(ct);
        }
        if (config is null) return null;
        var org = config[..config.IndexOf('/')];
        var full = string.IsNullOrEmpty(repo) ? config : repo;
        var slash = full.IndexOf('/');
        if (slash <= 0 || full[..slash] != org || full[(slash + 1)..] is not { Length: > 0 } name
            || name is "." or ".." || !RepositoryName().IsMatch(name))
        {
            return null;
        }
        return (org, name);
    }

    /// <summary>
    /// An https remote on the internet, without credentials in it: never this platform's own network.
    /// shortcut: names are checked when the mirror is added (here, and by Forgejo with
    /// migrations.ALLOW_LOCALNETWORKS off), not at each push -- a name re-pointed afterwards at an
    /// internal address is not caught; an egress firewall on Forgejo closes that, before prod.
    /// </summary>
    internal static string? Refused(string? address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return "The mirror is an https:// address.";
        if (!string.IsNullOrEmpty(uri.UserInfo)) return "Give the username and token separately, not in the address.";
        var host = uri.IdnHost;
        if (host.EndsWith('.')) return "Write the host without a trailing dot.";
        if (host is "localhost" || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) || !host.Contains('.'))
            return "The mirror must be on the internet.";
        if (IPAddress.TryParse(host, out var ip) && (IPAddress.IsLoopback(ip) || Private(ip)))
            return "The mirror must be on the internet.";
        return null;
    }

    /// <summary>A name that resolves, now, to any address this platform's network could reach is refused.</summary>
    private static async Task<string?> ResolvesPrivateAsync(string address, CancellationToken ct)
    {
        var host = new Uri(address).IdnHost;
        if (IPAddress.TryParse(host, out _)) return null;
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, ct);
            return addresses.Length == 0 || addresses.Any(a => IPAddress.IsLoopback(a) || Private(a)) ? "The mirror must be on the internet." : null;
        }
        catch (SocketException)
        {
            return "That host does not resolve.";
        }
    }

    private static bool Private(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetworkV6) return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal || ip.Equals(IPAddress.IPv6Any);
        var b = ip.GetAddressBytes();
        return b[0] is 10 or 127 or 0 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127);
    }

    private static string? WithoutCredentials(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.UserInfo.Length > 0
            ? new UriBuilder(uri) { UserName = "", Password = "" }.Uri.ToString() : address;

    private sealed record MirrorRequest(string Address, string? Username, string? Token, string? Repo, string? Interval);
}
