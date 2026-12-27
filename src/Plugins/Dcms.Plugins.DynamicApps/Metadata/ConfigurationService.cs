using System.Text.Json;
using System.Text.Json.Nodes;
using Dcms.Plugins.DynamicApps.Api;
using Dcms.Plugins.DynamicApps.Api.Model;
using Dcms.Plugins.DynamicApps.Automation;
using Dcms.PluginSdk.Abstractions;
using Dcms.PluginSdk.Abstractions.Contracts;
using Dcms.PluginSdk.Abstractions.Platform;
using Dcms.Shared.Audit;
using Dcms.Shared.Data.DynamicApps;
using Dcms.Shared.Data.Rls;
using Dcms.Shared.Security.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Dcms.Plugins.DynamicApps.Metadata;

/// <summary>
/// Which assistant conversation, run and tool call made a change: opaque links, recorded on the
/// revision, its change log and its audit entry, so a configuration change can be traced back
/// to the conversation that asked for it. The transcript is never the configuration record.
/// </summary>
public sealed record AiTrace(Guid? ConversationId, Guid? RunId, string? ToolCallId);

/// <summary>
/// The control plane of one application: its draft, its published revision and their history
/// (ADR 0021). The only code that writes configuration — the admin routes and the assistant's
/// contract call it alike, so a person and the AI are held to the same rules.
///
/// <para><b>Concurrency.</b> Every write locks the app row first, so writes to one application
/// are serial, and names the hash it was made against: a stale one is a
/// <see cref="ContractConflictException"/>, never an overwrite. There is one draft per
/// application; the first change opens it from the published revision.</para>
/// </summary>
public sealed class ConfigurationService(
    AppsDbContext db,
    IPluginContext context,
    IAuditRecorder audit,
    IMemoryCache cache,
    Data.AppEventLog events,
    TimeProvider clock,
    IServiceProvider services)
{
    private const string ResourceType = "app_revision";

    private Guid InstanceId => context.Instance?.InstanceId
        ?? throw new InvalidOperationException("Dynamic Apps configuration is per instance; this context has none.");

    private string? Actor => context.Actor.Id?.ToString() ?? context.Actor.Key;

    // ------------------------------------------------------------------ reads

    public async Task<AppState> GetStateAsync(CancellationToken ct)
    {
        using var rls = RlsScope.Tenant(context.TenantId);
        var app = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.InstanceId == InstanceId, ct);
        if (app is null)
        {
            return new AppState(null, null, ConfigJson.EmptyHash) { Managed = await IsManagedAsync(ct) };
        }
        var draft = app.DraftRevisionId is { } d ? await InfoAsync(d, ct) : null;
        var published = app.PublishedRevisionId is { } p ? await InfoAsync(p, ct) : null;
        return new AppState(draft, published, draft?.Hash ?? published?.Hash ?? ConfigJson.EmptyHash)
        {
            Managed = await IsManagedAsync(ct),
        };
    }

    public async Task<RevisionDocument?> GetDraftAsync(CancellationToken ct)
    {
        using var rls = RlsScope.Tenant(context.TenantId);
        var app = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.InstanceId == InstanceId, ct);
        return app?.DraftRevisionId is { } id ? await DocumentAsync(id, ct) : null;
    }

    /// <summary>What the runtime serves; null before the first publish. Cached by revision, which never changes.</summary>
    public async Task<RevisionDocument?> GetPublishedAsync(CancellationToken ct)
    {
        using var rls = RlsScope.Tenant(context.TenantId);
        var app = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.InstanceId == InstanceId, ct);
        return app?.PublishedRevisionId is { } id ? await DocumentAsync(id, ct) : null;
    }

    public async Task<RevisionDocument?> GetRevisionAsync(int number, CancellationToken ct)
    {
        using var rls = RlsScope.Tenant(context.TenantId);
        var id = await RevisionIdAsync(number, ct);
        return id is null ? null : await DocumentAsync(id.Value, ct);
    }

    public async Task<RevisionPage> ListRevisionsAsync(int page, int pageSize, CancellationToken ct)
    {
        using var rls = RlsScope.Tenant(context.TenantId);
        pageSize = Math.Clamp(pageSize, 1, 100);
        page = Math.Max(page, 1);
        var revisions = OfThisApp();
        var total = await revisions.CountAsync(ct);
        var items = await revisions.OrderByDescending(r => r.Number)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(WithoutSnapshot).ToListAsync(ct);
        return new RevisionPage(items.Select(Info).ToList(), total);
    }

    /// <summary>The change log of one revision, in the order the changes were made.</summary>
    public async Task<IReadOnlyList<ConfigChange>?> GetChangesAsync(int number, CancellationToken ct)
    {
        using var rls = RlsScope.Tenant(context.TenantId);
        if (await RevisionIdAsync(number, ct) is not { } id)
        {
            return null;
        }
        var rows = await db.Changes.AsNoTracking().Where(c => c.RevisionId == id).OrderBy(c => c.Seq).ToListAsync(ct);
        return rows.Select(c => new ConfigChange
        {
            Op = c.Op,
            ResourceType = c.ResourceType,
            ResourceId = c.ResourceId,
            Path = c.Path,
            Before = c.BeforeJson is null ? null : JsonNode.Parse(c.BeforeJson),
            After = c.AfterJson is null ? null : JsonNode.Parse(c.AfterJson),
        }).ToList();
    }

    public async Task<RevisionDiff?> DiffAsync(int from, int to, CancellationToken ct)
    {
        var a = await GetRevisionAsync(from, ct);
        var b = await GetRevisionAsync(to, ct);
        return a is null || b is null ? null : new RevisionDiff(a.Revision, b.Revision, ConfigDiff.Between(a.Config, b.Config));
    }

    /// <summary>What publishing the draft would change against what is live, and whether it may.</summary>
    public async Task<RevisionPreview> PreviewAsync(CancellationToken ct)
    {
        using var rls = RlsScope.Tenant(context.TenantId);
        var draft = await GetDraftAsync(ct) ?? throw NoDraft();
        var published = await GetPublishedAsync(ct);
        return new RevisionPreview(
            draft.Revision,
            published?.Revision,
            ConfigDiff.Between(published?.Config ?? new AppConfig(), draft.Config),
            await IssuesWithDataAsync(draft.Config, published?.Config, ct, cached: true));
    }

    // ------------------------------------------------------------------ writes

    /// <summary>Opens the draft from the published revision; returns the open one if there is one already.</summary>
    public async Task<RevisionInfo> CreateDraftAsync(string? description, AppChangeSource source, CancellationToken ct, AiTrace? ai = null)
    {
        // A draft here could never be published, and would hold up the next deployment.
        await EnsureNotManagedAsync(ct);
        using var rls = RlsScope.Tenant(context.TenantId);
        var (app, tx) = await LockAsync(ct);
        await using var _ = tx;
        if (app.DraftRevisionId is { } open)
        {
            // Nothing happened; recording "revision.created" for it would be a lie.
            if (audit.Declared is { } entry)
            {
                audit.Discard(entry);
            }
            return (await InfoAsync(open, ct))!;
        }
        var draft = await OpenDraftAsync(app, description, source, ct, ai);
        Declare(draft, "revision.created", ai);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await SignalAsync(ct);
        return Info(draft);
    }

    /// <exception cref="ContractConflictException"><paramref name="request"/>'s hash is not the current one.</exception>
    /// <exception cref="ContractValidationException">An operation is malformed or names something that does not exist.</exception>
    public async Task<ApplyChangesResult> ApplyAsync(ApplyChangesRequest request, AppChangeSource source, CancellationToken ct, AiTrace? ai = null)
    {
        // A draft here could never be published, and would hold up the next deployment.
        await EnsureNotManagedAsync(ct);
        using var rls = RlsScope.Tenant(context.TenantId);
        var (app, tx) = await LockAsync(ct);
        await using var _ = tx;

        var current = await CurrentHashAsync(app, ct);
        if (request.ExpectedHash != current)
        {
            throw Stale(current);
        }

        var draft = await OpenDraftAsync(app, request.Description, source, ct, ai);
        var before = ConfigJson.Parse(draft.Snapshot);
        var after = ChangeApplier.Apply(before, request.Operations);
        var changes = ConfigDiff.Between(before, after);

        draft.Snapshot = ConfigJson.Canonical(after);
        draft.Hash = ConfigJson.Hash(after);
        draft.UpdatedAt = clock.GetUtcNow();
        draft.Description ??= request.Description;
        if (source == AppChangeSource.Ai)
        {
            draft.Source = AppChangeSource.Ai;
            draft.SourceConversationId ??= ai?.ConversationId;
            draft.SourceAiRunId ??= ai?.RunId;
        }
        await RecordChangesAsync(draft, changes, source, ct, ai);

        Declare(draft, "change.applied", ai).With("changes", changes.Count);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await SignalAsync(ct);

        var published = await PublishedConfigAsync(app, ct);
        return new ApplyChangesResult(Info(draft), changes, await IssuesAsync(after, published, ct));
    }

    /// <summary>Validates the draft against what is live and, when it passes, stamps it validated.</summary>
    public async Task<ValidationResult> ValidateAsync(CancellationToken ct, AiTrace? ai = null)
    {
        using var rls = RlsScope.Tenant(context.TenantId);
        var (app, tx) = await LockAsync(ct);
        await using var _ = tx;
        var draft = await DraftAsync(app, ct);
        var issues = await IssuesWithDataAsync(ConfigJson.Parse(draft.Snapshot), await PublishedConfigAsync(app, ct), ct);
        var result = new ValidationResult(Info(draft), issues);
        if (result.Valid)
        {
            draft.ValidatedAt = clock.GetUtcNow();
            draft.ValidatedHash = draft.Hash;
        }
        Declare(draft, "revision.validated", ai).With("valid", result.Valid).With("issues", issues.Count);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result with { Revision = Info(draft) };
    }

    /// <summary>
    /// Makes the draft live: validated, still based on what is live, and the published pointer,
    /// the superseded revision and the audit record moved in one transaction.
    /// </summary>
    public async Task<PublishResult> PublishAsync(string expectedHash, CancellationToken ct, AiTrace? ai = null)
    {
        await EnsureNotManagedAsync(ct);
        using var rls = RlsScope.Tenant(context.TenantId);
        var (app, tx) = await LockAsync(ct);
        await using var _ = tx;
        var draft = await DraftAsync(app, ct);
        if (draft.Hash != expectedHash)
        {
            throw Stale(draft.Hash);
        }
        if (draft.BasePublishedId != app.PublishedRevisionId)
        {
            throw new ContractConflictException(
                "The live revision changed after this draft was opened. Discard the draft and open a new one.");
        }

        return await GoLiveAsync(app, draft, tx, ct, ai);
    }

    /// <summary>
    /// Makes <paramref name="snapshot"/> the live configuration in one step, as a new revision
    /// (source Import): what a deployment between environments does (ADR 0026). Held to every
    /// check publishing a draft is; refused while a draft is open, which is someone's unfinished
    /// work in this environment and not the deployment's to throw away.
    /// </summary>
    /// <param name="vouched">Permissions the deployer was checked to hold (<c>IEnvironmentConfigKind.PermissionsForAsync</c>):
    /// a job has no signed-in person for the flows' actions to be vouched by.</param>
    public async Task<PublishResult> ImportAsync(string snapshot, string? description, IReadOnlySet<string> vouched, CancellationToken ct)
    {
        _vouched = vouched;
        using var rls = RlsScope.Tenant(context.TenantId);
        var (app, tx) = await LockAsync(ct);
        await using var _ = tx;
        if (app.DraftRevisionId is not null)
        {
            throw new ContractConflictException("A draft is open here. Publish or discard it before deploying this application.");
        }
        // copyFrom carries a live field's values into the member that replaced it. Deployed or
        // copied in, it applies where that field exists here; where it does not -- a new environment
        // -- there are no values to carry, and the instruction is dropped rather than refusing the app.
        var config = WithoutUnmetCopies(ConfigJson.Parse(snapshot), await PublishedConfigAsync(app, ct));
        var draft = await OpenDraftAsync(app, description, AppChangeSource.Import, ct);
        draft.Snapshot = ConfigJson.Canonical(config);
        draft.Hash = ConfigJson.Hash(config);
        return await GoLiveAsync(app, draft, tx, ct, null);
    }

    /// <summary><paramref name="config"/> without the copyFrom of a member whose source field <paramref name="live"/> does not have.</summary>
    internal static AppConfig WithoutUnmetCopies(AppConfig config, AppConfig? live)
    {
        bool Met(Guid tableId, Guid memberId, string? copyFrom) =>
            copyFrom is null
            || live?.Tables.Any(t => t.Fields.Any(f => f.Id == memberId)) == true
            || live?.Relationships.Any(r => r.Id == memberId) == true
            || live?.Tables.FirstOrDefault(t => t.Id == tableId)?.Fields.Any(f => f.ApiName == copyFrom) == true;
        return config with
        {
            Tables = config.Tables
                .Select(t => t with { Fields = t.Fields.Select(f => Met(t.Id, f.Id, f.CopyFrom) ? f : f with { CopyFrom = null }).ToList() })
                .ToList(),
            Relationships = config.Relationships
                .Select(r => Met(r.SourceTableId, r.Id, r.CopyFrom) ? r : r with { CopyFrom = null })
                .ToList(),
        };
    }

    /// <summary>Checks the draft against what is live and, when nothing is an error, makes it live.</summary>
    private async Task<PublishResult> GoLiveAsync(DynamicApp app, AppRevision draft, IDbContextTransaction tx, CancellationToken ct, AiTrace? ai)
    {
        var config = ConfigJson.Parse(draft.Snapshot);
        var liveConfig = await PublishedConfigAsync(app, ct);
        var (issues, vouched) = await CheckAsync(config, liveConfig, ct);
        if (!issues.Any(i => i.Severity == IssueSeverity.Error))
        {
            issues.AddRange(await ReconcileDataAsync(liveConfig, config, ct));
        }
        if (issues.Any(i => i.Severity == IssueSeverity.Error))
        {
            Declare(draft, "revision.published", ai).Failed("validation").With("issues", issues.Count);
            return new PublishResult(false, Info(draft), issues);
        }

        var now = clock.GetUtcNow();
        var previous = await SupersedeAsync(app, AppRevisionStatus.Superseded, ct);
        draft.Status = AppRevisionStatus.Published;
        draft.PublishedAt = now;
        draft.PublishedBy = Actor;
        draft.ValidatedAt = now;
        draft.ValidatedHash = draft.Hash;
        draft.VouchedPermissions = vouched;
        app.PublishedRevisionId = draft.Id;
        app.DraftRevisionId = null;
        Published(app, draft, previous);

        Declare(draft, "revision.published", ai).With("previous", previous?.Number);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await SignalAsync(ct);
        return new PublishResult(true, Info(draft), issues);
    }

    /// <summary>
    /// Makes an earlier published revision's configuration live again — as a new revision, so
    /// history only ever moves forward and the one rolled back from stays inspectable.
    /// </summary>
    public async Task<PublishResult> RollbackAsync(RollbackRequest request, AppChangeSource source, CancellationToken ct, AiTrace? ai = null)
    {
        await EnsureNotManagedAsync(ct);
        using var rls = RlsScope.Tenant(context.TenantId);
        var (app, tx) = await LockAsync(ct);
        await using var _ = tx;
        if (app.DraftRevisionId is not null)
        {
            throw new ContractConflictException("A draft is open. Publish or discard it before rolling back.");
        }
        var live = app.PublishedRevisionId is { } liveId
            ? await db.Revisions.FirstAsync(r => r.Id == liveId, ct)
            : throw new ContractValidationException("Nothing has been published yet, so there is nothing to roll back.");
        if (request.ExpectedPublishedHash is { } expected && expected != live.Hash)
        {
            throw Stale(live.Hash);
        }
        var target = await OfThisApp().AsNoTracking().FirstOrDefaultAsync(r => r.Number == request.ToRevision, ct)
                     ?? throw new ContractValidationException($"There is no revision {request.ToRevision}.");
        if (target.Status is AppRevisionStatus.Draft or AppRevisionStatus.Discarded)
        {
            throw new ContractValidationException($"Revision {target.Number} was never published; only a published revision can be rolled back to.");
        }
        if (target.Id == live.Id)
        {
            throw new ContractValidationException($"Revision {target.Number} is already live.");
        }

        var liveConfig = ConfigJson.Parse(live.Snapshot);
        var config = ConfigJson.Parse(target.Snapshot);
        var (issues, vouched) = await CheckAsync(config, liveConfig, ct);
        if (!issues.Any(i => i.Severity == IssueSeverity.Error))
        {
            issues.AddRange(await ReconcileDataAsync(liveConfig, config, ct));
        }
        if (issues.Any(i => i.Severity == IssueSeverity.Error))
        {
            audit.Declared?.For(ResourceType, target.Id, $"r{target.Number}").Failed("validation");
            return new PublishResult(false, null, issues);
        }

        var now = clock.GetUtcNow();
        var revision = new AppRevision
        {
            Id = Guid.NewGuid(),
            AppId = app.Id,
            Number = ++app.LastRevisionNumber,
            ParentId = target.Id,
            BasePublishedId = live.Id,
            Status = AppRevisionStatus.Published,
            Source = source,
            Snapshot = ConfigJson.Canonical(config),
            Hash = ConfigJson.Hash(config),
            Description = request.Description ?? $"Rollback to revision {target.Number}",
            CreatedBy = Actor,
            CreatedAt = now,
            UpdatedAt = now,
            ValidatedAt = now,
            PublishedAt = now,
            PublishedBy = Actor,
            VouchedPermissions = vouched,
            SourceConversationId = ai?.ConversationId,
            SourceAiRunId = ai?.RunId,
        };
        revision.ValidatedHash = revision.Hash;
        db.Revisions.Add(revision);
        await SupersedeAsync(app, AppRevisionStatus.RolledBack, ct);
        app.PublishedRevisionId = revision.Id;
        await RecordChangesAsync(revision, ConfigDiff.Between(liveConfig, config), source, ct, ai);
        Published(app, revision, live);

        Declare(revision, "revision.rolled_back", ai).With("from", live.Number).With("to", target.Number);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await SignalAsync(ct);
        return new PublishResult(true, Info(revision), issues);
    }

    /// <summary>Throws the draft away. Its revision and change log stay, marked discarded.</summary>
    public async Task DiscardAsync(string expectedHash, CancellationToken ct, AiTrace? ai = null)
    {
        using var rls = RlsScope.Tenant(context.TenantId);
        var (app, tx) = await LockAsync(ct);
        await using var _ = tx;
        var draft = await DraftAsync(app, ct);
        if (draft.Hash != expectedHash)
        {
            throw Stale(draft.Hash);
        }
        draft.Status = AppRevisionStatus.Discarded;
        draft.UpdatedAt = clock.GetUtcNow();
        app.DraftRevisionId = null;
        Declare(draft, "revision.discarded", ai);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await SignalAsync(ct);
    }

    // ------------------------------------------------------------------ arrangement

    /// <summary>More tables than any app may have; past it, positions of tables long gone are dropped.</summary>
    private const int MaxPositions = 1000;
    private const double MaxCoordinate = 1_000_000;

    /// <summary>Where the team put each table on the diagram; a table nobody has placed is absent.</summary>
    public async Task<ModelLayout> GetLayoutAsync(CancellationToken ct)
    {
        using var rls = RlsScope.Tenant(context.TenantId);
        var layout = await db.Apps.AsNoTracking().Where(a => a.InstanceId == InstanceId).Select(a => a.Layout).FirstOrDefaultAsync(ct);
        return new ModelLayout(Positions(layout));
    }

    /// <summary>
    /// Moves the tables named and leaves the rest where they are, so two people arranging at once
    /// keep each other's work. Not configuration: it opens no draft, is in no revision and never
    /// reaches git or another environment.
    /// </summary>
    public async Task<ModelLayout> MoveTablesAsync(ModelLayout moved, CancellationToken ct)
    {
        if (moved.Positions is not { Count: > 0 and <= MaxPositions })
        {
            throw new ContractValidationException($"positions must name 1 to {MaxPositions} tables.");
        }
        if (moved.Positions.Values.Any(p => p is null || !(Math.Abs(p.X) <= MaxCoordinate && Math.Abs(p.Y) <= MaxCoordinate)))
        {
            throw new ContractValidationException($"Each position needs x and y between -{MaxCoordinate:N0} and {MaxCoordinate:N0}.");
        }
        using var rls = RlsScope.Tenant(context.TenantId);
        var (app, tx) = await LockAsync(ct);
        await using var _ = tx;
        var positions = Positions(app.Layout);
        foreach (var (table, position) in moved.Positions)
        {
            positions[table] = position;
        }
        if (positions.Count > MaxPositions)
        {
            var draft = app.DraftRevisionId is { } d ? (await DocumentAsync(d, ct)).Config : null;
            var known = (draft?.Tables ?? []).Concat((await PublishedConfigAsync(app, ct))?.Tables ?? []).Select(t => t.Id)
                .Concat(moved.Positions.Keys).ToHashSet();
            positions = positions.Where(p => known.Contains(p.Key)).ToDictionary();
        }
        app.Layout = JsonSerializer.Serialize(positions, LayoutJson);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await SignalAsync(ct);
        return new ModelLayout(positions);
    }

    private static readonly JsonSerializerOptions LayoutJson = new(JsonSerializerDefaults.Web);

    private static Dictionary<Guid, TablePosition> Positions(string? layout) =>
        layout is null ? [] : JsonSerializer.Deserialize<Dictionary<Guid, TablePosition>>(layout, LayoutJson) ?? [];

    // ------------------------------------------------------------------ internals

    /// <summary>Open consoles look again. The hint carries no data, and names no app: it reaches every console of the tenant.</summary>
    private async Task SignalAsync(CancellationToken ct)
    {
        try
        {
            await context.Contracts.Get<IPluginNotifications>().SignalChangeAsync(new ConsoleChange("model"), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The change is saved; a screen that missed the hint sees it when it next looks.
            services.GetRequiredService<ILogger<ConfigurationService>>().LogDebug(ex, "Hinting consoles about a model change failed.");
        }
    }

    /// <summary>The most records a table may hold for a new unique rule to be checked against them at publish.</summary>
    public const int MaxRecordsForNewUnique = 200_000;

    /// <summary>
    /// Brings the records in line with the configuration about to go live, inside the publish
    /// transaction: a new required field must already have a value in every record, and a unique
    /// rule that is new or changed has its keys claimed from the records that exist — a
    /// duplicate among them refuses the publish. Keys of rules that are gone are released.
    /// </summary>
    /// <param name="apply">False checks only — what validate and preview report — and writes nothing.</param>
    private async Task<IReadOnlyList<ConfigIssue>> ReconcileDataAsync(AppConfig? live, AppConfig next, CancellationToken ct, bool apply = true)
    {
        var issues = new List<ConfigIssue>();
        var instanceId = InstanceId;
        var populated = (await db.Records.Where(r => r.InstanceId == instanceId).Select(r => r.TableId).Distinct().ToListAsync(ct)).ToHashSet();
        var liveTables = (live?.Tables ?? []).Where(t => t.Enabled).ToDictionary(t => t.Id, t => new Data.RuntimeTable(t, live!));
        var nextTables = next.Tables.Where(t => t.Enabled).Select(t => new Data.RuntimeTable(t, next)).ToList();

        // A table becoming a system table: each of its rows will deploy with the app.
        var becoming = nextTables.Where(t => t.Def.System && populated.Contains(t.Id) && liveTables.GetValueOrDefault(t.Id)?.Def.System != true).ToList();
        if (becoming.Count > 0)
        {
            var cap = await services.GetRequiredService<Dcms.Shared.Data.Tenancy.ITenantLimits>()
                .GetAsync(context.TenantId, Dcms.Shared.Data.Tenancy.TenantLimits.DataSystemTableRows, ct) ?? long.MaxValue;
            foreach (var table in becoming)
            {
                var rows = await db.Records.CountAsync(r => r.InstanceId == instanceId && r.TableId == table.Id, ct);
                if (rows > cap)
                {
                    issues.Add(new ConfigIssue(IssueSeverity.Error, "too-many-system-rows", table.ApiName,
                        $"{table.ApiName} has {rows:N0} rows; a system table holds at most {cap:N0}, since each one deploys with the app."));
                }
            }
        }

        // Released: unique rules the next model no longer has.
        var kept = nextTables.SelectMany(t => t.Uniques).Select(u => u.Id).ToHashSet();
        var released = liveTables.Values.SelectMany(t => t.Uniques).Select(u => u.Id).Where(id => !kept.Contains(id)).ToList();
        if (apply && released.Count > 0)
        {
            // Set-based, under the revision.published entry the caller declares.
            await db.UniqueKeys.Where(k => k.InstanceId == instanceId && released.Contains(k.ConstraintId)).ExecuteDeleteAsync(ct);
        }

        foreach (var table in nextTables.Where(t => populated.Contains(t.Id)))
        {
            var was = liveTables.GetValueOrDefault(table.Id);
            var records = db.Records.Where(r => r.InstanceId == instanceId && r.TableId == table.Id);

            // Fields converted in place keep their values, if every value fits the new type.
            foreach (var member in table.Members.Where(m => m.Field is { } f
                         && was?.ById.GetValueOrDefault(m.Id)?.Field is { } before && before.Type != f.Type && ValueCarry.IsConversion(before.Type, f.Type)))
            {
                var before = was!.ById[member.Id].Field!.Type;
                issues.AddRange(await CarryAsync(table, member, before, member.Key, apply, convert: true, ct));
            }

            // New fields and lookups that take over a live field's values (copyFrom).
            var carried = new Dictionary<Guid, (string Condition, object[] Parameters)>();
            foreach (var member in table.Members.Where(m => was?.ById.ContainsKey(m.Id) != true))
            {
                var copyFrom = member.Field?.CopyFrom ?? member.Lookup?.CopyFrom;
                if (copyFrom is null || was?.Def.Fields.FirstOrDefault(f => f.ApiName == copyFrom) is not { } source)
                {
                    continue;
                }
                var (condition, _, parameters) = ValueCarry.Sql(source.Type, member.Field?.Type, source.Id.ToString(), member.Options ?? [],
                    member.Lookup?.TargetTableId, first: 2);
                carried[member.Id] = (condition, parameters);
                issues.AddRange(await CarryAsync(table, member, source.Type, source.Id.ToString(), apply, convert: false, ct, source.ApiName));
            }

            foreach (var member in table.Members.Where(m => m.Required && m.Field?.Default is null))
            {
                if (was?.ById.GetValueOrDefault(member.Id) is { Required: true })
                {
                    continue;
                }
                var missing = carried.TryGetValue(member.Id, out var carry)
                    ? await CountAsync(table, $$"""NOT (r."Data" ? {{{2 + carry.Parameters.Length}}}) AND NOT ({{carry.Condition}})""",
                        [.. carry.Parameters, member.Key], ct)
                    : await records.CountAsync(r => !EF.Functions.JsonExists(r.Data, member.Key), ct);
                if (missing > 0)
                {
                    issues.Add(new ConfigIssue(IssueSeverity.Error, "required-without-data", $"{table.ApiName}.{member.ApiName}",
                        $"{missing} existing record(s) have no value for it. {ReplacedHint(was, table, member)}"));
                }
            }

            var liveSignatures = was?.Uniques.ToDictionary(u => u.Id, u => u.Signature) ?? [];
            var rebuild = table.Uniques
                .Where(u => !liveSignatures.TryGetValue(u.Id, out var signature) || signature != u.Signature)
                .Select(u => u.Id).ToHashSet();
            if (rebuild.Count == 0)
            {
                continue;
            }
            var count = await records.CountAsync(ct);
            if (!apply && count > MaxRecordsForDryUnique)
            {
                issues.Add(new ConfigIssue(IssueSeverity.Warning, "unique-unchecked", table.ApiName,
                    $"A new unique rule on {count:N0} records is checked when you publish, not here."));
                continue;
            }
            if (count > MaxRecordsForNewUnique)
            {
                issues.Add(new ConfigIssue(IssueSeverity.Error, "unique-too-large", table.ApiName,
                    $"A new unique rule is checked against every record, and this table has more than {MaxRecordsForNewUnique:N0}."));
                continue;
            }
            if (apply)
            {
                await db.UniqueKeys.Where(k => k.InstanceId == instanceId && rebuild.Contains(k.ConstraintId)).ExecuteDeleteAsync(ct);
            }
            var claimed = new Dictionary<(Guid, string), Guid>();
            var clashes = new HashSet<Guid>();
            await foreach (var record in records.AsNoTracking().AsAsyncEnumerable().WithCancellation(ct))
            {
                var data = JsonNode.Parse(record.Data) as JsonObject ?? [];
                foreach (var key in Data.RecordCodec.UniqueKeys(table, data).Where(k => rebuild.Contains(k.ConstraintId)))
                {
                    if (!claimed.TryAdd(key, record.Id))
                    {
                        clashes.Add(key.ConstraintId);
                    }
                }
            }
            foreach (var constraint in table.Uniques.Where(u => clashes.Contains(u.Id)))
            {
                issues.Add(new ConfigIssue(IssueSeverity.Error, "unique-violated-by-data", table.ApiName,
                    $"Existing records share the same {string.Join(" + ", constraint.Members.Select(m => m.ApiName))}; make them distinct before requiring it."));
            }
            if (apply && clashes.Count == 0)
            {
                db.UniqueKeys.AddRange(claimed.Select(c => new AppUniqueKey
                {
                    Id = Guid.NewGuid(), InstanceId = instanceId, ConstraintId = c.Key.Item1, Key = c.Key.Item2, RecordId = c.Value,
                }));
            }
        }
        return issues;
    }

    /// <summary>
    /// What to tell someone whose new required member has no values: when it took the place
    /// of a live field (same name, or <c>x_id</c> for the lookup <c>x</c>), that the values did
    /// not come along and how to bring them — the first thing anyone tries, filling in the
    /// records, cannot work, because the live model still writes the old field.
    /// </summary>
    private static string ReplacedHint(Data.RuntimeTable? was, Data.RuntimeTable table, Data.RuntimeMember member)
    {
        var copyFrom = member.Field?.CopyFrom ?? member.Lookup?.CopyFrom;
        var old = was?.Def.Fields.FirstOrDefault(f => (f.ApiName == member.ApiName || f.ApiName == member.ApiName + "_id")
                                                       && !table.ById.ContainsKey(f.Id));
        return copyFrom is not null
            ? $"Not every value of '{copyFrom}' fits it. Fix those records first, give it a default, or leave it optional."
            : old is not null
                ? $"It replaces the deleted '{old.ApiName}' field, whose values are not carried over: set copyFrom '{old.ApiName}' on it to bring them, give it a default, or leave it optional. Editing the records first does not help; they still write the old field until this is published."
                : "Give it a default, fill it in first, or leave it optional.";
    }

    /// <summary>
    /// Moves one member's values: from its own key, for a field converted in place
    /// (<paramref name="convert"/>), or from the live field it replaces. A conversion refuses
    /// the publish when a value does not fit — it would be lost; a copy moves what fits and
    /// warns about the rest. <paramref name="apply"/> false only counts.
    /// </summary>
    private async Task<IReadOnlyList<ConfigIssue>> CarryAsync(Data.RuntimeTable table, Data.RuntimeMember member, FieldType sourceType,
        string sourceKey, bool apply, bool convert, CancellationToken ct, string? sourceName = null)
    {
        var path = $"{table.ApiName}.{member.ApiName}";
        var (condition, value, parameters) = ValueCarry.Sql(sourceType, member.Field?.Type, sourceKey, member.Options ?? [],
            member.Lookup?.TargetTableId, first: 2);
        // Blank text is no value: not counted, not carried, and dropped by a conversion.
        const string Present = """jsonb_typeof(r."Data" -> {2}) <> 'null' AND (r."Data" ->> {2}) <> ''""";
        var present = await CountAsync(table, Present, parameters, ct);
        var fit = await CountAsync(table, condition, parameters, ct);
        var issues = new List<ConfigIssue>();
        if (present > fit)
        {
            var samples = await SamplesAsync(table, $"{Present} AND NOT ({condition})", parameters, ct);
            var fits = member.IsLookup ? "the id of an existing record" : member.Options is not null ? "one of the options" : "the new type";
            var message = $"{present - fit} of {present} record(s) hold a value that is not {fits}: {string.Join(", ", samples.Select(v => $"'{v}'"))}";
            issues.Add(convert
                ? new ConfigIssue(IssueSeverity.Error, "conversion-invalid-values", path, $"{message}. Add them as options, or change those records first.")
                : new ConfigIssue(IssueSeverity.Warning, "copy-partial", path, $"{message}. They are not copied from '{sourceName}'."));
        }
        if (apply && !(convert && present > fit))
        {
            var sets = new List<string>();
            if (!convert || member.Field?.Type == FieldType.MultiChoice)
            {
                sets.Add($$"""UPDATE apps.records r SET "Data" = jsonb_set(r."Data", ARRAY[{{{2 + parameters.Length}}}], {{value}}), "Version" = r."Version" + 1 WHERE r."InstanceId" = {0} AND r."TableId" = {1} AND {{condition}}""");
            }
            if (convert)
            {
                sets.Add($$"""UPDATE apps.records r SET "Data" = r."Data" - {{{2 + parameters.Length}}}, "Version" = r."Version" + 1 WHERE r."InstanceId" = {0} AND r."TableId" = {1} AND (r."Data" ->> {2}) = ''""");
            }
            foreach (var sql in sets)
            {
                // Only this class's own fragments are formatted in; every value is a parameter.
                await db.Database.ExecuteSqlRawAsync(sql, [InstanceId, table.Id, .. parameters, member.Key], ct);
            }
        }
        return issues;
    }

    private async Task<int> CountAsync(Data.RuntimeTable table, string condition, object[] parameters, CancellationToken ct)
    {
        // Only this class's own fragments are formatted in; every value is a parameter.
        var sql = $$"""SELECT count(*)::int AS "Value" FROM apps.records r WHERE r."InstanceId" = {0} AND r."TableId" = {1} AND {{condition}}""";
        return await db.Database.SqlQueryRaw<int>(sql, [InstanceId, table.Id, .. parameters]).SingleAsync(ct);
    }

    private async Task<List<string>> SamplesAsync(Data.RuntimeTable table, string condition, object[] parameters, CancellationToken ct)
    {
        // Only this class's own fragments are formatted in; every value is a parameter.
        var sql = $$"""SELECT DISTINCT left(r."Data" ->> {2}, 40) AS "Value" FROM apps.records r WHERE r."InstanceId" = {0} AND r."TableId" = {1} AND {{condition}} LIMIT 5""";
        return await db.Database.SqlQueryRaw<string>(sql, [InstanceId, table.Id, .. parameters]).ToListAsync(ct);
    }

    /// <summary>
    /// The app row, created on first use and locked for the rest of the transaction: every write
    /// to one application queues here, which is what makes "check the hash, then write" safe.
    /// </summary>
    private async Task<(DynamicApp App, IDbContextTransaction Tx)> LockAsync(CancellationToken ct)
    {
        var tenantId = context.TenantId;
        var instanceId = InstanceId;
        // Not through EF: two first writes racing must both succeed, and ON CONFLICT is how.
        var environmentId = context.EnvironmentId;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO apps.apps ("Id", "TenantId", "EnvironmentId", "InstanceId", "LastRevisionNumber", "CreatedAt")
            VALUES ({Guid.NewGuid()}, {tenantId}, {environmentId}, {instanceId}, 0, now())
            ON CONFLICT ("TenantId", "EnvironmentId", "InstanceId") DO NOTHING
            """, ct);
        var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync(
            $"""SELECT 1 FROM apps.apps WHERE "TenantId" = {tenantId} AND "InstanceId" = {instanceId} FOR UPDATE""", ct);
        var app = await db.Apps.FirstAsync(a => a.InstanceId == instanceId, ct);
        return (app, tx);
    }

    private async Task<AppRevision> OpenDraftAsync(DynamicApp app, string? description, AppChangeSource source, CancellationToken ct, AiTrace? ai = null)
    {
        if (app.DraftRevisionId is { } open)
        {
            return await db.Revisions.FirstAsync(r => r.Id == open, ct);
        }
        var config = await PublishedConfigAsync(app, ct) ?? new AppConfig();
        var now = clock.GetUtcNow();
        var draft = new AppRevision
        {
            Id = Guid.NewGuid(),
            AppId = app.Id,
            Number = ++app.LastRevisionNumber,
            ParentId = app.PublishedRevisionId,
            BasePublishedId = app.PublishedRevisionId,
            Status = AppRevisionStatus.Draft,
            Source = source,
            Snapshot = ConfigJson.Canonical(config),
            Hash = ConfigJson.Hash(config),
            Description = description,
            CreatedBy = Actor,
            CreatedAt = now,
            UpdatedAt = now,
            SourceConversationId = ai?.ConversationId,
            SourceAiRunId = ai?.RunId,
        };
        db.Revisions.Add(draft);
        app.DraftRevisionId = draft.Id;
        return draft;
    }

    /// <summary>The <c>revision.published</c> event, in the publish's own transaction.</summary>
    private void Published(DynamicApp app, AppRevision revision, AppRevision? previous) =>
        events.Add(db, revision.Number, Api.AppEvent.RevisionPublished, new Api.AppEventEntity("app", app.Id), new JsonObject
        {
            ["number"] = revision.Number,
            ["hash"] = revision.Hash,
            ["previous"] = previous?.Number,
        });

    private async Task<AppRevision> DraftAsync(DynamicApp app, CancellationToken ct) =>
        app.DraftRevisionId is { } id ? await db.Revisions.FirstAsync(r => r.Id == id, ct) : throw NoDraft();

    private async Task<string> CurrentHashAsync(DynamicApp app, CancellationToken ct)
    {
        var id = app.DraftRevisionId ?? app.PublishedRevisionId;
        return id is null
            ? ConfigJson.EmptyHash
            : await db.Revisions.Where(r => r.Id == id).Select(r => r.Hash).FirstAsync(ct);
    }

    private async Task<AppRevision?> SupersedeAsync(DynamicApp app, AppRevisionStatus status, CancellationToken ct)
    {
        if (app.PublishedRevisionId is not { } id)
        {
            return null;
        }
        var previous = await db.Revisions.FirstAsync(r => r.Id == id, ct);
        previous.Status = status;
        previous.UpdatedAt = clock.GetUtcNow();
        return previous;
    }

    /// <summary><see cref="ConfigValidator.Validate"/>, against what is live.</summary>
    public async Task<IReadOnlyList<ConfigIssue>> IssuesAsync(AppConfig config, AppConfig? published, CancellationToken ct) =>
        (await CheckAsync(config, published, ct)).Issues;

    /// <summary>
    /// <see cref="IssuesAsync"/>, and — when the configuration itself is sound — what publishing
    /// would find in the records that exist (a new required field they lack, a new unique rule
    /// they break), checked without writing anything. So validate and preview say what publish
    /// would refuse.
    /// </summary>
    /// <remarks>
    /// Only for someone who may read the records: the findings describe them (how many lack a
    /// value, that some share one). And cached briefly per draft and live revision, because
    /// preview is a read anyone with model-read can repeat, and the check reads the records.
    /// Publish always runs it in full, whoever publishes.
    /// </remarks>
    /// <param name="cached">Preview's: it is a read anyone with model-read can repeat. Validate is a write, serialized by the app lock, and wants the records as they are now.</param>
    private async Task<IReadOnlyList<ConfigIssue>> IssuesWithDataAsync(AppConfig config, AppConfig? published, CancellationToken ct, bool cached = false)
    {
        var issues = (await IssuesAsync(config, published, ct)).ToList();
        if (issues.Any(i => i.Severity == IssueSeverity.Error) || !await HoldsAsync(DynamicAppsPermissions.DataRead))
        {
            return issues;
        }
        if (!cached)
        {
            issues.AddRange(await ReconcileDataAsync(published, config, ct, apply: false));
            return issues;
        }
        var key = $"dynamic-apps:data-issues:{InstanceId}:{ConfigJson.Hash(config)}:{(published is null ? "" : ConfigJson.Hash(published))}";
        var data = await cache.GetOrCreateAsync(key, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = DataCheckCacheFor;
            return await ReconcileDataAsync(published, config, ct, apply: false);
        });
        issues.AddRange(data ?? []);
        return issues;
    }

    private static readonly TimeSpan DataCheckCacheFor = TimeSpan.FromSeconds(30);

    /// <summary>Above this, a dry run leaves a new unique rule to publish rather than read every record for it.</summary>
    public const int MaxRecordsForDryUnique = 20_000;

    /// <summary>The issues; nothing in a configuration needs vouching since flows are functions (ADR 0029).</summary>
    private async Task<(List<ConfigIssue> Issues, List<string> Permissions)> CheckAsync(AppConfig config, AppConfig? published, CancellationToken ct)
    {
        var maxTables = await services.GetRequiredService<Dcms.Shared.Data.Tenancy.ITenantLimits>()
            .GetAsync(context.TenantId, Dcms.Shared.Data.Tenancy.TenantLimits.DataTables, ct);
        return (ConfigValidator.Validate(config, published, (int?)maxTables).ToList(), new List<string>());
    }

    /// <summary>
    /// Whether the member behind this request holds a permission; false outside a request, and on
    /// a plane that knows no member permissions at all (content-api, where a site user starts a
    /// flow): there the policy does not exist, and nobody holds it.
    /// </summary>
    /// <summary>
    /// Refuses changing a configuration here -- drafting it or making it live -- when this environment
    /// leaves the application to deployments (ADR 0026): it changes in the environment that deploys here, and arrives by
    /// <see cref="ImportAsync"/>. Here, not on the routes, so the assistant's contract is held to it too.
    /// </summary>
    private async Task EnsureNotManagedAsync(CancellationToken ct)
    {
        if (await IsManagedAsync(ct))
        {
            throw new ContractConflictException(
                "This application is managed by deployments: change it in the environment that deploys here, and deploy it.");
        }
    }

    private async Task<bool> IsManagedAsync(CancellationToken ct)
    {
        var slug = context.Instance?.Slug;
        if (slug is null) return false;
        using var rls = RlsScope.Tenant(context.TenantId);
        var tenancy = services.GetRequiredService<Dcms.Shared.Data.Tenancy.TenancyDbContext>();
        return await Dcms.Shared.Data.Tenancy.EnvironmentPolicies.IsManagedAsync(tenancy, context.TenantId, context.EnvironmentId, "dynamic-apps", slug, ct);
    }

    /// <summary>Permissions an import was given as already checked; null outside one.</summary>
    private IReadOnlySet<string>? _vouched;

    /// <summary>What applying a configuration needs vouched beyond publishing: nothing, now flows are functions.</summary>
    public Task<IReadOnlyCollection<string>> NeededPermissionsAsync(string snapshot, CancellationToken ct) =>
        Task.FromResult<IReadOnlyCollection<string>>([]);

    /// <summary>Whether the member holds a Dynamic Apps permission on this app (they are held per instance).</summary>
    private async Task<bool> HoldsAsync(string permission)
    {
        permission = PluginPermissions.Resolve(DynamicAppsPlugin.PluginId, context.Instance?.Slug, permission);
        if (_vouched?.Contains(permission) == true) return true;
        var user = services.GetService<IHttpContextAccessor>()?.HttpContext?.User;
        var authz = services.GetService<IAuthorizationService>();
        var policy = PermissionPolicyProvider.PolicyName(permission);
        return user is not null && authz is not null
               && await services.GetRequiredService<IAuthorizationPolicyProvider>().GetPolicyAsync(policy) is not null
               && (await authz.AuthorizeAsync(user, null, policy)).Succeeded;
    }

    private async Task<AppConfig?> PublishedConfigAsync(DynamicApp app, CancellationToken ct) =>
        app.PublishedRevisionId is { } id ? (await DocumentAsync(id, ct)).Config : null;

    private async Task RecordChangesAsync(AppRevision revision, IReadOnlyList<ConfigChange> changes, AppChangeSource source, CancellationToken ct,
        AiTrace? ai = null)
    {
        var seq = await db.Changes.Where(c => c.RevisionId == revision.Id).MaxAsync(c => (int?)c.Seq, ct) ?? 0;
        foreach (var change in changes)
        {
            db.Changes.Add(new AppChange
            {
                Id = Guid.NewGuid(),
                RevisionId = revision.Id,
                Seq = ++seq,
                Op = change.Op,
                ResourceType = change.ResourceType,
                ResourceId = change.ResourceId,
                Path = change.Path,
                BeforeJson = change.Before?.ToJsonString(),
                AfterJson = change.After?.ToJsonString(),
                ActorType = source,
                ActorId = Actor,
                AiConversationId = ai?.ConversationId,
                AiRunId = ai?.RunId,
                ToolCallId = ai?.ToolCallId,
                CreatedAt = clock.GetUtcNow(),
            });
        }
    }

    private async Task<RevisionDocument> DocumentAsync(Guid id, CancellationToken ct)
    {
        var revision = await db.Revisions.AsNoTracking().FirstAsync(r => r.Id == id, ct);
        // Published revisions never change, so their parsed form is cached for good; a draft is
        // read fresh every time.
        var config = revision.Status == AppRevisionStatus.Draft
            ? ConfigJson.Parse(revision.Snapshot)
            : await cache.GetOrCreateAsync(("dynamic-apps:revision", revision.Id), entry =>
            {
                entry.SlidingExpiration = TimeSpan.FromMinutes(30);
                return Task.FromResult(ConfigJson.Parse(revision.Snapshot));
            }) ?? ConfigJson.Parse(revision.Snapshot);
        return new RevisionDocument(Info(revision), config);
    }

    private async Task<RevisionInfo?> InfoAsync(Guid id, CancellationToken ct) =>
        await db.Revisions.AsNoTracking().Where(r => r.Id == id).Select(WithoutSnapshot).FirstOrDefaultAsync(ct) is { } r
            ? Info(r)
            : null;

    private async Task<Guid?> RevisionIdAsync(int number, CancellationToken ct) =>
        await OfThisApp().Where(r => r.Number == number).Select(r => (Guid?)r.Id).FirstOrDefaultAsync(ct);

    private IQueryable<AppRevision> OfThisApp()
    {
        var instanceId = InstanceId;
        return db.Revisions.AsNoTracking()
            .Where(r => db.Apps.Any(a => a.Id == r.AppId && a.InstanceId == instanceId));
    }

    /// <summary>Everything but the document, for lists and pointers.</summary>
    private static readonly System.Linq.Expressions.Expression<Func<AppRevision, AppRevision>> WithoutSnapshot = r => new AppRevision
    {
        Id = r.Id,
        TenantId = r.TenantId,
        AppId = r.AppId,
        Number = r.Number,
        ParentId = r.ParentId,
        BasePublishedId = r.BasePublishedId,
        Status = r.Status,
        Source = r.Source,
        Hash = r.Hash,
        SchemaVersion = r.SchemaVersion,
        Description = r.Description,
        CreatedBy = r.CreatedBy,
        CreatedAt = r.CreatedAt,
        UpdatedAt = r.UpdatedAt,
        ValidatedAt = r.ValidatedAt,
        ValidatedHash = r.ValidatedHash,
        PublishedAt = r.PublishedAt,
        PublishedBy = r.PublishedBy,
        SourceConversationId = r.SourceConversationId,
        SourceAiRunId = r.SourceAiRunId,
    };

    private static RevisionInfo Info(AppRevision r) => new()
    {
        Id = r.Id,
        Number = r.Number,
        Status = JsonNamingPolicy.CamelCase.ConvertName(r.Status.ToString()),
        Source = JsonNamingPolicy.CamelCase.ConvertName(r.Source.ToString()),
        Hash = r.Hash,
        ParentId = r.ParentId,
        BasePublishedId = r.BasePublishedId,
        Description = r.Description,
        CreatedBy = r.CreatedBy,
        CreatedAt = r.CreatedAt,
        UpdatedAt = r.UpdatedAt,
        ValidatedAt = r.ValidatedHash == r.Hash ? r.ValidatedAt : null,
        PublishedAt = r.PublishedAt,
        PublishedBy = r.PublishedBy,
        SourceConversationId = r.SourceConversationId,
        SourceAiRunId = r.SourceAiRunId,
    };

    /// <summary>
    /// The record of this write: the route's declared entry (its <c>AuditAs</c>), or — reached
    /// without one, from a job or a contract call — a record of its own under the same name.
    /// </summary>
    private AuditEntry Declare(AppRevision revision, string action, AiTrace? ai = null)
    {
        var entry = (audit.Declared ?? audit.Record($"plugin.{DynamicAppsPlugin.PluginId}.{action}"))
            .For(ResourceType, revision.Id, $"r{revision.Number}")
            .With("instance", InstanceId)
            .With("number", revision.Number)
            .With("hash", revision.Hash);
        if (ai is not null)
        {
            entry.With("ai.conversation", ai.ConversationId).With("ai.run", ai.RunId).With("ai.tool_call", ai.ToolCallId);
        }
        return entry;
    }

    private static ContractConflictException Stale(string current) =>
        new($"The configuration changed since you read it (current hash {current}). Read it again and re-apply your change.");

    private static ContractConflictException NoDraft() =>
        new("There is no open draft. Make a change, or create a draft, first.");
}
