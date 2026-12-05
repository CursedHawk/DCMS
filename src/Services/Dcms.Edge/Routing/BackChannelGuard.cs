using Microsoft.Extensions.Options;

namespace Dcms.Edge.Routing;

/// <summary>
/// Refuses, on three of the platform's own hosts, the paths that only services on the compose
/// network call:
///
/// <list type="bullet">
/// <item>admin host, <c>/api/internal</c>: admin-api's two webhooks (Forgejo's push, Grafana's
/// alerts) and the service-token routes content-api calls. Forgejo, Grafana and content-api all
/// reach admin-api at its compose address.</item>
/// <item>git host, <c>/api/internal</c>: Forgejo's own hook API, which Forgejo calls on itself.</item>
/// <item>auth host, <c>/edge</c>, <c>/api/realm-directory</c> and <c>/api/realms</c>: identity's
/// answers to the edge, content-api and admin-api, each of which calls identity at its compose
/// address.</item>
/// </list>
///
/// <para>Host-scoped, unlike <see cref="EdgeHttpPlane.UseInternalPathGuard"/>: on a tenant's domain
/// <c>/api/internal/…</c> is the API of a plugin instance the tenant may have named "internal", and
/// it keeps reaching content-api.</para>
/// </summary>
public static class BackChannelGuard
{
    public static IApplicationBuilder UseBackChannelGuard(this IApplicationBuilder app)
    {
        var rules = Rules(app.ApplicationServices.GetRequiredService<IOptions<EdgeOptions>>().Value);
        return app.Use(async (context, next) =>
        {
            if (IsRefused(rules, context.Request))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await next();
        });
    }

    internal static (string Host, PathString Prefix)[] Rules(EdgeOptions options) =>
    [
        (options.AdminHost, new PathString("/api/internal")),
        (options.GitHost, new PathString("/api/internal")),
        (options.AuthHost, new PathString("/edge")),
        (options.AuthHost, new PathString("/api/realm-directory")),
        (options.AuthHost, new PathString("/api/realms")),
    ];

    // A trailing dot names the same host; the path compares as ASP.NET routing does, ignoring case.
    internal static bool IsRefused((string Host, PathString Prefix)[] rules, HttpRequest request)
    {
        var host = request.Host.Host.TrimEnd('.');
        return rules.Any(rule => !string.IsNullOrWhiteSpace(rule.Host)
                                 && string.Equals(host, rule.Host, StringComparison.OrdinalIgnoreCase)
                                 && request.Path.StartsWithSegments(rule.Prefix, StringComparison.OrdinalIgnoreCase));
    }
}
