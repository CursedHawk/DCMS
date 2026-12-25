using System.Security.Claims;
using System.Text.Json;
using Dcms.Plugins.VisitorAuth.Api;
using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Abstractions.Contracts;
using Dcms.PluginSdk.Abstractions.Platform;
using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using Dcms.Shared.Data.Visitors;
using Dcms.Shared.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Dcms.Plugins.VisitorAuth;

/// <summary>
/// Website visitor authentication and profiles, mounted by the plugin runtime under
/// <c>/api/{slug}</c> for an enabled VisitorAuth instance only. register/login/refresh issue
/// per-tenant-audience JWTs; a separate identity pool per tenant, isolated from platform users
/// and from other tenants.
/// </summary>
internal static class VisitorAuthEndpoints
{
    private static readonly PasswordHasher<VisitorAccount> Hasher = new();

    /// <summary>
    /// Sign-in and sign-up attempts per minute (ADR 0042), checked before the password hash: only the
    /// general limiter applied, so one address could try hundreds of passwords a minute against one
    /// account and keep the CPU busy hashing them. Every attempt counts against its address; only
    /// failed passwords (<see cref="FailedSignInAsync"/>) count against an email, from that address
    /// and from everywhere together (ten times the limit), so nobody can lock a person out of their
    /// own account by sending their address with requests that never get as far as a password.
    /// </summary>
    private static async Task<bool> TooManyAttemptsAsync(HttpContext http, IPluginContext context, string? email, CancellationToken ct)
    {
        var perMinute = await http.RequestServices.GetRequiredService<Dcms.Shared.Data.Tenancy.ITenantLimits>()
            .GetAsync(context.TenantId, Dcms.Shared.Data.Tenancy.TenantLimits.SiteSignInsPerMinute, ct) ?? long.MaxValue;
        var cache = context.Contracts.Get<IPluginCache>();
        var address = ClientAddress.Of(http);
        if ((await cache.IncrementAsync(new CacheIncrement($"signin:ip:{address}", 1, 60), ct)).Value > perMinute)
        {
            return true;
        }
        if (string.IsNullOrEmpty(email))
        {
            return false;
        }
        // By 0: read the failure counts without adding to them.
        var fromHere = await cache.IncrementAsync(new CacheIncrement($"signin:failed:{email}:{address}", 0, 60), ct);
        var anywhere = await cache.IncrementAsync(new CacheIncrement($"signin:failed:{email}", 0, 60), ct);
        return fromHere.Value > perMinute || anywhere.Value > 10 * perMinute;
    }

    private static async Task FailedSignInAsync(HttpContext http, IPluginContext context, string email, CancellationToken ct)
    {
        var cache = context.Contracts.Get<IPluginCache>();
        await cache.IncrementAsync(new CacheIncrement($"signin:failed:{email}:{ClientAddress.Of(http)}", 1, 60), ct);
        await cache.IncrementAsync(new CacheIncrement($"signin:failed:{email}", 1, 60), ct);
    }

    private static IResult TooMany() =>
        Results.Json(new { error = "Too many attempts; wait a minute and try again." }, statusCode: StatusCodes.Status429TooManyRequests);

