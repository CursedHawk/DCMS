using System.Net;
using MaxMind.Db;

namespace Dcms.Edge.Access;

/// <summary>Where a client address belongs: an ISO country code or "unknown", and who runs its network.</summary>
public sealed record ClientOrigin(string Country, string Network)
{
    public static readonly ClientOrigin Unknown = new("unknown", "unknown");
}

/// <summary>
/// Country and network of a client address, looked up on this host in the DB-IP Lite files the
/// <c>geoip</c> compose service keeps current (scripts/obs-geoip-update.sh). Nothing is asked of a
/// third party. A missing or broken file means "unknown", never a failed request.
/// </summary>
public sealed class GeoIpLookup(IConfiguration configuration, TimeProvider clock, ILogger<GeoIpLookup> logger)
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(10);

    private readonly string _directory = configuration["Edge:GeoIp:Directory"] ?? "/geoip";
    private readonly Lock _reload = new();
    private Database? _country;
    private Database? _asn;
    private long _nextCheckTicks;

    private sealed record Database(Reader Reader, DateTime WrittenAt);

    public ClientOrigin Find(IPAddress? address)
    {
        if (address is null)
        {
            return ClientOrigin.Unknown;
        }
        ReloadWhenDue();

        var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        var country = Read(_country, ip)?.GetValueOrDefault("country") as IDictionary<string, object>;
        var network = Read(_asn, ip)?.GetValueOrDefault("autonomous_system_organization") as string;
        return new ClientOrigin(
            country is not null && country.TryGetValue("iso_code", out var code) && code is string { Length: 2 } iso
                ? iso : ClientOrigin.Unknown.Country,
            network ?? ClientOrigin.Unknown.Network);
    }

    private Dictionary<string, object>? Read(Database? database, IPAddress ip)
    {
        try
        {
            return database?.Reader.Find<Dictionary<string, object>>(ip);
        }
        catch (Exception ex) when (ex is InvalidDatabaseException or DeserializationException)
        {
            logger.LogDebug(ex, "GeoIP lookup failed");
            return null;
        }
    }

    private void ReloadWhenDue()
    {
        var now = clock.GetUtcNow();
        if (now.UtcTicks < Volatile.Read(ref _nextCheckTicks) || !_reload.TryEnter())
        {
            return;
        }
        try
        {
            Volatile.Write(ref _nextCheckTicks, (now + CheckEvery).UtcTicks);
            _country = Load("country.mmdb", _country);
            _asn = Load("asn.mmdb", _asn);
        }
        finally
        {
            _reload.Exit();
        }
    }

    // Read into memory, so a request still using the replaced copy needs no lock and no file.
    private Database? Load(string file, Database? current)
    {
        var path = Path.Combine(_directory, file);
        try
        {
            var writtenAt = File.GetLastWriteTimeUtc(path);
            return !File.Exists(path) || current?.WrittenAt == writtenAt
                ? current
                : new Database(new Reader(path, FileAccessMode.Memory), writtenAt);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDatabaseException)
        {
            logger.LogWarning(ex, "GeoIP database {File} could not be read; keeping the previous one", file);
            return current;
        }
    }
}
