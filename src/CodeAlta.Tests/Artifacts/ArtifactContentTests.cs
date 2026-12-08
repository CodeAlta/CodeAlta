using CodeAlta.Artifacts;

namespace CodeAlta.Tests.Artifacts;

/// <summary>What the page of an artifact may load of its folder, whoever serves it.</summary>
[TestClass]
public sealed class ArtifactContentTests
{
    private string _root = null!;
    private string _folder = null!;

    [TestInitialize]
    public void CreateArtifact()
    {
        _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-artifact-content-" + Guid.NewGuid().ToString("N"))).FullName;
        _folder = Path.Combine(_root, "report");
        Write("artifact.json", """{ "schemaVersion": 1, "id": "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", "type": "page", "card": { "title": "Report" } }""");
        Write("index.html", "<h1>Report</h1>");
        Write("assets/style.css", "h1 { color: red }");
        Write("assets/chart.svg", "<svg/>");
        Write("pages/index.html", "<h1>Pages</h1>");
        Write("data/values.bin", "1");
    }

    [TestCleanup]
    public void DeleteArtifact() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public void APage_LoadsTheFilesOfItsArtifact_EachWithItsType()
    {
        var index = ArtifactContent.Resolve(_folder, string.Empty)!;
        Assert.AreEqual(("index.html", Path.Combine(_folder, "index.html"), "text/html; charset=utf-8", true), (index.Path, index.FullPath, index.ContentType, index.IsDocument));
        Assert.AreEqual(index, ArtifactContent.Resolve(_folder, "index.html"));
        // A folder is its index document, with or without the slash.
        Assert.AreEqual("pages/index.html", ArtifactContent.Resolve(_folder, "pages/")!.Path);
        Assert.AreEqual("pages/index.html", ArtifactContent.Resolve(_folder, "pages")!.Path);
        Assert.AreEqual(("text/css; charset=utf-8", false), (ArtifactContent.Resolve(_folder, "assets/style.css")!.ContentType, ArtifactContent.Resolve(_folder, "assets/style.css")!.IsDocument));
        Assert.AreEqual("image/svg+xml", ArtifactContent.Resolve(_folder, "assets/chart.svg")!.ContentType);
        Assert.AreEqual("application/octet-stream", ArtifactContent.Resolve(_folder, "data/values.bin")!.ContentType);
        Assert.IsNull(ArtifactContent.Resolve(Path.Combine(_folder, "pages"), "index.html", plain: true), "A nested artifact page is not a standalone document.");
        // The manifest is a file of the artifact a page may read: its card says nothing a page does not show.
        Assert.AreEqual("application/json; charset=utf-8", ArtifactContent.Resolve(_folder, "artifact.json")!.ContentType);
        // Materialized pinned inputs under inputs/ are served to the page (while plugin/, review/, .source.json remain blocked).
        Write("inputs/theme/tokens.css", ":root { --ds-color-accent: #2d72d2; }");
        Write("inputs/theme/fonts/inter.woff2", "woff2");
        Assert.AreEqual("text/css; charset=utf-8", ArtifactContent.Resolve(_folder, "inputs/theme/tokens.css")!.ContentType);
        Assert.AreEqual("font/woff2", ArtifactContent.Resolve(_folder, "inputs/theme/fonts/inter.woff2")!.ContentType);
        Assert.IsNull(ArtifactContent.Resolve(_folder, "none.html"));
        Assert.IsNull(ArtifactContent.Resolve(_folder, "assets/"), "A folder without an index document is no document.");
    }

