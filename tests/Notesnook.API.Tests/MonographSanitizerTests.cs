using Microsoft.Extensions.Logging.Abstractions;
using Notesnook.API.Helpers;
using Notesnook.API.Models;
using Streetwriters.Common.Interfaces;

namespace Notesnook.API.Tests;

public class MonographSanitizerTests
{
    private sealed class SafeUrls : IURLAnalyzer
    {
        public Task<bool> IsURLSafeAsync(string uri) => Task.FromResult(true);
    }

    private static Task<string> Sanitize(string html, ContentSanitizationLevel level) =>
        MonographSanitizer.SanitizeAsync(html, level, new SafeUrls(), NullLogger.Instance);

    // what the editor produces for the blocks a monograph can carry
    private const string EditorContent =
        "<h2 data-block-id=\"b1\" style=\"text-align: center;\">Heading</h2>" +
        "<p data-block-id=\"b2\"><span style=\"color: rgb(255, 0, 0); font-family: monospace;\">red</span> <mark>marked</mark> <code>code</code></p>" +
        "<div class=\"callout collapsed\" data-callout-type=\"warn\"><h3>Note</h3><p>body</p></div>" +
        "<ul class=\"checklist\"><li class=\"checklist--item checked\"><p>done</p></li></ul>" +
        "<div class=\"math-block math-node\">x^2</div><span class=\"math-inline math-node\">y</span>" +
        "<pre class=\"language-js\"><code>let a = 1;</code></pre>" +
        "<table><colgroup><col style=\"width: 120px;\"></colgroup><tbody><tr><td data-colwidth=\"120\">cell</td></tr></tbody></table>" +
        "<img src=\"data:image/png;base64,iVBORw0KGgo=\" data-hash=\"abc\" data-mime=\"image/png\" width=\"100\" height=\"50\">" +
        "<iframe src=\"https://www.youtube.com/embed/abc\" width=\"560\" height=\"315\"></iframe>" +
        "<p><a href=\"https://example.com/\">link</a></p>";

    [Theory]
    [InlineData(ContentSanitizationLevel.Full)]
    [InlineData(ContentSanitizationLevel.Partial)]
    public async Task Navigation_and_script_vectors_are_removed(ContentSanitizationLevel level)
    {
        var html = "<html><head><base href=\"https://evil.example/\"></head><body><p>Reading list</p>" +
            "<meta http-equiv=\"refresh\" content=\"0;url=https://app.notesnook.com/recover?redirect=javascript%3Aalert(1)\">" +
            "<script>alert(1)</script><img src=\"x\" onerror=\"alert(1)\"><a href=\"javascript:alert(1)\">x</a>" +
            "<form action=\"https://evil.example/\"><input name=\"q\"></form></body></html>";

        var sanitized = await Sanitize(html, level);

        Assert.Contains("<p>Reading list</p>", sanitized);
        foreach (var vector in new[] { "<meta", "refresh", "<base", "<script", "onerror", "javascript:", "evil.example" })
            Assert.DoesNotContain(vector, sanitized);
    }

    [Fact]
    public async Task Partial_keeps_what_the_editor_produces()
    {
        var sanitized = await Sanitize(EditorContent, ContentSanitizationLevel.Partial);

        foreach (var kept in new[]
        {
            "data-block-id=\"b1\"", "text-align: center", "color: rgba(255, 0, 0, 1)", "font-family: monospace", "<mark>marked</mark>", "<code>code</code>",
            "class=\"callout collapsed\"", "data-callout-type=\"warn\"", "class=\"checklist--item checked\"",
            "class=\"math-block math-node\"", "class=\"math-inline math-node\"", "class=\"language-js\"",
            "width: 120px", "data-colwidth=\"120\"",
            "src=\"data:image/png;base64,iVBORw0KGgo=\"", "data-hash=\"abc\"",
            "src=\"https://www.youtube.com/embed/abc\"", "href=\"https://example.com/\"",
        })
            Assert.Contains(kept, sanitized);
    }

    [Fact]
    public async Task Full_keeps_the_text_and_strips_links_images_and_embeds()
    {
        var sanitized = await Sanitize(EditorContent, ContentSanitizationLevel.Full);

        Assert.Contains("class=\"callout collapsed\"", sanitized);
        Assert.Contains("<a>link</a>", sanitized);
        Assert.Contains("<img>", sanitized);
        Assert.DoesNotContain("data:image", sanitized);
        Assert.DoesNotContain("<iframe", sanitized);
    }

    [Fact]
    public async Task A_large_inline_image_survives()
    {
        var data = "data:image/jpeg;base64," + new string('A', 4 * 1024 * 1024);

        var sanitized = await Sanitize($"<img src=\"{data}\">", ContentSanitizationLevel.Partial);

        Assert.Contains(data, sanitized);
    }

    [Theory]
    [InlineData("<iframe src=\"https://app.notesnook.com/recover?redirect=x\"></iframe>")]
    [InlineData("<iframe src=\"https://monogr.ph/s/abc\"></iframe>")]
    [InlineData("<iframe src=\"https://auth.streetwriters.co/\"></iframe>")]
    [InlineData("<iframe src=\"data:text/html,<script>alert(1)</script>\"></iframe>")]
    [InlineData("<a href=\"data:text/html,<script>alert(1)</script>\">x</a>")]
    public async Task Frames_of_our_own_apps_and_non_image_data_urls_lose_their_url(string html)
    {
        var sanitized = await Sanitize(html, ContentSanitizationLevel.Partial);

        Assert.DoesNotContain("src=", sanitized);
        Assert.DoesNotContain("href=", sanitized);
    }
}
