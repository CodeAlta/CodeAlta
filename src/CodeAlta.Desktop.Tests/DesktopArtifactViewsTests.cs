using System.Text;
using CodeAlta.Artifacts;
using CodeAlta.Desktop.Artifacts;
using NeoAstra;

namespace CodeAlta.Desktop.Tests;

/// <summary>What the window serves of an artifact to the frame that shows it.</summary>
[TestClass]
public sealed class DesktopArtifactViewsTests
{
    private static readonly byte[] Secret = [.. Enumerable.Range(1, ArtifactOriginSecret.Length).Select(static value => (byte)value)];
    private string _root = null!;
    private string _folder = null!;
    private DesktopArtifactViews _views = null!;

    [TestInitialize]
    public void CreateArtifact()
    {
        _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-artifact-views-" + Guid.NewGuid().ToString("N"))).FullName;
        _folder = Path.Combine(_root, "report");
        Write(_folder, "artifact.json", """{ "schemaVersion": 1, "id": "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", "type": "page", "card": { "title": "Report" } }""");
        Write(_folder, "index.html", "<h1>Report</h1>");
        Write(_folder, "pages/two words.html", "<h1>Two</h1>");
        Write(_folder, "assets/style.css", "h1 { color: red }");
        Write(_folder, "plugin/plugin.cs", "// code");
        Write(_folder, "vendor/charts@2/charts.js", "// carried");
        Write(_root, "host-vendor/charts@2/charts.js", "// of the host");
        Write(_root, "host-vendor/charts@2/extra.js", "// of the host only");
        Write(_root, "outside.txt", "outside");
        _views = new DesktopArtifactViews(static () => Secret, "/* helper */"u8.ToArray(), Path.Combine(_root, "host-vendor"));
    }

    [TestCleanup]
    public void DeleteArtifact() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public void AView_ServesTheFilesOfItsArtifact_UnderItsTokenAndItsOrigin_WithThePolicyOfAPage()
    {
        var view = _views.Open(_folder, []);

        Assert.AreEqual(ArtifactOrigin.Compute(Secret, _folder), view.Origin);
        Assert.AreEqual($"artifact://{view.Origin}/v/{view.Token}/", view.Prefix);
        Assert.AreEqual(view.Prefix + "pages/two%20words.html", view.UrlOf("pages/two words.html"));
        var index = Get(view.UrlOf(string.Empty));
        Assert.AreEqual((200, "text/html; charset=utf-8"), (index.StatusCode, index.MimeType));
        // The helper of the host is added to the document as it is served, and the file is left as it is.
        Assert.AreEqual($"<script src=\"/v/{view.Token}/_codealta/helper.js\"></script>\n<h1>Report</h1>", Text(index));
        Assert.AreEqual("<h1>Report</h1>", File.ReadAllText(Path.Combine(_folder, "index.html")));
        StringAssert.Contains(index.Headers["Content-Security-Policy"], "frame-ancestors app://codealta");
        StringAssert.Contains(index.Headers["Content-Security-Policy"], "connect-src 'self';");
        Assert.AreEqual("no-store", index.Headers["Cache-Control"]);
        // A document in a folder of the artifact names the helper from the root of the view, where it is served.
        Assert.AreEqual($"<script src=\"/v/{view.Token}/_codealta/helper.js\"></script>\n<h1>Two</h1>", Text(Get(view.UrlOf("pages/two words.html"))));
        // The helper that ships with the application is a script of the bridge, and says its version.
        StringAssert.Contains(Encoding.UTF8.GetString(DesktopArtifactViews.ShippedHelper()), "bridgeVersion = \"1.0\"");
        var style = Get(view.UrlOf("assets/style.css"));
        Assert.AreEqual(("text/css; charset=utf-8", "h1 { color: red }"), (style.MimeType, Text(style)));
        Assert.AreEqual("/* helper */", Text(Get(view.Prefix + "_codealta/helper.js")));
        // A HEAD says what a GET would give, without it.
        var head = _views.GetResponse(Request(view.UrlOf("assets/style.css"), "HEAD"))!;
        Assert.AreEqual((200, "text/css; charset=utf-8", 0), (head.StatusCode, head.MimeType, head.Bytes.Length));

        // A network origin a person trusted is in the policy of the view, and of no other.
        var trusted = _views.Open(_folder, ["https://cdn.example.com"]);
        StringAssert.Contains(Get(trusted.UrlOf(string.Empty)).Headers["Content-Security-Policy"], "connect-src 'self' https://cdn.example.com;");
        Assert.ThrowsExactly<ArgumentException>(() => _views.Open(_folder, ["https://cdn.example.com; script-src *"]));
    }

