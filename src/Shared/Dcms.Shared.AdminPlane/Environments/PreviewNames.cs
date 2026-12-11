using System.Security.Cryptography;
using System.Text;
using Dcms.Shared.Data.Tenancy;

namespace Dcms.AdminApi.Environments;

/// <summary>How preview environments (ADR 0044 GC4.5, ADR 0045 part 2) are named, for jobs-worker that makes them and admin-api that shows them.</summary>
public static class PreviewNames
{
    public const string Prefix = "preview/";

    /// <summary>Where a solution's previews keep their main branch: apart from main's, so no branch of main can name one.</summary>
    public const string SolutionPrefix = "preview-of/";

    public static string BranchOf(string branch) => Prefix + branch;

    /// <summary>The preview's own branch in the configuration repository.</summary>
    public static string BranchOf(Solution? solution, string branch) =>
        solution is null or { IsMain: true } ? Prefix + branch : $"{SolutionPrefix}{solution.UniqueName}/{branch}";

    /// <summary>A branch only previews write: never a change's, never previewed itself.</summary>
    public static bool IsPreviewBranch(string branch) =>
        branch.StartsWith(Prefix, StringComparison.Ordinal) || branch.StartsWith(SolutionPrefix, StringComparison.Ordinal);

    /// <summary>
    /// What names a preview: the branch for main, <c>{solution}:{branch}</c> for a solution's. A branch
    /// name never holds ':', so no branch of main shares a solution's preview.
    /// </summary>
    public static string KeyOf(Solution? solution, string branch) => solution is null or { IsMain: true } ? branch : $"{solution.UniqueName}:{branch}";

    /// <summary>A valid environment name (1-32 of a-z 0-9 -), the same for the same branch.</summary>
    public static string NameOf(string branch)
    {
        var slug = new string([.. branch.ToLowerInvariant().Select(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' ? c : '-')]).Trim('-');
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(branch)))[..6];
        return $"pv-{(slug.Length > 22 ? slug[..22].TrimEnd('-') : slug)}-{hash}".Replace("--", "-");
    }

    /// <summary>Whether <paramref name="target"/> (an environment or a solution's view of one) is the preview of <paramref name="branch"/>.</summary>
    public static bool IsPreviewOf(TenantEnvironment target, string branch) =>
        target.Purpose == EnvironmentPurpose.Feature && target.Name == NameOf(KeyOf(target.Solution, branch));
}
