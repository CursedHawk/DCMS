using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using System.Security.Claims;
using Dcms.Identity.Data;
using Dcms.Identity.Domain;
using Dcms.Identity.Forgejo;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Dcms.Identity.Endpoints;

/// <summary>
/// Bearer-authenticated JSON API for the admin SPA's account-settings page
/// (same-origin under /account/api/*): read the profile + git status, set/change
/// the git password (kept in sync with Forgejo), and manage SSH keys on the user's
/// Forgejo account. These are the self-service controls that let every user — including
/// Google-only accounts with no password — establish git credentials.
/// </summary>
public static class AccountApiEndpoints
{
    /// <summary>Authorization policy name requiring an OpenIddict-validated access token.</summary>
    public const string PolicyName = "AccountApi";

    public static IEndpointRouteBuilder MapAccountApiEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/account/api").RequireAuthorization(PolicyName);

        // Profile + git status for the account page.
        group.MapGet("/me", async (ClaimsPrincipal principal, UserManager<DcmsUser> users) =>
        {
            var user = await FindUserAsync(principal, users);
            if (user is null) return Results.Unauthorized();
            return Results.Ok(new
            {
                email = user.Email,
                displayName = user.DisplayName,
                forgejoUsername = user.ForgejoUsername,
                hasGitPassword = await users.HasPasswordAsync(user),
            });
        });

