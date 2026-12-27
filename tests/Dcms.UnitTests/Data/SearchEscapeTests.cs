using System.Text.RegularExpressions;

namespace Dcms.UnitTests.Data;

/// <summary>
/// Without its third argument <c>EF.Functions.ILike</c> writes <c>ESCAPE ''</c>: the backslashes a
/// search puts before <c>%</c> and <c>_</c> then match only themselves, and looking for
/// <c>john_doe</c> finds nobody.
/// </summary>
public class SearchEscapeTests
{
    [Fact]
    public void Every_ILike_names_its_escape_character()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "pnpm-workspace.yaml"))) root = root.Parent!;

        var calls = Directory.EnumerateFiles(Path.Combine(root.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (Where: $"{Path.GetFileName(f)}:{i + 1}", Line: line)))
            .Where(l => l.Line.Contains("Functions.ILike(", StringComparison.Ordinal))
            .ToList();

        calls.Should().NotBeEmpty();
        calls.Where(l => Regex.Count(l.Line, @"Functions\.ILike\(") != Regex.Count(l.Line, @", ""\\\\""\)"))
            .Select(l => l.Where).Should().BeEmpty("a search that escapes its text has to say with what");
    }
}
