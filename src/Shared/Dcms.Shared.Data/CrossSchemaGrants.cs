using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Dcms.Shared.Data;

/// <summary>
/// The few tables a least-privilege role reads outside its own schemas:
/// <list type="bullet">
///   <item><c>platform.settings</c> (ADR 0043) for the edge (maintenance mode) and identity
///     (sign-up and security policy). <c>dcms_app</c> has the schema already.</item>
///   <item><c>tenancy.invitations</c> for identity, whose invite-only sign-up looks for a pending invitation;</item>
///   <item><c>tenancy.tenant_memberships</c> for identity, which counts a user's memberships
///     before deleting the account (read under <c>app.scope=platform</c>).</item>
/// </list>
/// <para>Here as well as in <c>infra/postgres/init/05</c> and <c>07</c>: on a fresh cluster
/// postgres-bootstrap runs before these tables exist, so the migrate job, which creates them,
/// grants them too. Best-effort per grant: a cluster without that role has nothing to grant to.</para>
/// </summary>
public static class CrossSchemaGrants
{
    public static readonly IReadOnlyList<(string Role, string Sql)> All =
    [
        ("dcms_edge", "GRANT USAGE ON SCHEMA platform TO dcms_edge; GRANT SELECT ON platform.settings TO dcms_edge;"),
        ("dcms_identity", "GRANT USAGE ON SCHEMA platform TO dcms_identity; GRANT SELECT ON platform.settings TO dcms_identity;"),
        ("dcms_identity", "GRANT USAGE ON SCHEMA tenancy TO dcms_identity; GRANT SELECT ON tenancy.tenant_memberships TO dcms_identity;"),
        // Invite-only sign-up (ADR 0043): whether an address has a pending invitation.
        ("dcms_identity", "GRANT SELECT ON tenancy.invitations TO dcms_identity;"),
    ];

    public static async Task ApplyAsync(DbContext context, ILogger logger, CancellationToken ct)
    {
        foreach (var (role, sql) in All)
        {
            try
            {
                // Constants above, never input.
#pragma warning disable EF1002
                await context.Database.ExecuteSqlRawAsync(sql, ct);
#pragma warning restore EF1002
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Cross-schema grant to {Role} skipped (role absent).", role);
            }
        }
    }
}
