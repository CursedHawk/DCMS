using System.Security.Claims;
using Dcms.Edge.Auth;
using Dcms.Shared.Data.Platform;
using Microsoft.Extensions.Options;

namespace Dcms.Edge.Protection;

/// <summary>
/// Maintenance mode (ADR 0043): while the platform setting is on, the edge refuses every change
/// (anything but GET, HEAD, OPTIONS) with 503 and the platform's message. Not refused: the
/// platform console, signing in and out, and SuperAdmins anywhere, who are the ones doing the
/// maintenance. Background work runs on; it does not come through here.
/// </summary>
public static class Maintenance
{
    private static readonly string[] SignInPaths = ["/account/", "/connect/", "/.edge/", "/.well-known/", "/realm/"];

    public static bool Refuses(HttpContext http, IPlatformSettings settings, EdgeOptions options)
    {
        if (!settings.Bool(PlatformSettings.MaintenanceEnabled)) return false;
        var method = http.Request.Method;
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method)) return false;
        if (string.Equals(http.Request.Host.Host, options.PlatformHost, StringComparison.OrdinalIgnoreCase)) return false;
        var path = http.Request.Path.Value ?? "";
        if (SignInPaths.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase))) return false;
        return !http.User.HasClaim(EdgePolicies.RoleClaimType, EdgePolicies.SuperAdminRole);
    }

    public static IApplicationBuilder UseMaintenanceMode(this IApplicationBuilder app) => app.Use(async (http, next) =>
    {
        var settings = http.RequestServices.GetRequiredService<IPlatformSettings>();
        if (!Refuses(http, settings, http.RequestServices.GetRequiredService<IOptions<EdgeOptions>>().Value))
        {
            await next(http);
            return;
        }
        http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        http.Response.Headers.RetryAfter = "300";
        await http.Response.WriteAsJsonAsync(new { error = settings.Text(PlatformSettings.MaintenanceMessage), maintenance = true });
    });
}
