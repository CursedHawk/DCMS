using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Runtime.Contracts;
using Dcms.PluginSdk.Abstractions.Contracts;
using Dcms.Shared.Kernel.Abstractions;
using Dcms.Shared.Audit.Http;
using Dcms.Shared.Audit;
using Dcms.Shared.Data.UserAuth;
using Microsoft.AspNetCore.Authorization;
using Dcms.Shared.Security.Authorization;
using Dcms.Shared.Security;
using Dcms.Shared.Security.Agents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.PluginSdk.Runtime;

/// <summary>
/// Mounts plugins' bespoke routes. Each plugin gets its own route group under
/// <c>{prefix}/{slug}</c> guarded by <see cref="PluginInstanceFilter"/>, so a handler only runs
/// for an enabled instance of its own plugin and always finds an <see cref="IPluginContext"/>.
///
/// <para>Two plugins mapping the same method and pattern would make routing ambiguous at
/// request time; that is refused at startup instead.</para>
/// </summary>
public static class PluginEndpoints
{
    /// <summary>Site plane (content-api): <c>/api/{slug}/...</c>.</summary>
    public static IEndpointRouteBuilder MapDcmsPluginSiteEndpoints(this IEndpointRouteBuilder app) =>
        Map(app, SitePrefix, admin: false);

    internal const string SitePrefix = "/api/{slug}";
    internal const string AdminPrefix = "/api/admin/plugins/{slug}";

