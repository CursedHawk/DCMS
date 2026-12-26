using System.Diagnostics;
using Dcms.Edge.Access;
using Dcms.Edge.Certificates;
using Dcms.Shared.Hosting;
using Dcms.Shared.Telemetry;
using Microsoft.Extensions.Options;

namespace Dcms.Edge;

/// <summary>
/// The plain-HTTP half of the edge: what happens on port 80 once the edge owns it.
/// </summary>
public static class EdgeHttpPlane
{
    /// <summary>
    /// Refuses every inbound request whose path is under <c>/internal</c> (SEC-03).
    ///
    /// <para>site-host maps <c>/internal/tls-allowed</c> and <c>/internal/tls-hostnames</c> for
    /// the edge's certificate machinery to call, and calls them "internal only". They are not:
    /// the tenant-sites catch-all (Order 100, no host filter) forwards every path on every
    /// unmatched host to site-host, so <c>curl -H 'Host: anything' https://&lt;edge&gt;/internal/tls-hostnames</c>
    /// would return the platform's whole list of verified customer domains, and
    /// <c>/internal/tls-allowed?domain=</c> is a membership oracle.</para>
    ///
    /// <para>This runs ahead of the proxy and short-circuits before any route matches. It is safe
    /// because the edge's OWN calls to those endpoints do not pass through here: <see
    /// cref="Certificates.TlsAllowList"/> reaches site-host directly on its cluster address
    /// (<c>http://site-host:8080/internal/...</c>), never by looping back through the edge's
    /// public listener. Nothing legitimate is served under <c>/internal</c> on the public plane
    /// — Forgejo's own internal API lives under the distinct <c>/api/internal</c> prefix, which
    /// <see cref="Microsoft.AspNetCore.Http.PathString.StartsWithSegments(PathString)"/> does not
    /// match here.</para>
    /// </summary>
    public static IApplicationBuilder UseInternalPathGuard(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/internal"))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await next();
        });

    /// <summary>
    /// Answers the edge's own <c>/health</c> and <c>/health/live</c> only to a caller inside the
    /// container: the compose healthcheck, which curls <c>localhost:8080</c>. Every public host
    /// otherwise reaches them, unthrottled (the limiter exempts <c>/health</c>), and each request
    /// runs the Postgres, Redis and NATS checks. The edge reads no forwarded headers, so the
    /// address is the real TCP peer. Only those two paths: <c>/health/anything-else</c> is a
    /// tenant's page and still reaches site-host.
    /// </summary>
    public static IApplicationBuilder UseLoopbackHealthOnly(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (IsHealthProbe(context.Request.Path) && !IsLoopback(context.Connection.RemoteIpAddress))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await next();
        });

    // The two routes MapDcmsDefaultEndpoints maps; routing also matches them with one trailing slash.
    private static bool IsHealthProbe(PathString path)
    {
        var value = path.Value ?? string.Empty;
        if (value.Length > 1 && value.EndsWith('/'))
        {
            value = value[..^1];
        }
        return value.Equals("/health", StringComparison.OrdinalIgnoreCase)
               || value.Equals("/health/live", StringComparison.OrdinalIgnoreCase);
    }

    // Kestrel on http://+:8080 reports an IPv4 peer as an IPv4-mapped IPv6 address.
    private static bool IsLoopback(System.Net.IPAddress? address) =>
        address is not null
        && System.Net.IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    /// <summary>
    /// Redirects HTTP to HTTPS, with two exemptions that both matter.
    ///
    /// <para><b>The ACME challenge is not redirected.</b> RFC 8555's HTTP-01 validation is
    /// performed over plain HTTP by definition — a certificate authority checking whether we
    /// control a name cannot be asked to trust the certificate for that name first. Redirecting
    /// it makes issuance fail for every new domain, and the CA's error says nothing about a
    /// redirect.</para>
    ///
    /// <para><b>Health probes are not redirected.</b> The compose healthcheck reaches
    /// <c>/health</c> over HTTP on the container's own port; a 308 there reads as an unhealthy
    /// container, and a deploy would roll the edge back for being healthy.</para>
    ///
    /// <para>308 rather than 301: it preserves the method and body, so a POST that arrived on
    /// HTTP is retried as a POST. 301 turns it into a GET and the request is silently lost.</para>
    /// </summary>
    public static IApplicationBuilder UseEdgeHttpsRedirection(this IApplicationBuilder app)
    {
        var certificates = app.ApplicationServices.GetRequiredService<IOptions<CertificateOptions>>().Value;
        if (!certificates.TlsEnabled)
        {
            // Nothing to redirect to. With TLS off the edge is reached over plain HTTP -- in
            // dev, or behind something else -- and every request would bounce forever.
            return app;
        }

        var httpPort = certificates.HttpPort;
        var publicHttpsPort = certificates.PublicHttpsPort;

        return app.Use(async (context, next) =>
        {
            var isPlainHttpPort = context.Connection.LocalPort == httpPort && !context.Request.IsHttps;
            var isExempt = context.Request.Path.StartsWithSegments("/.well-known/acme-challenge")
                           || context.Request.Path.StartsWithSegments("/health");

            if (!isPlainHttpPort || isExempt)
            {
                await next();
                return;
            }

            // The PUBLIC port, not the listener's. The container listens on an unprivileged
            // port and Docker publishes 443 to it, so the listener number is the one thing that
            // must not appear here — a browser sent to https://host:8443/ arrives where nothing
            // is published, and it looks like the site is down.
            var port = publicHttpsPort == 443 ? string.Empty : $":{publicHttpsPort}";
            context.Response.Redirect(
                $"https://{context.Request.Host.Host}{port}{context.Request.Path}{context.Request.QueryString}",
                permanent: true, preserveMethod: true);
        });
    }

    /// <summary>
    /// Adds HSTS to HTTPS responses when a max-age is configured.
    ///
    /// <para>Off unless asked for. HSTS is a promise a browser remembers for as long as it says,
    /// on a domain the tenant owns and we merely serve — and undoing it takes as long as the
    /// max-age, during which their site is unreachable over plain HTTP no matter what they do.
    /// Making that commitment on a tenant's behalf by default is not ours to make; Phase 5 turns
    /// it into a per-domain setting they choose.</para>
    /// </summary>
    public static IApplicationBuilder UseEdgeHsts(this IApplicationBuilder app)
    {
        var maxAge = app.ApplicationServices.GetRequiredService<IOptions<CertificateOptions>>().Value.HstsMaxAgeSeconds;
        if (maxAge <= 0)
        {
            return app;
        }

        return app.Use(async (context, next) =>
        {
            if (context.Request.IsHttps)
            {
                context.Response.Headers.StrictTransportSecurity = $"max-age={maxAge}";
            }
            await next();
        });
    }

    /// <summary>
    /// Records every request the edge serves: a counter by host and status class, a counter by
    /// country, and one access log line with the client's address (kept 30 days, see
    /// <see cref="DcmsHostingExtensions.AccessLogCategory"/>).
    ///
    /// <para>Deliberately its own counter rather than a lift of ASP.NET's
    /// <c>http.server.request.duration</c>: that one carries no hostname, and on the public edge
    /// "which site is being hit" is the first question anyone asks. See
    /// <see cref="DcmsMetrics.EdgeRequest"/> for why the hostname label is an accepted cost.</para>
    ///
    /// <para>The container's own healthcheck is not traffic and is left out. The query string is
    /// never logged: it is where sign-in codes, tickets and reset tokens travel.</para>
    /// </summary>
    public static IApplicationBuilder UseEdgeAccessLog(this IApplicationBuilder app)
    {
        var services = app.ApplicationServices;
        var metrics = services.GetRequiredService<DcmsMetrics>();
        var geo = services.GetRequiredService<GeoIpLookup>();
        var log = services.GetRequiredService<ILoggerFactory>().CreateLogger(DcmsHostingExtensions.AccessLogCategory);
        var platformHosts = services.GetRequiredService<IOptions<EdgeOptions>>().Value.PlatformHostnames
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return app.Use(async (context, next) =>
        {
            var address = context.Connection.RemoteIpAddress;
            var path = context.Request.Path;
            if (IsHealthProbe(path) && IsLoopback(address))
            {
                await next();
                return;
            }

            var started = Stopwatch.GetTimestamp();
            var completed = false;
            try
            {
                await next();
                completed = true;
            }
            finally
            {
                // An exception on its way out has not set a status yet: 499 for a client that hung up.
                var status = completed || context.Response.HasStarted ? context.Response.StatusCode
                    : context.RequestAborted.IsCancellationRequested ? StatusCodes.Status499ClientClosedRequest
                    : StatusCodes.Status500InternalServerError;
                var host = CertificateStore.Normalize(context.Request.Host.Host);
                var surface = platformHosts.Contains(host) ? "platform" : "site";
                var origin = geo.Find(address);

                // Every bare address and made-up number a scanner sends as its Host is one series.
                metrics.EdgeRequest(Uri.CheckHostName(host) == UriHostNameType.Dns ? host : "other", $"{status / 100}xx");
                metrics.EdgeVisit(origin.Country, surface);
                log.LogInformation(
                    "{Method} {Host}{Path} {Status} {DurationMs}ms from {ClientIp} {Country} {Network} {Surface} {UserAgent}",
                    context.Request.Method, Truncate(host, 253), Truncate(path.Value, 512), status,
                    (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    (address?.IsIPv4MappedToIPv6 == true ? address.MapToIPv4() : address)?.ToString() ?? "unknown",
                    origin.Country, origin.Network, surface,
                    Truncate(context.Request.Headers.UserAgent.ToString(), 256));
            }
        });
    }

    private static string Truncate(string? value, int length) =>
        value is null ? string.Empty : value.Length <= length ? value : value[..length];
}
