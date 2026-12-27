namespace Dcms.Shared.Data.Tenancy;

/// <summary>
/// The console menu as one member arranged it in one workspace (ADR 0049), the same in all of its
/// environments. Entries are named by their path; one that is gone is ignored, and one not named
/// here (a new app) comes last in its section.
/// </summary>
public sealed class MenuLayout : TenantEntity
{
    public Guid UserId { get; set; }
    public List<string> Order { get; set; } = [];

    /// <summary>Left out of the menu, not forbidden: still in the command palette and at its address.</summary>
    public List<string> Hidden { get; set; } = [];
}