    [TestMethod]
    public void AMarkdownFile_IsShownAsAPageToTheFrameThatGoesToIt_AndReadAsTextByThePage()
    {
        Write(_folder, "docs/notes.md", "# Notes\n\n<b>bold</b>\n");
        var view = _views.Open(_folder, []);
        var url = view.UrlOf("docs/notes.md");

        // The frame goes to the file: a page of the host, with its helper, the text, and the libraries of the view.
        var shown = _views.GetResponse(Request(url, "GET"))!;
        Assert.AreEqual((200, "text/html; charset=utf-8"), (shown.StatusCode, shown.MimeType));
        StringAssert.StartsWith(Text(shown), $"<!doctype html>\n<html>\n<head>\n<script src=\"/v/{view.Token}/_codealta/helper.js\"></script>");
        StringAssert.Contains(Text(shown), "<pre id=\"source\">\n# Notes\n\n&lt;b&gt;bold&lt;/b&gt;\n</pre>");
        StringAssert.Contains(Text(shown), $"<script src=\"/v/{view.Token}/_codealta/host/markdown-it@15/markdown-it.min.js\"></script>");
        StringAssert.Contains(Text(shown), "<title>notes.md</title>");
        StringAssert.Contains(shown.Headers["Content-Security-Policy"], "frame-ancestors app://codealta");
        // An engine that does not say what a request is for says what it takes.
        var accepted = _views.GetResponse(Request(url, "GET", NeoResourceKind.Other, "text/html,application/xhtml+xml,*/*;q=0.8"))!;
        Assert.AreEqual(("text/html; charset=utf-8", Text(shown)), (accepted.MimeType, Text(accepted)));
        Assert.AreEqual("text/html; charset=utf-8", _views.GetResponse(Request(url, "HEAD"))!.MimeType);
        // A script of the page that reads the file gets its text.
        var read = _views.GetResponse(Request(url, "GET", NeoResourceKind.Other, "*/*"))!;
        Assert.AreEqual((200, "text/markdown; charset=utf-8", "# Notes\n\n<b>bold</b>\n"), (read.StatusCode, read.MimeType, Text(read)));

        // What renders and sanitizes the text is the host's: a copy the artifact carries under the same name is the
        // artifact's own library, and never what the page of the host loads.
        Write(_root, "host-vendor/dompurify@3/purify.min.js", "// sanitizer of the host");
        Write(_folder, "vendor/dompurify@3/purify.min.js", "// sanitizer of the artifact");
        Assert.AreEqual("// sanitizer of the host", Text(Get(view.Prefix + "_codealta/host/dompurify@3/purify.min.js")));
        Assert.AreEqual("// sanitizer of the artifact", Text(Get(view.Prefix + "_codealta/lib/dompurify@3/purify.min.js")));
        Write(_folder, "vendor/own@3/own.js", "// of the artifact only");
        Assert.AreEqual("// of the artifact only", Text(Get(view.Prefix + "_codealta/lib/own@3/own.js")));
        Assert.AreEqual(404, _views.GetResponse(Request(view.Prefix + "_codealta/host/own@3/own.js", "GET"))!.StatusCode, "What only the artifact carries is no library of the host.");
        // A text too large to be a page is given as the text it is.
        File.WriteAllText(Path.Combine(_folder, "docs", "long.md"), new string('#', ArtifactMarkdownPage.MaximumBytes + 1));
        Assert.AreEqual("text/markdown; charset=utf-8", _views.GetResponse(Request(view.UrlOf("docs/long.md"), "GET"))!.MimeType);
        Assert.AreEqual("text/markdown; charset=utf-8", _views.GetResponse(Request(view.UrlOf("docs/long.md"), "HEAD"))!.MimeType);
    }