        // Set (Google-only accounts) or change the git password. It is the DCMS
        // password, which propagates to Forgejo so it works for git immediately.
        group.MapPost("/password", async (
            ClaimsPrincipal principal, UserManager<DcmsUser> users, ForgejoUserSync forgejo,
            IOpenIddictTokenManager tokens, IOpenIddictAuthorizationManager authorizations,
            SetPasswordRequest body, CancellationToken ct) =>
        {
            var user = await FindUserAsync(principal, users);
            if (user is null) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(body.NewPassword) || body.NewPassword.Length < 10)
                return Results.BadRequest(new { error = "Password must be at least 10 characters." });

            IdentityResult result;
            if (await users.HasPasswordAsync(user))
            {
                if (string.IsNullOrEmpty(body.CurrentPassword))
                    return Results.BadRequest(new { error = "Enter your current password." });
                result = await users.ChangePasswordAsync(user, body.CurrentPassword, body.NewPassword);
            }
            else
            {
                result = await users.AddPasswordAsync(user, body.NewPassword);
            }
            if (!result.Succeeded)
                return Results.BadRequest(new { error = result.Errors.FirstOrDefault()?.Description ?? "Could not update password." });

            // Propagate to Forgejo (also flips HasGitPassword).
            await forgejo.EnsureAsync(user, body.NewPassword, ct);

            // SEC-05: a password change must invalidate sessions minted under the old one — a
            // stolen refresh token stays valid otherwise. The caller re-authenticates via silent
            // renew.
            await UserSessionRevoker.RevokeAllAsync(tokens, authorizations, users, user, ct);
            return Results.NoContent();
        }).WithAudit(AuditActions.PasswordChanged, category: AuditCategory.Auth);

        // ---- SSH keys (on the user's Forgejo account) ----

        group.MapGet("/ssh-keys", async (
            ClaimsPrincipal principal, UserManager<DcmsUser> users,
            ForgejoUserSync forgejo, ForgejoAdminClient admin, CancellationToken ct) =>
        {
            var user = await FindUserAsync(principal, users);
            if (user is null) return Results.Unauthorized();
            var username = await forgejo.EnsureAccountAsync(user, ct);
            if (username is null) return Results.Ok(Array.Empty<object>());
            var keys = await admin.ListPublicKeysAsync(username, ct);
            return Results.Ok(keys.Select(k => new { id = k.Id, title = k.Title, fingerprint = k.Fingerprint, createdAt = k.CreatedAt }));
        });

        group.MapPost("/ssh-keys", async (
            ClaimsPrincipal principal, UserManager<DcmsUser> users,
            ForgejoUserSync forgejo, ForgejoAdminClient admin, AddKeyRequest body, CancellationToken ct) =>
        {
            var user = await FindUserAsync(principal, users);
            if (user is null) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(body.Key))
                return Results.BadRequest(new { error = "Paste an SSH public key." });

            var username = await forgejo.EnsureAccountAsync(user, ct);
            if (username is null) return Results.Problem("Git server is unavailable; try again shortly.", statusCode: 503);
            try
            {
                var title = string.IsNullOrWhiteSpace(body.Title) ? "key" : body.Title.Trim();
                var key = await admin.AddPublicKeyAsync(username, title, body.Key.Trim(), ct);
                return Results.Ok(new { id = key.Id, title = key.Title, fingerprint = key.Fingerprint, createdAt = key.CreatedAt });
            }
            catch (ForgejoApiException)
            {
                return Results.BadRequest(new { error = "That key is invalid or already registered." });
            }
        }).WithAudit(AuditActions.SshKeyAdded, category: AuditCategory.Auth);

        // ---- Account deletion ----
        //
        // Split across two services deliberately (see Dcms.AdminApi's
        // MyAccountEndpoints). admin-api owns the tenancy rules and detaches the user
        // from every workspace; identity owns the login and refuses to destroy it
        // while any membership remains. So the irreversible half cannot run before the
        // safe half, and neither service writes the other's tables — identity only
        // *counts* memberships.
        group.MapDelete("/me", async (
            ClaimsPrincipal principal, UserManager<DcmsUser> users, IdentityDbContext db,
            ForgejoAdminClient admin, IAuditRecorder audit, AuditScope scope,
            ILoggerFactory loggerFactory, CancellationToken ct) =>
        {
            var user = await FindUserAsync(principal, users);
            if (user is null) return Results.Unauthorized();

            var userId = user.Id;
            var memberships = await CountMembershipsAsync(db, userId, ct);
            if (memberships > 0)
            {
                return Results.Conflict(new
                {
                    error = "Leave your workspaces before deleting your account.",
                    memberships,
                });
            }

            // Held until the account is gone, so another SuperAdmin cannot be removed meanwhile.
            await using var exclusive = await users.IsInRoleAsync(user, GlobalRoles.SuperAdmin)
                ? await PlatformUserEndpoints.BeginSuperAdminChangeAsync(db, ct)
                : null;
            if (exclusive is not null && await PlatformUserEndpoints.IsLastSuperAdminAsync(db, userId, ct))
            {
                return Results.Conflict(new { error = "You are the last SuperAdmin. Make someone else one before deleting your account." });
            }

            var logger = loggerFactory.CreateLogger("AccountDeletion");

            // Forgejo first: once the identity row is gone we no longer know which
            // mirrored account belonged to this user, and it would be orphaned for good.
            if (user.ForgejoUsername is { Length: > 0 } username)
            {
                try
                {
                    await admin.DeleteUserAsync(username, ct);
                }
                catch (Exception ex)
                {
                    // Not fatal: an orphaned git account is tidy-up, whereas refusing
                    // to delete the login because a side system is down is not a
                    // defensible answer to "delete my account".
                    logger.LogError(ex, "Failed deleting Forgejo account {Username}; it is now orphaned.", username);
                }
            }

            // Queued credential syncs would otherwise keep re-creating the account. Not an
            // event: it is the mechanics of this deletion, which the record below describes.
            using var _ = scope.SuppressBulkCapture();
            await db.ForgejoSyncOutbox.Where(o => o.UserId == userId).ExecuteDeleteAsync(ct);

            var result = await users.DeleteAsync(user);
            if (!result.Succeeded)
            {
                return Results.Problem(
                    result.Errors.FirstOrDefault()?.Description ?? "Could not delete the account.",
                    statusCode: 500);
            }

            if (exclusive is not null) await exclusive.CommitAsync(ct);

            logger.LogWarning("Account {UserId} deleted at the user's request.", userId);

            // The email is captured because the account it identified no longer exists to be
            // looked up — a record naming only a guid answers nothing a year from now.
            audit.Declared?
                .Platform()
                .About(userId)
                .With("email", user.Email)
                .With("forgejo_username", user.ForgejoUsername);

            return Results.NoContent();
        }).WithAudit(AuditActions.AccountDeleted, category: AuditCategory.Auth);

        group.MapDelete("/ssh-keys/{id:long}", async (
            long id, ClaimsPrincipal principal, UserManager<DcmsUser> users,
            ForgejoUserSync forgejo, ForgejoAdminClient admin, CancellationToken ct) =>
        {
            var user = await FindUserAsync(principal, users);
            if (user is null) return Results.Unauthorized();
            var username = await forgejo.EnsureAccountAsync(user, ct);
            if (username is null) return Results.NoContent();
            await admin.DeletePublicKeyAsync(username, id, ct);
            return Results.NoContent();
        }).WithAudit(AuditActions.SshKeyRemoved, category: AuditCategory.Auth);

        // Ends one interactive login — the half of "sign out that device" that lives here.
        //
        // <para>The edge calls this when the account page ends a console session. Deleting the
        // edge's own session is not enough on its own: identity's cookie is still in that
        // browser, so the next press of "Sign in" completes /connect/authorize with no prompt
        // and the device is back within one redirect. See LoginSessions.</para>
        group.MapDelete("/sessions/{id}", async (
            string id, ClaimsPrincipal principal, UserManager<DcmsUser> users,
            LoginSessionRevocations revocations, CancellationToken ct) =>
        {
            var user = await FindUserAsync(principal, users);
            if (user is null) return Results.Unauthorized();

            // Ownership without storing live logins: the id carries its owner's subject, and
            // the random half is what makes it unguessable. A caller may only end their own.
            // Refused rather than ignored — unlike the edge's listing, a caller here names an
            // id they were given, so a mismatch is a bug or an attempt, never a race.
            if (!string.Equals(LoginSessions.SubjectOf(id), user.Id.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                // An explicit status, not Results.Forbid(): with no scheme named that negotiates
                // the default one, which here is the interactive cookie — so a JSON caller would
                // be answered with a 302 to a sign-in page it cannot use.
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            await revocations.RevokeAsync(id, ct);
            return Results.NoContent();
        }).WithAudit(AuditActions.SessionRevoked, category: AuditCategory.Auth);

        // The command lines signed in as this user (ADR 0031): one per device-flow approval.
        // Found by their refresh tokens, which carry the subject; the authorization OpenIddict
        // made for the device request does not (it is made before anyone approves it).
        group.MapGet("/devices", async (
            ClaimsPrincipal principal, UserManager<DcmsUser> users, IOpenIddictApplicationManager apps,
            IOpenIddictAuthorizationManager authorizations, IOpenIddictTokenManager tokens, CancellationToken ct) =>
        {
            var user = await FindUserAsync(principal, users);
            if (user is null) return Results.Unauthorized();
            if (await apps.FindByClientIdAsync(DcmsOAuth.Clients.Cli, ct) is not { } cli) return Results.Ok(Array.Empty<object>());
            var cliId = await apps.GetIdAsync(cli, ct);

            var devices = new Dictionary<string, (DateTimeOffset? CreatedAt, DateTimeOffset? LastUsedAt)>();
            await foreach (var token in tokens.FindAsync(user.Id.ToString(), cliId!, Statuses.Valid, TokenTypeIdentifiers.RefreshToken, ct))
            {
                if (await tokens.GetAuthorizationIdAsync(token, ct) is not { } id) continue;
                var at = await tokens.GetCreationDateAsync(token, ct);
                devices[id] = devices.TryGetValue(id, out var seen)
                    ? (seen.CreatedAt, at > seen.LastUsedAt ? at : seen.LastUsedAt)
                    : (await authorizations.FindByIdAsync(id, ct) is { } a ? await authorizations.GetCreationDateAsync(a, ct) : at, at);
            }
            return Results.Ok(devices
                .OrderByDescending(d => d.Value.LastUsedAt)
                .Select(d => new { id = d.Key, createdAt = d.Value.CreatedAt, lastUsedAt = d.Value.LastUsedAt }));
        });

        // Signs one command line out: every token of its authorization, and the authorization.
        // Its last access token still works until it expires, ten minutes at most.
        group.MapDelete("/devices/{id}", async (
            string id, ClaimsPrincipal principal, UserManager<DcmsUser> users,
            IOpenIddictAuthorizationManager authorizations, IOpenIddictTokenManager tokens, CancellationToken ct) =>
        {
            var user = await FindUserAsync(principal, users);
            if (user is null) return Results.Unauthorized();
            var owned = false;
            await foreach (var token in tokens.FindByAuthorizationIdAsync(id, ct))
            {
                owned |= string.Equals(await tokens.GetSubjectAsync(token, ct), user.Id.ToString(), StringComparison.OrdinalIgnoreCase);
            }
            // Someone else's, or gone: the same answer, so an id says nothing about anyone else.
            if (!owned) return Results.NoContent();
            await tokens.RevokeByAuthorizationIdAsync(id, ct);
            if (await authorizations.FindByIdAsync(id, ct) is { } authorization)
            {
                await authorizations.TryRevokeAsync(authorization, ct);
            }
            return Results.NoContent();
        }).WithAudit(AuditActions.CliDeviceRevoked, category: AuditCategory.Auth);

        return app;
    }

    /// <summary>
    /// How many tenant memberships the user still has. This is the one piece of
    /// tenancy state identity looks at, and it only reads: admin-api owns those rows
    /// and the rules about when they may go (see its MyAccountEndpoints). Read with
    /// raw SQL over the Identity connection rather than by taking a dependency on
    /// TenancyDbContext, which would drag Finbuckle's ambient-tenant resolution into
    /// a service that has no tenant. Both schemas live in the same database.
    /// </summary>
    /// <remarks>
    /// Under <c>app.scope=platform</c>, set for this transaction only: the table has row-level
    /// security, and with no scope it shows identity's role no rows at all, so every user would
    /// read as having none and could delete an account that still owns a workspace.
    /// </remarks>
    private static async Task<int> CountMembershipsAsync(IdentityDbContext db, Guid userId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT set_config('app.scope', 'platform', true)", ct);
        var counts = await db.Database
            .SqlQueryRaw<int>(
                """SELECT count(*)::int AS "Value" FROM tenancy.tenant_memberships WHERE "UserId" = {0}""",
                userId)
            .ToListAsync(ct);
        await tx.CommitAsync(ct);
        return counts.FirstOrDefault();
    }

    private static Task<DcmsUser?> FindUserAsync(ClaimsPrincipal principal, UserManager<DcmsUser> users)
    {
        var sub = principal.FindFirstValue(OpenIddictConstants.Claims.Subject)
                  ?? principal.FindFirstValue(ClaimTypes.NameIdentifier);
        return sub is null ? Task.FromResult<DcmsUser?>(null) : users.FindByIdAsync(sub)!;
    }

    private sealed record SetPasswordRequest(string? CurrentPassword, string NewPassword);
    private sealed record AddKeyRequest(string? Title, string Key);
}
