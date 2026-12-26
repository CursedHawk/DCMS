extern alias JobsWorkerApp;
using Dcms.IntegrationTests.Tenancy;
using Dcms.Shared.Data.Jobs;
using Dcms.Shared.Jobs;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.IntegrationTests.Jobs;

/// <summary>
/// A job worker end to end (ADR 0024): enqueue, JetStream delivery, claim, the handler in its
/// tenant, progress, and each way a run can end — done, canceled part-way, or failed for good.
/// </summary>
[Collection(AdminApiCollection.Name)]
public sealed class JobConsumerHostTests(AdminApiFixture fixture) : IAsyncDisposable
{
    private WebApplicationFactory<JobsWorkerApp::Program>? _worker;

    private WebApplicationFactory<JobsWorkerApp::Program> Worker => _worker ??= fixture.Worker.WithWebHostBuilder(b =>
    {
        // jobs-worker, draining the tenant lane the shared fixture leaves off.
        b.UseSetting("Jobs:Lanes:tenant:Enabled", "true");
        b.ConfigureServices(services =>
        {
            services.AddJobHandler<EchoHandler, EchoPayload>("test.echo");
            services.AddJobHandler<WaitForCancelHandler, EchoPayload>("test.wait");
            services.AddJobHandler<RejectHandler, EchoPayload>("test.reject");
        });
    });

    [DockerFact]
    public async Task A_job_runs_in_its_tenant_reports_progress_and_stores_its_result()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = Guid.NewGuid();
        var job = await EnqueueAsync(new JobSpec("test.echo", tenant, new EchoPayload("hello"), "t"), ct);

        var row = await WaitForAsync(job.Id, tenant, j => j.IsFinished, ct);

        row.Status.Should().Be(JobStatus.Succeeded);
        row.Done.Should().Be(3);
        row.Total.Should().Be(3);
        row.ResultJson.Should().Contain("hello").And.Contain(tenant.ToString());
    }

    [DockerFact]
    public async Task Canceling_a_running_job_stops_its_handler()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = Guid.NewGuid();
        var job = await EnqueueAsync(new JobSpec("test.wait", tenant, new EchoPayload("x"), "t"), ct);
        await WaitForAsync(job.Id, tenant, j => j.Status == JobStatus.Running, ct);

        using (var scope = Worker.Services.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<JobLedger>().RequestCancelAsync(job.Id, tenant, ct))
                .Should().Be(CancelOutcome.Requested);
        }

        var row = await WaitForAsync(job.Id, tenant, j => j.IsFinished, ct);
        row.Status.Should().Be(JobStatus.Canceled);
    }

    /// <summary>A tenant whose jobs wait for one another (deployments of one environment) leaves a slot for everyone else.</summary>
    [DockerFact]
    public async Task One_tenant_never_takes_the_last_slot_of_a_lane()
    {
        var ct = TestContext.Current.CancellationToken;
        var (busy, other) = (Guid.NewGuid(), Guid.NewGuid());
        var waiting = new List<Guid>();
        for (var i = 0; i < 6; i++) waiting.Add((await EnqueueAsync(new JobSpec("test.wait", busy, new EchoPayload("x"), "t"), ct)).Id);
        await WaitForAsync(waiting[2], busy, j => j.Status == JobStatus.Running, ct);

        var job = await EnqueueAsync(new JobSpec("test.echo", other, new EchoPayload("hello"), "t"), ct);

        (await WaitForAsync(job.Id, other, j => j.IsFinished, ct)).Status.Should().Be(JobStatus.Succeeded);
        using (var scope = Worker.Services.CreateScope())
        {
            var ledger = scope.ServiceProvider.GetRequiredService<JobLedger>();
            // What waited its turn gets it once the ones ahead are gone.
            foreach (var id in waiting.Take(3)) await ledger.RequestCancelAsync(id, busy, ct);
            await WaitForAsync(waiting[5], busy, j => j.Status == JobStatus.Running, ct);
            foreach (var id in waiting.Skip(3)) await ledger.RequestCancelAsync(id, busy, ct);
        }
        foreach (var id in waiting) await WaitForAsync(id, busy, j => j.IsFinished, ct);
    }

    [DockerFact]
    public async Task A_permanent_failure_fails_at_once_without_spending_attempts()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = Guid.NewGuid();
        var job = await EnqueueAsync(new JobSpec("test.reject", tenant, new EchoPayload("x"), "t", MaxAttempts: 5), ct);

        var row = await WaitForAsync(job.Id, tenant, j => j.IsFinished, ct);

        row.Status.Should().Be(JobStatus.Failed);
        row.ErrorKey.Should().Be("test.error.rejected");
        row.Attempts.Should().Be(1);
    }

    private async Task<JobRef> EnqueueAsync(JobSpec spec, CancellationToken ct)
    {
        using var scope = Worker.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IJobQueue>().EnqueueAsync(spec, ct);
    }

    private async Task<Job> WaitForAsync(Guid id, Guid tenant, Func<Job, bool> done, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(45);
        Job? row = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var scope = Worker.Services.CreateScope();
            row = await scope.ServiceProvider.GetRequiredService<JobLedger>().FindAsync(id, tenant, ct);
            if (row is not null && done(row))
            {
                return row;
            }
            await Task.Delay(200, ct);
        }
        throw new TimeoutException($"Job {id} never got there; last status {row?.Status}.");
    }

    public async ValueTask DisposeAsync()
    {
        if (_worker is not null)
        {
            await _worker.DisposeAsync();
        }
    }

    public sealed record EchoPayload(string Text);

    private sealed class EchoHandler : IJobHandler<EchoPayload>
    {
        public async Task<object?> RunAsync(EchoPayload payload, IJobContext context)
        {
            for (var i = 1; i <= 3; i++)
            {
                await context.ReportAsync(i, 3, "echoing");
            }
            return new { payload.Text, Tenant = context.TenantId };
        }
    }

    private sealed class WaitForCancelHandler : IJobHandler<EchoPayload>
    {
        public async Task<object?> RunAsync(EchoPayload payload, IJobContext context)
        {
            await Task.Delay(Timeout.Infinite, context.Cancellation);
            return null;
        }
    }

    private sealed class RejectHandler : IJobHandler<EchoPayload>
    {
        public Task<object?> RunAsync(EchoPayload payload, IJobContext context) =>
            throw new JobFailedException("test.error.rejected", "never valid");
    }
}