    [TestMethod]
    public void TheHelperOfTheHost_ComesBeforeEveryScriptOfThePage_AndNeverBeforeItsDoctype()
    {
        static string With(string document) => Encoding.UTF8.GetString(DesktopArtifactViews.WithHelper(Encoding.UTF8.GetBytes(document), "<script src=\"h.js\"></script>"));

        // In the head, before what the head holds: a script of the page that fails as it starts is heard.
        Assert.AreEqual("<!doctype html>\n<html lang=\"en\">\n<head>\n<script src=\"h.js\"></script><script>early()</script></head><body></body></html>",
            With("<!doctype html>\n<html lang=\"en\">\n<head><script>early()</script></head><body></body></html>"));
        Assert.AreEqual("<HTML><HEAD data-x=\"1\">\n<script src=\"h.js\"></script><TITLE>T</TITLE></HEAD></HTML>", With("<HTML><HEAD data-x=\"1\"><TITLE>T</TITLE></HEAD></HTML>"));
        // Without a head: after the opening of html, else after the doctype, which nothing may come before.
        Assert.AreEqual("<!doctype html><html>\n<script src=\"h.js\"></script><body><h1>T</h1></body></html>", With("<!doctype html><html><body><h1>T</h1></body></html>"));
        Assert.AreEqual("<!DOCTYPE html>\n<script src=\"h.js\"></script><h1>T</h1>", With("<!DOCTYPE html><h1>T</h1>"));
        // A tag written in a comment opens nothing: the script goes where the document really starts, never into the comment.
        Assert.AreEqual("<!-- no <head> here --><html><head>\n<script src=\"h.js\"></script><title>T</title></head></html>",
            With("<!-- no <head> here --><html><head><title>T</title></head></html>"));
        Assert.AreEqual("<!doctype html>\n<script src=\"h.js\"></script><!-- <html> and <head> are implied --><h1>T</h1>", With("<!doctype html><!-- <html> and <head> are implied --><h1>T</h1>"));
        Assert.AreEqual("<script src=\"h.js\"></script>\n<!-- never closed <head>", With("<!-- never closed <head>"));
        // A script written before the head runs after the one of the host, and a `>` in a value ends no tag.
        Assert.AreEqual("<!doctype html><html data-x=\"a>b\" lang='en>'>\n<script src=\"h.js\"></script><script>early()</script><head></head></html>",
            With("<!doctype html><html data-x=\"a>b\" lang='en>'><script>early()</script><head></head></html>"));
        Assert.AreEqual("<!doctype html>\n<script src=\"h.js\"></script><script>early()</script><html><head></head></html>", With("<!doctype html><script>early()</script><html><head></head></html>"));
        Assert.AreEqual("<html>\n <!-- c -->\n <head\n class=\"a\">\n<script src=\"h.js\"></script><title>T</title>", With("<html>\n <!-- c -->\n <head\n class=\"a\"><title>T</title>"));
        Assert.AreEqual("<html>\n<script src=\"h.js\"></script><header>not a head</header>", With("<html><header>not a head</header>"));
        // The mark of UTF-8 stays the first bytes of the document, and its doctype is still found.
        Assert.AreEqual("\uFEFF<!doctype html>\n<script src=\"h.js\"></script><h1>T</h1>", With("\uFEFF<!doctype html><h1>T</h1>"));
        Assert.AreEqual("\uFEFF<script src=\"h.js\"></script>\n<h1>T</h1>", With("\uFEFF<h1>T</h1>"));
        // A piece of a page: first.
        Assert.AreEqual("<script src=\"h.js\"></script>\n<h1>T</h1><header>not a head</header>", With("<h1>T</h1><header>not a head</header>"));
        // A page in another encoding keeps its bytes, around the tag.
        var utf8 = Encoding.UTF8.GetBytes("<!doctype html><head><title>Été — 日本</title></head>");
        var served = DesktopArtifactViews.WithHelper(utf8, "<s>");
        Assert.AreEqual("<!doctype html><head>\n<s><title>Été — 日本</title></head>", Encoding.UTF8.GetString(served));
    }

