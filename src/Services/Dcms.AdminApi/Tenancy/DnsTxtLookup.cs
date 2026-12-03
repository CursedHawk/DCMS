using DnsClient;

namespace Dcms.AdminApi.Tenancy;

/// <summary>Resolves TXT records for domain-ownership verification.</summary>
public sealed class DnsTxtLookup
{
    private readonly LookupClient _client = new();

    public async Task<IReadOnlyList<string>> GetTxtRecordsAsync(string name, CancellationToken ct = default)
    {
        var result = await _client.QueryAsync(name, QueryType.TXT, cancellationToken: ct);
        return result.Answers.TxtRecords()
            .SelectMany(r => r.Text)
            .ToList();
    }

    /// <summary>Where a name points: the CNAME chain it follows, and the IPv4 and IPv6 addresses at its end.</summary>
    public async Task<(IReadOnlyList<string> Cnames, IReadOnlyList<string> Addresses)> GetAddressesAsync(string name, CancellationToken ct = default)
    {
        var v4 = await _client.QueryAsync(name, QueryType.A, cancellationToken: ct);
        var v6 = await _client.QueryAsync(name, QueryType.AAAA, cancellationToken: ct);
        var cnames = v4.Answers.CnameRecords().Concat(v6.Answers.CnameRecords())
            .Select(r => r.CanonicalName.Value.TrimEnd('.')).Distinct().ToList();
        var addresses = v4.Answers.ARecords().Select(r => r.Address.ToString())
            .Concat(v6.Answers.AaaaRecords().Select(r => r.Address.ToString())).Distinct().ToList();
        return (cnames, addresses);
    }
}
