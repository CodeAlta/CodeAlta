using System.Text;
using CodeAlta.Artifacts;

namespace CodeAlta.Tests.Artifacts;

/// <summary>What a web browser gets of a plain document of a project, whatever brought its request (an artifact: <see cref="ArtifactBrowserServerTests"/>).</summary>
[TestClass]
public sealed class ArtifactBrowserPagesTests
{
    private const string Origin = "http://127.0.0.1:5173";
    private const string View = "/a/0123456789abcdef0123456789abcdef/";
    private string _root = null!;
    private string _folder = null!;

    [TestInitialize]
    public void CreateDocument()
    {
        _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-browser-pages-" + Guid.NewGuid().ToString("N"))).FullName;
        _folder = Path.Combine(_root, "mockups");
        Write(_folder, "home.html", "<link rel=\"stylesheet\" href=\"css/site.css\"><h1>Home</h1>");
        Write(_folder, "css/site.css", "h1 { color: red }");
        Write(_folder, ".env", "KEY=secret");
        Write(_folder, "report/artifact.json", """{ "schemaVersion": 1, "id": "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", "type": "page" }""");
        Write(_folder, "report/index.html", "<h1>An artifact</h1>");
        Write(_root, "outside.txt", "outside");
    }

    [TestCleanup]
    public void DeleteDocument() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public void APlainDocument_IsFramedAsAnArtifactIs_WithTheFilesOfItsFolderAPageMayLoad()
    {
        var wrapper = Ask("");
        Assert.AreEqual((200, "text/html; charset=utf-8"), (wrapper.Status, wrapper.ContentType));
        StringAssert.Contains(Encoding.UTF8.GetString(wrapper.Body!), "<iframe src=\"page/home.html\" title=\"home.html\" sandbox=\"allow-scripts allow-forms\"");
        Assert.AreEqual($"default-src 'none'; frame-src {Origin}{View}page/; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'",
            Header(wrapper, "Content-Security-Policy"));

        var page = Ask("page/home.html");
        Assert.AreEqual((200, "text/html; charset=utf-8"), (page.Status, page.ContentType));
        StringAssert.EndsWith(Header(page, "Content-Security-Policy")!, "; sandbox allow-scripts allow-forms");
        var style = Ask("page/css/site.css", origin: "null");
        Assert.AreEqual((200, "text/css; charset=utf-8", "h1 { color: red }", "null"),
            (style.Status, style.ContentType, Encoding.UTF8.GetString(style.Body!), Header(style, "Access-Control-Allow-Origin")));

        // A question about a file reads none of it, and says its length.
        var head = ArtifactBrowserPages.Answer(_folder, "home.html", null, Origin, View, new(Head: true, "page/css/site.css", null, null));
        Assert.AreEqual((200, null, 17L), (head.Status, head.Body, head.Length));
    }

    [TestMethod]
    public void APlainDocument_GivesNothingKeptFromPages_NothingOutsideItsFolder_AndNothingToAPageOfASite()
    {
        Assert.AreEqual(404, Ask("page/.env").Status, "a file whose name starts with a dot");
        Assert.AreEqual(404, Ask("page/../outside.txt").Status, "a path that climbs");
        Assert.AreEqual(404, Ask("page/%2e%2e/outside.txt").Status, "a path that climbs, encoded");
        Assert.AreEqual(404, Ask("page/report/index.html").Status, "an artifact below is shown by its own view only");
        Assert.AreEqual(404, Ask("page/none.css").Status);
        Assert.AreEqual(404, Ask("home.html").Status, "the files are below page/");
        Assert.AreEqual(403, Ask("page/css/site.css", origin: "https://site.example").Status);
        // A document that is not there frames nothing.
        Assert.AreEqual(404, ArtifactBrowserPages.Answer(_folder, "none.html", null, Origin, View, new(false, "", null, null)).Status);
    }

    private ArtifactPageAnswer Ask(string path, string? origin = null) => ArtifactBrowserPages.Answer(_folder, "home.html", null, Origin, View, new(false, path, "text/html", origin));

    private static string? Header(ArtifactPageAnswer answer, string name)
        => answer.Headers.FirstOrDefault(header => header.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

    private static void Write(string folder, string path, string content)
    {
        var full = Path.Combine(folder, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }
}