    /// <summary>Admin plane (admin-api): <c>/api/admin/plugins/{slug}/...</c>.</summary>
    /// <remarks>Returns the enclosing group so the host can add its member authentication.</remarks>
    public static RouteGroupBuilder MapDcmsPluginAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var root = app.MapGroup(AdminPrefix);
        Map(root, string.Empty, admin: true);
        return root;
    }

    /// <summary>
    /// Every plugin's <see cref="IPluginRequestGate"/>, in registration order. Place after
    /// authentication: a gate sees the request's tenant, user and routed endpoint.
    /// </summary>
    public static IApplicationBuilder UseDcmsPluginGates(this IApplicationBuilder app)
    {
        foreach (var gate in app.ApplicationServices.GetServices<IPluginRequestGate>())
        {
            app.Use(next => http => gate.InvokeAsync(http, next));
        }
        return app.Use(RefuseUncheckedAsync);
    }

    /// <summary>
    /// An instance the tenant restricted to its site users (<see cref="ApiRule"/>) answers no one when
    /// no gate checked the request: with the plugin that checks it switched off (<c>Plugins:Disabled</c>)
    /// it would otherwise answer everyone.
    /// </summary>
    private static async Task RefuseUncheckedAsync(HttpContext http, RequestDelegate next)
    {
        if (!http.Items.ContainsKey(ApiRuleVisibility.ReadableItem)
            && http.GetEndpoint() is RouteEndpoint { RoutePattern.RawText: { } pattern }
            && pattern.StartsWith(SitePrefix, StringComparison.OrdinalIgnoreCase)
            && http.GetRouteValue("slug") is string slug
            && http.RequestServices.GetRequiredService<ITenantContext>().TenantId is { } tenantId
            && http.RequestServices.GetService<UserAuthDbContext>() is { } db
            && await ApiRuleVisibility.RulesAsync(db, http.RequestServices.GetRequiredService<IMemoryCache>(), tenantId, http.RequestAborted)
                is { Count: > 0 } rules
            && (await http.RequestServices.GetRequiredService<PluginContextFactory>().EnabledInstancesAsync(tenantId, http.RequestAborted))
                .Any(i => rules.ContainsKey(i.InstanceId)
                          && (i.Slug == slug || string.Equals(i.InstanceId.ToString(), slug, StringComparison.OrdinalIgnoreCase))))
        {
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        await next(http);
    }

    /// <summary>
    /// Refuses a plugin instance route whose <c>{slug}</c> names no enabled instance of that plugin
    /// before the endpoint runs. <see cref="PluginInstanceFilter"/> makes the same refusal, but an
    /// endpoint filter runs only after parameter binding has read and parsed the body (JSON, or a
    /// multipart form), so without this every plugin's body parsing is reachable on every tenant
    /// domain whether or not the tenant enabled the plugin. Place after tenant and environment
    /// resolution.
    /// </summary>
    public static IApplicationBuilder UseDcmsPluginInstanceGate(this IApplicationBuilder app) =>
        app.Use(async (http, next) =>
        {
            if (http.GetEndpoint()?.Metadata.GetMetadata<PluginInstanceFilter>() is { } route
                && !await route.NamesEnabledInstanceAsync(http))
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            // A contract route serves any plugin's instance, by slug or by id.
            if (http.GetEndpoint()?.Metadata.GetMetadata<EnabledInstanceRequired>() is not null
                && !await NamesAnyEnabledInstanceAsync(http))
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await next(http);
        });

    /// <summary>Marks a route of no single plugin whose <c>{slug}</c> must still name an enabled instance.</summary>
    internal sealed class EnabledInstanceRequired;

    private static async Task<bool> NamesAnyEnabledInstanceAsync(HttpContext http) =>
        http.RequestServices.GetRequiredService<ITenantContext>().TenantId is { } tenantId
        && http.GetRouteValue("slug") is string slug
        && (await http.RequestServices.GetRequiredService<PluginContextFactory>().EnabledInstancesAsync(tenantId, http.RequestAborted))
            .Any(i => i.Slug == slug || string.Equals(i.InstanceId.ToString(), slug, StringComparison.OrdinalIgnoreCase));

    /// <summary>Each plugin's <see cref="IPlugin.MapHostEndpoints"/>: routes outside any instance prefix.</summary>
    public static IEndpointRouteBuilder MapDcmsPluginHostEndpoints(this IEndpointRouteBuilder app)
    {
        var registry = app.ServiceProvider.GetRequiredService<PluginRegistry>();
        var host = app.ServiceProvider.GetRequiredService<PluginHost>();
        foreach (var plugin in registry.Plugins)
        {
            // An empty-prefix group, so the plugin's route conventions can be applied and its
            // handlers get a tenant-wide IPluginContext (no instance) like every other plugin code.
            var group = app.MapGroup(string.Empty)
                .AddEndpointFilter(new PluginHostContextFilter(plugin.Manifest.Id))
                .AddEndpointFilter(PluginPermissionConvention.DeclareAudit);
            plugin.MapHostEndpoints(group, host);
            PluginPermissionConvention.Apply(group, plugin.Manifest, hostRoutes: true);
        }
        return app;
    }

    private static IEndpointRouteBuilder Map(IEndpointRouteBuilder app, string prefix, bool admin)
    {
        var registry = app.ServiceProvider.GetRequiredService<PluginRegistry>();
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var plugin in registry.Plugins)
        {
            MapPlugin(app, prefix, admin, plugin, seen);
        }
        return app;
    }

    /// <summary>One plugin build's instance routes under <paramref name="prefix"/>: the host's, or an older build's own table (ADR 0047).</summary>
    internal static void MapPlugin(IEndpointRouteBuilder app, string prefix, bool admin, IPlugin plugin, Dictionary<string, string> seen)
    {
        var pluginId = plugin.Manifest.Id;
        var instanceFilter = new PluginInstanceFilter(pluginId) { Admin = admin };
        var group = app.MapGroup(prefix)
            // Metadata too, for UseDcmsPluginInstanceGate: the same check, ahead of binding.
            .WithMetadata(instanceFilter)
            .AddEndpointFilter(instanceFilter)
            .AddEndpointFilter(PluginPermissionConvention.DeclareAudit);
        var builder = new LiveEndpointBuilder(group, pluginId, seen, allowContentRoutes: !admin);
        if (admin)
        {
            plugin.MapAdminEndpoints(builder);
        }
        else
        {
            plugin.MapEndpoints(builder);
        }
        PluginPermissionConvention.Apply(group, plugin.Manifest, hostRoutes: false);
    }

    private sealed class LiveEndpointBuilder(
        RouteGroupBuilder group, string pluginId, Dictionary<string, string> seen, bool allowContentRoutes)
        : IPluginEndpointBuilder
    {
        // Content routes are recorded by PluginRouteTable and served generically by delivery.
        public void MapContentList(string contentType, Action<ContentQueryOptions>? configure = null) => ContentRoute();

        public void MapContentGetBySlug(string contentType) => ContentRoute();

        public RouteHandlerBuilder MapGet(string pattern, Delegate handler) => Add("GET", pattern, () => group.MapGet(pattern, handler));
        public RouteHandlerBuilder MapPost(string pattern, Delegate handler) => Add("POST", pattern, () => group.MapPost(pattern, handler));
        public RouteHandlerBuilder MapPut(string pattern, Delegate handler) => Add("PUT", pattern, () => group.MapPut(pattern, handler));
        public RouteHandlerBuilder MapDelete(string pattern, Delegate handler) => Add("DELETE", pattern, () => group.MapDelete(pattern, handler));
        public RouteHandlerBuilder MapPatch(string pattern, Delegate handler) => Add("PATCH", pattern, () => group.MapPatch(pattern, handler));

        private RouteHandlerBuilder Add(string method, string pattern, Func<RouteHandlerBuilder> map)
        {
            if (!pattern.StartsWith('/'))
            {
                throw new InvalidOperationException($"Plugin '{pluginId}' route '{pattern}' must start with '/'.");
            }
            var key = $"{method} {pattern.TrimEnd('/')}";
            if (seen.TryGetValue(key, out var owner))
            {
                throw new InvalidOperationException(
                    $"Plugins '{owner}' and '{pluginId}' both map {key}; plugin routes must be unique.");
            }
            seen[key] = pluginId;
            return map().WithTags($"plugin:{pluginId}");
        }

        private void ContentRoute()
        {
            if (!allowContentRoutes)
            {
                throw new InvalidOperationException(
                    $"Plugin '{pluginId}' declares content routes in MapAdminEndpoints; they belong in MapEndpoints.");
            }
        }
    }
}

