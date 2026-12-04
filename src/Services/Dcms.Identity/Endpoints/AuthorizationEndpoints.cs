using Dcms.Identity.Signup;
using Dcms.Shared.Audit;
using Dcms.Shared.Audit.Http;
using System.Security.Claims;
using Dcms.Identity.Domain;
using Dcms.Identity.Realms;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Dcms.Identity.Endpoints;

/// <summary>
/// OpenIddict authorize / token / userinfo / logout endpoints.
/// Access tokens are signed JWTs (encryption disabled) so resource servers
/// validate them with plain JwtBearer against the discovery document.
/// </summary>
public static class AuthorizationEndpoints
{
    public static IEndpointRouteBuilder MapAuthorizationEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapMethods("/connect/authorize", ["GET", "POST"], AuthorizeAsync)
            .AuditExempt("Half of a sign-in that /account/login already records. A second record "
                       + "per authorize round-trip would double every login without adding a fact.");

        app.MapPost("/connect/token", ExchangeAsync)
            .WithAudit(AuditActions.TokenIssued, category: AuditCategory.Auth);

        app.MapMethods("/connect/userinfo", ["GET", "POST"], UserInfoAsync)
            .AuditExempt("Reads the caller's own claims. Called on every silent renew, and "
                       + "discloses nothing the caller did not already hold a token for.");

        app.MapMethods("/connect/logout", ["GET", "POST"], LogoutAsync)
            .WithAudit(AuditActions.Logout, category: AuditCategory.Auth);

