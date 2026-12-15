using System.Net;
using CodeAlta.Artifacts;

namespace CodeAlta.Tests.Artifacts;

/// <summary>What a web browser of this computer gets of an artifact shown outside the window.</summary>
[TestClass]
public sealed class ArtifactBrowserServerTests
{
    private string _root = null!;
    private string _folder = null!;

    [TestInitialize]
    public void CreateArtifact()
    {
        _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-artifact-browser-" + Guid.NewGuid().ToString("N"))).FullName;
        _folder = Path.Combine(_root, "report");
        Write(_folder, "artifact.json", """{ "schemaVersion": 1, "id": "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", "type": "page", "entry": "pages/start page.html", "card": { "title": "Q4 <report> & more" } }""");
        Write(_folder, "pages/start page.html", "<h1>Start</h1>");
        Write(_folder, "assets/data.json", "{ \"value\": 1 }");
        Write(_folder, "plugin/plugin.cs", "// code");
        Write(_folder, "review/comments.jsonl", "{}");
        Write(_folder, "vendor/charts@2/charts.js", "// carried");
        Write(_root, "host-libraries/charts@2/extra.js", "// of the host");
        Write(_root, "host-libraries/tables@1/tables.js", "// tables of the host");
        Write(_root, "outside.txt", "outside");
    }

