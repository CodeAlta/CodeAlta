using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using CodeAlta.Artifacts;
using CodeAlta.Artifacts.Export;
using CodeAlta.Plugin.Artifacts;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests.Artifacts;

/// <summary>The export of a page as one HTML file: what is written into it, what it can reach, and what is said to be left out.</summary>
[TestClass]
public sealed class SingleHtmlExportTests
{
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");
    private static readonly string PngData = "data:image/png;base64," + Convert.ToBase64String(Png);

    [TestMethod]
    public async Task APage_IsWrittenAsOneFile_WithItsStyleSheets_ItsScripts_ItsImagesAndItsFonts_EachAsData()
    {
        using var temp = TestTempDirectory.Create();
        const string script = "document.title = 'ran'; const end = '</script><img src=x onerror=alert(1)>'; // </SCRIPT>";
        var folder = Artifact(temp.Path, new()
        {
            ["index.html"] = """
                <!doctype html><html lang="en"><head><meta charset="iso-8859-1"><title>Q4 — résultats</title>
                <link rel="stylesheet" href="css/app.css" media="screen" integrity="sha256-abc" crossorigin="anonymous" title="Main"><link rel="icon" href="img/dot.png">
                <link rel="preload" href="js/app.js" as="script">
                <style>h1 { background: url(img/dot.png); }</style></head>
                <body><h1 style="background-image: url('img/dot.png')">Résultats</h1>
                <img src="img/dot.png" alt="dot"><img srcset="img/dot.png 1x, img/dot.png 2x" alt="set">
                <svg><image href="img/sprite.svg#mark"></image></svg>
                <script src="js/app.js" defer></script><script>window.inline = 1;</script>
                <script src="_codealta/lib/charts@6/charts.min.js"></script><script src="/_codealta/lib/absent@1/absent.js"></script></body></html>
                """,
            // A sheet that imports another one with what says when it applies, and holds what would end a style element.
            ["css/app.css"] = "@import \"base.css\" layer(base) print;\n/* </style><img src=x onerror=alert(1)> url(../img/none.png) */\nbody { font-family: Report; background: url(../img/dot.png); content: \"url(../img/none.png)\" }\n@font-face { font-family: Report; src: url('../fonts/report.woff2') }",
            ["css/base.css"] = "p { color: #222 }",
            ["js/app.js"] = script,
            ["img/sprite.svg"] = "<svg xmlns=\"http://www.w3.org/2000/svg\"><g id=\"mark\"/></svg>",
            // A library the page asks its host for, which the copy that is exported carries.
            ["vendor/charts@6/charts.min.js"] = "window.charts = 6;",
        }, new() { ["img/dot.png"] = Png, ["fonts/report.woff2"] = [1, 2, 3, 4] });

        var built = SingleHtmlDocument.Build(folder, "index.html");

        // A library the artifact does not carry is the one thing that is missing.
        CollectionAssert.AreEqual(new[] { ("export.missing", (string?)"_codealta/lib/absent@1/absent.js") }, built.Problems.Select(static problem => (problem.Code, problem.Path)).ToArray());
        CollectionAssert.AreEqual(new[] { "_codealta/lib/charts@6/charts.min.js", "css/app.css", "css/base.css", "fonts/report.woff2", "img/dot.png", "img/sprite.svg", "js/app.js" }, built.Inlined.ToArray());

        // The document is read again, as a browser reads it: what is asserted is what it is, not what its text looks like.
        var document = new HtmlParser().ParseDocument(built.Html);
        // Nothing a file holds became markup of the document: the elements are those of the page.
        Assert.AreEqual(2, document.QuerySelectorAll("img").Length);
        Assert.AreEqual(4, document.QuerySelectorAll("script").Length);
        Assert.AreEqual(1, document.QuerySelectorAll("style").Length);
        Assert.AreEqual(0, document.QuerySelectorAll("[onerror]").Length);

        // The sheet is still a sheet the page links, given as data, with the attributes that say when it applies.
        var link = document.QuerySelector("link[rel=stylesheet]")!;
        Assert.AreEqual(("screen", "Main", (string?)null, (string?)null), (link.GetAttribute("media"), link.GetAttribute("title"), link.GetAttribute("integrity"), link.GetAttribute("crossorigin")));
        var sheet = Text(link.GetAttribute("href")!, "text/css;charset=utf-8");
        // The sheet it imports is data in the place of its address, and what follows the address is kept.
        var imported = sheet[..sheet.IndexOf('\n')];
        StringAssert.StartsWith(imported, "@import url(\"data:text/css;charset=utf-8;base64,");
        StringAssert.EndsWith(imported, "\") layer(base) print;");
        Assert.AreEqual("p { color: #222 }", Text(imported["@import url(\"".Length..imported.IndexOf("\")", StringComparison.Ordinal)], "text/css;charset=utf-8"));
        // An address in a comment or in a string of the sheet is not an address.
        StringAssert.Contains(sheet, "/* </style><img src=x onerror=alert(1)> url(../img/none.png) */");
        StringAssert.Contains(sheet, "content: \"url(../img/none.png)\"");
        StringAssert.Contains(sheet, $"background: url(\"{PngData}\")");
        StringAssert.Contains(sheet, "src: url(\"data:font/woff2;base64,AQIDBA==\")");

        // A script is still a script the page loads, when it did, with the bytes it had.
        var scripts = document.QuerySelectorAll("script");
        Assert.IsTrue(scripts[0].HasAttribute("defer"));
        Assert.AreEqual(script, Text(scripts[0].GetAttribute("src")!, "text/javascript;charset=utf-8"));
        Assert.AreEqual("window.inline = 1;", scripts[1].TextContent);
        Assert.AreEqual("window.charts = 6;", Text(scripts[2].GetAttribute("src")!, "text/javascript;charset=utf-8"));
        Assert.AreEqual("/_codealta/lib/absent@1/absent.js", scripts[3].GetAttribute("src"));

        // The styles of the page itself, the images, the icon, the candidates of a set and a part of a drawing.
        Assert.AreEqual($"h1 {{ background: url(\"{PngData}\"); }}", document.QuerySelector("style")!.TextContent);
        Assert.AreEqual($"background-image: url(\"{PngData}\")", document.QuerySelector("h1")!.GetAttribute("style"));
        Assert.AreEqual(PngData, document.QuerySelector("img[alt=dot]")!.GetAttribute("src"));
        Assert.AreEqual($"{PngData} 1x, {PngData} 2x", document.QuerySelector("img[alt=set]")!.GetAttribute("srcset"));
        Assert.AreEqual(PngData, document.QuerySelector("link[rel=icon]")!.GetAttribute("href"));
        StringAssert.EndsWith(document.All.Single(static element => element.LocalName == "image").GetAttribute("href")!, "#mark");
        Assert.IsNull(document.QuerySelector("link[rel=preload]"), "What only prepares a load is gone.");

        // The document is UTF-8 and says so, once; and it carries the policy that lets it reach nothing but itself.
        var metas = document.Head!.Children.Take(2).ToArray();
        Assert.AreEqual("utf-8", metas[0].GetAttribute("charset"));
        Assert.AreEqual(("Content-Security-Policy", SingleHtmlDocument.Policy), (metas[1].GetAttribute("http-equiv"), metas[1].GetAttribute("content")));
        Assert.AreEqual(1, document.QuerySelectorAll("meta[charset]").Length);
        StringAssert.Contains(document.Title, "Q4 — résultats");

        // Through the exporter, as `alta artifact export --format html` runs it.
        var exporter = SingleHtmlArtifactExporter.Contribution;
        Assert.IsNull(exporter.Validate());
        var manifest = new ArtifactManifest { Id = "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", Type = "page", Entry = "index.html" };
        Assert.IsTrue(exporter.Handler.CanExport(new(folder, manifest)));
        using var written = new MemoryStream();
        var losses = await exporter.Handler.ExportAsync(new(folder, manifest), written, CancellationToken.None);
        Assert.AreEqual(1, losses.Count);
        Assert.AreEqual(built.Html, Encoding.UTF8.GetString(written.ToArray()));
        // A page of Markdown is no HTML document: this format does not write it.
        Assert.IsFalse(exporter.Handler.CanExport(new(folder, manifest with { Entry = "index.md" })));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await exporter.Handler.ExportAsync(new(folder, manifest with { Entry = "index.md" }), new MemoryStream(), CancellationToken.None));
    }

    [TestMethod]
    public void WhatOneFileCannotHold_StaysOut_IsSaid_AndIsNotFetchedByWhoOpensIt()
    {
        using var temp = TestTempDirectory.Create();
        var outside = Path.Combine(temp.Path, "secret.txt");
        File.WriteAllText(outside, "outside");
        var folder = Artifact(temp.Path, new()
        {
            ["pages/start.html"] = """
                <!doctype html><html><head><base href="../img/"><meta http-equiv="refresh" content="0; url=https://example.com/away">
                <meta http-equiv="Content-Security-Policy" content="default-src *">
                <link rel="stylesheet" href="https://cdn.example/app.css"><link rel="stylesheet" href="../css/missing.css">
                <script src="//cdn.example/app.js"></script><script type="module" src="../js/main.js"></script></head>
                <body><img src="../../secret.txt"><img src="../.env.png"><img src="data:image/png;base64,AAAA"><img src="../img/dot.png">
                <img srcset="data:image/png;base64,AA,BB 1x, ../img/dot.png 2x" alt="set">
                <a href="other.html#top">Other</a><a href="https://example.com/">Web</a><a href="#here">Here</a>
                <iframe src="frame.html"></iframe></body></html>
                """,
            ["pages/other.html"] = "<p>Other</p>", ["pages/frame.html"] = "<p>Frame</p>",
            ["js/main.js"] = "import { draw } from './draw.js';\ndraw();", ["js/draw.js"] = "export const draw = () => {};",
            [".env.png"] = "KEY=correct-horse",
        }, new() { ["img/dot.png"] = Png });

        var built = SingleHtmlDocument.Build(folder, "pages/start.html");

        var said = built.Problems.Select(static problem => (problem.Code, problem.Path)).ToArray();
        CollectionAssert.AreEquivalent(new (string, string?)[]
        {
            ("export.base", "../img/"), ("export.refresh", "0; url=https://example.com/away"),
            ("export.external", "https://cdn.example/app.css"), ("export.missing", "css/missing.css"), ("export.external", "//cdn.example/app.js"), ("export.module", "js/main.js"),
            ("export.missing", "../../secret.txt"), ("export.missing", ".env.png"), ("export.frame", "frame.html"), ("export.link", "other.html"),
        }, said, string.Join(" | ", said));
        // What is outside the artifact, or a file a page is not served, is never read into the document.
        Assert.IsFalse(built.Html.Contains("outside", StringComparison.Ordinal) || built.Html.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes("KEY=correct-horse")), StringComparison.Ordinal));
        CollectionAssert.AreEqual(new[] { "img/dot.png", "js/main.js" }, built.Inlined.ToArray());

        var document = new HtmlParser().ParseDocument(built.Html);
        // The addresses are read from the folder of the page, whatever its base said, and the base is gone with the refresh.
        Assert.IsNull(document.QuerySelector("base"));
        Assert.AreEqual(0, document.QuerySelectorAll("meta").Count(static meta => string.Equals(meta.GetAttribute("http-equiv"), "refresh", StringComparison.OrdinalIgnoreCase)));
        Assert.AreEqual(PngData, document.QuerySelectorAll("img")[3].GetAttribute("src"));
        // A candidate that is data already keeps its commas.
        Assert.AreEqual($"data:image/png;base64,AA,BB 1x, {PngData} 2x", document.QuerySelector("img[alt=set]")!.GetAttribute("srcset"));
        // What is on the web stays named, and the one policy of the document, the export's, keeps it from being fetched.
        Assert.AreEqual("https://cdn.example/app.css", document.QuerySelector("link[rel=stylesheet]")!.GetAttribute("href"));
        var policies = document.QuerySelectorAll("meta").Where(static meta => string.Equals(meta.GetAttribute("http-equiv"), "Content-Security-Policy", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.AreEqual(1, policies.Length);
        Assert.AreEqual(SingleHtmlDocument.Policy, policies[0].GetAttribute("content"));
        foreach (var rule in new[] { "default-src 'none'", "connect-src 'none'", "frame-src 'none'", "base-uri 'none'", "script-src 'unsafe-inline' data:", "style-src 'unsafe-inline' data:", "worker-src 'none'", "webrtc 'block'" })
            StringAssert.Contains(SingleHtmlDocument.Policy, rule);
        Assert.IsFalse(SingleHtmlDocument.Policy.Contains("http", StringComparison.Ordinal) || SingleHtmlDocument.Policy.Contains('*'));

        Assert.ThrowsExactly<InvalidDataException>(() => SingleHtmlDocument.Build(folder, "pages/none.html"));
    }

    [TestMethod]
    public void EachUseOfAFile_IsCounted_AndWhatDoesNotFitIsLeftOut()
    {
        using var temp = TestTempDirectory.Create();
        var image = new byte[3000];
        var folder = Artifact(temp.Path, new()
        {
            ["index.html"] = "<!doctype html><html><body>" + string.Concat(Enumerable.Range(0, 5).Select(static index => $"<img src=\"big.png\" alt=\"{index}\">")) + "<img src=\"huge.png\" alt=\"huge\"></body></html>",
        }, new() { ["big.png"] = image, ["huge.png"] = new byte[20_000] });

        // Room for two uses of the image (about 4 KiB each as it is written), not for five.
        var built = SingleHtmlDocument.Build(folder, "index.html", budget: 9_000);

        var document = new HtmlParser().ParseDocument(built.Html);
        var sources = document.QuerySelectorAll("img").Select(static element => element.GetAttribute("src")!).ToArray();
        Assert.AreEqual(2, sources.Count(static source => source.StartsWith("data:", StringComparison.Ordinal)), "The same file written again counts again.");
        Assert.AreEqual(3, sources.Count(static source => source == "big.png"));
        Assert.AreEqual("huge.png", sources[5], "A file that cannot fit is not read.");
        CollectionAssert.AreEquivalent(new[] { ("export.tooLarge", (string?)"big.png"), ("export.tooLarge", "huge.png") }, built.Problems.Select(static problem => (problem.Code, problem.Path)).ToArray());
        Assert.IsTrue(built.Html.Length < 12_000);

        // For a converter that reads the page as text with images: the images, and nothing else of the page.
        var plain = Artifact(Path.Combine(temp.Path, "plain"), new()
        {
            ["index.html"] = "<!doctype html><html><head><link rel=\"stylesheet\" href=\"app.css\"><base href=\"x/\"></head><body><img src=\"dot.png\"><img src=\"https://example.com/a.png\" alt=\"away\"><img src=\"\\\\\\\\attacker.example\\\\share\\\\a.png\" alt=\"share\"><script src=\"app.js\"></script></body></html>",
            ["app.css"] = "p { color: red }", ["app.js"] = "1;",
        }, new() { ["dot.png"] = Png });
        var images = new HtmlParser().ParseDocument(SingleHtmlDocument.Build(plain, "index.html", imagesOnly: true).Html);
        Assert.AreEqual(PngData, images.QuerySelector("img")!.GetAttribute("src"));
        // And no address left for that converter to follow: an image is data, or it has no source.
        Assert.IsNull(images.QuerySelector("link"));
        Assert.IsNull(images.QuerySelector("base"));
        Assert.IsFalse(images.QuerySelector("script")!.HasAttribute("src"));
        Assert.IsFalse(images.QuerySelector("img[alt=away]")!.HasAttribute("src") || images.QuerySelector("img[alt=share]")!.HasAttribute("src"));
        Assert.AreEqual(0, images.QuerySelectorAll("meta").Length);
    }

    [TestMethod]
    public void AStyleSheet_IsReadAsABrowserReadsIt_AndItsFilesCountOnce()
    {
        using var temp = TestTempDirectory.Create();
        var folder = Artifact(temp.Path, new()
        {
            ["index.html"] = """
                <!doctype html><html><head><link rel="stylesheet" href="app.css"><link rel="prerender" href="https://example.com/next">
                <script type="speculationrules">{ "prerender": [{ "urls": ["https://example.com/next"] }] }</script><script src="app.js"></script></head>
                <body><a href=" https://example.com/ " ping="https://example.com/ping">away</a><a href=" #top">top</a>
                <svg><script href="draw.js"></script></svg></body></html>
                """,
            // A comment before the address of an import, an address with a character named by its number, the choices of a set of images,
            // and a string that goes on after an end of line of two characters: what follows it is still a string.
            ["app.css"] = "@import /* the base */ \"base.css\" screen;\n.a { background: url(my\\20 image.png) }\n.b { background: image-set(\"dot.png\" 1x, \"https://example.com/2x.png\" type(\"image/png\") 2x) }\n"
                + ".c { content: \"one\\\r\n url(dot.png)\" }\n/*# sourceMappingURL=https://example.com/app.css.map */\n",
            ["base.css"] = "p { color: #222 }",
            ["app.js"] = "window.ran = 'é';\n//# sourceMappingURL=https://example.com/app.js.map\n",
        }, new() { ["my image.png"] = Png, ["dot.png"] = Png });

        var built = SingleHtmlDocument.Build(folder, "index.html");

        var document = new HtmlParser().ParseDocument(built.Html);
        var sheet = Text(document.QuerySelector("link[rel=stylesheet]")!.GetAttribute("href")!, "text/css;charset=utf-8");
        StringAssert.StartsWith(sheet, "@import url(\"data:text/css;charset=utf-8;base64,");
        StringAssert.Contains(sheet, $".a {{ background: url(\"{PngData}\") }}");
        StringAssert.Contains(sheet, $"image-set(url(\"{PngData}\") 1x, \"https://example.com/2x.png\" type(\"image/png\") 2x)");
        StringAssert.Contains(sheet, "content: \"one\\\r\n url(dot.png)\"");
        // The address of a source map is one the tools of a browser would fetch: it is not in what was written in.
        Assert.IsFalse(sheet.Contains("sourceMappingURL", StringComparison.Ordinal));
        Assert.AreEqual("window.ran = 'é';\n", Text(document.QuerySelector("script[src]")!.GetAttribute("src")!, "text/javascript;charset=utf-8"));
        // What makes a browser load a page ahead of its reader, or tell an address of a click, is gone.
        Assert.IsNull(document.QuerySelector("link[rel=prerender]"));
        Assert.IsNull(document.QuerySelector("script[type=speculationrules]"));
        Assert.IsNull(document.QuerySelector("[ping]"));
        // An address with white space around it is the address it holds: one of the web, and a place of the page; neither a file of the artifact.
        CollectionAssert.AreEquivalent(new[] { ("export.external", (string?)"https://example.com/2x.png"), ("export.missing", "draw.js") },
            built.Problems.Select(static problem => (problem.Code, problem.Path)).ToArray());

        // The files a sheet names count once, as the sheet: here the image twice in the sheet, and the sheet in the document.
        var image = new byte[30_000];
        var counted = Artifact(Path.Combine(temp.Path, "counted"), new()
        {
            ["index.html"] = "<!doctype html><html><head><link rel=\"stylesheet\" href=\"app.css\"><script src=\"after.js\"></script></head><body></body></html>",
            ["app.css"] = ".a { background: url(big.png) } .b { background: url(big.png) }",
            ["after.js"] = new string('1', 15_000),
        }, new() { ["big.png"] = image });
        // The sheet is about 107,000 characters as it is written (the image twice, then all of it once more), and the
        // script after it 20,000; counted with its images besides, the sheet alone would be 187,000.
        var whole = SingleHtmlDocument.Build(counted, "index.html", budget: 130_000);
        Assert.AreEqual(0, whole.Problems.Count, string.Join(" | ", whole.Problems.Select(static problem => problem.Code + " " + problem.Path)));
        CollectionAssert.AreEqual(new[] { "after.js", "app.css", "big.png" }, whole.Inlined.ToArray());
        // A sheet that does not fit leaves nothing of its files: not in the count, so the script after it fits, and not among what was written in.
        var without = SingleHtmlDocument.Build(counted, "index.html", budget: 90_000);
        CollectionAssert.AreEqual(new[] { ("export.tooLarge", (string?)"app.css") }, without.Problems.Select(static problem => (problem.Code, problem.Path)).ToArray());
        CollectionAssert.AreEqual(new[] { "after.js" }, without.Inlined.ToArray());

        // A sheet imported again and again is read a number of times, not without end.
        var many = Artifact(Path.Combine(temp.Path, "many"), new()
        {
            ["index.html"] = "<!doctype html><html><head><link rel=\"stylesheet\" href=\"a.css\"></head><body></body></html>",
            ["a.css"] = string.Concat(Enumerable.Repeat("@import \"b.css\";", 40)),
            ["b.css"] = string.Concat(Enumerable.Repeat("@import \"c.css\";", 40)),
            ["c.css"] = "p{}",
        }, []);
        var bounded = SingleHtmlDocument.Build(many, "index.html");
        Assert.IsTrue(bounded.Problems.Any(static problem => problem.Code == "export.tooLarge"), "More sheets than a document reads are left out, and said.");
    }

    [TestMethod]
    public void ForAConverterThatReadsThePageAsText_NothingButAnImageNamesAFile()
    {
        using var temp = TestTempDirectory.Create();
        var folder = Artifact(temp.Path, new()
        {
            ["index.html"] = """
                <!doctype html><html><head><style>@import url("\\\\attacker.example\\share\\a.css"); body { background: url(file:///etc/hosts) }</style>
                <style>p { color: #222 }</style><style>.x { b\61 ckground: \75rl(//attacker.example/x.png) }</style></head>
                <body><p style="background: url(//attacker.example/p.png)">One</p><p style="color: red">Two</p>
                <svg><image href="\\attacker.example\share\c.png"/><use href="//attacker.example/sprite.svg#a"/></svg>
                <a href="https://example.com/">A link stays a link</a><img src="dot.png"></body></html>
                """,
        }, new() { ["dot.png"] = Png });

        var document = new HtmlParser().ParseDocument(SingleHtmlDocument.Build(folder, "index.html", imagesOnly: true).Html);

        // The one style that names no file is kept; the others go whole.
        CollectionAssert.AreEqual(new[] { "p { color: #222 }" }, document.QuerySelectorAll("style").Select(static style => style.TextContent).ToArray());
        CollectionAssert.AreEqual(new[] { "color: red" }, document.QuerySelectorAll("[style]").Select(static styled => styled.GetAttribute("style")!).ToArray());
        // An address is left on a link a reader follows, and nowhere else.
        CollectionAssert.AreEqual(new[] { "a" }, document.QuerySelectorAll("*").Where(static element => element.Attributes.Any(static attribute => attribute.Name is "href" or "xlink:href")).Select(static element => element.LocalName).ToArray());
        Assert.AreEqual(PngData, document.QuerySelector("img")!.GetAttribute("src"));
        Assert.IsFalse(document.DocumentElement.OuterHtml.Contains("attacker.example", StringComparison.Ordinal));
    }

    [TestMethod]
    public void TheCandidatesOfASet_AreReadOneByOne_WhateverTheirAddressesHold()
    {
        CollectionAssert.AreEqual(new[] { ("a.png", "1x"), ("b.png", "2x") }, ArtifactFlowHtmlHelper.SrcsetCandidates("a.png 1x, b.png 2x").ToArray());
        CollectionAssert.AreEqual(new[] { ("data:image/png;base64,AA,BB", "480w"), ("c.png", string.Empty), ("d.png", string.Empty) },
            ArtifactFlowHtmlHelper.SrcsetCandidates(" data:image/png;base64,AA,BB\t480w ,c.png,\n d.png ").ToArray());
        Assert.AreEqual(0, ArtifactFlowHtmlHelper.SrcsetCandidates(" , ,").Count);
        // An address is read from the folder it is named in, and never leaves the artifact.
        Assert.AreEqual("img/dot.png", SingleHtmlDocument.Combine("pages", "../img/dot.png?v=2#x"));
        Assert.AreEqual("img/a b.png", SingleHtmlDocument.Combine("", "/img/a%20b.png"));
        Assert.AreEqual("css/x.css", SingleHtmlDocument.Combine("css", ".\\x.css"));
        Assert.IsNull(SingleHtmlDocument.Combine("pages", "../../x.png"));
        Assert.IsNull(SingleHtmlDocument.Combine("", "#top"));
    }

    // What a data address holds, as text; the address is of the type given.
    private static string Text(string data, string contentType)
    {
        var start = $"data:{contentType};base64,";
        StringAssert.StartsWith(data, start);
        return Encoding.UTF8.GetString(Convert.FromBase64String(data[start.Length..]));
    }

    private static string Artifact(string root, Dictionary<string, string> texts, Dictionary<string, byte[]> files)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "artifact")).FullName;
        File.WriteAllText(Path.Combine(folder, "artifact.json"), """{ "schemaVersion": 1, "id": "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", "type": "page", "entry": "index.html" }""");
        foreach (var (path, text) in texts) Write(folder, path, Encoding.UTF8.GetBytes(text));
        foreach (var (path, bytes) in files) Write(folder, path, bytes);
        return folder;

        static void Write(string folder, string path, byte[] bytes)
        {
            var full = Path.Combine(folder, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, bytes);
        }
    }
}
