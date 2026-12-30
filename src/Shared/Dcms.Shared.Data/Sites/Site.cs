namespace Dcms.Shared.Data.Sites;

public enum SiteRenderMode
{
    /// <summary>Mode A: editor/AI component tree prerendered to static HTML.</summary>
    StaticPrerender,

    /// <summary>Mode B: a code project (React, or Angular by its package.json) built to a static bundle.</summary>
    ReactApp,

    /// <summary>Mode C: user-uploaded, pre-built static files served as-is.</summary>
    StaticFiles,

    /// <summary>
    /// Mode D: a React application composed visually (ADR 0020). Its repo is a small Vite app
    /// whose pages are JSON documents, so it publishes through the Mode B build.
    /// </summary>
    ReactBuilder,

    /// <summary>
    /// The same code project as <see cref="ReactApp"/>, with another preview: the project's own dev
    /// server, run by Node in the browser (ADR 0052). Built to be compared with it, so offered only
    /// where the platform console allows it, and its repository is the same either way.
    /// </summary>
    NodeApp,
}

public static class SiteRenderModeExtensions
{
    /// <summary>
    /// Render modes whose source is a file map kept in a per-site git repo: Mode B
    /// a React project, Mode A the visual builder's site.json + pages/*.html +
    /// styles/*.css, Mode D a Vite app with dcms/*.json pages. They share the whole source stack — working drafts, granular
    /// autosave, branches, diffs, merges, and build-on-push to the release branch.
    /// Mode C (uploaded bundle) has no source to version.
    /// </summary>
    public static bool IsGitBacked(this SiteRenderMode mode) => mode != SiteRenderMode.StaticFiles;

    /// <summary>
    /// Render modes published by running the repo's own npm build in the sandbox: the code
    /// projects, and Mode D, whose repo is one (ADR 0020).
    /// Named for when they were all Vite's: a released plugin (ADR 0047) calls it by this name.
    /// </summary>
    public static bool IsViteApp(this SiteRenderMode mode) =>
        mode is SiteRenderMode.ReactApp or SiteRenderMode.ReactBuilder or SiteRenderMode.NodeApp;
}

public enum SiteBuildStatus
{
    Queued,
    Building,
    Succeeded,
    Failed,
}

/// <summary>
/// A tenant website. The draft definition (component tree) is authored in the
/// editor; publishing snapshots it into a build whose artifacts are served by
/// site-host once it becomes the active build.
/// </summary>
public sealed class Site : EnvironmentEntity
{
    public string Name { get; set; } = string.Empty;
    public SiteRenderMode RenderMode { get; set; } = SiteRenderMode.StaticPrerender;

    /// <summary>The editable site definition (component tree) as JSON.</summary>
    public string DraftDefinitionJson { get; set; } = "{}";

    // --- StaticFiles mode (Mode C): the currently staged upload ready to publish. ---
    /// <summary>Object-storage key of the staged bundle zip, or null if nothing uploaded yet.</summary>
    public string? StaticBundleKey { get; set; }
    public string? StaticBundleName { get; set; }
    public long? StaticBundleSize { get; set; }
    public int? StaticBundleFileCount { get; set; }
    public DateTimeOffset? StaticBundleUploadedAt { get; set; }

    public Guid? ActiveBuildId { get; set; }
    public int DefinitionVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    // --- Git-backed source (Mode B): mapping to the Forgejo repo that holds the
    // site's React source. Null until the repo has been provisioned. The IDE's
    // saves are mirrored as commits on GitDefaultBranch. ---
    public string? GitRepoFullName { get; set; }

    /// <summary>
    /// The site's identity across a workspace's environments (ADR 0026): set on a site a
    /// deployment created, to the key it had where it came from. Null on a site made here, whose
    /// key is its own id.
    /// </summary>
    public string? EnvironmentKey { get; set; }

