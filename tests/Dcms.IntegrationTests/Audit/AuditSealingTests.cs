using Dcms.Shared.Data.Platform;
using System.Security.Cryptography;
using System.Text;
using Dcms.Shared.Audit;
using Dcms.Shared.Data.Audit;
using Dcms.Shared.Kernel.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.PostgreSql;

namespace Dcms.IntegrationTests.Audit;

/// <summary>
/// Sealing, retention and omission detection against a real Postgres.
///
/// <para>These three exist to protect the property that survives a partition drop. The chain
/// itself is tested next door; what is tested here is what remains when the rows are gone, and
/// — the one that matters most — that nothing is ever dropped before it has been anchored.</para>
/// </summary>
public sealed class AuditSealingTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = TestPostgres.Build();
    private AuditDbContext _db = null!;
    private AuditChainAppender _appender = null!;
    private AuditChainVerifier _verifier = null!;
    private AuditChainSealer _sealer = null!;
    private FixedKey _keys = null!;

    private static readonly Guid Tenant = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");

    /// <summary>
    /// Two months back, so the period is unambiguously "finished" whichever day of the month
    /// the suite runs on. One month back would be finished too, but the extra distance means a
    /// run that straddles midnight on the first cannot flip the answer.
    /// </summary>
    private static DateOnly LastPeriod => AuditChainAppender.PeriodOf(DateTimeOffset.UtcNow).AddMonths(-2);

    public async ValueTask InitializeAsync()
    {
        await _postgres.StartAsync();

        var options = new DbContextOptionsBuilder<AuditDbContext>()
            .UseNpgsql(_postgres.GetConnectionString())
            .Options;

        _db = new AuditDbContext(options);
        await _db.Database.MigrateAsync();
        await AuditSchemaConfigurator.ApplyAsync(_db, NullLogger.Instance);

        // EnsurePartitionsAsync only creates the current month and the next few; a past month
        // has to be made by hand here, because rows landing in the default partition would make
        // the drop untestable — which is itself why the maintenance worker runs hourly.
        await CreatePartitionAsync(LastPeriod);

        _keys = new FixedKey();
        _appender = new AuditChainAppender(_db, _keys, TimeProvider.System);
        _verifier = new AuditChainVerifier(_db, _keys, new AuditMetrics(new TestMeterFactory()));
        _sealer = new AuditChainSealer(_db, _verifier, _keys, NullLogger<AuditChainSealer>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    [DockerFact]
    public async Task Sealing_a_finished_month_writes_an_authentic_anchor()
    {
        await AppendPastAsync(3);

        var sealedCount = await _sealer.SealCompletedAsync();
        sealedCount.Should().Be(1);

        var anchor = await _db.ChainAnchors.AsNoTracking()
            .SingleAsync(a => a.ChainKey == Tenant && a.Period == LastPeriod);

        anchor.RowCount.Should().Be(3);
        anchor.FirstSeq.Should().Be(1);
        anchor.LastSeq.Should().Be(3);
        _sealer.IsAuthentic(anchor).Should().BeTrue();
    }

    [DockerFact]
    public async Task An_anchor_edited_to_agree_with_a_rewritten_chain_stops_being_authentic()
    {
        await AppendPastAsync(2);
        await _sealer.SealCompletedAsync();

        var anchor = await _db.ChainAnchors.AsNoTracking()
            .SingleAsync(a => a.ChainKey == Tenant && a.Period == LastPeriod);

        // The single move an attacker with full database write access would have to make, and
        // the one the Vault key denies them.
        anchor.RowCount = 1;

        _sealer.IsAuthentic(anchor).Should().BeFalse();
    }

    [DockerFact]
    public async Task Sealing_is_idempotent()
    {
        await AppendPastAsync(2);

        (await _sealer.SealCompletedAsync()).Should().Be(1);
        (await _sealer.SealCompletedAsync()).Should().Be(0);

        var anchors = await _db.ChainAnchors.AsNoTracking()
            .CountAsync(a => a.ChainKey == Tenant && a.Period == LastPeriod);

        // A second anchor for one segment would make the pair meaningless: neither could be
        // shown to be the original.
        anchors.Should().Be(1);
    }

    [DockerFact]
    public async Task The_current_month_is_never_sealed()
    {
        await _appender.AppendAsync([Event("site.created")]);

        await _sealer.SealCompletedAsync();

        var current = AuditChainAppender.PeriodOf(DateTimeOffset.UtcNow);
        var anchored = await _db.ChainAnchors.AsNoTracking().AnyAsync(a => a.Period == current);

        // An anchor over a month still being written to is contradicted by the next record
        // that lands in it.
        anchored.Should().BeFalse();
    }

    [DockerFact]
    public async Task A_broken_segment_is_refused_rather_than_anchored()
    {
        await AppendPastAsync(3);

        await TamperAsync("site.not.what.happened");

        var result = await _sealer.SealAsync(Tenant, LastPeriod);

        result.Should().BeFalse();
        (await _db.ChainAnchors.AsNoTracking().AnyAsync(a => a.Period == LastPeriod))
            .Should().BeFalse();
    }

    [DockerFact]
    public async Task Retention_drops_a_sealed_expired_partition_and_keeps_its_anchor()
    {
        await AppendPastAsync(3);

        var dropped = await RetentionFor(retentionDays: 1).ApplyAsync();
        dropped.Should().Be(1);

        // The rows go with the partition...
        var remaining = await _db.Events.AsNoTracking().CountAsync(e => e.Period == LastPeriod);
        remaining.Should().Be(0);

        // ...and the anchor, which is what still answers "was that month intact", does not.
        var anchor = await _db.ChainAnchors.AsNoTracking()
            .SingleAsync(a => a.ChainKey == Tenant && a.Period == LastPeriod);

        anchor.PartitionDroppedAt.Should().NotBeNull();
        anchor.RowCount.Should().Be(3);
        _sealer.IsAuthentic(anchor).Should().BeTrue();
    }

    [DockerFact]
    public async Task Retention_never_drops_a_partition_that_would_not_seal()
    {
        await AppendPastAsync(3);
        await TamperAsync("tampered");

        var dropped = await RetentionFor(retentionDays: 1).ApplyAsync();

        // The right way round: the segment that most needs looking at is the one that stays.
        dropped.Should().Be(0);
        (await _db.Events.AsNoTracking().CountAsync(e => e.Period == LastPeriod)).Should().Be(3);
    }

    [DockerFact]
    public async Task Retention_leaves_everything_inside_the_window_alone()
    {
        await AppendPastAsync(2);

        var dropped = await RetentionFor(retentionDays: 3650).ApplyAsync();

        dropped.Should().Be(0);
        (await _db.Events.AsNoTracking().CountAsync(e => e.Period == LastPeriod)).Should().Be(2);
    }

    /// <summary>
    /// ADR 0015 phase 4. The maintenance worker runs as <c>dcms_app</c>, which may run no DDL, so
    /// partition upkeep and retention go through the owner's SECURITY DEFINER functions. This is
    /// that role doing both, and failing at the same drop done by hand.
    /// </summary>
    [DockerFact]
    public async Task The_runtime_role_maintains_partitions_through_the_functions_and_no_other_way()
    {
        await AppendPastAsync(3);
        await _sealer.SealCompletedAsync();

        await _db.Database.ExecuteSqlRawAsync("""
            CREATE ROLE dcms_app LOGIN PASSWORD 'app' NOSUPERUSER NOBYPASSRLS;
            GRANT USAGE ON SCHEMA audit TO dcms_app;
            GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA audit TO dcms_app;
            """);
        // What the migrate job does after postgres-bootstrap has made the role.
        await AuditSchemaConfigurator.ApplyAsync(_db, NullLogger.Instance);

        await using var app = new AuditDbContext(new DbContextOptionsBuilder<AuditDbContext>()
            .UseNpgsql(new Npgsql.NpgsqlConnectionStringBuilder(_postgres.GetConnectionString())
            {
                Username = "dcms_app",
                Password = "app",
            }.ConnectionString)
            .Options);

        // The furthest month ahead, made missing again, so the app role has one to create: this
        // is the path the hourly pass takes at every month boundary.
        var ahead = AuditChainAppender.PeriodOf(DateTimeOffset.UtcNow).AddMonths(3);
        var aheadName = $"audit_events_{ahead:yyyy}m{ahead:MM}";
        var dropAhead = $"DROP TABLE audit.\"{aheadName}\"";
        await _db.Database.ExecuteSqlRawAsync(dropAhead);

        await AuditSchemaConfigurator.EnsurePartitionsAsync(app, NullLogger.Instance);

        var policies = await _db.Database
            .SqlQuery<string>($"SELECT policyname AS \"Value\" FROM pg_policies WHERE schemaname = 'audit' AND tablename = {aheadName}")
            .ToListAsync();
        policies.Should().BeEquivalentTo(["tenant_isolation", "platform_scope"],
            "a partition is protected by the pass that creates it, or a query naming it directly reads every tenant");

        var drop = $"DROP TABLE audit.\"audit_events_{LastPeriod:yyyy}m{LastPeriod:MM}\"";
        var byHand = () => app.Database.ExecuteSqlRawAsync(drop);
        (await byHand.Should().ThrowAsync<Npgsql.PostgresException>()).Which.SqlState.Should().Be("42501");

        (await RetentionFor(retentionDays: 1, app).ApplyAsync()).Should().Be(1);
        (await _db.Events.AsNoTracking().CountAsync(e => e.Period == LastPeriod)).Should().Be(0);
    }

    /// <summary>
    /// The sealing rule held by the database itself, with AuditRetention's own check out of the
    /// way: the function is callable by the app role, so it must not trust its caller.
    /// </summary>
    [DockerFact]
    public async Task The_drop_function_refuses_an_unsealed_month_and_the_current_one()
    {
        await AppendPastAsync(3);

        var unsealed = () => _db.Database.ExecuteSqlAsync(
            $"SELECT audit.drop_sealed_partition({LastPeriod})");
        (await unsealed.Should().ThrowAsync<Npgsql.PostgresException>())
            .WithMessage("*unsealed chain*");

        var current = AuditChainAppender.PeriodOf(DateTimeOffset.UtcNow);
        var live = () => _db.Database.ExecuteSqlAsync($"SELECT audit.drop_sealed_partition({current})");
        (await live.Should().ThrowAsync<Npgsql.PostgresException>()).WithMessage("*not a finished month*");

        (await _db.Events.AsNoTracking().CountAsync(e => e.Period == LastPeriod)).Should().Be(3);
    }

    [DockerFact]
    public async Task A_missing_producer_sequence_is_detected()
    {
        var now = DateTimeOffset.UtcNow;

        // Sequences 1, 2 and 4: the process issued four and delivered three. A chain over the
        // three that arrived verifies perfectly, which is the whole reason this check exists.
        await _appender.AppendAsync([
            Event("a", seq: 1, at: now.AddMinutes(-30)),
            Event("b", seq: 2, at: now.AddMinutes(-29)),
            Event("d", seq: 4, at: now.AddMinutes(-27)),
        ]);

        var gaps = await Detector().FindAsync(now.AddHours(-6), now.AddMinutes(-5));

        var gap = gaps.Should().ContainSingle().Subject;
        gap.ServiceInstance.Should().Be("test-instance");
        gap.FirstSeq.Should().Be(1);
        gap.LastSeq.Should().Be(4);
        gap.Delivered.Should().Be(3);
        gap.Missing.Should().Be(1);
    }

    [DockerFact]
    public async Task A_dense_producer_sequence_reports_nothing()
    {
        var now = DateTimeOffset.UtcNow;

        await _appender.AppendAsync([
            Event("a", seq: 1, at: now.AddMinutes(-30)),
            Event("b", seq: 2, at: now.AddMinutes(-29)),
            Event("c", seq: 3, at: now.AddMinutes(-28)),
        ]);

        var gaps = await Detector().FindAsync(now.AddHours(-6), now.AddMinutes(-5));

        gaps.Should().BeEmpty();
    }

    [DockerFact]
    public async Task An_unflushed_tail_is_not_reported_as_a_gap()
    {
        var now = DateTimeOffset.UtcNow;

        // Seq 1 settled; seq 3 landed seconds ago with seq 2 still in flight. Without the
        // settle period this reads as a lost record, and an alert that cries wolf every hour
        // is an alert nobody reads.
        await _appender.AppendAsync([
            Event("a", seq: 1, at: now.AddMinutes(-30)),
            Event("c", seq: 3, at: now.AddSeconds(-5)),
        ]);

        var gaps = await Detector().FindAsync(now.AddHours(-6), now.AddMinutes(-5));

        gaps.Should().BeEmpty();
    }

    /// <summary>
    /// A number a failed save gave back is used by a later record, so it is out of time order: on
    /// either edge of the window it must be neither a gap of its own nor the start of a longer range.
    /// </summary>
    [DockerFact]
    public async Task A_number_used_again_later_is_not_a_gap()
    {
        var now = DateTimeOffset.UtcNow;
        await _appender.AppendAsync([
            Event("a", seq: 1, at: now.AddHours(-8)),
            Event("c", seq: 3, at: now.AddHours(-7)),
            Event("b", seq: 2, at: now.AddHours(-2)),   // given back by a save that failed at -8 h
            Event("d", seq: 4, at: now.AddHours(-1)),
            Event("f", seq: 6, at: now.AddMinutes(-30)),
            Event("e", seq: 5, at: now.AddMinutes(-1)), // and one used again inside the settle period
        ]);

        (await Detector().FindAsync(now.AddHours(-6), now.AddMinutes(-5))).Should().BeEmpty();
    }

    [DockerFact]
    public async Task A_gap_older_than_the_window_is_not_reported_again()
    {
        var now = DateTimeOffset.UtcNow;
        await _appender.AppendAsync([
            Event("a", seq: 1, at: now.AddHours(-9)),
            Event("c", seq: 3, at: now.AddHours(-8)),   // 2 was lost, and said so eight hours ago
            Event("d", seq: 4, at: now.AddHours(-1)),
            Event("f", seq: 6, at: now.AddMinutes(-30)),
        ]);

        var gap = (await Detector().FindAsync(now.AddHours(-6), now.AddMinutes(-5))).Should().ContainSingle().Subject;
        gap.Missing.Should().Be(1);
        gap.FirstSeq.Should().Be(4);
    }

    [DockerFact]
    public async Task The_outbox_keeps_a_week_of_delivered_rows_and_everything_undelivered()
    {
        var now = DateTimeOffset.UtcNow;
        AuditOutboxMessage Row(DateTimeOffset? applied, DateTimeOffset? published = null) =>
            new() { EventId = Guid.NewGuid(), OccurredAt = now.AddDays(-30), AppliedAt = applied, PublishedAt = published };
        _db.Outbox.AddRange(
            Row(now.AddDays(-20), now.AddDays(-20)),   // delivered long ago: goes
            Row(now.AddDays(-10)),                     // applied, fan-out failed, never retried: goes
            Row(now.AddDays(-2), now.AddDays(-2)),     // inside the week: stays
            Row(null));                                // not yet chained: stays, however old
        await _db.SaveChangesAsync();

        var pruned = await RetentionFor(400).PruneOutboxAsync();

        pruned.Should().Be(2);
        var left = await _db.Outbox.AsNoTracking().Select(o => o.AppliedAt).ToListAsync();
        left.Should().HaveCount(2).And.Contain((DateTimeOffset?)null);
    }

    private AuditGapDetector Detector() => new(_db, NullLogger<AuditGapDetector>.Instance);

    /// <summary>Retention of any length, below the console's floor too: a day lets a test drop last month.</summary>
    private sealed class Retention(int days) : IPlatformSettings
    {
        private readonly PlatformSettingsSnapshot _defaults = new();
        public DateTimeOffset? LoadedAt => DateTimeOffset.UtcNow;
        public long Int(string key) => key == PlatformSettings.AuditRetentionDays ? days : _defaults.Int(key);
        public bool Bool(string key) => _defaults.Bool(key);
        public string Text(string key) => _defaults.Text(key);
        public IReadOnlyList<string> List(string key) => _defaults.List(key);
    }

    private AuditRetention RetentionFor(int retentionDays, AuditDbContext? db = null) => new(
        db ?? _db,
        db is null ? _sealer : new AuditChainSealer(db, new AuditChainVerifier(db, _keys, new AuditMetrics(new TestMeterFactory())), _keys, NullLogger<AuditChainSealer>.Instance),
        new Retention(retentionDays),
        new NullRecorder(),
        NullLogger<AuditRetention>.Instance);

    /// <summary>
    /// Alters a committed row the way the owner can — disabling the trigger first, which is
    /// precisely the superuser path the append-only control cannot stop and the chain exists
    /// to catch.
    /// </summary>
    private async Task TamperAsync(string replacementAction)
    {
        await _db.Database.ExecuteSqlRawAsync(
            "ALTER TABLE audit.audit_events DISABLE TRIGGER audit_events_append_only;");
        await _db.Database.ExecuteSqlRawAsync(
            """UPDATE audit.audit_events SET "Action" = {0} WHERE "ChainKey" = {1} AND "Seq" = 2;""",
            replacementAction, Tenant);
        await _db.Database.ExecuteSqlRawAsync(
            "ALTER TABLE audit.audit_events ENABLE TRIGGER audit_events_append_only;");
    }

    private Task AppendPastAsync(int count)
    {
        // Mid-month and mid-day, so no rounding can push a record into a neighbouring partition.
        var at = new DateTimeOffset(LastPeriod.Year, LastPeriod.Month, 15, 12, 0, 0, TimeSpan.Zero);

        var events = new AuditEvent[count];
        for (var i = 0; i < count; i++)
        {
            events[i] = Event($"site.action.{i}", seq: i + 1, at: at.AddMinutes(i));
        }

        return _appender.AppendAsync(events);
    }

    private async Task CreatePartitionAsync(DateOnly period)
    {
        var to = period.AddMonths(1);
        var sql = $"""
                   CREATE TABLE IF NOT EXISTS audit."audit_events_{period:yyyy}m{period:MM}"
                       PARTITION OF audit.audit_events
                       FOR VALUES FROM ('{period:yyyy-MM-dd}') TO ('{to:yyyy-MM-dd}');
                   """;
        await _db.Database.ExecuteSqlRawAsync(sql);

        // The chain's unique index lives per-partition, never on the parent, so a partition
        // made by hand here has to be given it the same way production does — otherwise these
        // tests run against a weaker table than the one they are meant to describe.
        await AuditSchemaConfigurator.EnsurePartitionsAsync(_db, NullLogger.Instance);
    }

    private static AuditEvent Event(string action, long seq = 1, DateTimeOffset? at = null) => new()
    {
        TenantId = Tenant,
        Action = action,
        Actor = new AuditActor(ActorKind.User, Guid.NewGuid(), null, "tester@example.com", AuditAttribution.Direct),
        ServiceName = "admin-api",
        ServiceInstance = "test-instance",
        ProducerSeq = seq,
        OccurredAt = at ?? DateTimeOffset.UtcNow,
    };

    private sealed class FixedKey : IAuditChainKeyProvider
    {
        private readonly byte[] _key = SHA256.HashData(Encoding.UTF8.GetBytes("sealing-test-key"));
        public byte[] GetKey() => _key;
    }

    /// <summary>
    /// Retention records its own pruning, but where that record goes is not what these tests
    /// are about — and routing it through a real sink would make them depend on the outbox.
    /// </summary>
    private sealed class NullRecorder : IAuditRecorder
    {
        public AuditEntry? Declared => null;
        public IReadOnlyList<AuditEntry> Pending => [];
        public AuditEntry Record(string action) => new() { Action = action };
        public void Record(AuditEntry entry) { }
        public AuditEntry Declare(string action) => new() { Action = action };
        public void Discard(AuditEntry entry) { }
        public ValueTask RecordNowAsync(AuditEntry entry, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public IReadOnlyList<AuditEvent> Drain() => [];
        public void Return(IReadOnlyList<AuditEvent> drained, AuditEntry? keep) { }
        public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
