using Dcms.Identity.Realms;
using Dcms.Identity.Data;
using Dcms.Shared.Data.Platform;
using Dcms.Identity.Signup;
using System.Net;
using System.Security.Claims;
using Dcms.Identity.Domain;
using Dcms.Identity.Forgejo;
using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using Dcms.Shared.Messaging.Email;
using Dcms.Shared.Telemetry;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using OpenIddict.Abstractions;

namespace Dcms.Identity.Endpoints;

/// <summary>
/// Minimal interactive sign-in surface for the authorization-code flow: a plain
/// server-rendered sign in / sign up form plus optional Google SSO. The rich
/// admin UI lives in the SPA, which is redirected here only to establish the
/// cookie. New accounts created through Google are asked to pick a username
/// before the local account is created.
/// </summary>
public static class AccountEndpoints
{
    private const string GoogleScheme = "Google";

    // SEC-07: the hidden antiforgery field for a server-rendered POST form. GetAndStoreTokens
    // sets the cookie half on the response; the field carries the request half.
    internal static string CsrfField(HttpContext http, IAntiforgery antiforgery)
    {
        var t = antiforgery.GetAndStoreTokens(http);
        return $"<input type=\"hidden\" name=\"{t.FormFieldName}\" value=\"{Enc(t.RequestToken)}\" />";
    }