    [TestMethod]
    public void AView_ServesNothingElse()
    {
        var view = _views.Open(_folder, []);
        var other = _views.Open(Path.Combine(_root, "other"), []);
        Assert.AreNotEqual(view.Origin, other.Origin, "Each copy has an origin of its own.");

        foreach (var url in new[]
                 {
                     view.Prefix + "plugin/plugin.cs", view.Prefix + "none.html", view.Prefix + "../outside.txt", view.Prefix + "%2e%2e/outside.txt", view.Prefix + "..%2Foutside.txt",
                     // What the reading of an address leaves as it is written.
                     view.Prefix + "%2e%2e%2foutside.txt", view.Prefix + "assets%2F..%2F..%2Foutside.txt", view.Prefix + "assets%5c..%5c..%5coutside.txt",
                     view.Prefix + "%ZZ", view.Prefix + "_codealta/other.js", view.Prefix + "_codealta/lib/charts@2/../../outside.txt", view.Prefix + "_codealta/lib/charts/charts.js",
                     // Another token, another origin, no token.
                     $"artifact://{view.Origin}/v/{new string('0', 32)}/index.html", $"artifact://{other.Origin}/v/{view.Token}/index.html", $"artifact://{view.Origin}/index.html",
                     $"artifact://{view.Origin}/v/{view.Token}",
                     // The origin of the view exactly: a port, or a name before it, makes another origin, which is served nothing.
                     $"artifact://{view.Origin}:8080/v/{view.Token}/index.html", $"artifact://user@{view.Origin}/v/{view.Token}/index.html",
                 })
        {
            Assert.AreEqual(404, _views.GetResponse(Request(url, "GET"))!.StatusCode, url);
        }

        foreach (var method in new[] { "POST", "PUT", "DELETE", "OPTIONS" })
        {
            Assert.AreEqual(404, _views.GetResponse(Request(view.UrlOf(string.Empty), method))!.StatusCode, method);
        }
    }

    [TestMethod]
    public void ALibrary_IsTheOneTheArtifactCarries_ElseTheOneOfTheHost()
    {
        Write(_root, "host-vendor/tables@1/tables.js", "// tables of the host");
        var view = _views.Open(_folder, []);

        Assert.AreEqual("// carried", Text(Get(view.Prefix + "_codealta/lib/charts@2/charts.js")));
        // A library the artifact carries is the artifact's whole: a file it lacks is not taken from the host, so that
        // what shows here is what shows once the artifact is packed and opened elsewhere.
        Assert.AreEqual(404, _views.GetResponse(Request(view.Prefix + "_codealta/lib/charts@2/extra.js", "GET"))!.StatusCode);
        var hosted = Get(view.Prefix + "_codealta/lib/tables@1/tables.js");
        Assert.AreEqual(("// tables of the host", "text/javascript; charset=utf-8"), (Text(hosted), hosted.MimeType));
        Assert.IsTrue(hosted.Headers.ContainsKey("Content-Security-Policy"));
        Assert.AreEqual(404, _views.GetResponse(Request(view.Prefix + "_codealta/lib/charts@3/charts.js", "GET"))!.StatusCode);
        // A host without a set gives what the artifact carries, and nothing more.
        var bare = new DesktopArtifactViews(static () => Secret);
        var plain = bare.Open(_folder, []);
        Assert.AreEqual("// carried", Text(bare.GetResponse(Request(plain.Prefix + "_codealta/lib/charts@2/charts.js", "GET"))!));
        Assert.AreEqual(404, bare.GetResponse(Request(plain.Prefix + "_codealta/lib/charts@2/extra.js", "GET"))!.StatusCode);
        // And adds no helper it does not have.
        Assert.AreEqual("<h1>Report</h1>", Text(bare.GetResponse(Request(plain.UrlOf(string.Empty), "GET"))!));
        Assert.AreEqual(404, bare.GetResponse(Request(plain.Prefix + "_codealta/helper.js", "GET"))!.StatusCode);
    }

