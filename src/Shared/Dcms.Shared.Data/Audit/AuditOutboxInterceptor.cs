using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dcms.Shared.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Dcms.Shared.Data.Audit;

/// <summary>
/// Enlists buffered audit records into the transaction that is committing the change they
/// describe, after giving <see cref="AuditChangeCapture"/> the chance to attach a field diff.
///
/// <para>On every save, whatever the recorder has buffered is drained into the *saving*
/// context's change tracker as <see cref="AuditOutboxMessage"/> rows. They then commit — or
/// roll back — with the business change, atomically. This is the whole reason the write path
/// is an outbox rather than a message publish.</para>
///
/// <para><b>The one call-site convention this imposes: record before you save.</b>
/// <c>audit.Record(...)</c> followed by <c>db.SaveChangesAsync()</c> is atomic; the reverse
/// order leaves the entry for the end-of-request flush, which writes it a moment later
/// through <see cref="AuditDbContext"/> and is therefore not atomic. Both record; only the
/// first is durable against a crash in between. <c>.WithAudit(...)</c> satisfies the
/// convention for free, by opening the entry before the handler runs.</para>
///
/// <para>Registered in DI as <c>IInterceptor</c> and attached to each context by
/// <c>UseDcmsAuditInterceptors</c>. Registering it is <b>not</b> sufficient on its own — EF
/// Core does not pull interceptors out of the application container by itself, and a context
/// that misses the attaching line commits changes and records none of them without complaint.
/// <c>AuditInterceptorDiscoveryTests</c> saves through every context and asserts the buffer
/// drained, because the failure mode is silence.</para>
///
/// <para>A singleton (contexts are pooled, <see cref="ScopedDbContext"/>): the recorder and the change
/// capture are the request's, found through the context being saved.</para>
/// </summary>
public sealed class AuditOutboxInterceptor(AuditEventSerializer serializer) : SaveChangesInterceptor
{
    /// <summary>
    /// The rows this interceptor added to the current save, so they can be withdrawn if it
    /// fails. Per-context, because one scope may save through several; weak, so a context that
    /// goes back to its pool mid-save leaves nothing behind.
    /// </summary>
    private readonly ConditionalWeakTable<DbContext, Enlistment> _enlisted = new();

    /// <summary>What one save took from the recorder, and how to give it back.</summary>
    private sealed record Enlistment(List<AuditOutboxMessage> Rows, Action GiveBack);

    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        Enlist(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Enlist(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        Forget(eventData.Context);
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        Forget(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData) => Withdraw(eventData.Context);

    public override Task SaveChangesFailedAsync(
        DbContextErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        Withdraw(eventData.Context);
        return Task.CompletedTask;
    }

    // A canceled save is reported here and not as a failure, and commits just as little.
    public override void SaveChangesCanceled(DbContextEventData eventData) => Withdraw(eventData.Context);

    public override Task SaveChangesCanceledAsync(
        DbContextEventData eventData,
        CancellationToken cancellationToken = default)
    {
        Withdraw(eventData.Context);
        return Task.CompletedTask;
    }

    private void Enlist(DbContext? context)
    {
        if (context is null)
        {
            return;
        }

        // A context that does not map the outbox (a least-privilege worker's context, or one
        // deliberately left out) must not be handed rows it cannot write — leave the entries
        // buffered so the end-of-request flush deals with them, and do not bother diffing.
        if (context.Model.FindEntityType(typeof(AuditOutboxMessage)) is null)
        {
            return;
        }

        if (ScopedDbContext.ServicesOf(context) is not { } services
            || services.GetService<IAuditRecorder>() is not { } recorder)
        {
            return; // built by hand, outside any request: there is nobody's buffer to drain
        }

        var declared = recorder.Declared is { } entry && recorder.Pending.Contains(entry) ? entry : null;
        var undo = declared?.Checkpoint();

        // Before the drain, because the diff belongs on the entry it describes and the drain
        // is what freezes an entry into an immutable record.
        services.GetRequiredService<AuditChangeCapture>().Capture(context);

        if (recorder.Pending.Count == 0)
        {
            return;
        }

        var rows = new List<AuditOutboxMessage>();
        var drained = recorder.Drain();
        foreach (var @event in drained)
        {
            var row = new AuditOutboxMessage
            {
                EventId = @event.EventId,
                OccurredAt = @event.OccurredAt,
                PayloadJson = serializer.Serialize(@event),
            };
            context.Add(row);
            rows.Add(row);
        }

        _enlisted.AddOrUpdate(context, new Enlistment(rows, () =>
        {
            undo?.Invoke();
            recorder.Return(drained, declared);
        }));
    }

    private void Forget(DbContext? context)
    {
        if (context is not null)
        {
            _enlisted.Remove(context);
        }
    }

    /// <summary>
    /// Detaches the rows added for a save that threw.
    ///
    /// <para>Nothing was committed, so nothing should be recorded — and the entries have
    /// already left the recorder's buffer, so without this they would sit in the change
    /// tracker in <c>Added</c> state and be inserted by whatever saved next. A retry of the
    /// same work would then collide on <c>EventId</c>, and a caller that recovered and did
    /// something else entirely would have written the record for the thing that failed.</para>
    ///
    /// <para>Except the request's own record, which goes back in the buffer without this save's
    /// diff: the save that failed is often not what the request is about (queueing a job that is
    /// already queued collides, and is handled), and the middleware settles that record by how the
    /// request ends -- written, written as a failure, or discarded.</para>
    /// </summary>
    private void Withdraw(DbContext? context)
    {
        if (context is null || !_enlisted.TryGetValue(context, out var enlisted))
        {
            return;
        }
        _enlisted.Remove(context);

        foreach (var row in enlisted.Rows)
        {
            context.Entry(row).State = EntityState.Detached;
        }
        enlisted.GiveBack();
    }
}

/// <summary>
/// Serialises records for the outbox and for the wire. Kept as a service rather than a static
/// helper so the options live in one place: the payload is read back by the chain writer, and
/// a mismatch between how it is written and how it is read would corrupt the chain silently.
/// </summary>
public sealed partial class AuditEventSerializer
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
    };

    // An escaped null character; not the text "\u0000", whose backslash is itself escaped.
    [GeneratedRegex(@"(?<!\\)((?:\\\\)*)\\u0000")]
    private static partial Regex NullCharacter();

    /// <summary>
    /// The record as jsonb can hold it. Postgres refuses a null character, and with it the whole
    /// record, so one shows as the replacement character instead.
    /// </summary>
#pragma warning disable CA1822 // a service on purpose, see above
    public string Serialize(AuditEvent @event) =>
        NullCharacter().Replace(JsonSerializer.Serialize(@event, Options), @"$1\uFFFD");
#pragma warning restore CA1822

    public AuditEvent? Deserialize(string json) => JsonSerializer.Deserialize<AuditEvent>(json, Options);
}
