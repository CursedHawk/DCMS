namespace Dcms.Shared.Security;

/// <summary>
/// Platform-level permission keys. Plugin permissions follow the convention
/// plugin:{pluginId}:{action} and are contributed by plugin manifests; the
/// effective catalog per tenant is the union of these and enabled plugins'.
/// </summary>
public static class PlatformPermissions
{
    public const string TenantSettings = "tenant:settings";
    public const string MembersManage = "members:manage";
    public const string RolesManage = "roles:manage";
    public const string DomainsManage = "domains:manage";
    public const string PluginsManage = "plugins:manage";
    public const string MediaRead = "media:read";
    public const string MediaWrite = "media:write";
    public const string SiteEdit = "site:edit";
    public const string SitePublish = "site:publish";
    public const string AiSettings = "ai:settings";

    /// <summary>
    /// Read every member's assistant conversation, not only your own and the shared ones.
    ///
    /// <para>A scope escalation rather than a feature: the assistant writes to tenant content,
    /// so its transcripts are the record of who asked for what. Held by the roles that already
    /// answer for the workspace.</para>
    /// </summary>
    public const string AiChatsReadAll = "ai:chats:read-all";

    /// <summary>
    /// Write and delete entries of the AI knowledge store, in the console or through an agent
    /// (ADR 0034). Reading needs nothing: every member's agents read it. Writing does, because
    /// what is written there is read by every other member's agents.
    /// </summary>
    public const string AiKnowledge = "ai:knowledge";
    public const string AnalyticsRead = "analytics:read";
    public const string ContentRead = "content:read";
    public const string ContentWrite = "content:write";
    public const string ContentPublish = "content:publish";
    public const string ChatRead = "chat:read";
    public const string ChatManage = "chat:manage";
    public const string AuditRead = "audit:read";
    public const string AuditExport = "audit:export";

    /// <summary>
    /// Enable environments and add, rename, reorder or delete them; create migrations. Checked in
    /// the workspace root, because environments are the workspace's (ADR 0026).
    /// </summary>
    public const string EnvironmentsManage = "environments:manage";

    /// <summary>Apply or roll back migrations into this environment.</summary>
    public const string EnvironmentsPromote = "environments:promote";

    /// <summary>
    /// Set an environment's secrets, and make configuration use them (ADR 0044): using a secret is
    /// as good as reading it, since the item decides where it goes.
    /// </summary>
    public const string EnvironmentsSecrets = "environments:secrets";

    /// <summary>
    /// Read (clone, pull, browse in Forgejo) every site and functions repository of the workspace
    /// (ADR 0044). One switch for "who sees our code"; the per-site <see cref="RepoRead"/> grants
    /// still work for finer cases, and editing still needs its own permission.
    /// </summary>
    public const string CodeRead = "code:read";

    /// <summary>
    /// Push branches to the workspace's configuration repository (ADR 0044 GC4.2), and read it. The
    /// environments' own branches stay the platform's: a push there is refused, and a pushed branch
    /// reaches an environment only through a deployment, by someone who may deploy there.
    /// </summary>
    public const string EnvironmentsCommit = "environments:commit";

    /// <summary>All platform permission keys (excludes plugin-contributed ones).</summary>
    public static readonly IReadOnlyList<string> All =
    [
        TenantSettings, MembersManage, RolesManage, DomainsManage, PluginsManage,
        MediaRead, MediaWrite, SiteEdit, SitePublish, AiSettings, AiChatsReadAll, AiKnowledge, AnalyticsRead,
        ContentRead, ContentWrite, ContentPublish, ChatRead, ChatManage, AuditRead, AuditExport,
        EnvironmentsManage, EnvironmentsPromote, EnvironmentsSecrets, EnvironmentsCommit, CodeRead,
    ];

    /// <summary>A plugin-wide key: what manifests, routes and operations name. Never held by a role.</summary>
    public static string ForPlugin(string pluginId, string action) => $"plugin:{pluginId}:{action}";

    /// <summary>A plugin permission as roles hold it: per instance, by its slug.</summary>
    public static string ForPlugin(string pluginId, string slug, string action) => $"plugin:{pluginId}:{slug}:{action}";

    /// <summary>Whether <paramref name="key"/> is the plugin-wide <paramref name="pluginWide"/> on some instance.</summary>
    public static bool IsInstanceOf(string key, string pluginWide)
    {
        var wide = pluginWide.Split(':');
        var parts = key.Split(':');
        return wide.Length == 3 && wide[0] == "plugin" && parts.Length == 4 && parts[0] == "plugin"
               && parts[1] == wide[1] && parts[2].Length > 0 && parts[3] == wide[2];
    }

    // ---- Per-site git repository permissions (resource-scoped) ----
    // Each Mode B site has its own repo; access is granted per-site so a role can
    // permit pull (read) and/or push (write) on individual repos. Keys are
    // "repo:{siteId}:read" / "repo:{siteId}:write" and are stored like any other
    // permission string; write implies read.

    public const string RepoPrefix = "repo:";

    public static string RepoRead(Guid siteId) => $"repo:{siteId}:read";
    public static string RepoWrite(Guid siteId) => $"repo:{siteId}:write";

    /// <summary>Parse a per-site repo permission key. Returns false for non-repo keys.</summary>
    public static bool TryParseRepo(string key, out Guid siteId, out bool write)
    {
        siteId = default;
        write = false;
        if (!key.StartsWith(RepoPrefix, StringComparison.Ordinal)) return false;
        var rest = key.AsSpan(RepoPrefix.Length);
        var sep = rest.LastIndexOf(':');
        if (sep <= 0) return false;
        var level = rest[(sep + 1)..];
        if (level.SequenceEqual("write")) write = true;
        else if (!level.SequenceEqual("read")) return false;
        return Guid.TryParse(rest[..sep], out siteId);
    }
}
