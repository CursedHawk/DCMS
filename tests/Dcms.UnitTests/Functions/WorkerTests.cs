using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Dcms.Functions;

namespace Dcms.UnitTests.Functions;

/// <summary>
/// The C# worker (SR4) as the sandbox agent drives it: a process speaking JSON lines, with this
/// test as the broker. The tenant assembly is this test assembly; the probes are below.
/// </summary>
public sealed class WorkerTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("worker-");

    public void Dispose() => _dir.Delete(recursive: true);

    private Process Start(params (string Key, string Value)[] env)
    {
        var worker = Path.Combine(AppContext.BaseDirectory, "Dcms.Functions.Worker.dll");
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        Process.Start(new ProcessStartInfo(dotnet, [worker, "--egress-ca", _dir.FullName]))!.WaitForExit();
        var start = new ProcessStartInfo(dotnet, [worker])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        start.Environment["SSL_CERT_FILE"] = Path.Combine(_dir.FullName, "ca.pem");
        start.Environment["DCMS_EGRESS_CA_KEY"] = Path.Combine(_dir.FullName, "ca.key");
        foreach (var (key, value) in env) start.Environment[key] = value;
        return Process.Start(start)!;
    }

    private static readonly string Assembly = Convert.ToBase64String(File.ReadAllBytes(typeof(WorkerTests).Assembly.Location));
    private static readonly string Pdb = Convert.ToBase64String(File.ReadAllBytes(Path.ChangeExtension(typeof(WorkerTests).Assembly.Location, ".pdb")));

    private sealed record Outcome(JsonObject Done, List<string> Logs, List<JsonObject> Calls);

    /// <summary>One run: answers every http.fetch with what it was asked, refuses 169.254.169.254, and any other call with 42.</summary>
    private static async Task<Outcome> RunAsync(Process worker, string type, bool first = true)
    {
        await worker.StandardInput.WriteLineAsync(new JsonObject
        {
            ["type"] = "start", ["mode"] = "run", ["class"] = type, ["input"] = new JsonObject(), ["context"] = new JsonObject(), ["serve"] = true,
            ["assembly"] = first ? Assembly : null, ["pdb"] = first ? Pdb : null,
        }.ToJsonString());
        await worker.StandardInput.FlushAsync();
        var logs = new List<string>();
        var calls = new List<JsonObject>();
        while (await worker.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)) is { } line)
        {
            var message = JsonNode.Parse(line)!.AsObject();
            switch (message["type"]!.GetValue<string>())
            {
                case "log":
                    logs.Add($"{message["level"]}: {message["message"]}");
                    break;
                case "call":
                    calls.Add(message);
                    var args = message["args"]!;
                    var url = args["url"]?.GetValue<string>() ?? "";
                    JsonObject reply = message["op"]!.GetValue<string>() != "http.fetch"
                        ? new() { ["ok"] = true, ["result"] = 42 }
                        : url.Contains("169.254.169.254", StringComparison.Ordinal)
                            ? new() { ["ok"] = false, ["error"] = "169.254.169.254 is not in uses.egress." }
                            : new()
                            {
                                ["ok"] = true,
                                ["result"] = new JsonObject
                                {
                                    ["status"] = 200,
                                    ["headers"] = new JsonObject { ["content-type"] = "text/plain" },
                                    ["bodyBase64"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(
                                        $"{args["method"]} {url} {Convert.FromBase64String(args["bodyBase64"]?.GetValue<string>() ?? "").Length}")),
                                    ["url"] = url,
                                },
                            };
                    reply["type"] = "reply";
                    reply["id"] = message["id"]!.DeepClone();
                    await worker.StandardInput.WriteLineAsync(reply.ToJsonString());
                    await worker.StandardInput.FlushAsync();
                    break;
                case "done":
                    return new Outcome(message, logs, calls);
            }
        }
        throw new InvalidOperationException("The worker ended without a done line.");
    }

    [Fact]
    public async Task Every_HttpClient_goes_through_the_broker_https_included()
    {
        using var worker = Start();

        var run = await RunAsync(worker, typeof(EgressProbe).FullName!);

        run.Done["ok"]!.GetValue<bool>().Should().BeTrue(run.Done.ToJsonString());
        var result = run.Done["result"]!;
        result["tls"]!.GetValue<string>().Should().Be("GET https://api.example.com/a?q=1 0");
        // JsonContent has no length: HttpClient sends it chunked.
        result["posted"]!.GetValue<string>().Should().Be("POST http://api.example.com/p 7");
        result["refused"]!.GetValue<int>().Should().Be(502);
        result["refusal"]!.GetValue<string>().Should().Contain("not in uses.egress");
        result["direct"]!.GetValue<string>().Should().Be("GET https://api.example.com/d 0");
        result["directRefused"]!.GetValue<string>().Should().Contain("not in uses.egress");
        run.Calls.Where(c => c["op"]!.GetValue<string>() == "http.fetch").Should().HaveCount(6);
        run.Calls.Single(c => c["args"]!["method"]!.GetValue<string>() == "POST")["args"]!["headers"]!["content-type"]!
            .GetValue<string>().Should().StartWith("application/json");
        run.Logs.Should().Equal("log: console is the log");
    }

    [Fact]
    public async Task A_kept_worker_runs_again_with_its_statics_and_reports_errors_by_line()
    {
        using var worker = Start();

        (await RunAsync(worker, typeof(Counter).FullName!)).Done["result"]!.GetValue<int>().Should().Be(1);
        (await RunAsync(worker, typeof(Counter).FullName!, first: false)).Done["result"]!.GetValue<int>().Should().Be(2);
        var failed = (await RunAsync(worker, typeof(Thrower).FullName!, first: false)).Done;

        failed["ok"]!.GetValue<bool>().Should().BeFalse();
        failed["limit"]!.GetValue<bool>().Should().BeFalse();
        failed["error"]!.GetValue<string>().Should().StartWith("InvalidOperationException: bad input")
            .And.MatchRegex(@"at Thrower\.Run in .*WorkerTests\.cs:line \d+");
    }

    [Fact]
    public async Task Running_out_of_the_heap_is_a_limit()
    {
        using var worker = Start(("DOTNET_GCHeapHardLimit", "0x4000000"));

        var done = (await RunAsync(worker, typeof(Hog).FullName!)).Done;

        done["ok"]!.GetValue<bool>().Should().BeFalse();
        done["limit"]!.GetValue<bool>().Should().BeTrue(done.ToJsonString());
    }
}