    public static IEndpointRouteBuilder MapAccountEndpoints(this IEndpointRouteBuilder app)
    {
        // The accounts this browser has signed in with come first, Google-style: one click on a
        // live one switches to it, a signed-out one opens the form with its address filled in.
        // `add` is "Use another account", and an error or a prefilled email means the form is
        // what the person is already in the middle of.
        app.MapGet("/account/login", async (
            HttpContext http, IAntiforgery antiforgery, BrowserAccounts accounts,
            SignInManager<DcmsUser> signInManager, IPlatformSettings settings, string? returnUrl, string? error, string? email, bool? add) =>
        {
            var csrf = CsrfField(http, antiforgery);
            if (add != true && error is null && string.IsNullOrEmpty(email))
            {
                var current = await http.AuthenticateAsync(IdentityConstants.ApplicationScheme);
                var currentLogin = current.Succeeded
                    ? current.Properties?.GetString(LoginSessions.PropertyItem)
                    : null;
                var list = await accounts.ListAsync(http, currentLogin, http.RequestAborted);
                if (list.Count > 0)
                {
                    return Results.Content(ChooserPage(returnUrl, list, csrf), "text/html");
                }
            }
            return Results.Content(LoginPage(returnUrl, error, await GoogleEnabledAsync(signInManager), csrf, email,
                signupOpen: !SignupGate.Closed(settings), settings), "text/html");
        });

        // Sign in as an account this browser already holds a live login for: no password,
        // because the browser proves it holds that login the same way identity's own cookie
        // would — the HttpOnly device cookie the row is bound to. The login id is carried over,
        // so every console already running on it stays on it.
        app.MapPost("/account/switch", async (
            HttpContext http, BrowserAccounts accounts, SignInManager<DcmsUser> signInManager,
            IAuditRecorder audit, DcmsMetrics metrics,
            [FromForm] Guid id, [FromForm] string? returnUrl, CancellationToken ct) =>
        {
            if (await accounts.FindLiveAsync(http, id, ct) is not var (user, loginSessionId))
            {
                // Signed out between rendering the list and the click, or not this browser's.
                // Back to the list, which now says which.
                return Results.Redirect($"/account/login{QueryReturn(returnUrl)}");
            }

            var properties = new AuthenticationProperties();
            properties.Items[LoginSessions.PropertyItem] = loginSessionId;
            await signInManager.SignInAsync(user, properties, authenticationMethod: "switch");

            audit.Declare(AuditActions.AccountSwitched)
                .Platform()
                .As(AuditCategory.Auth)
                .About(user.Id);
            metrics.Login("switch", "succeeded");
            return Results.Redirect(SafeReturnUrl(returnUrl));
        }).WithAudit(AuditActions.AccountSwitched, category: AuditCategory.Auth);

        // "Remove from this browser". Ends the login too — see BrowserAccounts.ForgetAsync.
        app.MapPost("/account/forget", async (
            HttpContext http, BrowserAccounts accounts,
            [FromForm] Guid id, [FromForm] string? returnUrl, CancellationToken ct) =>
        {
            await accounts.ForgetAsync(http, id, ct);
            return Results.Redirect($"/account/login{QueryReturn(returnUrl)}");
        }).WithAudit(AuditActions.AccountRemoved, category: AuditCategory.Auth);

        app.MapPost("/account/login", async (
            SignInManager<DcmsUser> signInManager,
            UserManager<DcmsUser> userManager,
            ForgejoUserSync forgejo,
            IAuditRecorder audit,
            DcmsMetrics metrics,
            [FromForm] string email,
            [FromForm] string password,
            [FromForm] string? returnUrl,
            CancellationToken ct) =>
        {
            // By email, not by username: an account made with Google has a username of its own.
            var user = await userManager.FindByEmailAsync(email);
            var result = user is null
                ? Microsoft.AspNetCore.Identity.SignInResult.Failed
                : await signInManager.PasswordSignInAsync(user, password, isPersistent: false, lockoutOnFailure: true);
            // An unconfirmed account (IsNotAllowed) gets the same answer as a wrong password. Telling
            // it apart only for the right password was a password check outside the lockout, so
            // unlimited guessing (F202); the error offers the confirmation link to everyone instead.
            if (!result.Succeeded)
            {
                // A lockout is a different story from a wrong password — one is a user who
                // mistyped, the other is a pattern worth looking at — so they are separate
                // actions rather than one event with a flag.
                var entry = audit.Declare(result.IsLockedOut ? AuditActions.LoginLockedOut : AuditActions.LoginFailed)
                    .Platform()
                    .As(AuditCategory.Auth, result.IsLockedOut ? AuditSeverity.Warning : AuditSeverity.Notice)
                    // The address is recorded even when no account matches: repeated failures
                    // against unknown addresses are exactly what an investigator looks for.
                    .With("email", email)
                    .Failed(result.IsLockedOut ? "locked-out" : "invalid-credentials");
                if (user is not null)
                {
                    entry.About(user.Id);
                }

                // Counted as well as recorded. The audit entry answers "who tried"; this
                // answers "is the rate abnormal", which is a question about the shape of the
                // last hour and not about any one attempt. No email or address as a label —
                // that would be both unbounded and a disclosure.
                metrics.Login("password", result.IsLockedOut ? "lockedout" : "failed");

                return Results.Redirect($"/account/login?error=1&returnUrl={Uri.EscapeDataString(returnUrl ?? "/")}");
            }

            // Self-heal: login is the one place we have the plaintext for existing users, so
            // it is where a Forgejo mirror that drifted out of band gets repaired.
            //
            // DEFERRED AND CONDITIONAL. Inline, this put an unconditional Forgejo admin-API
            // PATCH on the critical path of every authentication: 421 ms of a 539 ms login,
            // against ~9 ms of Postgres for the sign-in itself. Deferring it to
            // ForgejoSyncWorker took that off the request but still rewrote an unchanged
            // password fifteen seconds later, and still wrote an outbox row here. Neither is
            // needed on a mirror that is already current -- every path that CHANGES a
            // credential syncs inline -- so the common sign-in now does neither.
            // See ForgejoUserSync.DeferLoginResyncAsync for when it does still fire.
            await forgejo.DeferLoginResyncAsync(user!, password, ct);

            audit.Declare(AuditActions.LoginSucceeded)
                .Platform()
                .As(AuditCategory.Auth)
                .With("method", "password")
                .About(user!.Id);

            metrics.Login("password", "succeeded");

            return Results.Redirect(SafeReturnUrl(returnUrl));
        }).WithAudit(AuditActions.LoginSucceeded, category: AuditCategory.Auth);

        app.MapGet("/account/register", async (
            HttpContext http, IAntiforgery antiforgery, IPlatformSettings settings,
            SignInManager<DcmsUser> signInManager, string? returnUrl, string? error) =>
            Results.Content(RegisterPage(returnUrl, error, await GoogleEnabledAsync(signInManager), CsrfField(http, antiforgery), settings), "text/html"));

        app.MapPost("/account/register", async (
            HttpContext http, IAntiforgery antiforgery,
            UserManager<DcmsUser> userManager,
            SignInManager<DcmsUser> signInManager,
            ForgejoUserSync forgejo,
            DcmsMetrics metrics,
            IPlatformSettings settings,
            IdentityDbContext db,
            IEmailQueue emailQueue,
            ILoggerFactory loggerFactory,
            [FromForm] string email,
            [FromForm] string password,
            [FromForm] string confirmPassword,
            [FromForm] string? returnUrl,
            CancellationToken ct) =>
        {
            var googleEnabled = await GoogleEnabledAsync(signInManager);
            email = email?.Trim() ?? string.Empty;
            if (await SignupGate.CheckAsync(settings, db, email, ct) is not SignupRefusal.None and var refused)
            {
                return RegisterError(SignupGate.Message(refused, settings), returnUrl, googleEnabled, CsrfField(http, antiforgery), settings);
            }
            if (password != confirmPassword)
            {
                return RegisterError("Passwords do not match.", returnUrl, googleEnabled, CsrfField(http, antiforgery), settings);
            }

            var user = new DcmsUser
            {
                UserName = email,
                Email = email,
                DisplayName = email,
                EmailConfirmationRequired = SignupGate.ConfirmationRequired(settings),
            };
            var create = await userManager.CreateAsync(user, password);
            if (!create.Succeeded)
            {
                return RegisterError(FirstError(create), returnUrl, googleEnabled, CsrfField(http, antiforgery), settings);
            }

            // Mirror the new account into Forgejo with the same login + password -- but only once
            // the address is proven (F201). An account that must confirm first gets its mirror
            // from the login resync (DeferLoginResyncAsync) on its first sign-in after confirming,
            // which is the next time the plaintext exists; until then nobody can squat its address
            // on the git server.
            if (!user.EmailConfirmationRequired)
            {
                await forgejo.EnsureAsync(user, password, ct);
            }
            metrics.Signup("password");

            if (user.EmailConfirmationRequired)
            {
                await SendConfirmationAsync(http, userManager, emailQueue, loggerFactory, user, returnUrl, ct);
                return Results.Content(ConfirmSentPage(returnUrl, email, CsrfField(http, antiforgery)), "text/html");
            }

            return Results.Redirect(SafeReturnUrl(returnUrl));
        }).WithAudit(AuditActions.AccountRegistered, category: AuditCategory.Auth);

        // Confirming an address (ADR 0043): the emailed link, and a fresh one on request. The
        // resend answers the same whether or not the address has an account waiting.
        app.MapGet("/account/confirm-email", async (
            UserManager<DcmsUser> userManager, string? userId, string? token, string? returnUrl) =>
        {
            var user = string.IsNullOrEmpty(userId) ? null : await userManager.FindByIdAsync(userId);
            var confirmed = user is not null && !string.IsNullOrEmpty(token)
                && (user.EmailConfirmed || (await userManager.ConfirmEmailAsync(user, token)).Succeeded);
            return Results.Content(ConfirmedPage(returnUrl, confirmed), "text/html");
        });

        app.MapPost("/account/confirm-email/resend", async (
            HttpContext http, IAntiforgery antiforgery, UserManager<DcmsUser> userManager, IEmailQueue emailQueue,
            ILoggerFactory loggerFactory, [FromForm] string email, [FromForm] string? returnUrl, CancellationToken ct) =>
        {
            email = email?.Trim() ?? string.Empty;
            if (await userManager.FindByEmailAsync(email) is { EmailConfirmationRequired: true, EmailConfirmed: false } user)
            {
                await SendConfirmationAsync(http, userManager, emailQueue, loggerFactory, user, returnUrl, ct);
            }
            return Results.Content(ConfirmSentPage(returnUrl, email, CsrfField(http, antiforgery)), "text/html");
        }).WithAudit(AuditActions.EmailConfirmationRequested, category: AuditCategory.Auth);

        // Forgot password: enter an email, receive a reset link.
        app.MapGet("/account/forgot-password", (HttpContext http, IAntiforgery antiforgery, string? returnUrl) =>
            Results.Content(ForgotPasswordPage(returnUrl, sent: false, error: null, CsrfField(http, antiforgery)), "text/html"));

        app.MapPost("/account/forgot-password", async (
            HttpContext context, IAntiforgery antiforgery,
            UserManager<DcmsUser> userManager,
            IEmailQueue emailQueue,
            ILoggerFactory loggerFactory,
            [FromForm] string email,
            [FromForm] string? returnUrl,
            CancellationToken ct) =>
        {
            email = email?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(email))
            {
                return Results.Content(ForgotPasswordPage(returnUrl, sent: false, "Please enter your email.", CsrfField(context, antiforgery)), "text/html");
            }

            // Only send when the account exists AND has a usable password (Google-only
            // accounts have none). Either way the response is identical so the form
            // never reveals whether an address is registered.
            var user = await userManager.FindByEmailAsync(email);
            if (user is not null && await userManager.HasPasswordAsync(user))
            {
                try
                {
                    await SendPasswordResetAsync(userManager, emailQueue, user,
                        RealmAccountEndpoints.PublicOrigin(context.RequestServices.GetRequiredService<IConfiguration>()), returnUrl, ct);
                }
                catch (Exception ex)
                {
                    // Don't leak queueing failures to the form (still no enumeration);
                    // log so the operator can see it. Delivery problems past this point
                    // are email-worker's to retry and report.
                    loggerFactory.CreateLogger("Account").LogError(ex, "Failed to queue password-reset email.");
                }
            }

            return Results.Content(ForgotPasswordPage(returnUrl, sent: true, error: null, string.Empty), "text/html");
        }).WithAudit(AuditActions.PasswordResetRequested, category: AuditCategory.Auth);

