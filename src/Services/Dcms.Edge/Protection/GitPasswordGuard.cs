using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Dcms.Edge.Transforms;
using Dcms.Shared.Security;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Dcms.Edge.Protection;

/// <summary>
/// Slows password guessing on the git host. Forgejo takes the account's DCMS password by Basic
/// authentication there, and neither identity's lockout nor the sign-in page's limit sees it.
///
/// <para>Only refused passwords count (Forgejo's 401), so a clone, a push or an LFS transfer with the
/// right one is never slowed. A request holds its place until it is answered, or a burst sent at once
/// would all be tried before the first refusal came back.</para>
///
/// <para>A password goes through only where git and API clients send one, and is the only credential its
/// request keeps. Forgejo falls back to another one when the password is wrong, a session cookie for one:
/// its answer would then tell a right guess from a wrong one without a 401 to count.</para>
///
/// <para>An address that has signed in as an account is counted on its own there, so strangers
/// guessing at the account cannot shut its owner out. Signing in to the git host in a browser counts
/// too, which lets an owner back in from an address that is new. Redis keeps these addresses across
/// restarts.</para>
///
/// <para>shortcut: counted in this process, like the edge's other limits; share the counts when the
/// edge runs as more than one replica. An account's user name and its email are counted apart.</para>
/// </summary>
public sealed class GitPasswordGuard(TimeProvider time, IConnectionMultiplexer? redis = null) : IDisposable
{
    public const int PerAddress = 30;
    public const int PerAccount = 10;
    public static readonly TimeSpan AddressWindow = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan AccountWindow = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan KnownFor = TimeSpan.FromDays(30);

    /// <summary>How long this process goes without asking Redis again, which is also what extends the 30 days there.</summary>
    private static readonly TimeSpan KnownHere = TimeSpan.FromDays(1);

