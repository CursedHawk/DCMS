using Dcms.PluginSdk.Runtime.Contracts;
using Dcms.Shared.Kernel.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.Routing.Template;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.PluginSdk.Runtime.Versions;

/// <summary>
/// Routes an app pinned to an older major to that build's own routes (ADR 0047). The host's route
/// table holds the current builds only; an older build's instance routes are mapped into a table of
/// their own, with its container, and this middleware swaps the request onto them once routing,
/// authentication, authorization and the tenant are settled.
///
/// <para>Only a route the current build also maps is dispatched: the host's authorization ran on
/// that endpoint, and the older build's own policies run here on top. A route only the older build
/// has is a 404.</para>
/// </summary>
public static class PluginVersionRouting
{
    /// <summary>Place after authorization and the tenant's resolution, before the endpoints.</summary>
    public static IApplicationBuilder UseDcmsPluginVersions(this IApplicationBuilder app) =>
        app.Use(async (http, next) =>
        {
            try
            {
                await DispatchAsync(http, next);
            }
            // A contract this request needed is served by a build that cannot be had: that app's own trouble, said as such.
            catch (PluginVersionUnavailableException ex) when (!http.Response.HasStarted)
            {
                await Unavailable(http, ex);
            }
        });

    private static Task Unavailable(HttpContext http, PluginVersionUnavailableException ex) =>
        Results.Json(new { error = $"This needs {ex.PluginId} {ex.Version}, which is unavailable right now.", code = "plugin_version_unavailable" },
            statusCode: StatusCodes.Status503ServiceUnavailable).ExecuteAsync(http);

    private static async Task DispatchAsync(HttpContext http, RequestDelegate next)
    {
        {
            if (http.GetEndpoint()?.Metadata.GetMetadata<PluginInstanceFilter>() is not { } route
                || http.RequestServices.GetService<PluginVersionHost>() is not { SideBySide: true } versions
                || http.RequestServices.GetRequiredService<ITenantContext>().TenantId is not { } tenantId
                || http.GetRouteValue("slug") is not string slug)
            {
                await next(http);
                return;
            }
            var factory = http.RequestServices.GetRequiredService<PluginContextFactory>();
            var instance = (await factory.EnabledInstancesAsync(tenantId, http.RequestAborted))
                .FirstOrDefault(i => i.PluginId == route.PluginId && string.Equals(i.Slug, slug, StringComparison.Ordinal));
            if (instance is null || versions.RunsCurrent(instance))
            {
                await next(http);
                return;
            }

            PluginVersionRuntime runtime;
            try
            {
                runtime = await versions.ForAsync(instance, http.RequestAborted);
            }
            catch (PluginVersionUnavailableException ex)
            {
                await Unavailable(http, ex);
                return;
            }
            var routes = runtime.Routes(route.Admin, () => Build(runtime, route.Admin));
            if (Match(routes, http) is not var (endpoint, values))
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            if (!await AuthorizedAsync(http, endpoint))
            {
                return;
            }
            http.SetEndpoint(endpoint);
            http.Request.RouteValues = values;
            http.RequestServices = http.RequestServices.GetRequiredService<PluginVersionScopes>().For(runtime);
            await next(http);
        }
    }

    /// <summary>The build's instance routes for one plane, mapped with its own container.</summary>
    internal static IReadOnlyList<RouteEndpoint> Build(PluginVersionRuntime runtime, bool admin)
    {
        var app = new VersionRouteBuilder(runtime.Services!);
        PluginEndpoints.MapPlugin(app, admin ? PluginEndpoints.AdminPrefix : PluginEndpoints.SitePrefix, admin, runtime.Plugin,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        return app.DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().ToList();
    }

    /// <summary>The most specific route matching the request's method and path, with its values; null when none does.</summary>
    internal static (RouteEndpoint Endpoint, RouteValueDictionary Values)? Match(IReadOnlyList<RouteEndpoint> routes, HttpContext http)
    {
        var constraints = http.RequestServices.GetService<IInlineConstraintResolver>();
        foreach (var route in routes.OrderBy(r => RoutePrecedence.ComputeInbound(new RouteTemplate(r.RoutePattern))))
        {
            if (route.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods is { Count: > 0 } methods
                && !methods.Contains(http.Request.Method, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }
            var values = new RouteValueDictionary();
            if (!new TemplateMatcher(new RouteTemplate(route.RoutePattern), new RouteValueDictionary()).TryMatch(http.Request.Path, values)
                || !ConstraintsHold(route.RoutePattern, values, http, constraints))
            {
                continue;
            }
            return (route, values);
        }
        return null;
    }

    private static bool ConstraintsHold(RoutePattern pattern, RouteValueDictionary values, HttpContext http, IInlineConstraintResolver? resolver)
    {
        foreach (var (name, policies) in pattern.ParameterPolicies)
        {
            foreach (var policy in policies)
            {
                var constraint = policy.ParameterPolicy as IRouteConstraint
                                 ?? (policy.Content is { } content ? resolver?.ResolveConstraint(content) : null);
                if (constraint is not null && !constraint.Match(http, null, name, values, RouteDirection.IncomingRequest))
                {
                    return false;
                }
            }
        }
        return true;
    }

    // The host's authorization ran on the current build's endpoint; the older build's policies run too.
    private static async Task<bool> AuthorizedAsync(HttpContext http, Endpoint endpoint)
    {
        var data = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>();
        if (data.Count == 0) return true;
        var provider = http.RequestServices.GetRequiredService<IAuthorizationPolicyProvider>();
        if (await AuthorizationPolicy.CombineAsync(provider, data) is not { } policy) return true;
        var evaluator = http.RequestServices.GetRequiredService<IPolicyEvaluator>();
        var authenticated = await evaluator.AuthenticateAsync(policy, http);
        var result = await evaluator.AuthorizeAsync(policy, authenticated, http, endpoint);
        if (result.Succeeded) return true;
        http.Response.StatusCode = result.Challenged ? StatusCodes.Status401Unauthorized : StatusCodes.Status403Forbidden;
        return false;
    }

    private sealed class VersionRouteBuilder(IServiceProvider services) : IEndpointRouteBuilder
    {
        public IServiceProvider ServiceProvider => services;

        public ICollection<EndpointDataSource> DataSources { get; } = [];

        public IApplicationBuilder CreateApplicationBuilder() => new ApplicationBuilder(services);
    }
}