/// <summary>
/// For a plugin's host routes: when the request carries a workspace, establishes the plugin's
/// tenant-wide <see cref="IPluginContext"/> (no instance) so the handler can reach its contracts
/// — its storage, its events — as anywhere else. A route without a workspace (an OAuth callback)
/// gets none and resolves what it needs itself.
/// </summary>
public sealed class PluginHostContextFilter(string pluginId) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var accessor = http.RequestServices.GetRequiredService<PluginContextAccessor>();
        if (accessor.Current is null && http.RequestServices.GetRequiredService<ITenantContext>().TenantId is { } tenantId)
        {
            var factory = http.RequestServices.GetRequiredService<PluginContextFactory>();
            accessor.Current = await factory.CreateAsync(tenantId, pluginId, null, factory.CurrentActor(), http.RequestAborted);
        }
        return await next(context);
    }
}

/// <summary>
/// Resolves <c>{slug}</c> to an enabled instance of one plugin for the request's tenant and
/// establishes the <see cref="IPluginContext"/> for the handler. Anything else is a 404: a
/// disabled instance, another plugin's slug, and no tenant all look the same from outside.
/// </summary>
public sealed class PluginInstanceFilter(string pluginId) : IEndpointFilter
{
    public string PluginId => pluginId;

    /// <summary>An admin-plane route (<c>/api/admin/plugins/{slug}</c>) rather than a site one.</summary>
    public bool Admin { get; init; }

    /// <summary>
    /// The instance lookup <see cref="InvokeAsync"/> starts with, for
    /// <see cref="PluginEndpoints.UseDcmsPluginInstanceGate"/>: whether the request's tenant has an
    /// enabled instance of this plugin at its <c>{slug}</c>.
    /// </summary>
    public async Task<bool> NamesEnabledInstanceAsync(HttpContext http)
    {
        var tenant = http.RequestServices.GetRequiredService<ITenantContext>();
        if (tenant.TenantId is not { } tenantId || http.GetRouteValue("slug") is not string slug)
        {
            return false;
        }

        var factory = http.RequestServices.GetRequiredService<PluginContextFactory>();
        var enabled = await factory.EnabledInstancesAsync(tenantId, http.RequestAborted);
        return enabled.Any(i => i.PluginId == pluginId && string.Equals(i.Slug, slug, StringComparison.Ordinal));
    }

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var tenant = http.RequestServices.GetRequiredService<ITenantContext>();
        if (tenant.TenantId is not { } tenantId || http.GetRouteValue("slug") is not string slug)
        {
            return Results.NotFound();
        }

        var factory = http.RequestServices.GetRequiredService<PluginContextFactory>();
        var enabled = await factory.EnabledInstancesAsync(tenantId, http.RequestAborted);
        var instance = enabled.FirstOrDefault(i =>
            i.PluginId == pluginId && string.Equals(i.Slug, slug, StringComparison.Ordinal));
        if (instance is null)
        {
            return Results.NotFound();
        }
        // A desktop agent (ADR 0032) reaches an app only where its AI tools are on, as the console's
        // assistant reaches its contract operations only there: one switch for "AI may touch this app".
        if (http.User.IsAgent() && !instance.AiToolsEnabled)
        {
            return Results.Json(new { error = "This app's AI tools are off: agents may not use it.", code = "agent_scope" },
                statusCode: StatusCodes.Status403Forbidden);
        }

