using Dcms.Shared.Data.Rls;
using Dcms.Shared.Data.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Dcms.AdminApi.Tenancy;

/// <summary>
/// ADR 0046: puts every workspace's environments into lanes. Runs at startup after every migration;
/// idempotent, so it also catches a row an older instance writes during a rolling deploy.
/// <list type="number">
/// <item>Every workspace gets its main lane (id = tenant id), where everything not otherwise placed is.</item>
/// <item>Each service environment (the old <see cref="EnvironmentPurpose.Service"/>) becomes the one
/// stage of a lane of its own, named after it.</item>
/// <item>Feature and preview environments follow the lane of the stage they branched from.</item>
/// </list>
/// </summary>
public static class EnvironmentLaneConversion
{
    public static async Task ApplyAsync(TenancyDbContext db, ILogger logger, CancellationToken ct)
    {
        // rls: platform -- every workspace's environments and lanes, each statement naming its rows.
        using var platform = RlsScope.Platform();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var mains = await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO tenancy.environment_lanes ("Id", "TenantId", "Name", "Color", "Order", "CreatedAt")
            SELECT e."Id", e."TenantId", 'Main', 'harbor', 0, now()
            FROM tenancy.environments e
            WHERE e."Id" = e."TenantId"
              AND NOT EXISTS (SELECT 1 FROM tenancy.environment_lanes l WHERE l."Id" = e."Id")
            """, ct);
        var services = await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO tenancy.environment_lanes ("Id", "TenantId", "Name", "Color", "Order", "CreatedAt")
            SELECT s."Id", s."TenantId",
                   -- A lane of that name already (a row an older instance wrote late): told apart by its id.
                   CASE WHEN EXISTS (SELECT 1 FROM tenancy.environment_lanes l WHERE l."TenantId" = s."TenantId" AND l."Name" = s."Name")
                        THEN s."Name" || '-' || left(s."Id"::text, 6) ELSE s."Name" END,
                   (ARRAY['lagoon','ochre','heath','fern','slate','harbor'])[((s.rn + s.taken - 1) % 6) + 1],
                   s.rn + s.taken, now()
            FROM (SELECT e."Id", e."TenantId", e."Name",
                         row_number() OVER (PARTITION BY e."TenantId" ORDER BY e."Order", e."Name") AS rn,
                         (SELECT count(*) FROM tenancy.environment_lanes l WHERE l."TenantId" = e."TenantId" AND l."Id" <> e."TenantId") AS taken
                  FROM tenancy.environments e
                  WHERE e."Purpose" = 'Service'
                    AND NOT EXISTS (SELECT 1 FROM tenancy.environment_lanes l WHERE l."Id" = e."Id")) s
            """, ct);
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE tenancy.environments e SET "LaneId" = e."Id", "Purpose" = 'Stage'
            WHERE e."Purpose" = 'Service' AND EXISTS (SELECT 1 FROM tenancy.environment_lanes l WHERE l."Id" = e."Id")
            """, ct);
        // A feature (or a preview) follows the stage it branched from, through any features between.
        var features = await db.Database.ExecuteSqlRawAsync("""
            WITH RECURSIVE chain AS (
                SELECT e."Id", e."LaneId", 0 AS depth FROM tenancy.environments e WHERE e."Purpose" <> 'Feature'
                UNION ALL
                SELECT f."Id", c."LaneId", c.depth + 1
                FROM tenancy.environments f JOIN chain c ON f."ForkedFrom" = c."Id"
                WHERE f."Purpose" = 'Feature' AND c.depth < 32)
            UPDATE tenancy.environments e SET "LaneId" = c."LaneId"
            FROM chain c
            WHERE e."Id" = c."Id" AND e."Purpose" = 'Feature' AND e."LaneId" IS DISTINCT FROM c."LaneId"
            """, ct);
        await tx.CommitAsync(ct);
        if (mains + services + features > 0)
        {
            logger.LogInformation("Environment lanes: {Mains} main lane(s), {Services} service lane(s) made, {Features} feature environment(s) placed.",
                mains, services, features);
        }
    }
}
