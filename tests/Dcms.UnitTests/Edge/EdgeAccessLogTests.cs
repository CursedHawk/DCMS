using System.Diagnostics.Metrics;
using System.Net;
using Dcms.Edge;
using Dcms.Edge.Access;
using Dcms.Shared.Hosting;
using Dcms.Shared.Telemetry;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Dcms.UnitTests.Edge;

/// <summary>What the edge writes down about a request, and what it must not.</summary>
public class EdgeAccessLogTests
{
    [Fact]
    public async Task Logs_the_client_address_and_never_the_query_string()
    {
        var run = await RunAsync("203.0.113.7", "admin.highgeek.eu", "/account/reset", "?token=s3cret");

        var line = run.Lines.Should().ContainSingle().Subject;
        line["ClientIp"].Should().Be("203.0.113.7");
        line["Path"].Should().Be("/account/reset");
        line["Status"].Should().Be(StatusCodes.Status403Forbidden);
        line["Surface"].Should().Be("platform");
        // No database on this host: unknown, not an exception on the request path.
        line["Country"].Should().Be("unknown");
        line.Values.Should().NotContain(v => v != null && v.ToString()!.Contains("s3cret"));
    }

    [Theory]
    [InlineData("shop.tenant.example", "shop.tenant.example")]
    [InlineData("198.51.100.4", "other")] // a scanner's Host header must not mint a series each
    public async Task Counts_by_hostname_but_not_by_whatever_a_scanner_sends(string host, string label)
    {
        var run = await RunAsync("::ffff:203.0.113.7", host, "/", "");

        run.Hosts.Should().Equal(label);
        run.Lines.Single()["ClientIp"].Should().Be("203.0.113.7", "an IPv4 client is logged as one");
        run.Lines.Single()["Surface"].Should().Be("site");
    }

    [Fact]
    public async Task The_containers_own_healthcheck_is_not_traffic()
    {
        var run = await RunAsync("127.0.0.1", "localhost", "/health", "");

        run.Lines.Should().BeEmpty();
        run.Hosts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_request_that_threw_is_logged_as_a_failure()
    {
        var run = await RunAsync("203.0.113.7", "shop.tenant.example", "/", "", _ => throw new InvalidOperationException());

        run.Lines.Single()["Status"].Should().Be(StatusCodes.Status500InternalServerError);
    }

    private sealed record Run(List<Dictionary<string, object?>> Lines, List<string> Hosts);

    private static async Task<Run> RunAsync(string ip, string host, string path, string query, RequestDelegate? handler = null)
    {
        var lines = new List<Dictionary<string, object?>>();
        var hosts = new List<string>();
        await using var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection([new("Edge:GeoIp:Directory", "/nonexistent")]).Build())
            .AddMetrics()
            .AddLogging(b => b.AddProvider(new Capture(lines)))
            .AddSingleton(TimeProvider.System)
            .AddSingleton<GeoIpLookup>()
            .AddSingleton<DcmsMetrics>()
            .AddOptions<EdgeOptions>().Services
            .BuildServiceProvider();

        using var listener = new MeterListener();
        // Another test may count on the same meter meanwhile; this provider's factory is ours.
        var factory = services.GetRequiredService<IMeterFactory>();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "dcms.edge.request" && instrument.Meter.Scope == factory)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "host")
                {
                    hosts.Add((string)tag.Value!);
                }
            }
        });
        listener.Start();

        var app = new ApplicationBuilder(services);
        app.UseEdgeAccessLog();
        app.Run(handler ?? (context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }));

        var context = new DefaultHttpContext { RequestServices = services };
        context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        context.Request.Method = "GET";
        context.Request.Host = new HostString(host);
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(query);
        try
        {
            await app.Build()(context);
        }
        catch (InvalidOperationException) when (handler is not null)
        {
            // The middleware records and rethrows; the exception handler outside it answers.
        }

        return new Run(lines, hosts);
    }

    private sealed class Capture(List<Dictionary<string, object?>> lines) : ILoggerProvider, ILogger
    {
        private bool _isAccessLog;

        public ILogger CreateLogger(string categoryName) =>
            new Capture(lines) { _isAccessLog = categoryName == DcmsHostingExtensions.AccessLogCategory };

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (_isAccessLog && state is IEnumerable<KeyValuePair<string, object?>> values)
            {
                lines.Add(values.ToDictionary(v => v.Key, v => v.Value));
            }
        }

        public void Dispose()
        {
        }
    }
}