        // Plugin permissions are held per instance, so the route's permission is checked here, once
        // the instance is known, rather than by a static policy on the endpoint.
        // (A platform key or another plugin's is the endpoint's static policy: see PluginPermissionConvention.)
        if (http.GetEndpoint()?.Metadata.OfType<PluginPermissionMetadata>().LastOrDefault() is { } required
            && PluginPermissions.TryParse(PluginPermissions.Resolve(pluginId, required.Permission), out var owner, out _, out _)
            && owner == pluginId)
        {
            var key = PluginPermissions.Resolve(pluginId, instance.Slug, required.Permission);
            var authz = http.RequestServices.GetRequiredService<IAuthorizationService>();
            if (!(await authz.AuthorizeAsync(http.User, null, PermissionPolicyProvider.PolicyName(key))).Succeeded)
            {
                return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Forbidden",
                    detail: $"This requires the '{key}' permission.");
            }
        }

        var pluginContext = await factory.CreateAsync(tenantId, pluginId, instance, factory.CurrentActor(), http.RequestAborted);
        http.RequestServices.GetRequiredService<PluginContextAccessor>().Current = pluginContext;
        return await next(context);
    }
}

/// <summary>
/// Turns the SDK's route conventions (<see cref="PluginEndpointConventions"/>) into the platform's
/// own: a required permission becomes the permission gate, a public route a permission
/// exemption, an audit name the audit action <c>plugin.{id}.{action}</c>. Runs as a
/// <c>Finally</c> convention so it sees metadata the plugin added after mapping the route; a
/// permission must be one the plugin or the platform declares.
/// </summary>
internal static class PluginPermissionConvention
{
    /// <summary>
    /// For a route named with <c>AuditAs</c>: opens its audit entry before the handler runs, as
    /// <c>WithAudit</c> does, so the request is recorded under the plugin's name even when the
    /// handler's contract calls record entries of their own.
    /// </summary>
    public static ValueTask<object?> DeclareAudit(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        if (context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<PluginAuditMetadata>() is not null)
        {
            AuditEndpointExtensions.Declare(context.HttpContext);
        }
        return next(context);
    }

    /// <param name="hostRoutes">
    /// Routes outside any instance: their permission is held on any instance of the plugin.
    /// Instance routes are checked by <see cref="PluginInstanceFilter"/> on the instance itself.
    /// </param>
    public static void Apply(IEndpointConventionBuilder group, PluginManifest manifest, bool hostRoutes) =>
        group.Finally(endpoint =>
        {
            if (endpoint.Metadata.OfType<PluginPermissionMetadata>().LastOrDefault() is { } required)
            {
                var key = PluginPermissions.Resolve(manifest.Id, required.Permission);
                if (!PluginRegistry.DeclaresPermission(manifest, key))
                {
                    throw new InvalidOperationException(
                        $"Plugin '{manifest.Id}' route {endpoint.DisplayName} requires '{key}', which neither the plugin nor the platform declares.");
                }
                endpoint.Metadata.Add(new PermissionMetadata(key));
                if (hostRoutes || !PluginPermissions.TryParse(key, out var owner, out _, out _) || owner != manifest.Id)
                {
                    // No instance, or a key that is not the plugin's own (platform or another plugin's):
                    // a static policy, with plugin keys held on any instance.
                    endpoint.Metadata.Add(new AuthorizeAttribute(PluginPermissions.TryParse(key, out _, out _, out _)
                        ? PermissionPolicyProvider.AnyInstancePolicyName(key)
                        : PermissionPolicyProvider.PolicyName(key)));
                }
            }
            if (endpoint.Metadata.OfType<PluginPublicRouteMetadata>().LastOrDefault() is { } open)
            {
                endpoint.Metadata.Add(new PermissionExemptMetadata($"Plugin '{manifest.Id}': {open.Reason}"));
            }
            if (endpoint.Metadata.OfType<PluginAuditMetadata>().LastOrDefault() is { } audit)
            {
                endpoint.Metadata.Add(new AuditMetadata(AuditActions.ForPlugin(manifest.Id, audit.Action), null, AuditCategory.TenantState));
            }
            if (endpoint.Metadata.OfType<PluginAuditExemptMetadata>().LastOrDefault() is { } skip)
            {
                endpoint.Metadata.Add(new AuditExemptMetadata($"Plugin '{manifest.Id}': {skip.Reason}"));
            }
            if (endpoint.Metadata.OfType<PluginCliMetadata>().LastOrDefault() is { } cli)
            {
                endpoint.Metadata.Add(new CliOperationMetadata($"{manifest.Id}.{cli.Name}", cli.Summary, cli.Risk switch
                {
                    OpRisk.Read => CliRisk.Read,
                    OpRisk.Safe => CliRisk.Safe,
                    _ => CliRisk.Dangerous,
                }, cli.HumanOnly, ExternalText: cli.ExternalText));
            }
        });
}
