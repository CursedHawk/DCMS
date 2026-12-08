using Dcms.AdminApi.Environments.Config;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Dcms.Shared.Kernel.Abstractions;
using Dcms.Shared.Security;
using Dcms.Shared.Security.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Environments;

/// <summary>
/// ADR 0044 GC4.3: the configuration repository's branches, as the current environment sees them --
/// whose each is (an environment's own, or anyone's), whether its head passed its check, and whether
/// this environment takes deployments from it.
/// </summary>
public static class ConfigBranchEndpoints
{
    public static IEndpointRouteBuilder MapConfigBranchEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/admin/environments/branches", async (
            ITenantContext tenant, EnvironmentStore environments, TenancyDbContext db, ConfigRepository repository, CancellationToken ct) =>
        {
            if (await environments.CurrentAsync(tenant, ct) is not { } current) return Results.NotFound();
            string? fullName;
            using (RlsScope.Tenant(current.TenantId))
            {
                fullName = await db.Tenants.AsNoTracking().Where(t => t.Id == current.TenantId.ToString()).Select(t => t.ConfigRepoFullName).FirstOrDefaultAsync(ct);
            }
            if (fullName is null || !repository.Enabled) return Results.Ok(Array.Empty<object>());
            var all = await environments.ListAsync(current.TenantId, ct);
            await using var git = repository.Open(fullName);
            var items = new List<object>();
            foreach (var (name, head) in (await git.ListRefsAsync("heads", ct)).OrderBy(b => b.Key, StringComparer.Ordinal))
            {
                var owner = all.FirstOrDefault(e => e.HeadCommit is not null && e.BranchName == name);
                items.Add(new
                {
                    name, head,
                    environment = owner?.Name,
                    check = owner is null ? await repository.CheckAsync(fullName, head, ct) : null,
                    deploysHere = owner is null && BranchPatterns.Matches(current.BranchSources, name),
                    autoDeploys = BranchPatterns.Matches(current.AutoDeployFrom, owner?.Name ?? name),
                });
            }
            return Results.Ok(items);
        }).RequirePermission(PlatformPermissions.EnvironmentsPromote)
          .Cli("environments.branches", "The configuration repository's branches: whose each is, whether its head passed its check, and whether this environment deploys from it.", CliRisk.Read, crossEnvironment: true);

        return app;
    }
}