    [TestCleanup]
    public void DeleteArtifact() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public async Task TheBrowserGetsAPageOfCodeAlta_WhoseOnlyContentIsASandboxedFrameOnTheArtifact()
    {
        await using var server = new ArtifactBrowserServer(Path.Combine(_root, "host-libraries"));
        using var client = new HttpClient();

        var address = server.Show(_folder);

        Assert.AreEqual(("http", "127.0.0.1"), (address.Scheme, address.Host));
        using var wrapper = await client.GetAsync(address);
        var html = await wrapper.Content.ReadAsStringAsync();
        // The frame may run scripts and submit forms, and has no origin of the server: no storage and no cookie of it.
        StringAssert.Contains(html, "<iframe src=\"page/pages/start%20page.html\" title=\"Q4 &lt;report&gt; &amp; more\" sandbox=\"allow-scripts allow-forms\" allow=\"\" referrerpolicy=\"no-referrer\">");
        Assert.IsFalse(html.Contains("allow-same-origin", StringComparison.Ordinal) || html.Contains("<script", StringComparison.Ordinal));
        // The frame shows the documents of this artifact only: not this page again, and not another artifact of the server.
        Assert.AreEqual($"default-src 'none'; frame-src {address.AbsoluteUri}page/; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'", Header(wrapper, "Content-Security-Policy"));
        Assert.AreEqual("no-store", Header(wrapper, "Cache-Control"));

        // The files of the artifact, under the policy of a page, framed by this server only, readable by the page that has no origin.
        using var page = await client.GetAsync(new Uri(address, "page/pages/start%20page.html"));
        Assert.AreEqual((HttpStatusCode.OK, "text/html; charset=utf-8", "<h1>Start</h1>"), (page.StatusCode, page.Content.Headers.ContentType?.ToString(), await page.Content.ReadAsStringAsync()));
        var policy = Header(page, "Content-Security-Policy")!;
        StringAssert.Contains(policy, $"frame-ancestors {address.GetLeftPart(UriPartial.Authority)};");
        StringAssert.Contains(policy, "connect-src 'self';");
        // Sandboxed by its own headers too: opened by its address, without the page of CodeAlta around it, it has no origin either.
        StringAssert.EndsWith(policy, "; sandbox allow-scripts allow-forms");
        Assert.AreEqual((null, null, "nosniff"), (Header(page, "Access-Control-Allow-Origin"), Header(page, "Cross-Origin-Resource-Policy"), Header(page, "X-Content-Type-Options")));
        // A script of the page, which has no origin, reads the files of its artifact; a page of a site does not.
        using (var ownRead = new HttpRequestMessage(HttpMethod.Get, new Uri(address, "page/assets/data.json")) { Headers = { { "Origin", "null" } } })
        using (var reply = await client.SendAsync(ownRead)) Assert.AreEqual(("null", "Origin"), (Header(reply, "Access-Control-Allow-Origin"), Header(reply, "Vary")));
        using (var foreignRead = new HttpRequestMessage(HttpMethod.Get, new Uri(address, "page/assets/data.json")) { Headers = { { "Origin", "https://elsewhere.example" } } })
        using (var reply = await client.SendAsync(foreignRead)) Assert.AreEqual((HttpStatusCode.Forbidden, null, 0L), (reply.StatusCode, Header(reply, "Access-Control-Allow-Origin"), reply.Content.Headers.ContentLength ?? 0));
        Assert.AreEqual("{ \"value\": 1 }", await client.GetStringAsync(new Uri(address, "page/assets/data.json")));
        Assert.AreEqual("// carried", await client.GetStringAsync(new Uri(address, "page/_codealta/lib/charts@2/charts.js")));
        // A library the artifact carries is served from the artifact alone; one it does not carry, from the host.
        using (var lacking = await client.GetAsync(new Uri(address, "page/_codealta/lib/charts@2/extra.js"))) Assert.AreEqual(HttpStatusCode.NotFound, lacking.StatusCode);
        Assert.AreEqual("// tables of the host", await client.GetStringAsync(new Uri(address, "page/_codealta/lib/tables@1/tables.js")));
        Assert.AreEqual("// of the host", await client.GetStringAsync(new Uri(address, "page/_codealta/host/charts@2/extra.js")));
        using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, new Uri(address, "page/assets/data.json")));
        Assert.AreEqual((HttpStatusCode.OK, 14L), (head.StatusCode, head.Content.Headers.ContentLength));
    }

    [TestMethod]
    public async Task AMarkdownFile_IsShownAsAPageToTheBrowserThatGoesToIt_AndReadAsTextByThePage()
    {
        Write(_folder, "docs/notes.md", "# Notes\n\n<b>bold</b>\n");
        await using var server = new ArtifactBrowserServer(Path.Combine(_root, "host-libraries"));
        using var client = new HttpClient();
        var address = new Uri(server.Show(_folder), "page/docs/notes.md");

        using var going = new HttpRequestMessage(HttpMethod.Get, address) { Headers = { { "Accept", "text/html,application/xhtml+xml,*/*;q=0.8" } } };
        using var shown = await client.SendAsync(going);
        var page = await shown.Content.ReadAsStringAsync();
        Assert.AreEqual((HttpStatusCode.OK, "text/html; charset=utf-8"), (shown.StatusCode, shown.Content.Headers.ContentType?.ToString()));
        StringAssert.Contains(page, "<pre id=\"source\">\n# Notes\n\n&lt;b&gt;bold&lt;/b&gt;\n</pre>");
        // The libraries of the host, under the address of this view: the page has no bridge, and no helper.
        StringAssert.Contains(page, $"<script src=\"{address.AbsolutePath[..^"docs/notes.md".Length]}_codealta/host/markdown-it@15/markdown-it.min.js\"></script>");
        Assert.IsFalse(page.Contains("helper.js", StringComparison.Ordinal));
        StringAssert.EndsWith(Header(shown, "Content-Security-Policy")!, "; sandbox allow-scripts allow-forms");

        using var read = await client.GetAsync(address);
        Assert.AreEqual(("text/markdown; charset=utf-8", "# Notes\n\n<b>bold</b>\n"), (read.Content.Headers.ContentType?.ToString(), await read.Content.ReadAsStringAsync()));
        // A question about the file says what going to it would give, and makes no page to say it.
        using var asked = new HttpRequestMessage(HttpMethod.Head, address) { Headers = { { "Accept", "text/html" } } };
        using var told = await client.SendAsync(asked);
        Assert.AreEqual((HttpStatusCode.OK, "text/html; charset=utf-8"), (told.StatusCode, told.Content.Headers.ContentType?.ToString()));
        // A text too large to be a page is given as the text it is.
        File.WriteAllText(Path.Combine(_folder, "docs", "long.md"), new string('#', ArtifactMarkdownPage.MaximumBytes + 1));
        using var large = new HttpRequestMessage(HttpMethod.Head, new Uri(address, "long.md")) { Headers = { { "Accept", "text/html" } } };
        using var plain = await client.SendAsync(large);
        Assert.AreEqual(("text/markdown; charset=utf-8", (long)ArtifactMarkdownPage.MaximumBytes + 1), (plain.Content.Headers.ContentType?.ToString(), plain.Content.Headers.ContentLength));
    }

    [TestMethod]
    public async Task OfAnotherMachine_ThisServerTakesTheFilesOnly_ThePageAroundThemAndEveryHeaderAreItsOwn()
    {
        await using var server = new ArtifactBrowserServer(Path.Combine(_root, "host-libraries"));
        using var client = new HttpClient();
        var asked = new List<(bool Head, string Path, string? Accept, string ViewPath)>();
        var address = server.Show((head, path, accept, viewPath, cancellationToken) =>
        {
            asked.Add((head, path, accept, viewPath));
            return path switch
            {
                "slow.html" => Task.FromCanceled<ArtifactPageFile>(new CancellationToken(canceled: true)),
                "none.html" => Task.FromResult(ArtifactPageFile.Of(404)),
                // A library the artifact carries is on the machine; the machine has no set of a host.
                "_codealta/lib/charts@2/charts.js" => Task.FromResult(new ArtifactPageFile(200, "text/javascript; charset=utf-8", "// carried"u8.ToArray(), 10)),
                _ when path.StartsWith("_codealta/", StringComparison.Ordinal) => Task.FromResult(ArtifactPageFile.Of(404)),
                "odd.html" => Task.FromResult(ArtifactPageFile.Of(302)),
                _ => Task.FromResult(new ArtifactPageFile(200, "text/html; charset=utf-8", head ? null : "<p>remote</p>"u8.ToArray(), 13)),
            };
        }, new ArtifactPageEntry("pages/start page.html", "Remote <page>"));

        // The page around the frame is made here, from the document and the name the machine gave: the machine is not asked.
        using (var wrapper = await client.GetAsync(address))
        {
            StringAssert.Contains(await wrapper.Content.ReadAsStringAsync(),
                "<iframe src=\"page/pages/start%20page.html\" title=\"Remote &lt;page&gt;\" sandbox=\"allow-scripts allow-forms\" allow=\"\" referrerpolicy=\"no-referrer\">");
            Assert.AreEqual($"default-src 'none'; frame-src {address.AbsoluteUri}page/; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'", Header(wrapper, "Content-Security-Policy"));
            Assert.AreEqual(0, asked.Count);
        }

        // A file is asked of the machine by its path below the page, and served under the headers of a page of an artifact of this computer.
        using var page = await client.GetAsync(new Uri(address, "page/pages/start%20page.html?x=1"));
        Assert.AreEqual((HttpStatusCode.OK, "text/html; charset=utf-8", "<p>remote</p>"), (page.StatusCode, page.Content.Headers.ContentType?.ToString(), await page.Content.ReadAsStringAsync()));
        Assert.AreEqual((false, "pages/start%20page.html", (string?)null, address.AbsolutePath), asked.Single());
        var policy = Header(page, "Content-Security-Policy")!;
        StringAssert.Contains(policy, $"frame-ancestors {address.GetLeftPart(UriPartial.Authority)};");
        StringAssert.Contains(policy, "connect-src 'self';");
        StringAssert.EndsWith(policy, "; sandbox allow-scripts allow-forms");
        Assert.AreEqual((null, "no-store", "nosniff"), (Header(page, "Access-Control-Allow-Origin"), Header(page, "Cache-Control"), Header(page, "X-Content-Type-Options")));

        using (var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, new Uri(address, "page/a.html"))))
            Assert.AreEqual((HttpStatusCode.OK, 13L, true), (head.StatusCode, head.Content.Headers.ContentLength, asked[^1].Head));
        // What this server refuses is not asked of the machine: another method, another name of this computer, a page of a site, what is not below the page.
        using (var posted = await client.PostAsync(address, new StringContent("x"))) Assert.AreEqual(HttpStatusCode.MethodNotAllowed, posted.StatusCode);
        // Use a separate client so the synthetic Host override does not share the loopback keep-alive pool: on Linux,
        // managed HttpListener rejects an unmatched Host with 400 and can emit an empty 200 if that socket is reused.
        using (var namedClient = new HttpClient())
        using (var named = new HttpRequestMessage(HttpMethod.Get, address) { Headers = { Host = "localhost:" + address.Port } })
        using (var reply = await namedClient.SendAsync(named)) Assert.AreNotEqual(HttpStatusCode.OK, reply.StatusCode);
        using (var site = new HttpRequestMessage(HttpMethod.Get, new Uri(address, "page/a.html")) { Headers = { { "Origin", "https://site.example" } } })
        using (var reply = await client.SendAsync(site)) Assert.AreEqual(HttpStatusCode.Forbidden, reply.StatusCode);
        using (var beside = await client.GetAsync(new Uri(address, "other.html"))) Assert.AreEqual(HttpStatusCode.NotFound, beside.StatusCode);
        Assert.AreEqual(2, asked.Count);
        // What the machine says of a file it does not give is a status of this server; one it should not say is its failure.
        using (var none = await client.GetAsync(new Uri(address, "page/none.html"))) Assert.AreEqual(HttpStatusCode.NotFound, none.StatusCode);
        using (var odd = await client.GetAsync(new Uri(address, "page/odd.html"))) Assert.AreEqual(HttpStatusCode.BadGateway, odd.StatusCode);
        // A machine that does not answer in time is a status, not a page that loads forever.
        using (var slow = await client.GetAsync(new Uri(address, "page/slow.html"))) Assert.AreEqual(HttpStatusCode.GatewayTimeout, slow.StatusCode);

        // The libraries of the host are those of this computer, and the machine is not asked for them: what shows a Markdown file comes from here.
        var before = asked.Count;
        Assert.AreEqual("// tables of the host", await client.GetStringAsync(new Uri(address, "page/_codealta/host/tables@1/tables.js")));
        using (var missing = await client.GetAsync(new Uri(address, "page/_codealta/host/none@1/none.js"))) Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
        using (var climbing = await client.GetAsync(new Uri(address, "page/_codealta/host/tables@1/..%2F..%2F..%2Foutside.txt"))) Assert.AreEqual(HttpStatusCode.NotFound, climbing.StatusCode);
        Assert.AreEqual(before, asked.Count);
        // A library a page asks its host for: the one its artifact carries, on the machine, else the one of this computer.
        Assert.AreEqual("// carried", await client.GetStringAsync(new Uri(address, "page/_codealta/lib/charts@2/charts.js")));
        Assert.AreEqual("// tables of the host", await client.GetStringAsync(new Uri(address, "page/_codealta/lib/tables@1/tables.js")));
        Assert.AreEqual(before + 2, asked.Count);
    }

    [TestMethod]
    public async Task TheBrowserGetsNothingElse_AndNothingOnceAViewIsClosed()
    {
        await using var server = new ArtifactBrowserServer();
        using var client = new HttpClient();
        var address = server.Show(_folder);
        var other = server.Show(Path.Combine(_root, "none"));
        var root = address.GetLeftPart(UriPartial.Authority);

        foreach (var path in new[]
                 {
                     "page/plugin/plugin.cs", "page/review/comments.jsonl", "page/none.html", "page/%2e%2e/outside.txt", "page/..%2F..%2Foutside.txt", "page/_codealta/helper.js",
                     // What the reading of an address leaves as it is written.
                     "page/%2e%2e%2foutside.txt", "page/assets%2F..%2F..%2Foutside.txt", "page/assets%5c..%5c..%5coutside.txt",
                     "page/_codealta/lib/charts@2/extra.js", "other", "pages/start%20page.html",
                 })
        {
            using var reply = await client.GetAsync(new Uri(address, path));
            Assert.AreEqual(HttpStatusCode.NotFound, reply.StatusCode, path);
        }

        foreach (var url in new[] { root + "/", root + "/a/", root + "/a/" + new string('0', 32) + "/", other.AbsoluteUri + "page/index.html", other.AbsoluteUri })
        {
            using var reply = await client.GetAsync(url);
            Assert.AreNotEqual(HttpStatusCode.OK, reply.StatusCode, url);
        }

        using (var posted = await client.PostAsync(address, new StringContent("x"))) Assert.AreEqual(HttpStatusCode.MethodNotAllowed, posted.StatusCode);
        // A page elsewhere that reaches this server under another name is not answered.
        // Use a separate client so the synthetic Host override does not share the loopback keep-alive pool: on Linux,
        // managed HttpListener rejects an unmatched Host with 400 and can emit an empty 200 if that socket is reused.
        using (var namedClient = new HttpClient())
        using (var named = new HttpRequestMessage(HttpMethod.Get, address) { Headers = { Host = "localhost:" + address.Port } })
        using (var reply = await namedClient.SendAsync(named)) Assert.AreNotEqual(HttpStatusCode.OK, reply.StatusCode);

        // An artifact whose manifest does not read, or names a first document a page may not load, has no page to frame.
        foreach (var (name, manifest) in new[] { ("unreadable", "{ not json"), ("outside", Manifest("../outside.txt")), ("code", Manifest("plugin/plugin.cs")), ("none", Manifest("none.html")) })
        {
            Write(Path.Combine(_root, name), "artifact.json", manifest);
            Write(Path.Combine(_root, name), "plugin/plugin.cs", "// code");
            using var reply = await client.GetAsync(server.Show(Path.Combine(_root, name)));
            Assert.AreEqual((HttpStatusCode.NotFound, 0L), (reply.StatusCode, reply.Content.Headers.ContentLength ?? 0), name);
        }

        Assert.IsTrue(server.Close(address));
        Assert.IsFalse(server.Close(address));
        using (var closed = await client.GetAsync(address)) Assert.AreEqual(HttpStatusCode.NotFound, closed.StatusCode);
        // More views than the server keeps: the oldest ones are forgotten.
        var first = server.Show(_folder);
        for (var index = 0; index < ArtifactBrowserServer.MaximumViews; index++) server.Show(_folder);
        Assert.AreEqual(ArtifactBrowserServer.MaximumViews, server.Count);
        using (var forgotten = await client.GetAsync(first)) Assert.AreEqual(HttpStatusCode.NotFound, forgotten.StatusCode);

        await server.DisposeAsync();
        Assert.ThrowsExactly<ObjectDisposedException>(() => server.Show(_folder));
        await Assert.ThrowsAsync<HttpRequestException>(async () => await client.GetAsync(address));
    }

    private static string Manifest(string entry)
        => $$"""{ "schemaVersion": 1, "id": "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", "type": "page", "entry": "{{entry}}" }""";

    private static string? Header(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values) ? string.Join(", ", values) : null;

    private static void Write(string folder, string path, string content)
    {
        var full = Path.Combine(folder, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }
}