public sealed class EgressProbe : Function<JsonNode, object>
{
    public override async Task<object> Run(JsonNode input, Context ctx)
    {
        Console.WriteLine("console is the log");
        using var plain = new HttpClient();
        var tls = await plain.GetStringAsync("https://api.example.com/a?q=1");
        var posted = await plain.PostAsync("http://api.example.com/p", JsonContent.Create(new { n = 1 }));
        var refused = await plain.GetAsync("https://169.254.169.254/latest");
        var direct = await ctx.Http.Client.GetStringAsync("https://api.example.com/d");
        string directRefused;
        try
        {
            await ctx.Http.Client.GetStringAsync("http://169.254.169.254/latest");
            directRefused = "answered";
        }
        catch (HttpRequestException e)
        {
            directRefused = e.Message;
        }
        // A second request on the same client: the proxy keeps the connection.
        await plain.GetStringAsync("https://api.example.com/a?q=1");
        return new
        {
            tls,
            posted = await posted.Content.ReadAsStringAsync(),
            refused = (int)refused.StatusCode,
            refusal = await refused.Content.ReadAsStringAsync(),
            direct,
            directRefused,
        };
    }
}

public sealed class Counter : Function<JsonNode, int>
{
    private static int s_runs;

    public override Task<int> Run(JsonNode input, Context ctx) => Task.FromResult(++s_runs);
}

public sealed class Thrower : Function<JsonNode, int>
{
    public override Task<int> Run(JsonNode input, Context ctx) => throw new InvalidOperationException("bad input");
}

public sealed class Hog : Function<JsonNode, int>
{
    public override Task<int> Run(JsonNode input, Context ctx)
    {
        var keep = new List<byte[]>();
        while (true) keep.Add(new byte[16 * 1024 * 1024]);
    }
}
