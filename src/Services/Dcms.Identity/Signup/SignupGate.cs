using Dcms.Identity.Data;
using Dcms.Identity.Domain;
using Dcms.Shared.Data.Platform;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Modes = Dcms.Shared.Data.Platform.PlatformSettings.SignupModes;

namespace Dcms.Identity.Signup;

public enum SignupRefusal { None, Closed, NotInvited, Domain }

/// <summary>
/// Who may create a platform account (ADR 0043), by password or on a first Google sign-in: open
/// (optionally to some domains), only addresses a workspace has invited, or no one. An invited
/// address passes a domain list; nothing passes a closed platform.
/// </summary>
public static class SignupGate
{
    public static SignupRefusal Decide(string mode, IReadOnlyList<string> allowedDomains, string email, bool invited)
    {
        if (mode == Modes.Closed) return SignupRefusal.Closed;
        if (invited) return SignupRefusal.None;
        if (mode == Modes.Invite) return SignupRefusal.NotInvited;
        if (allowedDomains.Count == 0) return SignupRefusal.None;
        var domain = email[(email.LastIndexOf('@') + 1)..];
        return allowedDomains.Any(d => string.Equals(d.Trim().TrimStart('@'), domain, StringComparison.OrdinalIgnoreCase))
            ? SignupRefusal.None
            : SignupRefusal.Domain;
    }

    public static string Message(SignupRefusal refusal, IPlatformSettings settings) => refusal switch
    {
        SignupRefusal.Closed => "Sign-up is closed on this platform.",
        SignupRefusal.NotInvited => "Sign-up is by invitation: use the address a workspace invited.",
        SignupRefusal.Domain => $"Only addresses at {string.Join(", ", settings.List(PlatformSettings.SignupAllowedDomains))} may sign up, unless a workspace invited you.",
        _ => string.Empty,
    };

    /// <summary>What the sign-up page says before anyone types: null when anyone may.</summary>
    public static string? Notice(IPlatformSettings settings) => settings.Text(PlatformSettings.SignupMode) switch
    {
        Modes.Closed => Message(SignupRefusal.Closed, settings),
        Modes.Invite => Message(SignupRefusal.NotInvited, settings),
        _ when settings.List(PlatformSettings.SignupAllowedDomains).Count > 0 => Message(SignupRefusal.Domain, settings),
        _ => null,
    };

    public static bool Closed(IPlatformSettings settings) => settings.Text(PlatformSettings.SignupMode) == Modes.Closed;

    /// <summary>A password account must confirm its address: when asked for, and always by invitation, so
    /// no one can take an invited address by registering it first.</summary>
    public static bool ConfirmationRequired(IPlatformSettings settings) =>
        settings.Bool(PlatformSettings.SignupRequireEmailConfirmation) || settings.Text(PlatformSettings.SignupMode) == Modes.Invite;

    public static async Task<SignupRefusal> CheckAsync(IPlatformSettings settings, IdentityDbContext db, string email, CancellationToken ct)
    {
        var mode = settings.Text(PlatformSettings.SignupMode);
        var domains = settings.List(PlatformSettings.SignupAllowedDomains);
        // Only look for an invitation when it would change the answer.
        var first = Decide(mode, domains, email, invited: false);
        if (first is SignupRefusal.None or SignupRefusal.Closed) return first;
        return Decide(mode, domains, email, await InvitedAsync(db, email, ct));
    }

    /// <summary>Whether a workspace has a pending invitation for the address. Under the platform scope:
    /// with none, row security shows identity no tenant's rows.</summary>
    private static async Task<bool> InvitedAsync(IdentityDbContext db, string email, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT set_config('app.scope', 'platform', true)", ct);
        var found = await db.Database
            .SqlQueryRaw<bool>(
                """SELECT EXISTS (SELECT 1 FROM tenancy.invitations WHERE lower("Email") = lower({0}) AND "AcceptedAt" IS NULL AND "ExpiresAt" > now()) AS "Value" """,
                email.Trim())
            .ToListAsync(ct);
        await tx.CommitAsync(ct);
        return found.FirstOrDefault();
    }
}

/// <summary>Refuses sign-in only to an account made to confirm its address that has not (ADR 0043).</summary>
public sealed class DcmsUserConfirmation : IUserConfirmation<DcmsUser>
{
    public Task<bool> IsConfirmedAsync(UserManager<DcmsUser> manager, DcmsUser user) =>
        Task.FromResult(!user.EmailConfirmationRequired || user.EmailConfirmed);
}
