using System.Reflection;
using Dcms.PluginSdk.Abstractions;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Cms;
using Dcms.Shared.Data.Platform;
using Dcms.Shared.Data.Rls;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Dcms.AdminApi.Tenancy;

/// <summary>
/// Refuses a pending migration marked <see cref="DropsPluginSchemaAttribute"/> while an older plugin
/// version still reads what it drops (ADR 0047): the deploy fails before the data is lost.
/// </summary>
public static class PluginSchemaGuard
{
    public static async Task CheckAsync(DbContext context, IServiceProvider scoped, DateTimeOffset now, CancellationToken ct)
    {
        var migrations = context.GetService<IMigrationsAssembly>().Migrations;
        var pending = (await context.Database.GetPendingMigrationsAsync(ct)).ToList();
        var marks = pending
            .Select(id => migrations.TryGetValue(id, out var type) ? (Id: id, Marks: type.GetCustomAttributes<DropsPluginSchemaAttribute>().ToList()) : (id, []))
            .Where(m => m.Marks.Count > 0)
            .ToList();
        // A new database has nothing an older version could read.
        if (marks.Count == 0 || !(await context.Database.GetAppliedMigrationsAsync(ct)).Any()) return;

        var cms = scoped.GetRequiredService<CmsDbContext>();
        var platform = scoped.GetRequiredService<PlatformDbContext>();
        var problems = new List<string>();
        foreach (var (id, attrs) in marks)
        {
            foreach (var mark in attrs)
            {
                List<string> pins;
                using (RlsScope.Platform())
                {
                    pins = await cms.PluginInstances.IgnoreTenantFilter().AsNoTracking()
                        .Where(p => p.PluginId == mark.PluginId).Select(p => p.PluginVersion).ToListAsync(ct);
                }
                var below = pins.Count(v => PluginVersions.Compare(string.IsNullOrEmpty(v) ? PluginVersions.Initial : v, mark.MinVersion) < 0);
                var supported = (await platform.PluginReleases.AsNoTracking().Where(r => r.PluginId == mark.PluginId).ToListAsync(ct))
                    .Where(r => PluginVersions.Compare(r.Version, mark.MinVersion) < 0 && (r.SupportEnds is null || r.SupportEnds > now))
                    .Select(r => r.Version).ToList();
                if (below > 0 || supported.Count > 0)
                {
                    problems.Add($"{id} drops what {mark.PluginId} before {mark.MinVersion} reads, but {below} app(s) are pinned below it"
                                 + (supported.Count > 0 ? $" and {string.Join(", ", supported)} is still supported" : "") + ".");
                }
            }
        }
        if (problems.Count > 0)
        {
            throw new InvalidOperationException("Migrations refused (ADR 0047): " + string.Join(" ", problems)
                + " Ship it once those apps are upgraded and the older versions' support has ended.");
        }
    }
}
