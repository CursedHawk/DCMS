using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Dcms.Functions;

namespace Dcms.Functions.Worker;

/// <summary>
/// Every <c>new HttpClient()</c> of a function or its packages, through the broker (ADR 0031). The
/// sandbox has no network, so the only way out is the run's <c>http.fetch</c> host call; this is a
/// forward proxy on loopback, set as <see cref="HttpClient.DefaultProxy"/> before tenant code loads,
/// that turns each request into one. HTTPS arrives as CONNECT and is terminated here with a
/// certificate this process mints for the host, under an authority only this sandbox trusts
/// (<c>SSL_CERT_FILE</c>, written by <see cref="WriteAuthority"/>). <c>ctx.Http.Client</c> goes
/// to the broker directly, without this.
/// </summary>
internal static class EgressProxy
{
    private const int MaxBodyBytes = 16 * 1024 * 1024;
    private const int MaxLineChars = 16 * 1024;

    private static readonly HttpMessageInvoker Broker = new(new BrokerHandler());
    private static readonly ConcurrentDictionary<string, X509Certificate2> Leaves = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lazy<X509Certificate2?> Authority = new(LoadAuthority);

    /// <summary>Not forwarded: they describe this hop, not the request.</summary>
    private static readonly HashSet<string> HopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "host", "connection", "keep-alive", "proxy-connection", "proxy-authorization", "transfer-encoding", "content-length", "expect", "te", "upgrade",
    };

    public static void Install()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        HttpClient.DefaultProxy = new WebProxy($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
        _ = AcceptAsync(listener);
    }

    /// <summary>
    /// The sandbox's authority, read when the first HTTPS connection needs a certificate. The agent
    /// writes it in the background as the sandbox starts (ADR 0041), so a run reaching HTTPS in the
    /// sandbox's first moments waits for it; the client checks the certificate after it is minted,
    /// so by then the file it trusts (SSL_CERT_FILE) is there too.
    /// </summary>
    private static X509Certificate2? LoadAuthority()
    {
        if (Environment.GetEnvironmentVariable("SSL_CERT_FILE") is not { } cert || Environment.GetEnvironmentVariable("DCMS_EGRESS_CA_KEY") is not { } key)
        {
            return null;
        }
        var until = Environment.TickCount64 + 10_000;
        while (!(File.Exists(cert) && File.Exists(key)) && Environment.TickCount64 < until)
        {
            Thread.Sleep(25);
        }
        return File.Exists(cert) && File.Exists(key) ? X509Certificate2.CreateFromPemFile(cert, key) : null;
    }

    /// <summary>A sandbox's authority, written as one file each: the tests' (the agent writes its own, the same way).</summary>
    public static void WriteAuthority(string directory)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=DCMS function egress", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using var authority = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "ca.pem"), authority.ExportCertificatePem());
        File.WriteAllText(Path.Combine(directory, "ca.key"), key.ExportPkcs8PrivateKeyPem());
    }

    private static async Task AcceptAsync(TcpListener listener)
    {
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync();
                _ = ServeAsync(client);
            }
        }
        catch (Exception e) when (e is ObjectDisposedException or SocketException)
        {
            // The listener was stopped: nothing more to accept.
        }
    }

    private static async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            Stream stream = client.GetStream();
            var reader = new Reader(stream);
            var head = await ReadHeadAsync(reader);
            string? origin = null;
            if (head is { Method: "CONNECT" })
            {
                var host = head.Target.Split(':')[0];
                await stream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray());
                var tls = new SslStream(stream);
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificateSelectionCallback = (_, name) => Leaf(string.IsNullOrEmpty(name) ? host : name),
                });
                stream = tls;
                reader = new Reader(tls);
                origin = "https://" + head.Target.Replace(":443", "", StringComparison.Ordinal);
                head = await ReadHeadAsync(reader);
            }
            // Keep-alive: one connection carries a client's requests one after another.
            while (head is not null)
            {
                await ForwardAsync(head, origin, reader, stream);
                head = await ReadHeadAsync(reader);
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or AuthenticationException or SocketException or ObjectDisposedException)
        {
            // The client went, or spoke something that is not HTTP: the connection ends.
        }
    }

    private static async Task ForwardAsync(Head head, string? origin, Reader reader, Stream stream)
    {
        var body = await ReadBodyAsync(head, reader);
        var url = head.Target.StartsWith('/') && origin is not null ? origin + head.Target : head.Target;
        using var request = new HttpRequestMessage(new System.Net.Http.HttpMethod(head.Method), url);
        if (body is not null) request.Content = new ByteArrayContent(body);
        foreach (var (name, value) in head.Headers.Where(h => !HopHeaders.Contains(h.Name)))
        {
            if (!request.Headers.TryAddWithoutValidation(name, value)) request.Content?.Headers.TryAddWithoutValidation(name, value);
        }

        int status;
        IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers;
        byte[] answer;
        try
        {
            using var response = await Broker.SendAsync(request, CancellationToken.None);
            status = (int)response.StatusCode;
            headers = [.. response.Headers, .. response.Content.Headers];
            answer = await response.Content.ReadAsByteArrayAsync();
        }
        catch (HttpRequestException e)
        {
            // The broker refused (a host not in uses.egress) or the request failed: its reason, as the answer.
            status = 502;
            headers = [KeyValuePair.Create("content-type", (IEnumerable<string>)["text/plain; charset=utf-8"])];
            answer = Encoding.UTF8.GetBytes(e.Message);
        }
        if (head.Method == "HEAD") answer = [];

        var text = new StringBuilder($"HTTP/1.1 {status} {(HttpStatusCode)status}\r\n");
        foreach (var (name, values) in headers.Where(h => !HopHeaders.Contains(h.Key)))
        {
            text.Append(name).Append(": ").Append(string.Join(", ", values)).Append("\r\n");
        }
        text.Append($"Content-Length: {answer.Length}\r\n\r\n");
        await stream.WriteAsync(Encoding.UTF8.GetBytes(text.ToString()));
        await stream.WriteAsync(answer);
        await stream.FlushAsync();
    }

    private static X509Certificate2 Leaf(string host) => Leaves.GetOrAdd(host, name =>
    {
        var authority = Authority.Value ?? throw new AuthenticationException("This sandbox has no egress authority: HTTPS through HttpClient needs one.");
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(name, out var ip)) names.AddIpAddress(ip);
        else names.AddDnsName(name);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(authority, true, false));
        using var issued = request.Create(authority, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30), RandomNumberGenerator.GetBytes(16));
        return issued.CopyWithPrivateKey(key);
    });

    private sealed record Head(string Method, string Target, List<(string Name, string Value)> Headers)
    {
        public string? this[string name] => Headers.FirstOrDefault(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
    }

    private static async Task<Head?> ReadHeadAsync(Reader reader)
    {
        if (await reader.ReadLineAsync() is not { Length: > 0 } first) return null;
        var parts = first.Split(' ');
        if (parts.Length != 3) throw new InvalidDataException("Not an HTTP request.");
        var headers = new List<(string, string)>();
        while (await reader.ReadLineAsync() is { Length: > 0 } line)
        {
            var colon = line.IndexOf(':');
            if (colon <= 0 || headers.Count > 200) throw new InvalidDataException("Not an HTTP header.");
            headers.Add((line[..colon].Trim(), line[(colon + 1)..].Trim()));
        }
        return new Head(parts[0], parts[1], headers);
    }

    private static async Task<byte[]?> ReadBodyAsync(Head head, Reader reader)
    {
        if (head["transfer-encoding"]?.Contains("chunked", StringComparison.OrdinalIgnoreCase) == true)
        {
            using var body = new MemoryStream();
            while (true)
            {
                var size = Convert.ToInt32((await reader.ReadLineAsync() ?? "0").Split(';')[0].Trim(), 16);
                if (size == 0)
                {
                    while (await reader.ReadLineAsync() is { Length: > 0 }) { }
                    return body.ToArray();
                }
                if (body.Length + size > MaxBodyBytes) throw new InvalidDataException("The body is too large.");
                await body.WriteAsync(await reader.ReadExactlyAsync(size));
                await reader.ReadLineAsync();
            }
        }
        if (head["content-length"] is { } length && long.TryParse(length, out var n) && n > 0)
        {
            if (n > MaxBodyBytes) throw new InvalidDataException("The body is too large.");
            return await reader.ReadExactlyAsync((int)n);
        }
        return null;
    }

    /// <summary>Lines and exact byte counts from a stream, through one buffer.</summary>
    private sealed class Reader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[16 * 1024];
        private int _start;
        private int _end;

        private async ValueTask<bool> FillAsync()
        {
            _start = 0;
            _end = await stream.ReadAsync(_buffer);
            return _end > 0;
        }

        public async Task<string?> ReadLineAsync()
        {
            var line = new StringBuilder();
            while (true)
            {
                if (_start == _end && !await FillAsync()) return line.Length > 0 ? line.ToString() : null;
                var b = _buffer[_start++];
                if (b == '\n') return line.ToString().TrimEnd('\r');
                if (line.Length >= MaxLineChars) throw new InvalidDataException("A line is too long.");
                line.Append((char)b);
            }
        }

        public async Task<byte[]> ReadExactlyAsync(int count)
        {
            var bytes = new byte[count];
            var have = Math.Min(count, _end - _start);
            _buffer.AsSpan(_start, have).CopyTo(bytes);
            _start += have;
            if (have < count) await stream.ReadExactlyAsync(bytes.AsMemory(have));
            return bytes;
        }
    }
}