    public string KeyAcrossEnvironments => EnvironmentKey ?? Id.ToString();
    public string? GitDefaultBranch { get; set; }

    /// <summary>
    /// The branch this environment's site is built and served from (ADR 0044): <c>release</c>, or,
    /// once the workspace's environments share one repository per site, this environment's code
    /// branch (<c>env/&lt;name&gt;</c>).
    /// </summary>
    public string GitReleaseBranch { get; set; } = "release";

    public DateTimeOffset? GitProvisionedAt { get; set; }

    /// <summary>
    /// What search engines may see (#648), as <see cref="SiteSearchSettings"/>; null for the
    /// defaults. Read through <see cref="SiteSearchSettings.Parse"/>.
    /// </summary>
    public string? SearchSettingsJson { get; set; }

    public List<SiteBuild> Builds { get; set; } = [];
}

/// <summary>
/// A git branch besides <c>release</c> that publishes to its own domains (#277): pushes to it
/// build, and its active build is what a domain linked to the branch serves. Release itself is
/// not one of these; its active build stays <see cref="Site.ActiveBuildId"/>.
/// </summary>
public sealed class SitePublishBranch : EnvironmentEntity
{
    public Guid SiteId { get; set; }
    public string Branch { get; set; } = string.Empty;
    public Guid? ActiveBuildId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>One publish attempt: an immutable snapshot of the definition and its rendered artifacts.</summary>
public sealed class SiteBuild : EnvironmentEntity
{
    /// <summary>The build's log, beside its files in storage. site-host never serves it.</summary>
    public const string LogFile = "_dcms-build.log";

    public Guid SiteId { get; set; }
    /// <summary>The publishing branch built (<see cref="SitePublishBranch"/>); null for release.</summary>
    public string? Branch { get; set; }
    public SiteBuildStatus Status { get; set; } = SiteBuildStatus.Queued;
    public string DefinitionSnapshotJson { get; set; } = "{}";
    /// <summary>Git commit the build was sourced from (Mode B git-backed sites), for provenance/rollback.</summary>
    public string? GitCommitSha { get; set; }
    /// <summary>
    /// What the build was made from (<see cref="SiteFileMap.ContentHash"/> of its snapshot), set by the
    /// builder: equal files, whatever commit holds them, build to the same output (ADR 0045).
    /// </summary>
    public string? ContentHash { get; set; }
    /// <summary>The build whose output this one copied instead of building; null when it built.</summary>
    public Guid? ReusedFromBuildId { get; set; }
    public string ArtifactPrefix { get; set; } = string.Empty;
    public string? LogObjectKey { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>
    /// Set on an <b>audit build</b> (#649): built like any other, never made live, and served for
    /// a while at <c>audit-{token}.{managed zone}</c> so PageSpeed Insights can reach an unpublished
    /// site. Null on every build that publishes.
    /// </summary>
    public string? AuditToken { get; set; }

    /// <summary>When an audit build's address stops answering.</summary>
    public DateTimeOffset? AuditExpiresAt { get; set; }

    public bool IsAudit => AuditToken is not null;

    /// <summary>The first label of an audit build's address: <c>audit-{token}.{managed zone}</c>.</summary>
    public const string AuditHostPrefix = "audit-";

    /// <summary>The first label of a <see cref="SiteRenderMode.NodeApp"/> site's preview runner: <c>run-{site id}.{managed zone}</c>.</summary>
    public const string RunnerHostPrefix = "run-";

    /// <summary>The platform's managed zone (<c>Domains:ManagedZone</c>) when none is configured.</summary>
    public const string DefaultManagedZone = "dcms.highgeek.eu";

    /// <summary>The managed zone, as configured: the only zone an audit build is served under.</summary>
    public static string ManagedZone(string? configured) =>
        (string.IsNullOrWhiteSpace(configured) ? DefaultManagedZone : configured).Trim().Trim('.').ToLowerInvariant();
}
