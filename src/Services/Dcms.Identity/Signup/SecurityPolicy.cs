using Dcms.Identity.Domain;
using Dcms.Shared.Data.Platform;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using System.Security.Claims;

namespace Dcms.Identity.Signup;

/// <summary>The platform's shortest password (ADR 0043), over the fixed floor of 8 Identity checks.</summary>
public sealed class PlatformPasswordValidator(IPlatformSettings settings) : IPasswordValidator<DcmsUser>
{
    public Task<IdentityResult> ValidateAsync(UserManager<DcmsUser> manager, DcmsUser user, string? password)
    {
        var min = settings.Int(PlatformSettings.PasswordMinLength);
        return Task.FromResult((password?.Length ?? 0) >= min
            ? IdentityResult.Success
            : IdentityResult.Failed(new IdentityError { Code = "PasswordTooShort", Description = $"Passwords must be at least {min} characters." }));
    }
}

/// <summary>
/// The user manager with the platform's lockout rules (ADR 0043), read per scope. On its own
/// copy of the options: the <see cref="IdentityOptions"/> singleton is shared by every request
/// and must never be changed.
/// </summary>
public sealed class DcmsUserManager : UserManager<DcmsUser>
{
    public DcmsUserManager(
        IUserStore<DcmsUser> store, IOptions<IdentityOptions> options, IPasswordHasher<DcmsUser> hasher,
        IEnumerable<IUserValidator<DcmsUser>> userValidators, IEnumerable<IPasswordValidator<DcmsUser>> passwordValidators,
        ILookupNormalizer normalizer, IdentityErrorDescriber errors, IServiceProvider services, ILogger<UserManager<DcmsUser>> logger,
        IPlatformSettings settings)
        : base(store, options, hasher, userValidators, passwordValidators, normalizer, errors, services, logger)
    {
        Settings = settings;
        Options = WithLockout(options.Value, settings);
    }

    /// <summary>The platform's settings, for what is issued to this user (token lifetimes).</summary>
    public IPlatformSettings Settings { get; }

    public static IdentityOptions WithLockout(IdentityOptions shared, IPlatformSettings settings) => new()
    {
        ClaimsIdentity = shared.ClaimsIdentity,
        User = shared.User,
        Password = shared.Password,
        SignIn = shared.SignIn,
        Tokens = shared.Tokens,
        Stores = shared.Stores,
        Lockout = new LockoutOptions
        {
            AllowedForNewUsers = shared.Lockout.AllowedForNewUsers,
            MaxFailedAccessAttempts = (int)settings.Int(PlatformSettings.LockoutAttempts),
            DefaultLockoutTimeSpan = TimeSpan.FromMinutes(settings.Int(PlatformSettings.LockoutMinutes)),
        },
    };
}

/// <summary>Token lifetimes and the session limit for platform sign-ins (ADR 0043).</summary>
public static class SessionPolicy
{
    /// <summary>When this browser sign-in began: kept across sliding renewals, which move IssuedUtc.</summary>
    public const string SignedInAtItem = ".dcms.signedInAt";

    public static void ApplyTokenLifetimes(ClaimsPrincipal principal, IPlatformSettings settings)
    {
        principal.SetAccessTokenLifetime(TimeSpan.FromMinutes(settings.Int(PlatformSettings.AccessTokenMinutes)));
        principal.SetRefreshTokenLifetime(TimeSpan.FromDays(settings.Int(PlatformSettings.RefreshTokenDays)));
    }

    /// <summary>Whether a sign-in that began at <paramref name="signedInAt"/> is over, however active it has been.</summary>
    public static bool Expired(DateTimeOffset signedInAt, DateTimeOffset now, IPlatformSettings settings) =>
        now - signedInAt > TimeSpan.FromDays(settings.Int(PlatformSettings.SessionDays));
}
