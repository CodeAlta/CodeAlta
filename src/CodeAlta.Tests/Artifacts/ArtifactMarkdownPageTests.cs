using System.Text;
using CodeAlta.Artifacts;

namespace CodeAlta.Tests.Artifacts;

/// <summary>The page a Markdown file of an artifact is shown as.</summary>
[TestClass]
public sealed class ArtifactMarkdownPageTests
{
    [TestMethod]
    public void AMarkdownFile_IsShownAsAPage_ToWhatGoesToIt_AndReadAsTextByAScript()
    {
        Assert.IsTrue(ArtifactMarkdownPage.IsMarkdown("readme.md") && ArtifactMarkdownPage.IsMarkdown("docs/Guide.MARKDOWN"));
        Assert.IsFalse(ArtifactMarkdownPage.IsMarkdown("readme.md.html") || ArtifactMarkdownPage.IsMarkdown("md") || ArtifactMarkdownPage.IsMarkdown("notes.txt"));

        // A browser that goes to an address says it takes a page.
        Assert.IsTrue(ArtifactMarkdownPage.IsShown("readme.md", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8"));
        // A script that reads the file, and an image or a style that names it, do not.
        Assert.IsFalse(ArtifactMarkdownPage.IsShown("readme.md", "*/*"));
        Assert.IsFalse(ArtifactMarkdownPage.IsShown("readme.md", null));
        Assert.IsFalse(ArtifactMarkdownPage.IsShown("index.html", "text/html"));
    }

    [TestMethod]
    public void ThePage_CarriesTheTextAsText_AndNamesTheLibrariesOfTheHost()
    {
        var page = Encoding.UTF8.GetString(ArtifactMarkdownPage.Build(
            Encoding.UTF8.GetBytes("\uFEFF# Q4 & more\n\n</pre><script>alert(1)</script>\n\n{{lib}} {{title}} {{text}}\n"), "Q4 <report> {{text}}", "/v/0123abcd/_codealta/host/"));

        // The text is in the page, where it shows without a script: nothing of it is markup, and the mark of UTF-8 is no part of it.
        StringAssert.Contains(page, "<main id=\"page\"><pre id=\"source\">\n# Q4 &amp; more\n\n&lt;/pre&gt;&lt;script&gt;alert(1)&lt;/script&gt;\n\n{{lib}} {{title}} {{text}}\n</pre></main>");
        StringAssert.Contains(page, "<title>Q4 &lt;report&gt; {{text}}</title>");
        Assert.AreEqual(1, page.Split("<pre id=\"source\">").Length - 1, "What a title or a text holds is not a place of the page.");
        StringAssert.StartsWith(page, "<!doctype html>\n<html>\n<head>\n");
        Assert.IsFalse(page.Contains('\r'), "The lines of the page end as they do in a page.");
        // The libraries, by their address from the root of the server: a document in a folder finds them too.
        foreach (var library in new[] { "markdown-it@15/markdown-it.min.js", "dompurify@3/purify.min.js", "highlight.js@11/highlight.min.js", "katex@0/katex.min.js" })
            StringAssert.Contains(page, $"<script src=\"/v/0123abcd/_codealta/host/{library}\"></script>");
        StringAssert.Contains(page, "<link rel=\"stylesheet\" href=\"/v/0123abcd/_codealta/host/katex@0/katex.min.css\">");
        // What the text holds of HTML is sanitized before it is shown.
        StringAssert.Contains(page, "DOMPurify.sanitize(markdown.render(source.textContent), { FORBID_TAGS: [\"style\"] })");

        foreach (var path in new[] { "", "_codealta/lib/", "/v/x/lib", "/v/\"x/", "//host/lib/", "/v/x y/" })
            Assert.ThrowsExactly<ArgumentException>(() => ArtifactMarkdownPage.Build([], "T", path), path);
        // A text too large to be a page is not made one: whoever serves it gives the text.
        Assert.ThrowsExactly<ArgumentException>(() => ArtifactMarkdownPage.Build(new byte[ArtifactMarkdownPage.MaximumBytes + 1], "T", "/v/x/_codealta/host/"));
    }
}
