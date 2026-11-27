using System.Text;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Artifacts;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests.Artifacts;

/// <summary>The export of a page as one HTML file: what is written into it, and what is said to be left out.</summary>
[TestClass]
public sealed class SingleHtmlExportTests
{
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    [TestMethod]
    public async Task APage_IsWrittenAsOneFile_WithItsStyleSheets_ItsScripts_ItsImagesAndItsFonts()
    {
        using var temp = TestTempDirectory.Create();
        var folder = Artifact(temp.Path, new()
        {
            ["index.html"] = """
                <!doctype html><html lang="en"><head><meta charset="iso-8859-1"><title>Q4 — résultats</title>
                <link rel="stylesheet" href="css/app.css" media="screen"><link rel="icon" href="img/dot.png">
                <style>h1 { background: url(img/dot.png); }</style></head>
                <body><h1 style="background-image: url('img/dot.png')">Résultats</h1>
                <img src="img/dot.png" alt="dot"><img srcset="img/dot.png 1x, img/dot.png 2x" alt="set">
                <script src="js/app.js"></script><script>window.inline = 1;</script></body></html>
                """,
            ["css/app.css"] = "@import \"base.css\" print;\nbody { font-family: Report; background: url(../img/dot.png) }\n@font-face { font-family: Report; src: url('../fonts/report.woff2') }",
            ["css/base.css"] = "p { color: #222 }",
            ["js/app.js"] = "document.title = 'ran'; const end = '</script>';",
        }, new() { ["img/dot.png"] = Png, ["fonts/report.woff2"] = [1, 2, 3, 4] });

        var document = SingleHtmlDocument.Build(folder, "index.html");

        var html = document.Html;
        Assert.AreEqual(0, document.Problems.Count, string.Join(" | ", document.Problems.Select(static problem => problem.Code + " " + problem.Path)));
        CollectionAssert.AreEqual(new[] { "css/app.css", "css/base.css", "fonts/report.woff2", "img/dot.png", "index.html", "js/app.js" }, document.Inlined.ToArray());
        var data = "data:image/png;base64," + Convert.ToBase64String(Png);
        // Nothing of the folder is named any more: the styles, the script, the images and the font are in the document.
        Assert.IsFalse(html.Contains("css/app.css", StringComparison.Ordinal) || html.Contains("js/app.js", StringComparison.Ordinal) || html.Contains("img/dot.png", StringComparison.Ordinal)
            || html.Contains("report.woff2", StringComparison.Ordinal), html);
        StringAssert.Contains(html, "<style media=\"screen\">");
        StringAssert.Contains(html, "@media print {\np { color: #222 }\n}");
        StringAssert.Contains(html, "url(\"data:font/woff2;base64,AQIDBA==\")");
        StringAssert.Contains(html, $"url(\"{data}\")");
        StringAssert.Contains(html, $"<img src=\"{data}\" alt=\"dot\">");
        StringAssert.Contains(html, $"srcset=\"{data} 1x, {data} 2x\"");
        StringAssert.Contains(html, $"<link rel=\"icon\" href=\"{data}\">");
        // The script is in the document, and what would end it early is written so that it does not.
        StringAssert.Contains(html, "document.title = 'ran'; const end = '<\\/script>';");
        StringAssert.Contains(html, "<script>window.inline = 1;</script>");
        // The document is UTF-8 and says so, once, whatever the page said.
        StringAssert.Contains(html, "<meta charset=\"utf-8\">");
        Assert.IsFalse(html.Contains("iso-8859-1", StringComparison.Ordinal));
        StringAssert.Contains(html, "Q4 — résultats");
        StringAssert.StartsWith(html, "<!DOCTYPE html>");

        // Through the exporter, as `alta artifact export --format html` runs it.
        var exporter = SingleHtmlArtifactExporter.Contribution;
        Assert.IsNull(exporter.Validate());
        var manifest = new ArtifactManifest { Id = "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", Type = "page", Entry = "index.html" };
        Assert.IsTrue(exporter.Handler.CanExport(new(folder, manifest)));
        using var written = new MemoryStream();
        var losses = await exporter.Handler.ExportAsync(new(folder, manifest), written, CancellationToken.None);
        Assert.AreEqual(0, losses.Count);
        Assert.AreEqual(html, Encoding.UTF8.GetString(written.ToArray()));
        // A page of Markdown is no HTML document: this format does not write it.
        Assert.IsFalse(exporter.Handler.CanExport(new(folder, manifest with { Entry = "index.md" })));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await exporter.Handler.ExportAsync(new(folder, manifest with { Entry = "index.md" }), new MemoryStream(), CancellationToken.None));
    }

    [TestMethod]
    public void WhatOneFileCannotHold_StaysOut_AndIsSaid()
    {
        using var temp = TestTempDirectory.Create();
        var outside = Path.Combine(temp.Path, "secret.txt");
        File.WriteAllText(outside, "outside");
        var folder = Artifact(temp.Path, new()
        {
            ["pages/start.html"] = """
                <!doctype html><html><head><link rel="stylesheet" href="https://cdn.example/app.css"><link rel="stylesheet" href="../css/missing.css">
                <script src="//cdn.example/app.js"></script><script type="module" src="../js/main.js"></script></head>
                <body><img src="../../secret.txt"><img src="../.env.png"><img src="data:image/png;base64,AAAA"><img src="../img/dot.png">
                <a href="other.html#top">Other</a><a href="https://example.com/">Web</a><a href="#here">Here</a>
                <iframe src="frame.html"></iframe></body></html>
                """,
            ["pages/other.html"] = "<p>Other</p>", ["pages/frame.html"] = "<p>Frame</p>",
            ["js/main.js"] = "import { draw } from './draw.js';\ndraw();", ["js/draw.js"] = "export const draw = () => {};",
            [".env.png"] = "KEY=correct-horse",
        }, new() { ["img/dot.png"] = Png });

        var document = SingleHtmlDocument.Build(folder, "pages/start.html");

        var said = document.Problems.Select(static problem => (problem.Code, problem.Path)).ToArray();
        CollectionAssert.AreEquivalent(new (string, string?)[]
        {
            ("export.external", "https://cdn.example/app.css"), ("export.missing", "css/missing.css"), ("export.external", "//cdn.example/app.js"), ("export.module", "js/main.js"),
            ("export.missing", "../../secret.txt"), ("export.missing", ".env.png"), ("export.frame", "frame.html"), ("export.link", "other.html"),
        }, said, string.Join(" | ", said));
        // What is outside the artifact, or a file a page is not served, is never read into the document.
        Assert.IsFalse(document.Html.Contains("outside", StringComparison.Ordinal) || document.Html.Contains("correct-horse", StringComparison.Ordinal));
        // What is on the web stays named as it was, and what was in the artifact is written in.
        StringAssert.Contains(document.Html, "href=\"https://cdn.example/app.css\"");
        StringAssert.Contains(document.Html, "data:image/png;base64," + Convert.ToBase64String(Png));
        StringAssert.Contains(document.Html, "import { draw } from './draw.js';");
        CollectionAssert.AreEqual(new[] { "img/dot.png", "js/main.js", "pages/start.html" }, document.Inlined.ToArray());

        Assert.ThrowsExactly<InvalidDataException>(() => SingleHtmlDocument.Build(folder, "pages/none.html"));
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
