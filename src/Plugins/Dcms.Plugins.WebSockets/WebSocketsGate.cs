using Dcms.Plugins.WebSockets.Api;
using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Runtime.Contracts;
using Dcms.Shared.Kernel.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.Plugins.WebSockets;

/// <summary>
/// Answers 404 at <c>/hub/ws</c> when <c>instance</c> names nothing enabled that the hub serves.
/// <see cref="WebSocketsHub.OnConnectedAsync"/> refuses the same requests, but only once the
/// WebSocket is open and the SignalR handshake is read, on every tenant domain and uncounted by
/// content-api's rate limiter, which leaves /hub out. What the hub checks beyond this stays there.
/// </summary>
public sealed class WebSocketsGate(IEnumerable<WebSocketChannelSet> sets) : IPluginRequestGate
{
    public async Task InvokeAsync(HttpContext http, RequestDelegate next)
    {
        if (http.Request.Path.StartsWithSegments(WebSocketsPlugin.HubPath) && !await ServesAsync(http))
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        await next(http);
    }

    private async Task<bool> ServesAsync(HttpContext http)
    {
        var slug = http.Request.Query["instance"].ToString();
        return http.RequestServices.GetRequiredService<ITenantContext>().TenantId is { } tenantId
            && (await http.RequestServices.GetRequiredService<PluginContextFactory>().EnabledInstancesAsync(tenantId, http.RequestAborted))
                .Any(i => i.Slug == slug && Channels.Serves(i, sets));
    }
}
