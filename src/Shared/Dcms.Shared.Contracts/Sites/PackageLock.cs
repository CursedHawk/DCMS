namespace Dcms.Shared.Contracts.Sites;

/// <param name="Name">A name on the npm registry.</param>
/// <param name="Version">A version, range or tag; null takes the latest. What it resolves to is written exactly.</param>
/// <param name="Dev">Where a package new to the manifest goes; one already there stays in its section.</param>
public sealed record PackageChange(string Name, string? Version = null, bool Dev = false, bool Remove = false);

/// <summary>
/// site-builder's <c>POST /packages/lock</c> (ADR 0051): npm itself resolves the changes, in the
/// build sandbox. No changes locks the manifest as it is.
/// </summary>
public sealed record PackageLockRequest(string Manifest, string? Lockfile, IReadOnlyList<PackageChange> Changes);

public sealed record PackageLockResult(string Manifest, string Lockfile);