    public static void Map(IPluginEndpointBuilder endpoints)
    {
        endpoints.MapPost("/register", async (
            AuthRequest body, HttpContext http, IPluginContext context, VisitorsDbContext db, VisitorTokenService tokens,
            ILogger<VisitorTokenService> logger, CancellationToken ct) =>
        {
            var email = body.Email?.Trim().ToLowerInvariant() ?? string.Empty;
            if (await TooManyAttemptsAsync(http, context, email: null, ct))
            {
                return TooMany();
            }
            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(body.Password))
            {
                return Results.BadRequest(new { error = "Email and password are required." });
            }
            if (body.Password.Length < MinPasswordLength)
            {
                return Results.BadRequest(new { error = $"Use a password of at least {MinPasswordLength} characters." });
            }
            if (await db.Accounts.AnyAsync(a => a.Email == email, ct))
            {
                return Results.Conflict(new { error = "An account with that email already exists." });
            }

            var account = new VisitorAccount { Id = Guid.NewGuid(), TenantId = context.TenantId, Email = email, DisplayName = body.DisplayName };
            account.PasswordHash = Hasher.HashPassword(account, body.Password);
            db.Accounts.Add(account);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
            {
                // Signed up twice at the same moment (a double click): the other one won.
                return Results.Conflict(new { error = "An account with that email already exists." });
            }

            try
            {
                await context.PublishAsync(new VisitorRegistered(account.Id), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The account exists; a bus hiccup must not turn a successful sign-up into an error.
                logger.LogWarning(ex, "Could not publish visitor.registered for {VisitorId}.", account.Id);
            }

            return Results.Ok(await IssueAsync(db, tokens, context.TenantId, account, ct));
        }).WithAudit(AuditActions.VisitorRegistered, "visitor", AuditCategory.Auth)
          .PermissionExempt("Anonymous by design: a site visitor creating their own account.");

        endpoints.MapPost("/login", async (
            AuthRequest body, HttpContext http, IPluginContext context, VisitorsDbContext db, VisitorTokenService tokens, CancellationToken ct) =>
        {
            var email = body.Email?.Trim().ToLowerInvariant() ?? string.Empty;
            if (await TooManyAttemptsAsync(http, context, email, ct))
            {
                return TooMany();
            }
            var account = await db.Accounts.FirstOrDefaultAsync(a => a.Email == email, ct);
            if (account is null ||
                Hasher.VerifyHashedPassword(account, account.PasswordHash, body.Password ?? string.Empty) == PasswordVerificationResult.Failed)
            {
                await FailedSignInAsync(http, context, email, ct);
                return Results.Unauthorized();
            }
            return Results.Ok(await IssueAsync(db, tokens, context.TenantId, account, ct));
        }).WithAudit(AuditActions.VisitorLoggedIn, "visitor", AuditCategory.Auth)
          .PermissionExempt("Anonymous by design: the password check is the gate.");

        endpoints.MapPost("/refresh", async (
            RefreshRequest body, IPluginContext context, VisitorsDbContext db, VisitorTokenService tokens, AuditScope audit, CancellationToken ct) =>
        {
            var hash = VisitorTokenService.HashToken(body.RefreshToken ?? string.Empty);
            var stored = await db.RefreshTokens.AsNoTracking()
                .FirstOrDefaultAsync(t => t.TokenHash == hash && t.RevokedAt == null && t.ExpiresAt > DateTimeOffset.UtcNow, ct);
            if (stored is null)
            {
                return Results.Unauthorized();
            }
            var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == stored.VisitorId, ct);
            if (account is null)
            {
                return Results.Unauthorized();
            }
            // Rotate. One conditional update, so of two uses at once only one gets a session.
            using var quiet = audit.SuppressBulkCapture(); // exempt from the record, as the route says below
            var now = DateTimeOffset.UtcNow;
            if (await db.RefreshTokens.Where(t => t.Id == stored.Id && t.RevokedAt == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), ct) == 0)
            {
                return Results.Unauthorized();
            }
            return Results.Ok(await IssueAsync(db, tokens, context.TenantId, account, ct));
        }).PermissionExempt("Gated by possession of an unexpired, unrevoked refresh token.")
          .AuditExempt("Token refresh. High volume, low signal — the sign-in it renews is already recorded, and the visitor plane refreshes every 15 minutes.");

        endpoints.MapGet("/me", async (ClaimsPrincipal user, VisitorsDbContext db, CancellationToken ct) =>
        {
            var account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == user.VisitorId(), ct);
            return account is null
                ? Results.Unauthorized()
                : Results.Ok(new { id = account.Id, email = account.Email, displayName = account.DisplayName });
        }).RequireVisitor();

        // The visitor's own profile: every attribute, private ones included, plus the
        // definitions so a site can render the form without a second request.
        endpoints.MapGet("/me/profile", async (ClaimsPrincipal user, IPluginContext context, VisitorsDbContext db, CancellationToken ct) =>
        {
            var account = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == user.VisitorId(), ct);
            return account is null ? Results.Unauthorized() : Results.Ok(OwnProfile(account, context));
        }).RequireVisitor();

        endpoints.MapPut("/me/profile", async (
            ProfileUpdate body, ClaimsPrincipal user, IPluginContext context, VisitorsDbContext db,
            ILogger<VisitorTokenService> logger, CancellationToken ct) =>
        {
            var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == user.VisitorId(), ct);
            if (account is null)
            {
                return Results.Unauthorized();
            }
            var definitions = VisitorProfiles.Definitions(context);
            Dictionary<string, JsonElement> next;
            List<string> changed;
            try
            {
                next = VisitorAttributes.Apply(
                    VisitorAttributes.Parse(account.AttributesJson), body.Attributes ?? new Dictionary<string, JsonElement>(),
                    definitions, d => d.VisitorEditable, out changed);
            }
            catch (ContractValidationException e)
            {
                return Results.BadRequest(new { error = e.Message });
            }
            if (body.DisplayName is { } displayName)
            {
                var trimmed = displayName.Trim();
                if (trimmed.Length > 256)
                {
                    return Results.BadRequest(new { error = "Display name is at most 256 characters." });
                }
                if (trimmed != account.DisplayName)
                {
                    account.DisplayName = trimmed.Length == 0 ? null : trimmed;
                    changed.Add("displayName");
                }
            }
            if (changed.Count > 0)
            {
                account.AttributesJson = VisitorAttributes.Serialize(next);
                await db.SaveChangesAsync(ct);
                await VisitorProfiles.PublishUpdatedAsync(context, account.Id, changed, logger, ct);
            }
            return Results.Ok(OwnProfile(account, context));
        }).RequireVisitor()
          .PermissionExempt("Self-scoped: RequireVisitor, and the handler only ever loads the caller's own account.")
          .WithAudit(AuditActions.VisitorProfileUpdated, "visitor", AuditCategory.TenantState);
    }

    private static object OwnProfile(VisitorAccount account, IPluginContext context) => new
    {
        id = account.Id,
        email = account.Email,
        displayName = account.DisplayName,
        attributes = VisitorAttributes.Parse(account.AttributesJson),
        definitions = VisitorProfiles.Definitions(context),
    };

    private static async Task<object> IssueAsync(
        VisitorsDbContext db, VisitorTokenService tokens, Guid tenantId, VisitorAccount account, CancellationToken ct)
    {
        var access = tokens.IssueAccessToken(tenantId, account.Id, account.Email);
        var refresh = tokens.IssueRefreshToken();
        db.RefreshTokens.Add(new VisitorRefreshToken
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            VisitorId = account.Id,
            TokenHash = refresh.TokenHash,
            ExpiresAt = refresh.ExpiresAt,
        });
        await db.SaveChangesAsync(ct);
        return new { accessToken = access, refreshToken = refresh.Token };
    }

    /// <summary>For new accounts; the same as the console's own (identity).</summary>
    private const int MinPasswordLength = 8;

    private sealed record AuthRequest(string? Email, string? Password, string? DisplayName);
    private sealed record RefreshRequest(string? RefreshToken);
    private sealed record ProfileUpdate(string? DisplayName, Dictionary<string, JsonElement>? Attributes);
}
