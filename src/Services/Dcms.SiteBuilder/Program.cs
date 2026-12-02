using Dcms.Shared.Jobs;
using Dcms.Shared.Audit;
using Dcms.SiteBuilder;
using Dcms.Shared.Data.Media;
using Dcms.Shared.Data.Sites;
using Dcms.Shared.Hosting;
using Dcms.Shared.Messaging;
using Dcms.Shared.Storage;

var builder = WebApplication.CreateBuilder(args);
builder.AddDcmsServiceDefaults("site-builder", AuditProfile.Consumer);
builder.Services.AddDcmsMessaging(builder.Configuration);
// Connects as dcms_sitebuilder, which has USAGE on "sites" and nothing else — the audit
// schema is deliberately not reachable from here, so records go over JetStream.
builder.Services.AddDcmsAuditOverNats();
builder.Services.AddDcmsObjectStorage(builder.Configuration);
// Build progress onto the jobs ledger (ADR 0024), over the bus: this role reads the sites schema
// alone, and admin-api folds the reports in.
builder.Services.AddJobReporter();

// Reads/writes the sites schema with no ambient tenant (scoped per job).
//
// The *only* schema this service can reach: it connects as a least-privilege role
// with USAGE on `sites` alone. It briefly also registered CmsDbContext, to ask
// whether the tenant had analytics enabled — a query that failed with 42501 on
// every publish. That answer now travels on the publish message, computed by
// admin-api, which already holds the permission. Anything else this service needs
// to know about a tenant belongs on the message too, not in a new DbContext.
builder.Services.AddDcmsSitesData(builder.Configuration);
builder.Services.AddNullTenantContext();
builder.Services.AddSingleton<StaticSiteAssembler>();
builder.Services.AddSingleton<ReactAppBuilder>();
// No timeout of its own: a step may run for up to 10 minutes, bounded by the runner and per call.
builder.Services.AddHttpClient(SandboxRunnerClient.Name, http =>
{
    http.BaseAddress = SandboxRunnerClient.BaseAddress;
    http.Timeout = Timeout.InfiniteTimeSpan;
});
// One consumer per queue lane, so an expensive build can never be in front of a cheap one.
// See SiteBuildLane: the lanes are the policy, and this loop is the whole of the wiring.
foreach (var lane in SiteBuildLane.All())
{
    builder.Services.AddSingleton<IHostedService>(sp =>
        ActivatorUtilities.CreateInstance<SitePublishConsumer>(sp, lane));
}

var app = builder.Build();
// First in the pipeline, so an exception anywhere below it becomes a ProblemDetails
// carrying the trace id instead of a bare Kestrel 500 with no body and nothing to quote.
app.UseDcmsProblemDetails();

app.MapDcmsDefaultEndpoints();
app.MapGet("/", () => Results.Ok(new { service = "site-builder" }));
await app.RunAsync();
