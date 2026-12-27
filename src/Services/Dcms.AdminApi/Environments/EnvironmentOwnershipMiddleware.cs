using Dcms.PluginSdk.Abstractions;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Data.UserAuth;
using Dcms.Shared.Kernel.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// Refuses a direct change to configuration an environment leaves to deployments (ADR 0026):
/// a write to a route marked <see cref="EnvironmentManagedMetadata"/> whose kind — or the one item
/// it touches — is <see cref="EnvironmentOwnership.Managed"/> here answers
/// <c>409 environment_managed</c>. Deployments write through the kinds in a job, not through these
/// routes, so they are never stopped by it.
///
/// <para>The item is named the way the kind exports it; a route that creates one answers to the
/// policy of the name its body gives, or the kind's when it gives none.</para>
/// </summary>
public sealed class EnvironmentOwnershipMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext http, ITenantContext tenant)
    {
        if (HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method)
            || !tenant.HasEnvironments || tenant.TenantId is not { } tenantId
            || http.GetEndpoint()?.Metadata.GetMetadata<EnvironmentManagedMetadata>() is not { } managed)
        {
            await next(http);
            return;
        }

        // rls: request tenant and environment -- every query below names the tenant, and the
        // environment filter keeps it to the request's environment (ADR 0028).
        var services = http.RequestServices;
        var tenancy = services.GetRequiredService<TenancyDbContext>();
        var environmentId = tenant.EnvironmentId ?? tenantId;
        var kinds = EnvironmentPolicies.KindsFor(managed.Kind);
        var policies = await tenancy.EnvironmentPolicies.AsNoTracking()
            .Where(p => p.TenantId == tenantId && p.EnvironmentId == environmentId && kinds.Contains(p.Kind))
            .ToListAsync(http.RequestAborted);
        if (policies.Count == 0)
        {
            await next(http);
            return;
        }
        // The item as it is, and as the request would name it: renaming an item of one's own onto
        // the name of one the pipeline owns, or creating one under that name, is refused as well.
        var key = await KeyAsync(managed.Kind, http, tenantId, services);
        var (renamed, ambiguous) = managed.Kind == "content-order" || (managed.Kind == "content" && key is null)
            ? await ContentKeyAsync(managed.Kind, http, tenantId, services)
            : await BodyKeyAsync(managed.Kind, http);
        if (ambiguous)
        {
            // Which of the duplicates a handler binds is its serializer's business; checking one
            // and writing another would walk round the policy.
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            await http.Response.WriteAsJsonAsync(new { error = "The request is not readable as UTF-8 JSON, or names the item more than once." }, http.RequestAborted);
            return;
        }
        // A new item (no key yet) is judged by the name it is given: an item exception covers creating it.
        if (EnvironmentMigrator.Ownership(policies, managed.Kind, key ?? renamed ?? "") != EnvironmentOwnership.Managed
            && (renamed is null || EnvironmentMigrator.Ownership(policies, managed.Kind, renamed) != EnvironmentOwnership.Managed))
        {
            await next(http);
            return;
        }

        await EnvironmentManagedRefusal.Refusal(await EnvironmentManagedRefusal.RefusalBodyAsync(services, tenantId, environmentId, managed.Kind, http.RequestAborted)).ExecuteAsync(http);
    }


    /// <summary>
    /// The key a request body gives the item (a role's new name, a new app's slug), when it can;
    /// ambiguous when the body names it more than once, in any casing.
    /// </summary>
    private static async Task<(string? Key, bool Ambiguous)> BodyKeyAsync(string kind, HttpContext http)
    {
        var property = kind switch
        {
            "roles" => "name",
            "plugins" => "slug",
            "user-auth" => "key",
            _ => null,
        };
        if (property is null || http.Request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true) return (null, false);
        if (http.Request.ContentLength == 0) return (null, false);
        if (OtherEncoding(http)) return (null, true);
        http.Request.EnableBuffering();
        try
        {
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return (null, false);
            var matches = doc.RootElement.EnumerateObject()
                .Where(p => p.Name.Equals(property, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count > 1) return (null, true);
            var value = matches.FirstOrDefault().Value;
            var text = value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString()?.Trim() : null;
            return (text is null ? null : kind == "user-auth" ? $"role:{text}" : text, false);
        }
        catch (System.Text.Json.JsonException)
        {
            return (null, true); // unread here is unchecked, whatever the handler makes of it
        }
        finally
        {
            http.Request.Body.Position = 0;
        }
    }

    /// <summary>The handler decodes the body by its charset; this reads UTF-8, so nothing else is let past it.</summary>
    private static bool OtherEncoding(HttpContext http) =>
        http.Request.GetTypedHeaders().ContentType?.Charset is { HasValue: true, Length: > 0 } charset
        && !charset.Value!.Trim('"').Equals("utf-8", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A new content item's key, <c>{app}/{type}/{slug}</c>, from the body that creates it:
    /// <c>pluginInstanceId</c>, <c>contentType</c> and <c>slug</c>; or the collection a new order is
    /// for, <c>{app}/{type}</c>, from its <c>instanceId</c> and <c>contentType</c>.
    /// </summary>
    private static async Task<(string? Key, bool Ambiguous)> ContentKeyAsync(string kind, HttpContext http, Guid tenantId, IServiceProvider services)
    {
        if (http.Request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true) return (null, false);
        if (http.Request.ContentLength == 0) return (null, false);
        if (OtherEncoding(http)) return (null, true);
        http.Request.EnableBuffering();
        try
        {
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return (null, false);
            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            var (instanceName, slugName) = kind == "content" ? ("pluginInstanceId", "slug") : ("instanceId", null);
            foreach (var name in new[] { instanceName, "contentType", slugName }.OfType<string>())
            {
                var matches = doc.RootElement.EnumerateObject().Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
                if (matches.Count > 1) return (null, true);
                values[name] = matches.FirstOrDefault().Value.ValueKind == System.Text.Json.JsonValueKind.String ? matches[0].Value.GetString() : null;
            }
            var slug = slugName is null ? null : values[slugName];
            if (!Guid.TryParse(values[instanceName], out var instanceId) || values["contentType"] is not { } type || (slugName is not null && slug is null))
            {
                return (null, false);
            }
            var app = await services.GetRequiredService<CmsDbContext>().PluginInstances.AsNoTracking()
                .Where(p => p.TenantId == tenantId && p.Id == instanceId).Select(p => p.Slug).FirstOrDefaultAsync(http.RequestAborted);
            return (app is null ? null : slug is null ? $"{app}/{type}" : $"{app}/{type}/{slug}", false);
        }
        catch (System.Text.Json.JsonException)
        {
            return (null, true);
        }
        finally
        {
            http.Request.Body.Position = 0;
        }
    }

    /// <summary>The item a route touches, keyed as its kind exports it; null for a new one.</summary>
    private static async Task<string?> KeyAsync(string kind, HttpContext http, Guid tenantId, IServiceProvider services)
    {
        var values = http.Request.RouteValues;
        Guid? Id(string name) => Guid.TryParse(values[name]?.ToString(), out var id) ? id : null;
        var ct = http.RequestAborted;
        switch (kind)
        {
            case "roles" when Id("id") is { } roleId:
                return await services.GetRequiredService<TenancyDbContext>().TenantRoles.AsNoTracking()
                    .Where(r => r.TenantId == tenantId && r.Id == roleId).Select(r => r.Name).FirstOrDefaultAsync(ct);
            case "plugins" when Id("id") is { } instanceId:
                return await services.GetRequiredService<CmsDbContext>().PluginInstances.AsNoTracking()
                    .Where(p => p.TenantId == tenantId && p.Id == instanceId).Select(p => p.Slug).FirstOrDefaultAsync(ct);
            case "api-connections" or "dynamic-apps":
                return values["slug"]?.ToString();
            case "sites" when Id("id") is { } siteId:
                var site = await services.GetRequiredService<SitesDbContext>().Sites.AsNoTracking()
                    .FirstOrDefaultAsync(s => s.TenantId == tenantId && s.Id == siteId, ct);
                return site?.KeyAcrossEnvironments;
            case "content" when Id("id") is { } itemId:
                var cms = services.GetRequiredService<CmsDbContext>();
                return await (from c in cms.ContentItems.AsNoTracking()
                              join p in cms.PluginInstances.AsNoTracking() on c.PluginInstanceId equals p.Id
                              where c.Id == itemId && p.TenantId == tenantId
                              select p.Slug + "/" + c.ContentType + "/" + c.Slug).FirstOrDefaultAsync(ct);
            case "user-auth" when Id("roleId") is { } userRoleId:
                var roleKey = await services.GetRequiredService<UserAuthDbContext>().Roles.AsNoTracking()
                    .Where(r => r.TenantId == tenantId && r.Id == userRoleId).Select(r => r.Key).FirstOrDefaultAsync(ct);
                return roleKey is null ? null : $"role:{roleKey}";
            case "user-auth" when Id("instanceId") is { } appId:
                var slug = await services.GetRequiredService<CmsDbContext>().PluginInstances.AsNoTracking()
                    .Where(p => p.TenantId == tenantId && p.Id == appId).Select(p => p.Slug).FirstOrDefaultAsync(ct);
                return slug is null ? null : $"api:{slug}";
            default:
                return null;
        }
    }
}
