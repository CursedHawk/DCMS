using System.Security.Cryptography;
using Dcms.Identity.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using OpenIddict.Abstractions;

namespace Dcms.Identity;

/// <summary>
/// Ends a user's live sessions. Revokes every OpenIddict access/refresh token and authorization
/// held for the subject and rotates the ASP.NET Identity security stamp.
///
/// <para>Called when an account is locked or its password changes so those actions actually
/// <b>contain</b> a compromised or terminated account rather than only stopping the next
/// interactive sign-in. Before this, a locked account kept minting access tokens by refreshing
/// for the whole 14-day refresh lifetime, and a password change left the attacker's existing
/// refresh token working. (SEC-05)</para>
/// </summary>
public static class UserSessionRevoker
{
    public static async Task RevokeAllAsync(
        IOpenIddictTokenManager tokens,
        IOpenIddictAuthorizationManager authorizations,
        UserManager<DcmsUser> users,
        DcmsUser user,
        CancellationToken ct = default)
    {
        await RevokeSubjectAsync(tokens, authorizations, await users.GetUserIdAsync(user), ct);

        // Desktop agent tokens live in the admin plane, out of identity's reach. Saved with the
        // stamp below and announced from there, so a broker outage cannot leave them working.
        // Rotating the stamp ends the interactive session too (the cookie's validation is keyed on it).
        var revokedAt = DateTimeOffset.UtcNow;
        user.SessionsRevokedAt = revokedAt;
        user.SessionsRevokedAnnounced = 0;
        if ((await users.UpdateSecurityStampAsync(user)).Succeeded)
        {
            return;
        }

        // Refused, usually because another update of the row won its concurrency stamp, which left
        // both the old stamp and no revocation. Written straight to the row instead, which cannot lose.
        // Every caller is an audited endpoint (lock, reset, sign-out; AuditScope: no per-statement record).
        var stamp = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
        var concurrency = Guid.NewGuid().ToString();
        var written = await users.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s
            .SetProperty(u => u.SecurityStamp, stamp)
            .SetProperty(u => u.ConcurrencyStamp, concurrency)
            .SetProperty(u => u.SessionsRevokedAt, revokedAt)
            .SetProperty(u => u.SessionsRevokedAnnounced, 0), ct);
        if (written == 0)
        {
            throw new InvalidOperationException($"Ending the sessions of user {user.Id} could not be saved: the account is gone.");
        }
    }

    /// <summary>
    /// Revokes every token and authorization held for a subject. A realm user (ADR 0022) has no
    /// <see cref="DcmsUser"/>, so the realm admin API calls this directly and restamps the
    /// account itself.
    /// </summary>
    public static async Task RevokeSubjectAsync(
        IOpenIddictTokenManager tokens, IOpenIddictAuthorizationManager authorizations, string subject, CancellationToken ct = default)
    {
        // Revoke the tokens first: an authorization with no live tokens is inert, but a token
        // whose authorization was revoked is still refused, so tokens are the load-bearing half.
        await foreach (var token in tokens.FindBySubjectAsync(subject, ct))
        {
            await tokens.TryRevokeAsync(token, ct);
        }

        await foreach (var authorization in authorizations.FindBySubjectAsync(subject, ct))
        {
            await authorizations.TryRevokeAsync(authorization, ct);
        }
    }
}