    [TestMethod]
    public void APage_NeverLoadsTheCode_TheReview_WhatTheHostKeeps_OrWhatAnArtifactMayNotCarry()
    {
        Write("plugin/plugin.cs", "// code");
        Write("review/comments.jsonl", "{}");
        Write(".source.json", "{}");
        Write(".env", "TOKEN=1");
        Write("keys/server.pem", "-----BEGIN PRIVATE KEY-----");
        Write("AGENTS.md", "Do this.");
        Write("_codealta/helper.js", "// not the host's");
        File.WriteAllText(Path.Combine(_root, "outside.txt"), "outside");

        foreach (var path in new[]
                 {
                     "plugin/plugin.cs", "plugin", "plugin/", "PLUGIN/plugin.cs", "review/comments.jsonl", "review", ".source.json", ".env", "keys/server.pem", "AGENTS.md",
                     "_codealta/helper.js", "../outside.txt", "assets/../../outside.txt", "/index.html", "assets//style.css", "assets/./style.css", "C:/Windows/win.ini",
                 })
        {
            Assert.IsNull(ArtifactContent.Resolve(_folder, path), path);
        }

        // The review is where the manifest says it is: that folder is not served, and `review` is then a folder like another.
        Write("artifact.json", """{ "schemaVersion": 1, "id": "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", "type": "page", "card": { "title": "Report" }, "review": { "path": "notes" } }""");
        Write("notes/comments.jsonl", "{}");
        Assert.IsNull(ArtifactContent.Resolve(_folder, "notes/comments.jsonl"));
        Assert.IsNotNull(ArtifactContent.Resolve(_folder, "review/comments.jsonl"));
    }

