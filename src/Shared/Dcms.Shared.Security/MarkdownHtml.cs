using System.Net;
using Markdig;
using Markdig.Extensions.EmphasisExtras;

namespace Dcms.Shared.Security;

/// <summary>
/// A Markdown field as HTML that is safe to put on a page. Reads what the console's editor writes:
/// HTML in the source is text, a single line break is a line break.
/// </summary>
public static class MarkdownHtml
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .DisableHtml().UseSoftlineBreakAsHardlineBreak().UsePipeTables().UseEmphasisExtras(EmphasisExtraOptions.Strikethrough).UseAutoLinks().Build();

    public static string Render(string markdown)
    {
        try
        {
            return HtmlContentSanitizer.Sanitize(Markdown.ToHtml(markdown, Pipeline))?.Trim() ?? "";
        }
        catch (ArgumentException)
        {
            // Nested deeper than the parser goes (hundreds of levels): shown as it was typed.
            return $"<p>{WebUtility.HtmlEncode(markdown)}</p>";
        }
    }
}
