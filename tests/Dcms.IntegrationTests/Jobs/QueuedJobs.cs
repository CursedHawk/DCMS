extern alias JobsWorkerApp;

using System.Net;
using System.Reflection;
using System.Text.Json;
using Dcms.Shared.Data.Jobs;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.IntegrationTests.Jobs;

/// <summary>
/// Runs a job a route queued, in-process, as jobs-worker would (ADR 0045 part 2: every git write is
/// a job): its handler is found by its <c>Kind</c> in jobs-worker's assembly and built from the
/// test host's services. No worker races the test for it; the ledger row is marked done after.
/// </summary>
public static class QueuedJobs
{
    private static readonly Dictionary<string, (Type Handler, Type Payload)> Handlers =
        typeof(JobsWorkerApp::Dcms.AdminApi.Environments.EnvironmentApplyJob).Assembly.GetTypes()
            .Where(t => t is { IsAbstract: false, IsClass: true } && t.GetField("Kind", BindingFlags.Public | BindingFlags.Static) is { IsLiteral: true })
            .SelectMany(t => t.GetInterfaces()
                .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IJobHandler<>))
                .Select(i => (Kind: (string)t.GetField("Kind")!.GetRawConstantValue()!, t, i.GetGenericArguments()[0])))
            .GroupBy(x => x.Kind)
            .ToDictionary(g => g.Key, g => (g.First().t, g.First().Item3), StringComparer.Ordinal);

    /// <summary>
    /// A client of <paramref name="host"/> on which the jobs that write git (commits, withdrawals,
    /// solutions) run as soon as a route queues them: the 202 becomes a 200 with the job's result,
    /// or a 409 with its refusal, as these routes answered before they were jobs. Deployments and
    /// rollbacks stay queued: tests run those themselves.
    /// </summary>
    public static HttpClient Client<T>(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<T> host) where T : class =>
        host.CreateDefaultClient(new RunQueued(host.Services));

    private static bool RunsInline(string kind) => kind is "environments.commit" or "environments.withdraw" || kind.StartsWith("solutions.", StringComparison.Ordinal);

    private sealed class RunQueued(IServiceProvider services) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (response.StatusCode != HttpStatusCode.Accepted) return response;
            var body = await response.Content.ReadAsStringAsync(ct);
            response.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            if (!body.TrimStart().StartsWith('{') || !JsonDocument.Parse(body).RootElement.TryGetProperty("jobId", out var id)) return response;
            string kind;
            using (var scope = services.CreateScope())
            using (RlsScope.Platform())
            {
                kind = await scope.ServiceProvider.GetRequiredService<JobsDbContext>().Jobs.IgnoreQueryFilters().AsNoTracking()
                    .Where(j => j.Id == id.GetGuid()).Select(j => j.Kind).FirstAsync(ct);
            }
            if (!RunsInline(kind)) return response;
            try
            {
                var result = await RunAsync(services, id.GetGuid(), ct);
                return new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = JsonContent(result.GetRawText()) };
            }
            catch (JobFailedException ex)
            {
                return new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    RequestMessage = request, Content = JsonContent(JsonSerializer.Serialize(new { error = ex.ErrorKey, detail = ex.Detail })),
                };
            }
        }

        private static StringContent JsonContent(string json) => new(json, System.Text.Encoding.UTF8, "application/json");
    }

    /// <summary>The 202's job, run; its result. Fails the test when the route did not queue one.</summary>
    public static async Task<JsonElement> RunAsync(IServiceProvider services, HttpResponseMessage response, CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode != HttpStatusCode.Accepted) throw new InvalidOperationException($"Expected a queued job, got {(int)response.StatusCode}: {body}");
        return await RunAsync(services, JsonDocument.Parse(body).RootElement.GetProperty("jobId").GetGuid(), ct);
    }

    public static async Task<JsonElement> RunAsync(IServiceProvider services, Guid jobId, CancellationToken ct)
    {
        Job job;
        using (var scope = services.CreateScope())
        using (RlsScope.Platform())
        {
            job = await scope.ServiceProvider.GetRequiredService<JobsDbContext>().Jobs.IgnoreQueryFilters().AsNoTracking().FirstAsync(j => j.Id == jobId, ct);
        }
        var (handlerType, payloadType) = Handlers[job.Kind];
        using (var scope = services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<JobLedger>().ClaimAsync(job.Id, job.TenantId, ct);
        }
        object? result;
        using (var scope = services.CreateScope())
        // A platform job (no tenant) runs as the worker runs it: platform-wide.
        using (job.TenantId is { } tenant ? RlsScope.Environment(tenant, job.EnvironmentId ?? tenant) : RlsScope.Platform())
        {
            var handler = Create(scope.ServiceProvider, handlerType);
            var payload = job.PayloadJson is null ? null : JsonSerializer.Deserialize(job.PayloadJson, payloadType, JsonSerializerOptions.Web);
            var run = (Task<object?>)handlerType.GetMethod("RunAsync")!.Invoke(handler, [payload, new Context(job, ct)])!;
            result = await run;
        }
        var json = JsonSerializer.Serialize(result, JsonSerializerOptions.Web);
        using (var scope = services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<JobLedger>().CompleteAsync(job.Id, job.TenantId, json, ct);
        }
        return JsonDocument.Parse(json).RootElement;
    }

    /// <summary>The handler, its dependencies from the host, a handler it runs (the apply job) built the same way.</summary>
    private static object Create(IServiceProvider services, Type type)
    {
        var ctor = type.GetConstructors().Single();
        return ctor.Invoke([.. ctor.GetParameters().Select(p => services.GetService(p.ParameterType)
            ?? (Handlers.Values.Any(h => h.Handler == p.ParameterType)
                ? Create(services, p.ParameterType)
                : ActivatorUtilities.CreateInstance(services, p.ParameterType)))]);
    }

    private sealed class Context(Job job, CancellationToken ct) : IJobContext
    {
        public Guid JobId => job.Id;
        public Guid? TenantId => job.TenantId;
        public Guid? EnvironmentId => job.EnvironmentId;
        public Guid? ParentId => job.ParentId;
        public int Attempt => 1;
        public CancellationToken Cancellation => ct;
        public ValueTask ReportAsync(long done, long? total = null, string? stageKey = null) => ValueTask.CompletedTask;
    }
}
