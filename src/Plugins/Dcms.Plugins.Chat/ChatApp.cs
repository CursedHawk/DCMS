using System.Collections.Concurrent;
using Dcms.Shared.Data;
using Dcms.Shared.Data.Community;

namespace Dcms.Plugins.Chat;

/// <summary>The chat app a request works in: its tenant, environment, slug and switches.</summary>
public sealed record ChatApp(Guid TenantId, Guid EnvironmentId, Guid InstanceId, string Slug, ChatSettings Settings);

/// <summary>
/// Who is asking: their participant (null for an anonymous reader) and what they may do beyond
/// their channel roles. The team is a console member writing for the tenant.
/// </summary>
public sealed record ChatCaller(CommunityParticipant? Me, bool CanCreateChannels, bool CanModerate)
{
    public static readonly ChatCaller Anonymous = new(null, false, false);

    public bool IsUser => Me?.Kind == CommunityParticipantKind.User;
    public bool IsGuest => Me?.Kind == CommunityParticipantKind.Guest;
    public bool IsTeam => Me?.Kind == CommunityParticipantKind.Team;
}

/// <summary>A refusal the routes turn into a problem response with this status.</summary>
public sealed class ChatProblem(int status, string message) : Exception(message)
{
    public int Status { get; } = status;

    public static ChatProblem NotFound(string what = "That is not in this chat.") => new(404, what);
}

internal static class CommunityQueries
{
    /// <summary>
    /// The app's rows. rls: the tenant and environment are named here, and are the request's own
    /// on the site plane (which the database already narrows to) or the console's on the admin plane.
    /// </summary>
    public static IQueryable<T> In<T>(this IQueryable<T> source, ChatApp app) where T : EnvironmentEntity =>
        source.IgnoreTenantFilter().Where(x => x.TenantId == app.TenantId && x.EnvironmentId == app.EnvironmentId);

    public static string Lower<T>(this T value) where T : struct, Enum => value.ToString().ToLowerInvariant();
}

/// <summary>
/// Caps per participant and per address, so one member or one script cannot flood a channel or
/// mint guests. shortcut: per replica, in memory; move to Redis when content-api runs replicas.
/// </summary>
internal static class ChatLimits
{
    private sealed class Window(DateTimeOffset start)
    {
        public DateTimeOffset Start = start;
        public int Count;
    }

    private static readonly ConcurrentDictionary<string, Window> Windows = new(StringComparer.Ordinal);

    public static void Admit(string key, TimeSpan span, int max, string refusal)
    {
        var now = DateTimeOffset.UtcNow;
        if (Windows.Count > 100_000)
        {
            foreach (var (k, w) in Windows)
            {
                if (now - w.Start > TimeSpan.FromHours(1)) Windows.TryRemove(k, out _);
            }
        }
        var window = Windows.GetOrAdd(key, _ => new Window(now));
        lock (window)
        {
            if (now - window.Start > span)
            {
                window.Start = now;
                window.Count = 0;
            }
            if (++window.Count > max)
            {
                throw new ChatProblem(429, refusal);
            }
        }
    }
}

/// <summary>
/// Who is online: the last heartbeat of each participant. shortcut: per replica, in memory (ADR
/// 0038); move to Redis when content-api runs replicas.
/// </summary>
internal static class ChatPresence
{
    public static readonly TimeSpan Online = TimeSpan.FromSeconds(75);
    private static readonly ConcurrentDictionary<Guid, DateTimeOffset> Seen = new();

    public static void Beat(Guid participantId)
    {
        var now = DateTimeOffset.UtcNow;
        if (Seen.Count > 100_000)
        {
            foreach (var (k, at) in Seen)
            {
                if (now - at > Online) Seen.TryRemove(k, out _);
            }
        }
        Seen[participantId] = now;
    }

    public static bool IsOnline(Guid participantId) =>
        Seen.TryGetValue(participantId, out var at) && DateTimeOffset.UtcNow - at < Online;
}
