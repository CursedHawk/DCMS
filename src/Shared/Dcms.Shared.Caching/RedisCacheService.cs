using System.Text.Json;
using StackExchange.Redis;

namespace Dcms.Shared.Caching;

public sealed class RedisCacheService(IConnectionMultiplexer redis) : ICacheService
{
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(24);

    private IDatabase Db => redis.GetDatabase();

    public async Task<T?> GetAsync<T>(string key, CancellationToken ct = default)
    {
        var value = await Db.StringGetAsync(key);
        return value.IsNullOrEmpty ? default : JsonSerializer.Deserialize<T>((byte[])value!);
    }

    public async Task SetAsync<T>(string key, T value, TimeSpan? ttl = null, CancellationToken ct = default)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(value);
        await Db.StringSetAsync(key, json, ttl ?? DefaultTtl);
    }

    public Task RemoveAsync(string key, CancellationToken ct = default)
        => Db.KeyDeleteAsync(key);

    public Task<long> IncrementAsync(string key, CancellationToken ct = default)
        => Db.StringIncrementAsync(key);

    public async Task<long> IncrementAsync(string key, long by, TimeSpan ttl, CancellationToken ct = default)
    {
        // One script, so a counter can never be left without its expiry: a rate limit that did not
        // expire locked its caller out for good. The expiry is set only where there is none, since
        // setting it on every write would push the deadline forward and the window never close.
        const string script = """
            local value = redis.call('INCRBY', KEYS[1], ARGV[1])
            if redis.call('PTTL', KEYS[1]) < 0 then redis.call('PEXPIRE', KEYS[1], ARGV[2]) end
            return value
            """;
        return (long)await Db.ScriptEvaluateAsync(script, [key], [by, (long)ttl.TotalMilliseconds]);
    }
}
