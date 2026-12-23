using Dcms.Shared.Security;

namespace Dcms.UnitTests.Security;

public class MarkdownHtmlTests
{
    [Fact]
    public void Markdown_becomes_the_html_the_editor_shows()
    {
        MarkdownHtml.Render("## Bread\n\nRye and **wheat**\nevery day\n\n- one\n- two\n\n[shop](https://example.com/a) ![loaf](/api/media/1/original)\n\n~~old~~\n\n```js\nx < 1\n```\n\n| a |\n|---|\n| b |")
            .Should().Contain("<h2>Bread</h2>").And.Contain("<strong>wheat</strong><br>").And.Contain("<li>one</li>")
            .And.Contain("href=\"https://example.com/a\"").And.Contain("src=\"/api/media/1/original\"").And.Contain("<del>old</del>")
            .And.Contain("x &lt; 1").And.Contain("<td>b</td>");
    }

    [Theory]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("hi <img src=x onerror=\"alert(1)\">")]
    [InlineData("[go](javascript:alert(1))")]
    [InlineData("[go](JaVaScRiPt&#58;alert(1))")]
    [InlineData("![x](javascript:alert(1))")]
    [InlineData("<javascript:alert(1)>")]
    public void Nothing_in_it_runs(string markdown) =>
        MarkdownHtml.Render(markdown).Should().NotMatchRegex("(?i)<script|<img[^>]*onerror|(href|src)=\"javascript");

    [Fact]
    public void Text_nested_too_deep_is_shown_as_typed() =>
        MarkdownHtml.Render(new string('>', 5_000) + " x <b>").Should().Contain("x &lt;b&gt;");
}
