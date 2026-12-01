// SonarQube quality gate -> job log, and -> Discord when THIS analysis changed the gate status
// (SonarQube records a QUALITY_GATE event only on a change, so a red gate alerts once, not on
// every push). Run after `dotnet sonarscanner end` with:  dotnet run scripts/ci/sonar-notify.cs
// Env: SONAR_HOST_URL, SONAR_TOKEN, CI_COMMIT_SHA, CI_COMMIT_SHORT_SHA, CI_COMMIT_TITLE,
//      CI_PIPELINE_URL; DISCORD_WEBHOOK_URL optional (no webhook: log only). Never fails the job.
#:property PublishAot=false
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

const string Project = "baas-dcms";
string Env(string name) => Environment.GetEnvironmentVariable(name) ?? "";

try
{
    var host = Env("SONAR_HOST_URL").TrimEnd('/');
    using var sonar = new HttpClient { BaseAddress = new Uri(host + "/") };
    sonar.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Env("SONAR_TOKEN"));

    var status = JsonNode.Parse(await sonar.GetStringAsync($"api/qualitygates/project_status?projectKey={Project}"))!["projectStatus"]!;
    var failing = status["conditions"]!.AsArray()
        .Where(c => (string?)c!["status"] == "ERROR")
        .Select(c => $"{c!["metricKey"]}: {c["actualValue"]} (limit {c["errorThreshold"]})")
        .ToList();
    Console.WriteLine($"Quality gate: {status["status"]}");
    failing.ForEach(f => Console.WriteLine("  " + f));

    var latest = JsonNode.Parse(await sonar.GetStringAsync($"api/project_analyses/search?project={Project}&ps=1"))!["analyses"]![0]!;
    if ((string?)latest["revision"] != Env("CI_COMMIT_SHA"))
    {
        Console.WriteLine("The latest analysis is not this commit's; no notification.");
        return;
    }
    var gateEvent = latest["events"]!.AsArray().FirstOrDefault(e => (string?)e!["category"] == "QUALITY_GATE");
    if (gateEvent is null)
    {
        Console.WriteLine("Gate status unchanged; no notification.");
        return;
    }
    var webhook = Env("DISCORD_WEBHOOK_URL");
    if (webhook == "")
    {
        Console.WriteLine("Gate status changed, but DISCORD_WEBHOOK_URL is not set.");
        return;
    }

    var passed = (string?)status["status"] == "OK";
    var description = new StringBuilder($"`{Env("CI_COMMIT_SHORT_SHA")}` {Env("CI_COMMIT_TITLE")}\n");
    if (failing.Count > 0) description.Append("\n**Failing conditions**\n").AppendJoin('\n', failing.Select(f => "• " + f));
    description.Append($"\n\n[Pipeline]({Env("CI_PIPELINE_URL")})");
    var payload = new JsonObject
    {
        ["username"] = "SonarQube",
        ["embeds"] = new JsonArray(new JsonObject
        {
            ["title"] = $"{Project}: quality gate {(passed ? "passed" : "failed")} ({gateEvent["name"]})",
            ["url"] = $"{host}/dashboard?id={Project}",
            ["color"] = passed ? 0x2EB67D : 0xE01E5A,
            ["description"] = description.ToString()[..Math.Min(description.Length, 4000)],
        }),
    };
    using var discord = new HttpClient();
    var res = await discord.PostAsync(webhook, new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"));
    Console.WriteLine($"Discord notification: HTTP {(int)res.StatusCode}");
}
catch (Exception e)
{
    Console.WriteLine($"WARNING: quality gate notification skipped: {e.Message}");
}
