namespace Dcms.Shared.Data.Tenancy;

/// <summary>Whether a domain serves its site, as the delivery plane decides it (DomainResolver).</summary>
public static class DomainServing
{
    /// <summary>
    /// Why a domain does not serve, in the order DomainResolver refuses it, or null when it serves:
    /// what the platform console shows beside a domain. Keep the two in step.
    /// </summary>
    public static string? NotServingBecause(bool verified, bool linked, bool siteExists, bool published, bool tenantSuspended) =>
        !verified ? "unverified"
        : !linked ? "unlinked"
        : !siteExists ? "site-deleted"
        : !published ? "unpublished"
        : tenantSuspended ? "suspended"
        : null;
}
