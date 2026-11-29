using System.Security.Cryptography;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Community;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Dcms.Plugins.Chat;

/// <summary>A guest as their token says: a server-chosen id and the nickname they picked.</summary>
public sealed record ChatGuest(Guid Id, string Nickname);

/// <summary>
/// Guest tokens (ADR 0038): data-protected, time-limited and bound to one app, so a token from one
/// tenant's chat is worthless on another's. The key ring is the platform's shared one, so any
/// replica reads a token another issued.
/// </summary>
public sealed class GuestTokens(IDataProtectionProvider provider)
{
    public const string Header = "X-Dcms-Chat-Guest";
    public const string QueryName = "guest";
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);

    private readonly ITimeLimitedDataProtector protector =
        provider.CreateProtector("dcms.chat.guest.v1").ToTimeLimitedDataProtector();

    public string Issue(Guid instanceId, ChatGuest guest) =>
        protector.Protect($"{instanceId:N}|{guest.Id:N}|{guest.Nickname}", Lifetime);

    /// <summary>Null for a missing, tampered, expired or other app's token.</summary>
    public ChatGuest? Read(Guid instanceId, string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 1024)
        {
            return null;
        }
        try
        {
            var parts = protector.Unprotect(token).Split('|', 3);
            return parts.Length == 3
                   && Guid.TryParseExact(parts[0], "N", out var instance) && instance == instanceId
                   && Guid.TryParseExact(parts[1], "N", out var id)
                ? new ChatGuest(id, parts[2])
                : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}

/// <summary>Names people pick for themselves: a guest's nickname.</summary>
public static class ChatNames
{
    public const int Max = 32;

    /// <summary>The trimmed name, or why it is refused.</summary>
    public static (string? Name, string? Problem) Check(string? raw)
    {
        var name = string.Join(' ', (raw ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (name.Length < 2)
        {
            return (null, "Pick a name of at least 2 characters.");
        }
        if (name.Length > Max)
        {
            return (null, $"A name has at most {Max} characters.");
        }
        if (name.Any(char.IsControl))
        {
            return (null, "A name cannot contain control characters.");
        }
        return (name, null);
    }
}

/// <summary>
/// Participants: the chat identity of a signed-in person, a guest or the team, made on first use
/// and kept in step with the name their identity provider reports.
/// </summary>
internal static class CommunityParticipants
{
    public static Task<CommunityParticipant> EnsureAsync(CommunityDbContext db, Guid tenantId, Guid environmentId,
        CommunityParticipantKind kind, Guid subjectId, string displayName, CancellationToken ct) =>
        EnsureCoreAsync(db, tenantId, environmentId, kind, subjectId, displayName, retried: false, ct);

    private static async Task<CommunityParticipant> EnsureCoreAsync(CommunityDbContext db, Guid tenantId, Guid environmentId,
        CommunityParticipantKind kind, Guid subjectId, string displayName, bool retried, CancellationToken ct)
    {
        var name = displayName.Length > 100 ? displayName[..100] : displayName;
        // rls: the caller's tenant and environment, named explicitly: a request's own on the site
        // plane, an RlsScope.Environment block off it.
        var existing = await db.Participants.IgnoreTenantFilter()
            .FirstOrDefaultAsync(p => p.TenantId == tenantId && p.EnvironmentId == environmentId
                                      && p.Kind == kind && p.SubjectId == subjectId, ct);
        if (existing is not null)
        {
            if (existing.DisplayName != name)
            {
                existing.DisplayName = name;
                await db.SaveChangesAsync(ct);
            }
            return existing;
        }
        var participant = new CommunityParticipant
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            EnvironmentId = environmentId,
            Kind = kind,
            SubjectId = subjectId,
            DisplayName = name,
        };
        db.Participants.Add(participant);
        try
        {
            await db.SaveChangesAsync(ct);
            return participant;
        }
        catch (DbUpdateException) when (!retried)
        {
            // Two first requests at once: the unique index let one through; read that one.
            db.Entry(participant).State = EntityState.Detached;
            return await EnsureCoreAsync(db, tenantId, environmentId, kind, subjectId, displayName, retried: true, ct);
        }
    }

    /// <summary>The signed-in person's participant if they have used the chat; never makes one.</summary>
    public static Task<CommunityParticipant?> FindUserAsync(CommunityDbContext db, Guid tenantId, Guid environmentId, Guid subjectId, CancellationToken ct) =>
        db.Participants.IgnoreTenantFilter().AsNoTracking()
            .FirstOrDefaultAsync(p => p.TenantId == tenantId && p.EnvironmentId == environmentId
                                      && p.Kind == CommunityParticipantKind.User && p.SubjectId == subjectId, ct);

    public static bool IsBanned(CommunityParticipant participant) =>
        participant.BannedUntil is { } until && until > DateTimeOffset.UtcNow;
}
