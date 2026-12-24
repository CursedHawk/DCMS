using Dcms.Identity.Domain;
using Dcms.Shared.Contracts.Events;
using Dcms.Shared.Contracts.Messaging;
using Dcms.Shared.Messaging;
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
        IEventPublisher events,
        UserManager<DcmsUser> users,
        DcmsUser user,
        CancellationToken ct = default)
    {
        await RevokeSubjectAsync(tokens, authorizations, await users.GetUserIdAsync(user), ct);

        // Rotates the stamp so anything keyed on it — notably the interactive Identity cookie's
        // validation — no longer matches, ending the interactive session too.
        await users.UpdateSecurityStampAsync(user);

        // Desktop agent tokens live in the admin plane, out of identity's reach; they outlived a
        // lock or a reset until this told jobs-worker to revoke them. A failed publish fails the
        // request, so the operator sees it and retries rather than trusting a half-done lock.
        await events.PublishAsync(Subjects.UserSessionsRevoked,
            new UserSessionsRevoked(Guid.NewGuid(), DateTimeOffset.UtcNow, user.Id), ct);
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