    [TestMethod]
    public void AClosedView_ServesNothing_AndTheSameCopyOpenedAgainKeepsItsOrigin()
    {
        var view = _views.Open(_folder, []);

        Assert.IsTrue(_views.Close(view.Token));
        Assert.IsFalse(_views.Close(view.Token));
        Assert.AreEqual(404, _views.GetResponse(Request(view.UrlOf(string.Empty), "GET"))!.StatusCode);
        Assert.AreEqual(0, _views.Count);
        var again = _views.Open(_folder, []);
        Assert.AreNotEqual(view.Token, again.Token);
        Assert.AreEqual(view.Origin, again.Origin, "The same copy keeps its origin, and what its page stored.");
        _views.Close(again.Token);

        // Every view of a folder is closed together, and the views of another folder stay.
        var one = _views.Open(_folder, []);
        var two = _views.Open(_folder, [], ofProject: true, shownHash: "h1");
        var elsewhere = _views.Open(Path.Combine(_root, "other"), []);
        Assert.AreEqual((true, "h1"), (two.OfProject, two.ShownHash));
        Assert.AreEqual(2, _views.CloseFolder(_folder));
        Assert.IsTrue(_views.Find(one.Token) is null && _views.Find(two.Token) is null && _views.Find(elsewhere.Token) is not null);
        Assert.AreEqual(0, _views.CloseFolder(_folder));
        _views.Close(elsewhere.Token);

        // More views than the window keeps: the oldest ones are closed.
        var first = _views.Open(_folder, []);
        for (var index = 0; index < DesktopArtifactViews.MaximumViews; index++) _views.Open(_folder, []);
        Assert.AreEqual(DesktopArtifactViews.MaximumViews, _views.Count);
        Assert.IsNull(_views.Find(first.Token));
    }

    [TestMethod]
    public void UnknownFrame_AllowsOpenViewsOnlyInSubframes()
    {
        var view = _views.Open(_folder, []);
        var mcpApps = new DesktopMcpAppViews();
        var mcpView = OpenMcpView(mcpApps);

        // WebKitGTK reports every navigation as main-frame until it receives the response.
        NeoDecisionAction Decide(string url) => DesktopApplication.DecideNavigation(
            new NeoNavigationRequest(new Uri(url), true) { IsMainFrameKnown = false }, _views, mcpApps).Action;

        Assert.AreEqual(NeoDecisionAction.AllowSubframe, Decide(view.UrlOf(string.Empty)));
        Assert.AreEqual(NeoDecisionAction.AllowSubframe, Decide(mcpView.FrameUrl));
        Assert.AreEqual(NeoDecisionAction.Allow, Decide(DesktopApplication.ApplicationDocument.AbsoluteUri));
        Assert.AreEqual(NeoDecisionAction.Cancel, Decide("https://example.com/"));

        _views.Close(view.Token);
        mcpApps.Close(mcpView.Token);
        Assert.AreEqual(NeoDecisionAction.Cancel, Decide(view.UrlOf(string.Empty)));
        Assert.AreEqual(NeoDecisionAction.Cancel, Decide(mcpView.FrameUrl));
    }