    private readonly MemoryCache _counts = new(new MemoryCacheOptions());

    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        var path = Segments(request.Path);
        // Forgejo's own sign-in form: the edge signs people in here, and nothing would count its guesses.
        if (HttpMethods.IsPost(request.Method) && path is ["user", "login", ..])
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (Read(request.Headers.Authorization.ToString()) is not { } credential)
        {
            await KnowSignedInAsync(context);
            await next(context);
            return;
        }
        if (!TakesPassword(path))
        {
            // Pages know people by their session, and the package registry has credentials of its own to fall back to.
            request.Headers.Remove("Authorization");
            await next(context);
            return;
        }
        if (request.Query.ContainsKey("token") || request.Query.ContainsKey("access_token"))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        request.Headers.Remove("Cookie");
        request.Headers.Remove("Signature");
        await CountAsync(context, next, credential.Account, credential.Password);
    }

    private async Task CountAsync(HttpContext context, RequestDelegate next, string account, string password)
    {
        var client = ClientAddress.Of(context);
        var pair = $"{client} {account}";
        var address = Of("ip:" + client, AddressWindow);
        if (!address.TryTake(PerAddress))
        {
            await RefuseAsync(context, AddressWindow, "Too many wrong passwords from this address.");
            return;
        }
        var known = await IsKnownAsync(pair);
        var name = Of(known ? "pair:" + pair : "account:" + account, AccountWindow);
        if (!name.TryTake(PerAccount))
        {
            address.GiveBack();
            await RefuseAsync(context, AccountWindow, known
                ? "Too many wrong passwords for this account."
                : $"Too many wrong passwords for this account. If it is yours, sign in at https://{context.Request.Host} in a browser on this network, then try again.");
            return;
        }
        var refused = false;
        try
        {
            await next(context);
            refused = context.Response.StatusCode == StatusCodes.Status401Unauthorized;
            if (context.Response.StatusCode is >= 200 and < 300 && ProvesPassword(context.Request)
                && !MayBeToken(password))
            {
                await KnowAsync(pair);
            }
        }
        finally
        {
            if (!refused)
            {
                address.GiveBack();
                name.GiveBack();
            }
        }
    }

    /// <summary>
    /// Someone signed in to the git host in a browser: their address is known for both names Forgejo
    /// takes for them. Both come from identity, never from the request.
    /// </summary>
    private async Task KnowSignedInAsync(HttpContext context)
    {
        if (context.User.Identity?.IsAuthenticated != true) return;
        foreach (var claim in new[] { IdentityHeaders.ForgejoUsernameClaim, "email" })
        {
            if (context.User.FindFirstValue(claim) is { Length: > 0 } name)
            {
                await KnowAsync($"{ClientAddress.Of(context)} {Key(name)}");
            }
        }
    }

    private async Task KnowAsync(string pair)
    {
        if (_counts.TryGetValue("known:" + pair, out _)) return;
        _counts.Set("known:" + pair, true, KnownHere);
        await InRedisAsync(db => db.StringSetAsync(RedisKey(pair), "1", KnownFor));
    }

    private async Task<bool> IsKnownAsync(string pair)
    {
        if (_counts.TryGetValue("known:" + pair, out _)) return true;
        if (!await InRedisAsync(db => db.KeyExpireAsync(RedisKey(pair), KnownFor))) return false;
        _counts.Set("known:" + pair, true, KnownHere);
        return true;
    }

    /// <summary>False without Redis: an address then counts as new, and git goes on working.</summary>
    private async Task<bool> InRedisAsync(Func<IDatabase, Task<bool>> run)
    {
        if (redis is not { IsConnected: true }) return false;
        try
        {
            return await run(redis.GetDatabase());
        }
        catch (Exception e) when (e is RedisException or TimeoutException)
        {
            return false;
        }
    }

    /// <summary>Hashed: who signs in from where is nobody's to read there.</summary>
    private static string RedisKey(string pair) => "edge:git-known:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(pair)));

    /// <summary>The account a Basic credential names, lower case; null for any other credential, or none.</summary>
    public static string? AccountOf(string authorization) => Read(authorization)?.Account;

    private static (string Account, string Password)? Read(string authorization)
    {
        if (!authorization.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return null;
        var encoded = authorization["Basic ".Length..].Trim();
        var bytes = new byte[encoded.Length];
        // Not base64: Forgejo refuses it too, and it still counts, under no name.
        if (!Convert.TryFromBase64String(encoded, bytes, out var length)) return ("", "");
        var parts = Encoding.UTF8.GetString(bytes, 0, length).Split(':', 2);
        return (Key(parts[0]), parts.Length > 1 ? parts[1] : "");
    }

    /// <summary>One key for each spelling Forgejo takes for the same name: Go also lowers a dotted capital I to i.</summary>
    private static string Key(string name)
    {
        name = name.Trim().Replace('\u0130', 'i').ToLowerInvariant();
        return name.Length > 254 ? name[..254] : name;
    }

    /// <summary>The path as Forgejo reads it: %2F is a slash there, and slashes in a row are one.</summary>
    private static string[] Segments(PathString path) =>
        (path.Value ?? "").Replace("%2F", "/", StringComparison.OrdinalIgnoreCase).Split('/', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The API, and a repository's git and LFS paths (the edge's routes for them, PlatformRoutes).</summary>
    private static bool TakesPassword(string[] path) =>
        path is ["api", "v1", ..]
        || (path is [not "api", _, "info" or "objects" or "git-upload-pack" or "git-receive-pack" or "git-upload-archive", ..]);

    /// <summary>
    /// Forgejo takes an access token for the password and then ignores the name, so a success with one
    /// says nothing about the account named: 40 hex digits, a JWT, or a token sent as the name. A real
    /// password of that shape only leaves its address unknown.
    /// </summary>
    private static bool MayBeToken(string password) =>
        password is "" or "x-oauth-basic"
        || (password.Length == 40 && password.All(char.IsAsciiHexDigit))
        || password.Count(c => c == '.') >= 2;

    /// <summary>
    /// Where Forgejo answers 401 to a wrong password whatever its settings, so a success proves the
    /// right one. Elsewhere (pages, assets, /api/healthz) it ignores the credential. Reads only: a
    /// form posted to the API may carry a token of its own.
    /// </summary>
    private static bool ProvesPassword(HttpRequest request) =>
        (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
        && Segments(request.Path) is ["api", "v1", ..] or [_, _, "info", "refs"];

    /// <summary>Plain text, which git shows its user.</summary>
    private static Task RefuseAsync(HttpContext context, TimeSpan window, string message)
    {
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.Headers.RetryAfter = ((int)window.TotalSeconds).ToString();
        context.Response.ContentType = "text/plain; charset=utf-8";
        return context.Response.WriteAsync(message + "\n", context.RequestAborted);
    }

    private Count Of(string key, TimeSpan window)
    {
        lock (_counts)
        {
            var now = time.GetUtcNow();
            if (_counts.TryGetValue(key, out Count? count) && count!.Until > now) return count;
            count = new Count(now + window);
            _counts.Set(key, count, window);
            return count;
        }
    }

    public void Dispose() => _counts.Dispose();

    private sealed class Count(DateTimeOffset until)
    {
        private int _taken;

        public DateTimeOffset Until => until;

        public bool TryTake(int limit)
        {
            if (Interlocked.Increment(ref _taken) <= limit) return true;
            Interlocked.Decrement(ref _taken);
            return false;
        }

        public void GiveBack() => Interlocked.Decrement(ref _taken);
    }
}

public static class GitPasswordGuardExtensions
{
    /// <summary>On the git host only. After UseRateLimiter, so a flood is shed before it is counted here.</summary>
    public static void UseGitPasswordGuard(this WebApplication app)
    {
        var gitHost = app.Services.GetRequiredService<IOptions<EdgeOptions>>().Value.GitHost;
        var guard = app.Services.GetRequiredService<GitPasswordGuard>();
        app.Use((context, next) => string.Equals(context.Request.Host.Host, gitHost, StringComparison.OrdinalIgnoreCase)
            ? guard.InvokeAsync(context, next)
            : next(context));
    }
}
