using System.Text;
using Dcms.Shared.Security;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Dcms.Edge.Protection;

/// <summary>
/// Slows password guessing on the git host. Forgejo takes the account's DCMS password by Basic
/// authentication there, and neither identity's lockout nor the sign-in page's limit sees it.
///
/// <para>Only refused passwords count (Forgejo's 401), so a clone, a push or an LFS transfer with the
/// right one is never slowed. A request holds its place until it is answered, or a burst sent at once
/// would all be tried before the first refusal came back.</para>
///
/// <para>shortcut: counted in this process, like the edge's other limits; share the counts when the
/// edge runs as more than one replica.</para>
/// </summary>
public sealed class GitPasswordGuard(TimeProvider time) : IDisposable
{
    public const int PerAddress = 30;
    public const int PerAccount = 10;
    public static readonly TimeSpan AddressWindow = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan AccountWindow = TimeSpan.FromMinutes(15);

    private readonly MemoryCache _counts = new(new MemoryCacheOptions());

    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        if (AccountOf(context.Request.Headers.Authorization.ToString()) is not { } account)
        {
            await next(context);
            return;
        }
        var address = Of("ip:" + ClientAddress.Of(context), AddressWindow);
        var name = Of("account:" + account, AccountWindow);
        if (!address.TryTake(PerAddress))
        {
            Refuse(context, AddressWindow);
            return;
        }
        if (!name.TryTake(PerAccount))
        {
            address.GiveBack();
            Refuse(context, AccountWindow);
            return;
        }
        var refused = false;
        try
        {
            await next(context);
            refused = context.Response.StatusCode == StatusCodes.Status401Unauthorized;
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

    /// <summary>The account a Basic credential names, lower case; null for any other credential, or none.</summary>
    public static string? AccountOf(string authorization)
    {
        if (!authorization.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return null;
        var encoded = authorization["Basic ".Length..].Trim();
        var bytes = new byte[encoded.Length];
        // Not base64: Forgejo refuses it too, and it still counts, under no name.
        if (!Convert.TryFromBase64String(encoded, bytes, out var length)) return "";
        var name = Encoding.UTF8.GetString(bytes, 0, length).Split(':', 2)[0].Trim().ToLowerInvariant();
        return name.Length > 254 ? name[..254] : name;
    }

    private static void Refuse(HttpContext context, TimeSpan window)
    {
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.Headers.RetryAfter = ((int)window.TotalSeconds).ToString();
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