        // Reset password: reached via the emailed link (email + token in the query).
        app.MapGet("/account/reset-password", (HttpContext http, IAntiforgery antiforgery, string? email, string? token, string? returnUrl) =>
        {
            if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(token))
            {
                return Results.Content(ResetInvalidPage(), "text/html");
            }
            return Results.Content(ResetPasswordPage(email, token, returnUrl, error: null, CsrfField(http, antiforgery)), "text/html");
        });

        app.MapPost("/account/reset-password", async (
            HttpContext http, IAntiforgery antiforgery,
            UserManager<DcmsUser> userManager,
            ForgejoUserSync forgejo,
            IOpenIddictTokenManager tokens,
            IOpenIddictAuthorizationManager authorizations,
            [FromForm] string email,
            [FromForm] string token,
            [FromForm] string password,
            [FromForm] string confirmPassword,
            [FromForm] string? returnUrl,
            CancellationToken ct) =>
        {
            if (password != confirmPassword)
            {
                return Results.Content(ResetPasswordPage(email, token, returnUrl, "Passwords do not match.", CsrfField(http, antiforgery)), "text/html");
            }

            var user = await userManager.FindByEmailAsync(email);
            if (user is null)
            {
                // Same generic failure as a bad token — don't reveal whether the email exists.
                return Results.Content(ResetPasswordPage(email, token, returnUrl, "This reset link is invalid or has expired.", CsrfField(http, antiforgery)), "text/html");
            }

            var result = await userManager.ResetPasswordAsync(user, token, password);
            if (!result.Succeeded)
            {
                return Results.Content(ResetPasswordPage(email, token, returnUrl, FirstError(result), CsrfField(http, antiforgery)), "text/html");
            }

            // Propagate the new password to Forgejo so git credentials stay in sync.
            await forgejo.EnsureAsync(user, password, ct);

            // SEC-05: a reset is a recovery from a lost/compromised password — kill any sessions
            // that were minted under the old one.
            await UserSessionRevoker.RevokeAllAsync(tokens, authorizations, userManager, user, ct);

            return Results.Content(ResetDonePage(returnUrl), "text/html");
        }).WithAudit(AuditActions.PasswordResetCompleted, category: AuditCategory.Auth);

        // Google SSO: kick off the challenge, then handle the callback.
        app.MapGet("/account/external/google", async (
            SignInManager<DcmsUser> signInManager, string? returnUrl) =>
        {
            if (!await GoogleEnabledAsync(signInManager))
            {
                return Results.Redirect($"/account/login?returnUrl={Uri.EscapeDataString(returnUrl ?? "/")}");
            }
            var callback = "/account/external/callback?returnUrl=" + Uri.EscapeDataString(returnUrl ?? "/");
            var properties = signInManager.ConfigureExternalAuthenticationProperties(GoogleScheme, callback);
            return Results.Challenge(properties, [GoogleScheme]);
        });

        app.MapGet("/account/external/callback", async (
            HttpContext http, IAntiforgery antiforgery,
            UserManager<DcmsUser> userManager,
            SignInManager<DcmsUser> signInManager, IPlatformSettings settings, IdentityDbContext db,
            string? returnUrl, CancellationToken ct) =>
        {
            var info = await signInManager.GetExternalLoginInfoAsync();
            // Coming back from Google proves the scheme exists; only the platform's switch can refuse it here.
            if (info is null || !settings.Bool(PlatformSettings.GoogleEnabled))
            {
                return Results.Redirect($"/account/login?error=external&returnUrl={Uri.EscapeDataString(returnUrl ?? "/")}");
            }

            // Already linked → sign straight in.
            var signIn = await signInManager.ExternalLoginSignInAsync(
                info.LoginProvider, info.ProviderKey, isPersistent: false, bypassTwoFactor: true);
            if (signIn.Succeeded)
            {
                return Results.Redirect(SafeReturnUrl(returnUrl));
            }

            // An account already owns this email → offer to add Google to it. Emails are
            // unique, so creating a second account would only fail further on.
            var email = info.Principal.FindFirstValue(ClaimTypes.Email);
            if (!string.IsNullOrEmpty(email) && await userManager.FindByEmailAsync(email) is { } existing)
            {
                return GoogleVerifiedEmail(info)
                    ? Results.Content(LinkExternalPage(returnUrl, email, await LinkNeedsPasswordAsync(userManager, existing), error: null, CsrfField(http, antiforgery)), "text/html")
                    : Results.Redirect($"/account/login?error=external&returnUrl={Uri.EscapeDataString(returnUrl ?? "/")}");
            }

            // New user: the account is created with the email confirmed, so Google must have proved it.
            if (!GoogleVerifiedEmail(info))
            {
                return Results.Redirect($"/account/login?error=external&returnUrl={Uri.EscapeDataString(returnUrl ?? "/")}");
            }

            // The platform decides whether there may be one (ADR 0043).
            if (await SignupGate.CheckAsync(settings, db, email ?? string.Empty, ct) is not SignupRefusal.None and var refused)
            {
                return Results.Redirect($"/account/login?error=signup-{refused.ToString().ToLowerInvariant()}&returnUrl={Uri.EscapeDataString(returnUrl ?? "/")}");
            }

            // New user → ask for a username before creating the local account. The
            // external cookie set during the challenge still carries the provider
            // info, so GetExternalLoginInfoAsync works again on the POST below.
            var suggested = SuggestUsername(email, info.Principal.FindFirstValue(ClaimTypes.Name));
            return Results.Content(CompleteExternalPage(returnUrl, email, suggested, error: null, CsrfField(http, antiforgery)), "text/html");
        });

        app.MapPost("/account/external/complete", async (
            HttpContext http, IAntiforgery antiforgery,
            UserManager<DcmsUser> userManager,
            SignInManager<DcmsUser> signInManager,
            ForgejoUserSync forgejo,
            IPlatformSettings settings,
            IdentityDbContext db,
            [FromForm] string username,
            [FromForm] string? returnUrl,
            CancellationToken ct) =>
        {
            var info = await signInManager.GetExternalLoginInfoAsync();
            // Posted directly, not only via the callback: the new account trusts this email as confirmed.
            if (info is null || !GoogleVerifiedEmail(info))
            {
                return Results.Redirect($"/account/login?error=external&returnUrl={Uri.EscapeDataString(returnUrl ?? "/")}");
            }

            var email = info.Principal.FindFirstValue(ClaimTypes.Email);
            username = username?.Trim() ?? string.Empty;
            if (await SignupGate.CheckAsync(settings, db, email ?? string.Empty, ct) is not SignupRefusal.None and var refused)
            {
                return Results.Redirect($"/account/login?error=signup-{refused.ToString().ToLowerInvariant()}&returnUrl={Uri.EscapeDataString(returnUrl ?? "/")}");
            }

            if (string.IsNullOrWhiteSpace(username))
            {
                return Results.Content(CompleteExternalPage(returnUrl, email, username, "Please choose a username.", CsrfField(http, antiforgery)), "text/html");
            }
            // An address as a username would keep its owner from registering with it.
            if (username.Contains('@'))
            {
                return Results.Content(CompleteExternalPage(returnUrl, email, username, "A username cannot contain @.", CsrfField(http, antiforgery)), "text/html");
            }
            if (await userManager.FindByNameAsync(username) is not null)
            {
                return Results.Content(CompleteExternalPage(returnUrl, email, username, "That username is already taken.", CsrfField(http, antiforgery)), "text/html");
            }

            var user = new DcmsUser
            {
                UserName = username,
                Email = email,
                EmailConfirmed = true, // Google has verified the address.
                DisplayName = info.Principal.FindFirstValue(ClaimTypes.Name) ?? username,
            };
            var create = await userManager.CreateAsync(user);
            if (!create.Succeeded)
            {
                return Results.Content(CompleteExternalPage(returnUrl, email, username, FirstError(create), CsrfField(http, antiforgery)), "text/html");
            }

            var link = await userManager.AddLoginAsync(user, info);
            if (!link.Succeeded)
            {
                return Results.Content(CompleteExternalPage(returnUrl, email, username, FirstError(link), CsrfField(http, antiforgery)), "text/html");
            }

            // Mirror into Forgejo with no git password (Google-only account). The Web IDE
            // prompts them to set a password or add an SSH key before cloning.
            await forgejo.EnsureAsync(user, password: null, ct);

            await signInManager.SignInAsync(user, isPersistent: false);
            return Results.Redirect(SafeReturnUrl(returnUrl));
        }).WithAudit(AuditActions.SsoLinked, category: AuditCategory.Auth);

        // Add Google to the existing account that owns its email, on the user's say-so. The
        // email is the only proof of ownership here, so it must be one Google verified.
        app.MapPost("/account/external/link", async (
            HttpContext http, IAntiforgery antiforgery,
            UserManager<DcmsUser> userManager,
            SignInManager<DcmsUser> signInManager,
            IAuditRecorder audit,
            [FromForm] string? password,
            [FromForm] string? returnUrl) =>
        {
            var info = await signInManager.GetExternalLoginInfoAsync();
            var email = info?.Principal.FindFirstValue(ClaimTypes.Email);
            var user = string.IsNullOrEmpty(email) ? null : await userManager.FindByEmailAsync(email);
            if (info is null || user is null || !GoogleVerifiedEmail(info))
            {
                return Results.Redirect($"/account/login?error=external&returnUrl={Uri.EscapeDataString(returnUrl ?? "/")}");
            }

            var needsPassword = await LinkNeedsPasswordAsync(userManager, user);
            // The sign-in below does not look at a lock, an operator's or one after wrong passwords.
            if (await userManager.IsLockedOutAsync(user))
            {
                audit.Declare(AuditActions.LoginLockedOut).Platform().As(AuditCategory.Auth, AuditSeverity.Warning).About(user.Id).Failed("locked-out");
                return Results.Redirect($"/account/login?error=1&returnUrl={Uri.EscapeDataString(returnUrl ?? "/")}");
            }
            if (needsPassword && !await userManager.CheckPasswordAsync(user, password ?? string.Empty))
            {
                await userManager.AccessFailedAsync(user);
                audit.Declare(AuditActions.LoginFailed).Platform().As(AuditCategory.Auth, AuditSeverity.Notice).About(user.Id).Failed("invalid-credentials");
                return Results.Content(LinkExternalPage(returnUrl, user.Email!, needsPassword, "That is not this account's password.", CsrfField(http, antiforgery)), "text/html");
            }

            user.EmailConfirmed = true; // Google has verified the address. Saved with the login.
            var link = await userManager.AddLoginAsync(user, info);
            if (!link.Succeeded)
            {
                return Results.Content(LinkExternalPage(returnUrl, user.Email!, needsPassword, FirstError(link), CsrfField(http, antiforgery)), "text/html");
            }

            await signInManager.SignInAsync(user, isPersistent: false);
            return Results.Redirect(SafeReturnUrl(returnUrl));
        }).WithAudit(AuditActions.SsoLinkedToExisting, category: AuditCategory.Auth);

        return app;
    }

    // Mapped from Google's userinfo in Program.cs. A Google account can carry an address it never
    // proved it owns; linking on one of those would hand over whoever's account has it here.
    private static bool GoogleVerifiedEmail(ExternalLoginInfo info) =>
        string.Equals(info.Principal.FindFirstValue("email_verified"), "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whoever registered this account never proved the address is theirs, so it may be a stranger's,
    /// made to share it with the owner once they come by with Google. The password tells them apart;
    /// the owner of the address who does not have it resets it by email, which shuts the stranger out.
    /// </summary>
    private static async Task<bool> LinkNeedsPasswordAsync(UserManager<DcmsUser> userManager, DcmsUser user) =>
        !user.EmailConfirmed && await userManager.HasPasswordAsync(user);

    /// <summary>Configured here, and not switched off by the platform (ADR 0043).</summary>
    private static async Task<bool> GoogleEnabledAsync(SignInManager<DcmsUser> signInManager)
    {
        if (!signInManager.Context.RequestServices.GetRequiredService<IPlatformSettings>().Bool(PlatformSettings.GoogleEnabled)) return false;
        var schemes = await signInManager.GetExternalAuthenticationSchemesAsync();
        return schemes.Any(s => s.Name == GoogleScheme);
    }

    private static IResult RegisterError(string message, string? returnUrl, bool googleEnabled, string csrf, IPlatformSettings settings) =>
        Results.Content(RegisterPage(returnUrl, message, googleEnabled, csrf, settings), "text/html");

    private static async Task SendConfirmationAsync(
        HttpContext http, UserManager<DcmsUser> userManager, IEmailQueue emailQueue, ILoggerFactory loggerFactory,
        DcmsUser user, string? returnUrl, CancellationToken ct)
    {
        var token = await userManager.GenerateEmailConfirmationTokenAsync(user);
        // The configured address, never the request's Host: whoever sends the request picks that one.
        var link = $"{RealmAccountEndpoints.PublicOrigin(http.RequestServices.GetRequiredService<IConfiguration>())}/account/confirm-email?userId={user.Id}&token={Uri.EscapeDataString(token)}"
                   + (string.IsNullOrEmpty(returnUrl) ? "" : "&returnUrl=" + Uri.EscapeDataString(returnUrl));
        try
        {
            await emailQueue.EnqueueAsync(new EmailMessage(
                Recipients: [user.Email!],
                Subject: "Confirm your DCMS email address",
                HtmlBody: $$"""
                    <div style="font-family:system-ui,sans-serif;color:#0f172a;line-height:1.5">
                      <h2 style="font-size:1.1rem">Confirm your email address</h2>
                      <p>Confirm this address to finish creating your DCMS account. If you did not sign up, you can ignore this email.</p>
                      <p style="margin:1.5rem 0">
                        <a href="{{Enc(link)}}" style="background:#0f172a;color:#fff;padding:.65rem 1.25rem;border-radius:.375rem;text-decoration:none;display:inline-block">Confirm address</a>
                      </p>
                      <p style="font-size:.85rem;color:#475569">Or paste this link into your browser:<br /><a href="{{Enc(link)}}">{{Enc(link)}}</a></p>
                    </div>
                    """,
                Purpose: "email-confirmation"), ct);
        }
        catch (Exception ex)
        {
            // The page says to look for the mail and offers another; a queue outage is the operator's to see.
            loggerFactory.CreateLogger("Account").LogError(ex, "Failed to queue an email confirmation.");
        }
    }

    private static string ConfirmSentPage(string? returnUrl, string email, string csrf) => Layout("DCMS — Confirm your email", $$"""
        <form method="post" action="/account/confirm-email/resend">
          {{csrf}}
          <h1>Check your email</h1>
          <p>If {{Enc(email)}} has an account waiting, a link to confirm it is on its way. Follow it, then sign in.</p>
          <input type="hidden" name="email" value="{{Enc(email)}}" />
          <input type="hidden" name="returnUrl" value="{{Enc(returnUrl)}}" />
          <button type="submit">Send the link again</button>
          <p class="alt"><a href="/account/login{{QueryReturn(returnUrl)}}">Back to sign in</a></p>
        </form>
        """);

    private static string ConfirmedPage(string? returnUrl, bool confirmed) => Layout("DCMS — Confirm your email", $$"""
        <main class="card">
          <h1>{{(confirmed ? "Email confirmed" : "This link does not work")}}</h1>
          <p>{{(confirmed ? "Your address is confirmed. You can sign in now." : "It may have expired or been replaced by a newer one. Sign in to have another sent.")}}</p>
          <p class="alt"><a href="/account/login{{QueryReturn(returnUrl)}}">Sign in</a></p>
        </main>
        """);

    private static string FirstError(IdentityResult result) =>
        result.Errors.FirstOrDefault()?.Description ?? "Something went wrong. Please try again.";

    private static string SuggestUsername(string? email, string? name)
    {
        var local = email?.Split('@').FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(local)) return local;
        return name?.Replace(" ", string.Empty) ?? string.Empty;
    }

    // Prevent open redirects: only allow local paths. Not "//host" (protocol-relative), and not
    // "/\host" either -- browsers read a backslash as a slash, so that is "//host" in disguise --
    // nor anything with a control character a browser might strip on the way.
    internal static string SafeReturnUrl(string? returnUrl)
        => !string.IsNullOrEmpty(returnUrl) && returnUrl[0] == '/'
           && (returnUrl.Length == 1 || (returnUrl[1] != '/' && returnUrl[1] != '\\'))
           && !returnUrl.Any(char.IsControl)
            ? returnUrl
            : "/";

    private static string LoginPage(
        string? returnUrl, string? error, bool googleEnabled, string csrf, string? email, bool signupOpen, IPlatformSettings settings)
    {
        var autofocus = string.IsNullOrEmpty(email) ? ("autofocus", "") : ("", "autofocus");
        var errorBlock = error switch
        {
            null => string.Empty,
            "signup-closed" => ErrorBlock(SignupGate.Message(SignupRefusal.Closed, settings)),
            "signup-notinvited" => ErrorBlock(SignupGate.Message(SignupRefusal.NotInvited, settings)),
            "signup-domain" => ErrorBlock(SignupGate.Message(SignupRefusal.Domain, settings)),
            // Covers an unconfirmed account too, without saying which (F202). The resend answers
            // the same for any address, so offering it to everyone discloses nothing.
            _ => ErrorBlock("Invalid email or password, or this address isn't confirmed yet: check your inbox for the link.")
                + $"""<button type="submit" formaction="/account/confirm-email/resend" formnovalidate class="secondary">Send the confirmation link again</button>""",
        };
        var signup = signupOpen
            ? $"""<p class="alt">Don't have an account? <a href="/account/register{QueryReturn(returnUrl)}">Sign up</a></p>"""
            : string.Empty;
        var body = $$"""
            <form method="post" action="/account/login">
              {{csrf}}
              <h1>Sign in to DCMS</h1>
              {{errorBlock}}
              <input type="hidden" name="returnUrl" value="{{Enc(returnUrl)}}" />
              <label for="email">Email</label>
              <input id="email" name="email" type="email" autocomplete="username" value="{{Enc(email)}}" required {{autofocus.Item1}} />
              <label for="password">Password</label>
              <input id="password" name="password" type="password" autocomplete="current-password" required {{autofocus.Item2}} />
              <p class="forgot"><a href="/account/forgot-password{{QueryReturn(returnUrl)}}">Forgot password?</a></p>
              <button type="submit">Sign in</button>
              {{GoogleBlock(googleEnabled, returnUrl)}}
              {{signup}}
            </form>
            """;
        return Layout("DCMS — Sign in", body);
    }

    /// <summary>
    /// The accounts this browser has signed in with. One form per live account (a POST, so a
    /// link on someone else's page cannot switch who you are), and a plain link for a
    /// signed-out one, which needs its password again.
    /// </summary>
    private static string ChooserPage(string? returnUrl, IReadOnlyList<BrowserAccountView> accounts, string csrf)
    {
        var ret = $"<input type=\"hidden\" name=\"returnUrl\" value=\"{Enc(returnUrl)}\" />";
        var items = string.Join("\n", accounts.Select(a =>
        {
            var initial = Enc(string.IsNullOrEmpty(a.Name) ? "?" : a.Name[..1].ToUpperInvariant());
            var status = a.LoggedIn
                ? "<span class=\"status live\">Logged in</span>"
                : "<span class=\"status out\">Signed out</span>";
            var current = a.Current && a.LoggedIn ? " <span class=\"current\">current</span>" : string.Empty;
            var who = $$"""
                <span class="avatar" aria-hidden="true">{{initial}}</span>
                <span class="who"><span class="name">{{Enc(a.Name)}}{{current}}</span><span class="mail">{{Enc(a.Email)}}</span></span>
                {{status}}
                """;
            var pick = a.LoggedIn
                ? $$"""
                    <form method="post" action="/account/switch">
                      {{csrf}}{{ret}}
                      <input type="hidden" name="id" value="{{a.Id}}" />
                      <button type="submit" class="account">{{who}}</button>
                    </form>
                    """
                : $"<a class=\"account\" href=\"/account/login?email={Uri.EscapeDataString(a.Email)}{(string.IsNullOrEmpty(returnUrl) ? "" : "&returnUrl=" + Uri.EscapeDataString(returnUrl))}\">{who}</a>";
            return $$"""
                <li>
                  {{pick}}
                  <form method="post" action="/account/forget" class="forget">
                    {{csrf}}{{ret}}
                    <input type="hidden" name="id" value="{{a.Id}}" />
                    <button type="submit" title="Remove from this browser" aria-label="Remove {{Enc(a.Email)}} from this browser">&times;</button>
                  </form>
                </li>
                """;
        }));
        var add = string.IsNullOrEmpty(returnUrl)
            ? "/account/login?add=true"
            : "/account/login?add=true&returnUrl=" + Uri.EscapeDataString(returnUrl);
        var body = $$"""
            <main class="card">
              <h1>Choose an account</h1>
              <ul class="accounts">
                {{items}}
              </ul>
              <a class="another" href="{{Enc(add)}}">Use another account</a>
            </main>
            """;
        return Layout("DCMS — Choose an account", body);
    }

    private static string RegisterPage(string? returnUrl, string? error, bool googleEnabled, string csrf, IPlatformSettings settings)
    {
        if (SignupGate.Closed(settings))
        {
            return Layout("DCMS — Sign up", $$"""
                <main class="card">
                  <h1>Sign-up is closed</h1>
                  <p>New accounts cannot be made on this platform.</p>
                  <p class="alt"><a href="/account/login{{QueryReturn(returnUrl)}}">Sign in</a></p>
                </main>
                """);
        }
        var errorBlock = error is null
            ? SignupGate.Notice(settings) is { } notice ? $"<p class=\"notice\">{Enc(notice)}</p>" : string.Empty
            : ErrorBlock(error);
        var min = settings.Int(PlatformSettings.PasswordMinLength);
        var body = $$"""
            <form method="post" action="/account/register">
              {{csrf}}
              <h1>Create your DCMS account</h1>
              {{errorBlock}}
              <input type="hidden" name="returnUrl" value="{{Enc(returnUrl)}}" />
              <label for="email">Email</label>
              <input id="email" name="email" type="email" autocomplete="username" required autofocus />
              <label for="password">Password</label>
              <input id="password" name="password" type="password" autocomplete="new-password" minlength="{{min}}" required />
              <label for="confirmPassword">Confirm password</label>
              <input id="confirmPassword" name="confirmPassword" type="password" autocomplete="new-password" minlength="{{min}}" required />
              <button type="submit">Sign up</button>
              {{GoogleBlock(googleEnabled, returnUrl)}}
              <p class="alt">Already have an account? <a href="/account/login{{QueryReturn(returnUrl)}}">Sign in</a></p>
            </form>
            """;
        return Layout("DCMS — Sign up", body);
    }

    private static string CompleteExternalPage(string? returnUrl, string? email, string? username, string? error, string csrf)
    {
        var errorBlock = error is null ? string.Empty : ErrorBlock(error);
        var emailBlock = string.IsNullOrEmpty(email)
            ? string.Empty
            : $"<label>Email</label><input type=\"email\" value=\"{Enc(email)}\" disabled />";
        var body = $$"""
            <form method="post" action="/account/external/complete">
              {{csrf}}
              <h1>Choose a username</h1>
              <p class="lead">You're almost done. Pick a username to finish creating your account.</p>
              {{errorBlock}}
              <input type="hidden" name="returnUrl" value="{{Enc(returnUrl)}}" />
              {{emailBlock}}
              <label for="username">Username</label>
              <input id="username" name="username" type="text" autocomplete="username" value="{{Enc(username)}}" required autofocus />
              <button type="submit">Finish sign up</button>
            </form>
            """;
        return Layout("DCMS — Choose a username", body);
    }

    private static string LinkExternalPage(string? returnUrl, string email, bool askPassword, string? error, string csrf)
    {
        var errorBlock = error is null ? string.Empty : ErrorBlock(error);
        var passwordBlock = askPassword
            ? $$"""
              <label for="password">Password of that account</label>
              <input id="password" name="password" type="password" autocomplete="current-password" required autofocus />
              <p class="alt"><a href="/account/forgot-password{{QueryReturn(returnUrl)}}">Not yours, or forgotten? Set a new password by email</a></p>
              """
            : string.Empty;
        var body = $$"""
            <form method="post" action="/account/external/link">
              {{csrf}}
              <h1>Connect Google?</h1>
              <p class="lead">An account for <strong>{{Enc(email)}}</strong> already exists. Do you want to add Google as a way to sign in to it?</p>
              {{errorBlock}}
              <input type="hidden" name="returnUrl" value="{{Enc(returnUrl)}}" />
              {{passwordBlock}}
              <button type="submit" {{(askPassword ? "" : "autofocus")}}>Yes, connect Google</button>
              <p class="alt"><a href="/account/login{{QueryReturn(returnUrl)}}">No, back to sign in</a></p>
            </form>
            """;
        return Layout("DCMS — Connect Google", body);
    }

    private static string ForgotPasswordPage(string? returnUrl, bool sent, string? error, string csrf)
    {
        if (sent)
        {
            var back = $"<p class=\"alt\"><a href=\"/account/login{QueryReturn(returnUrl)}\">Back to sign in</a></p>";
            return Layout("DCMS — Check your email", $$"""
                <form>
                  <h1>Check your email</h1>
                  <p class="notice">If an account exists for that email, we've sent a link to reset your password. The link expires shortly.</p>
                  {{back}}
                </form>
                """);
        }

        var errorBlock = error is null ? string.Empty : ErrorBlock(error);
        var body = $$"""
            <form method="post" action="/account/forgot-password">
              {{csrf}}
              <h1>Reset your password</h1>
              <p class="lead">Enter your email and we'll send you a link to reset your password.</p>
              {{errorBlock}}
              <input type="hidden" name="returnUrl" value="{{Enc(returnUrl)}}" />
              <label for="email">Email</label>
              <input id="email" name="email" type="email" autocomplete="username" required autofocus />
              <button type="submit">Send reset link</button>
              <p class="alt"><a href="/account/login{{QueryReturn(returnUrl)}}">Back to sign in</a></p>
            </form>
            """;
        return Layout("DCMS — Reset your password", body);
    }

    private static string ResetPasswordPage(string email, string token, string? returnUrl, string? error, string csrf)
    {
        var errorBlock = error is null ? string.Empty : ErrorBlock(error);
        var body = $$"""
            <form method="post" action="/account/reset-password">
              {{csrf}}
              <h1>Choose a new password</h1>
              {{errorBlock}}
              <input type="hidden" name="email" value="{{Enc(email)}}" />
              <input type="hidden" name="token" value="{{Enc(token)}}" />
              <input type="hidden" name="returnUrl" value="{{Enc(returnUrl)}}" />
              <label for="password">New password</label>
              <input id="password" name="password" type="password" autocomplete="new-password" minlength="8" required autofocus />
              <label for="confirmPassword">Confirm password</label>
              <input id="confirmPassword" name="confirmPassword" type="password" autocomplete="new-password" minlength="8" required />
              <button type="submit">Reset password</button>
            </form>
            """;
        return Layout("DCMS — Choose a new password", body);
    }

    private static string ResetDonePage(string? returnUrl)
    {
        var body = $$"""
            <form>
              <h1>Password updated</h1>
              <p class="notice">Your password has been reset. You can now sign in with your new password.</p>
              <p class="alt"><a href="/account/login{{QueryReturn(returnUrl)}}">Go to sign in</a></p>
            </form>
            """;
        return Layout("DCMS — Password updated", body);
    }

    private static string ResetInvalidPage()
    {
        var body = """
            <form>
              <h1>Invalid reset link</h1>
              <p class="lead">This password-reset link is invalid or has expired. Please request a new one.</p>
              <p class="alt"><a href="/account/forgot-password">Request a new link</a></p>
            </form>
            """;
        return Layout("DCMS — Invalid reset link", body);
    }

    // Builds the absolute reset link from the current request. Behind the edge the
    // ForwardedHeaders middleware makes Scheme/Host the public origin
    // (https://admin.highgeek.eu), so the link is externally clickable. The token
    // contains base64 characters, so both it and the email are URL-encoded.
    /// <summary>Queues a password-reset email: the forgot-password form, and an operator from the console.</summary>
    internal static async Task SendPasswordResetAsync(
        UserManager<DcmsUser> userManager, IEmailQueue emailQueue, DcmsUser user, string origin, string? returnUrl, CancellationToken ct)
    {
        var token = await userManager.GeneratePasswordResetTokenAsync(user);
        await emailQueue.EnqueueAsync(new EmailMessage(
            Recipients: [user.Email!],
            Subject: "Reset your DCMS password",
            HtmlBody: ResetEmailBody(BuildResetLink(origin, user.Email!, token, returnUrl)),
            Purpose: "password-reset"), ct);
    }

    private static string BuildResetLink(string origin, string email, string token, string? returnUrl)
    {
        var url = $"{origin}/account/reset-password?email={Uri.EscapeDataString(email)}&token={Uri.EscapeDataString(token)}";
        if (!string.IsNullOrEmpty(returnUrl))
        {
            url += "&returnUrl=" + Uri.EscapeDataString(returnUrl);
        }
        return url;
    }

    private static string ResetEmailBody(string link) => $$"""
        <div style="font-family:system-ui,sans-serif;color:#0f172a;line-height:1.5">
          <h2 style="font-size:1.1rem">Reset your DCMS password</h2>
          <p>We received a request to reset your password. Click the button below to choose a new one. If you didn't request this, you can safely ignore this email.</p>
          <p style="margin:1.5rem 0">
            <a href="{{Enc(link)}}" style="background:#0f172a;color:#fff;padding:.65rem 1.25rem;border-radius:.375rem;text-decoration:none;display:inline-block">Reset password</a>
          </p>
          <p style="font-size:.85rem;color:#475569">Or paste this link into your browser:<br /><a href="{{Enc(link)}}">{{Enc(link)}}</a></p>
        </div>
        """;

    private static string GoogleBlock(bool enabled, string? returnUrl)
    {
        if (!enabled) return string.Empty;
        return $$"""
            <div class="divider"><span>or</span></div>
            <a class="google" href="/account/external/google{{QueryReturn(returnUrl)}}">
              <svg width="18" height="18" viewBox="0 0 48 48" aria-hidden="true"><path fill="#EA4335" d="M24 9.5c3.54 0 6.71 1.22 9.21 3.6l6.85-6.85C35.9 2.38 30.47 0 24 0 14.62 0 6.51 5.38 2.56 13.22l7.98 6.19C12.43 13.72 17.74 9.5 24 9.5z"/><path fill="#4285F4" d="M46.98 24.55c0-1.57-.15-3.09-.38-4.55H24v9.02h12.94c-.58 2.96-2.26 5.48-4.78 7.18l7.73 6c4.51-4.18 7.09-10.36 7.09-17.65z"/><path fill="#FBBC05" d="M10.53 28.59c-.48-1.45-.76-2.99-.76-4.59s.27-3.14.76-4.59l-7.98-6.19C.92 16.46 0 20.12 0 24c0 3.88.92 7.54 2.56 10.78l7.97-6.19z"/><path fill="#34A853" d="M24 48c6.48 0 11.93-2.13 15.89-5.81l-7.73-6c-2.15 1.45-4.92 2.3-8.16 2.3-6.26 0-11.57-4.22-13.47-9.91l-7.98 6.19C6.51 42.62 14.62 48 24 48z"/></svg>
              <span>Continue with Google</span>
            </a>
            """;
    }

    internal static string ErrorBlock(string message) => $"<p class=\"error\">{Enc(message)}</p>";

    private static string QueryReturn(string? returnUrl) =>
        string.IsNullOrEmpty(returnUrl) ? string.Empty : "?returnUrl=" + Uri.EscapeDataString(returnUrl);

    internal static string Enc(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

    internal static string Layout(string title, string body) => $$"""
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8" />
          <meta name="viewport" content="width=device-width, initial-scale=1" />
          <title>{{Enc(title)}}</title>
          <style>
            body { font-family: system-ui, sans-serif; background:#f1f5f9; display:flex; min-height:100vh; align-items:center; justify-content:center; margin:0; }
            form { background:#fff; padding:2rem; border-radius:.75rem; box-shadow:0 1px 3px rgba(0,0,0,.1); width:20rem; }
            h1 { font-size:1.25rem; margin:0 0 1rem; }
            p.lead { font-size:.85rem; color:#475569; margin:0 0 1rem; }
            label { display:block; font-size:.8rem; color:#475569; margin:.75rem 0 .25rem; }
            input { width:100%; padding:.5rem; border:1px solid #cbd5e1; border-radius:.375rem; box-sizing:border-box; }
            input:disabled { background:#f8fafc; color:#94a3b8; }
            button { margin-top:1.25rem; width:100%; padding:.6rem; background:#0f172a; color:#fff; border:0; border-radius:.375rem; cursor:pointer; font-size:.9rem; }
            button:hover { background:#1e293b; }
            .error { color:#dc2626; font-size:.85rem; margin:.5rem 0 0; }
            button.secondary { margin-top:.5rem; background:#fff; color:#0f172a; border:1px solid #cbd5e1; }
            button.secondary:hover { background:#f8fafc; }
            .notice { color:#166534; background:#f0fdf4; border:1px solid #bbf7d0; border-radius:.375rem; padding:.75rem; font-size:.85rem; margin:0 0 1rem; }
            p.forgot { text-align:right; font-size:.78rem; margin:.5rem 0 0; }
            p.forgot a { color:#2563eb; text-decoration:none; }
            p.forgot a:hover { text-decoration:underline; }
            .divider { display:flex; align-items:center; text-align:center; color:#94a3b8; font-size:.75rem; margin:1.25rem 0 .75rem; }
            .divider::before, .divider::after { content:""; flex:1; border-bottom:1px solid #e2e8f0; }
            .divider span { padding:0 .75rem; }
            a.google { display:flex; align-items:center; justify-content:center; gap:.5rem; width:100%; padding:.55rem; border:1px solid #cbd5e1; border-radius:.375rem; background:#fff; color:#0f172a; text-decoration:none; font-size:.9rem; box-sizing:border-box; }
            a.google:hover { background:#f8fafc; }
            p.alt { font-size:.8rem; color:#475569; text-align:center; margin:1.25rem 0 0; }
            p.alt a { color:#2563eb; text-decoration:none; }
            p.alt a:hover { text-decoration:underline; }
            main.card { background:#fff; padding:2rem; border-radius:.75rem; box-shadow:0 1px 3px rgba(0,0,0,.1); width:22rem; }
            main.card form { background:none; padding:0; box-shadow:none; width:auto; border-radius:0; }
            ul.accounts { list-style:none; margin:0; padding:0; }
            ul.accounts li { display:flex; align-items:center; gap:.25rem; border-bottom:1px solid #e2e8f0; }
            ul.accounts li > :first-child { flex:1; min-width:0; }
            .account { display:flex; align-items:center; gap:.75rem; width:100%; margin:0; padding:.75rem .25rem; background:none; color:#0f172a; border:0; border-radius:.375rem; text-align:left; text-decoration:none; font-size:.9rem; cursor:pointer; box-sizing:border-box; }
            .account:hover { background:#f8fafc; }
            .avatar { flex:none; width:2rem; height:2rem; border-radius:50%; background:#e2e8f0; color:#334155; display:flex; align-items:center; justify-content:center; font-weight:600; }
            .who { flex:1; min-width:0; display:flex; flex-direction:column; }
            .who .name, .who .mail { overflow:hidden; text-overflow:ellipsis; white-space:nowrap; }
            .who .mail { font-size:.78rem; color:#64748b; }
            .current { font-size:.7rem; color:#64748b; font-weight:400; }
            .status { flex:none; font-size:.72rem; border-radius:999px; padding:.15rem .5rem; }
            .status.live { color:#166534; background:#f0fdf4; }
            .status.out { color:#64748b; background:#f1f5f9; }
            form.forget button { margin:0; width:auto; padding:.25rem .5rem; background:none; color:#94a3b8; font-size:1.1rem; line-height:1; }
            form.forget button:hover { background:#f1f5f9; color:#dc2626; }
            a.another { display:block; margin-top:1rem; font-size:.85rem; color:#2563eb; text-decoration:none; }
            a.another:hover { text-decoration:underline; }
          </style>
        </head>
        <body>
          {{body}}
        </body>
        </html>
        """;
}