    [TestMethod]
    public void AFileReachedThroughALinkThatLeavesTheArtifact_IsNotServed()
    {
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "secret.html"), "outside");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_folder, "linked"), outside);
            File.CreateSymbolicLink(Path.Combine(_folder, "linked.html"), Path.Combine(outside, "secret.html"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive("This system does not let the test create a link.");
        }

        Assert.IsNull(ArtifactContent.Resolve(_folder, "linked/secret.html"));
        Assert.IsNull(ArtifactContent.Resolve(_folder, "linked.html"));
    }

    [TestMethod]
    public void ALinkInsideTheArtifact_IsNoOtherNameForItsCodeOrItsReview()
    {
        Write("plugin/plugin.cs", "// code");
        Write("review/comments.jsonl", "{}");
        try
        {
            // Names a page may ask for, which lead to what it may not load.
            Directory.CreateSymbolicLink(Path.Combine(_folder, "public"), Path.Combine(_folder, "plugin"));
            File.CreateSymbolicLink(Path.Combine(_folder, "assets", "code.txt"), Path.Combine(_folder, "plugin", "plugin.cs"));
            Directory.CreateSymbolicLink(Path.Combine(_folder, "notes"), Path.Combine(_folder, "review"));
            // And one that leads to a file a page may load: a link all the same.
            File.CreateSymbolicLink(Path.Combine(_folder, "home.html"), Path.Combine(_folder, "index.html"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive("This system does not let the test create a link.");
        }

        foreach (var path in new[] { "public/plugin.cs", "public", "assets/code.txt", "notes/comments.jsonl", "home.html" }) Assert.IsNull(ArtifactContent.Resolve(_folder, path), path);
        Assert.IsNotNull(ArtifactContent.Resolve(_folder, "index.html"));
    }

    [TestMethod]
    public void TheFolderOfAPlainDocument_ServesItsFilesWithoutAManifest_ButWhatIsKeptFromPages()
    {
        File.Delete(Path.Combine(_folder, "artifact.json"));
        Write("plugin/app.js", "1");
        Write("review/notes.html", "<p>Notes</p>");
        Write(".env", "KEY=1");
        Assert.IsNull(ArtifactContent.Resolve(_folder, "index.html"), "As an artifact, a folder without a manifest serves nothing.");

        // No manifest gives a folder a meaning: what an artifact keeps for its code and its review is a folder like another.
        foreach (var path in new[] { "index.html", "", "pages/", "assets/style.css", "plugin/app.js", "review/notes.html" })
            Assert.IsNotNull(ArtifactContent.Resolve(_folder, path, plain: true), path);
        Assert.IsTrue(ArtifactContent.Resolve(_folder, "pages", plain: true)!.IsDocument);
        // An artifact below the folder is its own: nothing of it is a file of the plain document.
        Write("nested/artifact.json", "{}");
        Write("nested/index.html", "<h1>Nested</h1>");
        Write("nested/pages/more.html", "<h1>More</h1>");
        foreach (var path in new[] { "nested/", "nested/index.html", "nested/artifact.json", "nested/pages/more.html" })
            Assert.IsNull(ArtifactContent.Resolve(_folder, path, plain: true), path);
        // What no page is given stays so: a file of secrets, a path that leaves the folder, a file that is not there.
        foreach (var path in new[] { ".env", "../report/index.html", "/etc/hosts", "none.html" })
            Assert.IsNull(ArtifactContent.Resolve(_folder, path, plain: true), path);
    }

    [TestMethod]
    public void AFileIsReadAsItWasFound_AndNotOnceItBecameALink_AndAnArtifactWithoutAManifestServesNothing()
    {
        var style = ArtifactContent.Resolve(_folder, "assets/style.css")!;
        Assert.AreEqual("h1 { color: red }", System.Text.Encoding.UTF8.GetString(ArtifactContent.Read(_folder, style)!));

        Assert.IsNull(ArtifactContent.Read(_folder, style, Path.Combine(_root, "another-folder")), "A remote preview is pinned to the folder that was published.");

        // Between the moment a file is found and the moment it is read, its folder becomes a link to another place.
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "style.css"), "outside");
        Directory.Move(Path.Combine(_folder, "assets"), Path.Combine(_root, "assets-moved"));
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_folder, "assets"), outside);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Assert.Inconclusive("This system does not let the test create a link.");
        }

        Assert.IsNull(ArtifactContent.Read(_folder, style), "What is read is not what was found.");
        // A file that is gone is not read either.
        Assert.IsNull(ArtifactContent.Read(_folder, new ArtifactServedFile("none.css", Path.Combine(_folder, "none.css"), "text/css", false)));

        // The manifest says where the review is: while it cannot be read (it is being saved, or is gone), nothing is served.
        Write("notes/comments.jsonl", "{}");
        File.WriteAllText(Path.Combine(_folder, "artifact.json"), "{ \"schemaVersion\": 1, \"review\": { \"path\": \"not");
        Assert.IsNull(ArtifactContent.Resolve(_folder, "index.html"));
        Assert.IsNull(ArtifactContent.Resolve(_folder, "notes/comments.jsonl"));
        File.Delete(Path.Combine(_folder, "artifact.json"));
        Assert.IsNull(ArtifactContent.Resolve(_folder, "index.html"));
    }

    [TestMethod]
    public void WindowsShortNamesOfHiddenOrForbiddenFiles_AreNotServed()
    {
        if (!OperatingSystem.IsWindows()) return;
        Write(".source.json", """{"kind":"store"}""");
        Write(".env", "SECRET=1");
        Write("AGENTS.override.md", "Do not read.");
        var names = new[] { ".source.json", ".env", "AGENTS.override.md" };
        var probed = 0;
        foreach (var name in names)
        {
            var full = Path.Combine(_folder, name);
            var shortPath = GetShortPathName(full);
            if (shortPath is null) continue;
            var shortName = Path.GetFileName(shortPath);
            if (!shortName.Contains('~')) continue;
            probed++;
            Assert.IsNull(ArtifactContent.Resolve(_folder, shortName), $"{name} via short name {shortName} must not be served.");
            Assert.IsNull(ArtifactContent.Resolve(_folder, shortName, plain: true), $"{name} via short name {shortName} must not be served in plain mode.");
        }

        if (probed == 0) Assert.Inconclusive("8.3 short names are disabled on the temporary volume.");
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", ExactSpelling = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint GetShortPathNameW(string lpszLongPath, char[] lpszShortPath, uint cchBuffer);

    private static string? GetShortPathName(string path)
    {
        var buffer = new char[1024];
        var length = GetShortPathNameW(path, buffer, (uint)buffer.Length);
        return length is > 0 and < 1024 ? new string(buffer, 0, (int)length) : null;
    }

    private void Write(string path, string content)
    {
        var full = Path.Combine(_folder, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }
}