    [TestMethod]
    public void AFrame_GoesToTheDocumentsOfAnOpenView_AndTheWindowItselfNeverDoes()
    {
        var view = _views.Open(_folder, []);
        NeoDecisionAction Decide(string url, bool mainFrame = false)
            => DesktopApplication.DecideNavigation(new NeoNavigationRequest(new Uri(url), mainFrame), _views).Action;

        // The first document of the frame, and a link of the page to another document of its artifact.
        Assert.AreEqual(NeoDecisionAction.Allow, Decide(view.UrlOf(string.Empty)));
        Assert.AreEqual(NeoDecisionAction.Allow, Decide(view.UrlOf("pages/two words.html") + "#part"));
        // The window is the application: it does not become an artifact.
        Assert.AreEqual(NeoDecisionAction.Cancel, Decide(view.UrlOf(string.Empty), mainFrame: true));
        // A frame goes nowhere else: another origin, a token that is not open, the web, the application itself.
        foreach (var url in new[]
                 {
                     $"artifact://{new string('a', 32)}/v/{view.Token}/index.html", $"artifact://{view.Origin}/v/{new string('0', 32)}/index.html", $"artifact://{view.Origin}/index.html",
                     $"artifact://user@{view.Origin}/v/{view.Token}/index.html", "https://example.com/", "mcpapp://abc/view/" + new string('0', 32), "file:///etc/hosts",
                     DesktopApplication.ApplicationDocument.AbsoluteUri,
                 })
        {
            Assert.AreEqual(NeoDecisionAction.Cancel, Decide(url), url);
        }

        Assert.AreEqual(NeoDecisionAction.Allow, Decide(DesktopApplication.ApplicationDocument.AbsoluteUri, mainFrame: true), "The window goes to a document of the application as before.");
        // Once the view is closed, nothing of it is a place to go.
        _views.Close(view.Token);
        Assert.AreEqual(NeoDecisionAction.Cancel, Decide(view.UrlOf(string.Empty)));
        // Without views, the window decides as it did.
        Assert.AreEqual(NeoDecisionAction.Cancel, DesktopApplication.DecideNavigation(new NeoNavigationRequest(new Uri(view.UrlOf(string.Empty)), false)).Action);

        // An open MCP App view is also allowed in a frame, and refused once closed or on the main frame.
        var mcpApps = new DesktopMcpAppViews();
        var mcpView = OpenMcpView(mcpApps);
        Assert.AreEqual(NeoDecisionAction.Allow, DesktopApplication.DecideNavigation(new NeoNavigationRequest(new Uri(mcpView.FrameUrl), false), _views, mcpApps).Action);
        Assert.AreEqual(NeoDecisionAction.Cancel, DesktopApplication.DecideNavigation(new NeoNavigationRequest(new Uri(mcpView.FrameUrl), true), _views, mcpApps).Action);
        mcpApps.Close(mcpView.Token);
        Assert.AreEqual(NeoDecisionAction.Cancel, DesktopApplication.DecideNavigation(new NeoNavigationRequest(new Uri(mcpView.FrameUrl), false), _views, mcpApps).Action);
    }

    private static DesktopMcpAppView OpenMcpView(DesktopMcpAppViews mcpApps)
        => mcpApps.Open("session-1", "demo", "tool", null,
            new CodeAlta.Plugin.Mcp.McpAppView("<html></html>", new CodeAlta.Plugin.Mcp.McpAppResourceMeta(), null));

    private NeoResourceResponse Get(string url)
    {
        var response = _views.GetResponse(Request(url, "GET"))!;
        Assert.AreEqual(200, response.StatusCode, url);
        return response;
    }

    private static NeoResourceRequest Request(string url, string method, NeoResourceKind kind = NeoResourceKind.Document, string? accept = null)
        => new(new Uri(url), method, accept is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["Accept"] = accept }, null, kind, false, ReadOnlyMemory<byte>.Empty);

    private static string Text(NeoResourceResponse response) => Encoding.UTF8.GetString(response.Bytes.Span);

    private static void Write(string folder, string path, string content)
    {
        var full = Path.Combine(folder, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }
}