        // The dcms CLI's device code (ADR 0031): the person signed in here approves the code their
        // terminal shows, and the terminal gets their token. Never without that click.
        app.MapGet("/connect/verify", VerifyPageAsync)
            .AuditExempt("Shows the code to approve; the approval itself is recorded.");
        app.MapPost("/connect/verify", VerifyAsync)
            .WithAudit(AuditActions.CliDeviceDecided, category: AuditCategory.Auth);
        return app;
    }

    private static async Task<IResult> AuthorizeAsync(
        HttpContext context,
        UserManager<DcmsUser> userManager,
        SignInManager<DcmsUser> signInManager,
        IOpenIddictScopeManager scopeManager)
    {
        var request = context.GetOpenIddictServerRequest()
                      ?? throw new InvalidOperationException("OpenIddict request not found.");

        // A tenant realm's client (ADR 0022): its own cookie, its own users, its own tokens.
        // Nothing below — the platform cookie, DcmsUser — is consulted for it.
        if (RealmClients.TryParse(request.ClientId, out var realmTenant))
        {
            return await RealmAuthorization.AuthorizeAsync(context, request, realmTenant);
        }

        // "Switch account" in a console. The chooser lists this browser's accounts whether or
        // not one is signed in, and hands back to this same authorization once one is picked —
        // minus the prompt, or picking would only show the chooser again.
        if (request.HasPromptValue(PromptValues.SelectAccount))
        {
            var resume = context.Request.PathBase + context.Request.Path + QueryString.Create(
                context.Request.Query
                    .Where(q => !string.Equals(q.Key, Parameters.Prompt, StringComparison.Ordinal))
                    .SelectMany(q => q.Value.Select(v => new KeyValuePair<string, string?>(q.Key, v))));
            return Results.Redirect("/account/login?returnUrl=" + Uri.EscapeDataString(resume));
        }

        // Require an authenticated cookie session; otherwise bounce to login.
        var result = await context.AuthenticateAsync(IdentityConstants.ApplicationScheme);
        if (!result.Succeeded || result.Principal?.Identity?.IsAuthenticated != true)
        {
            // Redirect straight to the interactive login form, carrying the full
            // authorize request as returnUrl so we resume it after sign-in.
            //
            // Do NOT use Results.Challenge here: the cookie handler treats
            // AuthenticationProperties.RedirectUri as the *value* of its
            // ReturnUrlParameter and nests it under LoginPath, producing
            // /Account/Login?ReturnUrl=<our /account/login?returnUrl=...>. That
            // double-wraps the URL, so the post-login redirect lands back on the
            // login page instead of /connect/authorize — the user must sign in
            // twice before any authorization code is issued. A plain redirect
            // goes straight to the form with the correct returnUrl.
            var returnUrl = context.Request.PathBase + context.Request.Path + context.Request.QueryString;
            // The SPA's register() sends dcms_flow=register so a new user lands on
            // the sign-up form; everyone else gets the sign-in form.
            var target = context.Request.Query["dcms_flow"] == "register" ? "/account/register" : "/account/login";
            return Results.Redirect(target + "?returnUrl=" + Uri.EscapeDataString(returnUrl));
        }

        var user = await userManager.GetUserAsync(result.Principal)
                   ?? throw new InvalidOperationException("Authenticated user not found.");

        // SEC-05: a still-valid interactive cookie must not turn into an authorization code for
        // an account that has since been locked. Drop the cookie and bounce to sign-in.
        if (!await signInManager.CanSignInAsync(user) || await userManager.IsLockedOutAsync(user))
        {
            await signInManager.SignOutAsync();
            var returnUrl = context.Request.PathBase + context.Request.Path + context.Request.QueryString;
            return Results.Redirect("/account/login?error=1&returnUrl=" + Uri.EscapeDataString(returnUrl));
        }

        // The id of the interactive login this authorization is being issued from, so the
        // session it produces can be ended together with the login behind it.
        var loginSessionId = await EnsureLoginSessionAsync(context, result, user);
        await context.RequestServices.GetRequiredService<BrowserAccounts>().TouchAsync(loginSessionId, context.RequestAborted);

        var principal = await BuildUserPrincipalAsync(
            user, userManager, scopeManager, request.GetScopes(), loginSessionId);
        return Results.SignIn(principal, properties: null, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    /// <summary>
    /// The id of the interactive login this cookie represents, minting and storing one if it
    /// does not have it yet.
    ///
    /// <para><b>Here, and not at sign-in.</b> The obvious place is the cookie's
    /// <c>OnSigningIn</c>, and that is where this started. It fires only on an explicit
    /// <c>SignInAsync</c> — so a browser already holding a cookie from before the feature
    /// shipped never gets an id, every console session it creates is unrevokable, and it stays
    /// that way for the cookie's whole 14-day sliding life. The bug presents as "sign out that
    /// device" working perfectly in a private window and never in the browser you actually use,
    /// which is a long way from the code that causes it.</para>
    ///
    /// <para>Every authorization passes through here, and this is the only thing that reads the
    /// id, so minting on demand makes it true for every cookie at the moment it first matters.
    /// The cookie is re-issued so the id is <b>stable</b>: without that, each authorization
    /// would invent a new one, and ending a session would revoke an id the login had already
    /// stopped using — the same silent failure, one layer down.</para>
    /// </summary>
    private static async Task<string> EnsureLoginSessionAsync(
        HttpContext context, AuthenticateResult result, DcmsUser user)
    {
        var properties = result.Properties ?? new AuthenticationProperties();
        if (properties.Items.TryGetValue(LoginSessions.PropertyItem, out var existing)
            && !string.IsNullOrEmpty(existing))
        {
            return existing;
        }

        properties.Items[LoginSessions.PropertyItem] = LoginSessions.New(user.Id.ToString());
        // Re-issues the cookie in place. The principal is the one it already carries, so this
        // changes nothing about who is signed in — only that the login can now be named.
        await context.SignInAsync(IdentityConstants.ApplicationScheme, result.Principal!, properties);
        // Read back rather than returning the one minted above: signing in records the account
        // on this browser, and a live login already recorded for it wins (BrowserAccounts.
        // RecordAsync). Returning the minted id would put an id in the tokens that the cookie
        // does not carry and no row names.
        return properties.Items[LoginSessions.PropertyItem]!;
    }

    private static async Task<IResult> ExchangeAsync(
        HttpContext context,
        UserManager<DcmsUser> userManager,
        IOpenIddictScopeManager scopeManager,
        BrowserAccounts browserAccounts,
        IAuditRecorder audit)
    {
        var request = context.GetOpenIddictServerRequest()
                      ?? throw new InvalidOperationException("OpenIddict request not found.");

        // Which client asked, for what. Without these every record is an anonymous POST to
        // /connect/token, and "who is minting all these tokens" has no answer in the log.
        audit.Declared?
            .With("grant_type", request.GrantType)
            .With("client_id", request.ClientId)
            .With("scope", request.Scope);

        if (request.IsClientCredentialsGrantType())
        {
            // Service-to-service: the subject is the client application itself.
            audit.Declared?.For("client", request.ClientId, request.ClientId);
            var identity = new ClaimsIdentity(
                OpenIddictServerAspNetCoreDefaults.AuthenticationScheme,
                Claims.Name,
                Claims.Role);
            identity.AddClaim(new Claim(Claims.Subject, request.ClientId!).SetDestinations(Destinations.AccessToken));
            identity.AddClaim(new Claim(Claims.Name, request.ClientId!).SetDestinations(Destinations.AccessToken));

            var principal = new ClaimsPrincipal(identity);
            principal.SetScopes(request.GetScopes());
            await SetResourcesAsync(principal, scopeManager);
            return Results.SignIn(principal, properties: null, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        }

        if (request.IsAuthorizationCodeGrantType() || request.IsRefreshTokenGrantType() || request.IsDeviceCodeGrantType())
        {
            var result = await context.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);

            // A realm's code or refresh token, exchanged by that realm's client and no other.
            var realmClaim = result.Principal?.FindFirst(RealmStore.RealmClaim)?.Value;
            var isRealmClient = RealmClients.TryParse(request.ClientId, out var clientRealm);
            if (realmClaim is not null || isRealmClient)
            {
                return isRealmClient && realmClaim == clientRealm.ToString()
                    ? await RealmAuthorization.ExchangeAsync(context, result.Principal!)
                    : Results.Forbid(
                        authenticationSchemes: [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme],
                        properties: new AuthenticationProperties(new Dictionary<string, string?>
                        {
                            [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InvalidGrant,
                            [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = "The token is no longer valid.",
                        }));
            }
            var user = result.Principal is null ? null : await userManager.GetUserAsync(result.Principal);
            if (user is null)
            {
                return Results.Forbid(
                    authenticationSchemes: [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme],
                    properties: new AuthenticationProperties(new Dictionary<string, string?>
                    {
                        [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InvalidGrant,
                        [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = "The token is no longer valid.",
                    }));
            }

            // SEC-05: a locked (or otherwise sign-in-disabled) account must not be able to keep
            // minting fresh access tokens by refreshing. Without this, "lock account" in the
            // console left the holder with working tokens for the whole 14-day refresh lifetime.
            if (await userManager.IsLockedOutAsync(user))
            {
                return Results.Forbid(
                    authenticationSchemes: [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme],
                    properties: new AuthenticationProperties(new Dictionary<string, string?>
                    {
                        [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InvalidGrant,
                        [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = "This account is locked.",
                    }));
            }

            // A token minted from a login that has since been ended -- signed out in any
            // console, or from the account page's session list -- renews nothing. This is what
            // makes one sign-out reach every console in that browser rather than only the one
            // whose button was pressed.
            var loginSessionId = result.Principal!.FindFirst(LoginSessions.ClaimType)?.Value;
            if (!string.IsNullOrEmpty(loginSessionId)
                && await browserAccounts.HasEndedAsync(loginSessionId, context.RequestAborted))
            {
                return Results.Forbid(
                    authenticationSchemes: [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme],
                    properties: new AuthenticationProperties(new Dictionary<string, string?>
                    {
                        [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InvalidGrant,
                        [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = "This sign-in has ended.",
                    }));
            }

            // Still alive, but this browser has since picked another account: the console
            // signs in again and lands on that one, so a switch made anywhere reaches it.
            if (!string.IsNullOrEmpty(loginSessionId)
                && await browserAccounts.HasSwitchedAwayAsync(loginSessionId, context.RequestAborted))
            {
                return Results.Forbid(
                    authenticationSchemes: [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme],
                    properties: new AuthenticationProperties(new Dictionary<string, string?>
                    {
                        [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InvalidGrant,
                        [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = LoginSessions.SwitchedAway,
                    }));
            }

            // A console renewing from this login keeps its account "Logged in" on the sign-in
            // page for as long as the refresh token it just got.
            if (!string.IsNullOrEmpty(loginSessionId))
            {
                await browserAccounts.TouchAsync(loginSessionId, context.RequestAborted);
            }
            audit.Declared?.For("user", user.Id, user.Email).About(user.Id);

            // Carried forward from the authorization code (and then from each refresh token),
            // which is what puts it in the ID token the client actually receives: in the code
            // flow the ID token is minted here, not at the authorize endpoint.
            var principal = await BuildUserPrincipalAsync(
                user, userManager, scopeManager, result.Principal!.GetScopes(), loginSessionId);
            return Results.SignIn(principal, properties: null, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        }

        return Results.BadRequest(new { error = Errors.UnsupportedGrantType });
    }

    /// <summary>The signed-in person, or where to sign in first and come back.</summary>
    /// <summary>
    /// Whether OpenIddict found a live device request behind the user_code. An unknown or
    /// expired code still authenticates, with an empty principal: the client id is what says.
    /// </summary>
    private static bool IsLiveUserCode(AuthenticateResult result)
        => result.Succeeded && !string.IsNullOrEmpty(result.Principal?.GetClaim(OpenIddictConstants.Claims.ClientId));

    private static async Task<(DcmsUser? User, IResult? Elsewhere)> VerifierAsync(
        HttpContext context, UserManager<DcmsUser> userManager, SignInManager<DcmsUser> signInManager)
    {
        var here = context.Request.PathBase + context.Request.Path + context.Request.QueryString;
        var cookie = await context.AuthenticateAsync(IdentityConstants.ApplicationScheme);
        if (!cookie.Succeeded || cookie.Principal?.Identity?.IsAuthenticated != true)
        {
            return (null, Results.Redirect("/account/login?returnUrl=" + Uri.EscapeDataString(here)));
        }
        var user = await userManager.GetUserAsync(cookie.Principal);
        if (user is null || !await signInManager.CanSignInAsync(user) || await userManager.IsLockedOutAsync(user))
        {
            await signInManager.SignOutAsync();
            return (null, Results.Redirect("/account/login?error=1&returnUrl=" + Uri.EscapeDataString(here)));
        }
        return (user, null);
    }

    private static async Task<IResult> VerifyPageAsync(
        HttpContext context, UserManager<DcmsUser> userManager, SignInManager<DcmsUser> signInManager,
        Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery)
    {
        if (context.Request.Query["done"] == "1") return Page("Signed in", "<h1>Done</h1><p class=\"lead\">The command line is signed in. You can close this window.</p>");
        if (context.Request.Query["denied"] == "1") return Page("Not signed in", "<h1>Not signed in</h1><p class=\"lead\">The command line was not signed in. You can close this window.</p>");
        var (user, elsewhere) = await VerifierAsync(context, userManager, signInManager);
        if (elsewhere is not null) return elsewhere;

        // OpenIddict reads the user_code from the query and says whether it is a live one.
        var result = await context.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        var code = context.Request.Query["user_code"].ToString();
        var csrf = AccountEndpoints.CsrfField(context, antiforgery);
        if (!IsLiveUserCode(result))
        {
            var error = string.IsNullOrEmpty(code) ? "" : "<p class=\"error\">That code is not valid, or it has expired. Run <code>dcms login</code> again.</p>";
            return Page("Sign in the command line", $"""
                <form method="get" action="/connect/verify">
                  <h1>Sign in the command line</h1>
                  <p class="lead">Enter the code <code>dcms login</code> showed in your terminal.</p>
                  {error}
                  <label>Code<input name="user_code" autocomplete="off" autofocus required /></label>
                  <button type="submit">Continue</button>
                </form>
                """);
        }
        var who = AccountEndpoints.Enc(user!.Email);
        var shown = AccountEndpoints.Enc(code);
        return Page("Sign in the command line", $$"""
            <form method="post" action="/connect/verify">
              <h1>Sign in the command line?</h1>
              <p class="lead">A <code>dcms</code> command line on a computer asks to act as <b>{{who}}</b>: to read and change what you may in the console.</p>
              <p>Approve only if <code>dcms login</code> in your own terminal shows <b>{{shown}}</b>.</p>
              <input type="hidden" name="user_code" value="{{shown}}" />
              {{csrf}}
              <button type="submit" name="decision" value="approve">Approve</button>
              <button type="submit" name="decision" value="deny" class="secondary">Deny</button>
            </form>
            """);
    }

    private static async Task<IResult> VerifyAsync(
        HttpContext context, [FromForm(Name = "decision")] string? decision, [FromForm(Name = "user_code")] string? userCode,
        UserManager<DcmsUser> userManager, SignInManager<DcmsUser> signInManager, IOpenIddictScopeManager scopeManager)
    {
        var (user, elsewhere) = await VerifierAsync(context, userManager, signInManager);
        if (elsewhere is not null) return elsewhere;
        var result = await context.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        if (!IsLiveUserCode(result))
        {
            return Results.Redirect("/connect/verify?user_code=" + Uri.EscapeDataString(userCode ?? ""));
        }
        if (decision != "approve")
        {
            return Results.Forbid(
                authenticationSchemes: [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme],
                properties: new AuthenticationProperties { RedirectUri = "/connect/verify?denied=1" });
        }
        // The person's own principal, as a console's, but tied to no browser login: signing out
        // of a browser does not sign out a terminal. The account page's devices list does.
        var principal = await BuildUserPrincipalAsync(user!, userManager, scopeManager, result.Principal!.GetScopes(), loginSessionId: null);
        return Results.SignIn(principal, new AuthenticationProperties { RedirectUri = "/connect/verify?done=1" },
            OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    private static IResult Page(string title, string body) =>
        Results.Content(AccountEndpoints.Layout("DCMS — " + title, body), "text/html");

    private static async Task<IResult> UserInfoAsync(HttpContext context, UserManager<DcmsUser> userManager)
    {
        var principal = (await context.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme)).Principal;
        if (principal is null)
        {
            return Results.Unauthorized();
        }
        if (principal.FindFirst(RealmStore.RealmClaim) is not null)
        {
            return await RealmAuthorization.UserInfoAsync(context, principal);
        }

        var user = await userManager.GetUserAsync(principal);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        return Results.Ok(new Dictionary<string, object?>
        {
            [Claims.Subject] = user.Id.ToString(),
            [Claims.Email] = user.Email,
            [Claims.Name] = user.DisplayName ?? user.UserName,
            ["roles"] = await userManager.GetRolesAsync(user),
        });
    }

    private static async Task<IResult> LogoutAsync(
        HttpContext context, SignInManager<DcmsUser> signInManager, LoginSessionRevocations revocations)
    {
        // A realm's sign-out ends that realm's cookie only; the platform sign-in is not its to end.
        if (RealmClients.TryParse(context.GetOpenIddictServerRequest()?.ClientId, out var realmTenant))
        {
            return await RealmAuthorization.LogoutAsync(context, realmTenant);
        }

        // Ends the LOGIN, not only this cookie. Every console session in this browser was
        // authorized from it -- the platform console's refresh token, the edge's BFF session --
        // and each carries its id, so the token endpoint refuses to renew any of them from here
        // on. Deleting the cookie alone left those running for their whole 14-day refresh life:
        // signing out of the admin console left the platform console signed in, and the next
        // Grafana visit bounced to the login form because the cookie it needed was gone.
        var cookie = await context.AuthenticateAsync(IdentityConstants.ApplicationScheme);
        if (cookie.Properties?.Items.TryGetValue(LoginSessions.PropertyItem, out var loginSessionId) == true
            && !string.IsNullOrEmpty(loginSessionId))
        {
            await revocations.RevokeAsync(loginSessionId, context.RequestAborted);
        }

        await signInManager.SignOutAsync();
        return Results.SignOut(
            new AuthenticationProperties { RedirectUri = "/" },
            [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);
    }

    /// <summary>
    /// Builds the principal whose claims become the tokens. Granted scopes drive
    /// the access-token audiences (resources). Permission claims are deliberately
    /// absent — resource servers resolve permissions per request (Phase 3).
    /// </summary>
    private static async Task<ClaimsPrincipal> BuildUserPrincipalAsync(
        DcmsUser user, UserManager<DcmsUser> userManager,
        IOpenIddictScopeManager scopeManager, IEnumerable<string> scopes,
        string? loginSessionId = null)
    {
        var identity = new ClaimsIdentity(
            OpenIddictServerAspNetCoreDefaults.AuthenticationScheme,
            Claims.Name,
            Claims.Role);

        identity.AddClaim(new Claim(Claims.Subject, user.Id.ToString())
            .SetDestinations(Destinations.AccessToken, Destinations.IdentityToken));
        identity.AddClaim(new Claim(Claims.Name, user.DisplayName ?? user.UserName ?? string.Empty)
            .SetDestinations(Destinations.AccessToken, Destinations.IdentityToken));
        if (!string.IsNullOrEmpty(user.Email))
        {
            identity.AddClaim(new Claim(Claims.Email, user.Email)
                .SetDestinations(Destinations.AccessToken, Destinations.IdentityToken));
        }

        foreach (var role in await userManager.GetRolesAsync(user))
        {
            identity.AddClaim(new Claim(Claims.Role, role)
                .SetDestinations(Destinations.AccessToken, Destinations.IdentityToken));
        }

        // The user's Forgejo account name, when they have one.
        //
        // Here rather than derived by whoever needs it, because it CANNOT be derived. Forgejo
        // usernames come from the email's local part with a numeric suffix on collision
        // (ForgejoUserSync.CreateWithUniqueNameAsync), so two people whose addresses share a
        // local part become "jmartin" and "jmartin-2" -- and a service that recomputed the name
        // would sign one of them in as the other. The edge asserts this to Forgejo's
        // reverse-proxy auth, in a server holding every tenant's site repositories, so the
        // difference between "the right name" and "a plausible name" is somebody else's push.
        //
        // Absent when the mirror has not run for this user, which the edge treats as "assert
        // nothing" rather than as a name to invent.
        if (!string.IsNullOrEmpty(user.ForgejoUsername))
        {
            identity.AddClaim(new Claim("forgejo_username", user.ForgejoUsername)
                .SetDestinations(Destinations.AccessToken, Destinations.IdentityToken));
        }

        // Identity token only. The resource servers have no use for it — it names a browser
        // login, not an authorization — and a claim in an access token is a claim ten services
        // start reading. OpenIddict persists it in the authorization code and refresh token
        // regardless of destination, which is what lets the exchange above carry it forward.
        if (!string.IsNullOrEmpty(loginSessionId))
        {
            identity.AddClaim(new Claim(LoginSessions.ClaimType, loginSessionId)
                .SetDestinations(Destinations.IdentityToken));
        }

        var principal = new ClaimsPrincipal(identity);
        principal.SetScopes(scopes);
        await SetResourcesAsync(principal, scopeManager);
        if (userManager is DcmsUserManager platform) SessionPolicy.ApplyTokenLifetimes(principal, platform.Settings);
        return principal;
    }

    /// <summary>
    /// Stamps the access-token audiences (<c>aud</c>) from the granted scopes'
    /// registered resources. Without this the issued JWT carries no audience and
    /// resource servers (audience-validating JwtBearer) reject it with 401.
    /// </summary>
    private static async Task SetResourcesAsync(ClaimsPrincipal principal, IOpenIddictScopeManager scopeManager)
    {
        var resources = new List<string>();
        await foreach (var resource in scopeManager.ListResourcesAsync(principal.GetScopes()))
        {
            resources.Add(resource);
        }
        principal.SetResources(resources);
    }
}
