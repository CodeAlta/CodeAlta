using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Artifacts;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests.Artifacts;

[TestClass]
public sealed class ArtifactFontServiceTests
{
    private static readonly byte[] FakeWoff2Bytes = [0x77, 0x4F, 0x46, 0x32, 0x00, 0x01, 0x00, 0x00, 0x10, 0x20, 0x30, 0x40];

    [TestMethod]
    public void ArtifactFontCss_ValidatesMagicBytes_BuildsStacks_AndEmitsFontFaces()
    {
        Assert.IsTrue(ArtifactFontCss.IsSupportedFontExtension(".woff2"));
        Assert.IsTrue(ArtifactFontCss.IsSupportedFontExtension(".ttf"));
        Assert.IsFalse(ArtifactFontCss.IsSupportedFontExtension(".svg"));

        Assert.IsTrue(ArtifactFontCss.IsValidFontFileBytes(".woff2", FakeWoff2Bytes));
        Assert.IsFalse(ArtifactFontCss.IsValidFontFileBytes(".woff2", "<html>not a font</html>"u8.ToArray()));
        Assert.IsTrue(ArtifactFontCss.IsValidFontFileBytes(".ttf", [0x00, 0x01, 0x00, 0x00, 0x00, 0x00]));
        Assert.IsTrue(ArtifactFontCss.IsValidFontFileBytes(".otf", [0x4F, 0x54, 0x54, 0x4F, 0x00, 0x00]));

        Assert.AreEqual("Fraunces, Georgia, 'Times New Roman', serif", ArtifactFontCss.BuildFontStack("Fraunces", "serif"));
        Assert.AreEqual("'JetBrains Mono', 'Cascadia Code', ui-monospace, monospace", ArtifactFontCss.BuildFontStack("JetBrains Mono", "monospace"));
        Assert.AreEqual("Inter, -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif", ArtifactFontCss.BuildFontStack("Inter", "sans-serif"));

        var root = Directory.CreateTempSubdirectory("codealta-font-css-");
        try
        {
            Directory.CreateDirectory(Path.Combine(root.FullName, "assets", "fonts"));
            File.WriteAllBytes(Path.Combine(root.FullName, "assets", "fonts", "fraunces-400.woff2"), FakeWoff2Bytes);
            File.WriteAllBytes(Path.Combine(root.FullName, "assets", "fonts", "private-700.woff2"), FakeWoff2Bytes);
            File.WriteAllText(Path.Combine(root.FullName, "assets", "catalog.json"),
                """
                {
                  "schemaVersion": 1,
                  "assets": [
                    {
                      "path": "assets/fonts/fraunces-400.woff2",
                      "kind": "font",
                      "rights": "redistributable",
                      "family": "Fraunces",
                      "weight": "400",
                      "style": "normal",
                      "license": "OFL-1.1"
                    },
                    {
                      "path": "assets/fonts/private-700.woff2",
                      "kind": "font",
                      "rights": "internal-only",
                      "family": "Private Brand",
                      "weight": "700",
                      "style": "normal"
                    }
                  ]
                }
                """);

            var all = ArtifactFontCss.ReadCatalogFonts(root.FullName);
            Assert.AreEqual(2, all.Count);
            CollectionAssert.AreEqual(new[] { "Fraunces", "Private Brand" }, ArtifactFontCss.ListFontFamilies(root.FullName).ToArray());

            var cssAll = ArtifactFontCss.EmitFontFaces(root.FullName, assetUrlPrefix: "../../");
            StringAssert.Contains(cssAll, "font-family: \"Fraunces\";");
            StringAssert.Contains(cssAll, "url(\"../../assets/fonts/fraunces-400.woff2\") format(\"woff2\")");
            StringAssert.Contains(cssAll, "font-family: \"Private Brand\";");

            var cssRedistOnly = ArtifactFontCss.EmitFontFaces(root.FullName, assetUrlPrefix: "", redistributableOnly: true);
            StringAssert.Contains(cssRedistOnly, "Fraunces");
            Assert.IsFalse(cssRedistOnly.Contains("Private Brand", StringComparison.Ordinal));
        }
        finally
        {
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task ArtifactFontService_SearchCachePreviewAndInstall_WorksWithStubbedFontsource()
    {
        var root = Directory.CreateTempSubdirectory("codealta-font-svc-");
        try
        {
            var cacheDir = Path.Combine(root.FullName, "cache");
            var catalogJson = """
                [
                  { "id": "fraunces", "family": "Fraunces", "category": "serif", "weights": [400, 600, 700], "styles": ["normal", "italic"], "subsets": ["latin"], "defSubset": "latin", "variable": true, "license": "OFL-1.1" },
                  { "id": "space-grotesk", "family": "Space Grotesk", "category": "sans-serif", "weights": [400, 500, 700], "styles": ["normal"], "subsets": ["latin"], "defSubset": "latin", "variable": true, "license": "OFL-1.1" },
                  { "id": "lobster-two", "family": "Lobster Two", "category": "display", "weights": [400, 700], "styles": ["normal"], "subsets": ["latin"], "defSubset": "latin", "variable": false, "license": "OFL-1.1" }
                ]
                """;

            var requests = new List<string>();
            using var handler = new StubHttpHandler(url =>
            {
                requests.Add(url);
                if (url == "https://api.fontsource.org/v1/fonts")
                    return JsonResponse(catalogJson);
                if (url.StartsWith("https://cdn.jsdelivr.net/fontsource/fonts/fraunces@latest/", StringComparison.Ordinal))
                    return BinaryResponse(FakeWoff2Bytes, "font/woff2");
                if (url.StartsWith("https://cdn.jsdelivr.net/fontsource/fonts/corrupt@latest/", StringComparison.Ordinal))
                    return BinaryResponse("NOT_WOFF2"u8.ToArray(), "text/html");
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });
            using var fontService = new ArtifactFontService(cacheDir, handler);

            // 1. Search catalog from remote, then verify subsequent search hits memory/disk cache.
            var all = await fontService.SearchCatalogAsync(query: null, category: null, limit: 50, curatedOnly: false, CancellationToken.None);
            Assert.IsFalse(all.Offline);
            Assert.AreEqual("remote", all.Source);
            Assert.IsTrue(all.TotalCount >= 37, $"Expected curated seeds + remote entry, got {all.TotalCount}");
            Assert.IsTrue(all.Fonts.Any(static f => f.Id == "lobster-two"), "Remote non-curated font should appear in catalog.");
            Assert.AreEqual(1, requests.Count(static r => r.EndsWith("/v1/fonts", StringComparison.Ordinal)));

            var serif = await fontService.SearchCatalogAsync(query: "frau", category: "serif", limit: 10, curatedOnly: false, CancellationToken.None);
            Assert.AreEqual(1, serif.Fonts.Count);
            Assert.AreEqual("fraunces", serif.Fonts[0].Id);
            Assert.AreEqual(1, requests.Count(static r => r.EndsWith("/v1/fonts", StringComparison.Ordinal)), "Second search should use memory cache.");

            // 2. Preview fetches WOFF2 once and caches it on disk.
            var preview1 = await fontService.GetPreviewAsync("fraunces", CancellationToken.None);
            Assert.IsNotNull(preview1);
            Assert.AreEqual("Fraunces", preview1.Family);
            Assert.AreEqual("woff2", preview1.Format);
            Assert.AreEqual(Convert.ToBase64String(FakeWoff2Bytes), preview1.DataBase64);
            Assert.IsFalse(preview1.FromCache);

            var previewCallsBefore = requests.Count;
            var preview2 = await fontService.GetPreviewAsync("fraunces", CancellationToken.None);
            Assert.IsNotNull(preview2);
            Assert.IsTrue(preview2.FromCache);
            Assert.AreEqual(previewCallsBefore, requests.Count, "Second preview should be served from disk cache.");

            // 3. Invalid font ids are rejected cleanly.
            Assert.IsFalse(ArtifactFontService.IsValidFontId("../etc/passwd"));
            Assert.IsFalse(ArtifactFontService.IsValidFontId("UpperCase"));
            Assert.IsNull(await fontService.GetPreviewAsync("../etc/passwd", CancellationToken.None));

            // 4. Install bundles .woff2 into artifact's assets/fonts/ + assets/catalog.json and deduplicates!
            var artifactsPlugin = new ArtifactsPlugin();
            var artifactService = new ArtifactService(new ArtifactServiceOptions
            {
                Types = () => artifactsPlugin.GetArtifactTypes().Select(t => new ArtifactTypeRegistration(t, ArtifactsPlugin.Id)).ToArray(),
            });
            var pageFolder = Path.Combine(root.FullName, "sample-page");
            await artifactService.CreateAsync(new() { Folder = pageFolder, Type = "page", Title = "Sample Page" }, CancellationToken.None);

            var install = await fontService.InstallIntoArtifactAsync(artifactService, pageFolder, "fraunces", requestedWeights: [400, 700], requestedStyles: ["normal"], requestedSubsets: null, projectPath: null, CancellationToken.None);
            Assert.AreEqual("fraunces", install.FontId);
            Assert.AreEqual("Fraunces", install.Family);
            Assert.AreEqual("Fraunces, Georgia, 'Times New Roman', serif", install.Stack);
            Assert.AreEqual(2, install.Files.Count);
            foreach (var relPath in install.Files)
            {
                StringAssert.StartsWith(relPath, "assets/fonts/fraunces-");
                Assert.IsTrue(File.Exists(Path.Combine(pageFolder, relPath.Replace('/', Path.DirectorySeparatorChar))), $"Missing {relPath}");
            }
            CollectionAssert.AreEqual(new[] { "Fraunces" }, ArtifactFontCss.ListFontFamilies(pageFolder).ToArray());

            var catalogEntries = ArtifactFontCss.ReadCatalogFonts(pageFolder);
            Assert.AreEqual(2, catalogEntries.Count);
            Assert.IsTrue(catalogEntries.All(static e => e.Rights == "redistributable" && e.Family == "Fraunces"));

            // Re-installing the exact same font with same bytes should be idempotent (no duplicate catalog entries).
            _ = await fontService.InstallIntoArtifactAsync(artifactService, pageFolder, "fraunces", requestedWeights: [400, 700], requestedStyles: ["normal"], requestedSubsets: null, projectPath: null, CancellationToken.None);
            Assert.AreEqual(2, ArtifactFontCss.ReadCatalogFonts(pageFolder).Count);
            CollectionAssert.AreEqual(new[] { "Fraunces" }, ArtifactFontCss.ListFontFamilies(pageFolder).ToArray());
        }
        finally
        {
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task ArtifactFontService_OfflineFallback_ReturnsCuratedSeedCatalog()
    {
        var root = Directory.CreateTempSubdirectory("codealta-font-offline-");
        try
        {
            using var handler = new StubHttpHandler(_ => throw new HttpRequestException("offline"));
            using var fontService = new ArtifactFontService(Path.Combine(root.FullName, "cache"), handler);

            var res = await fontService.SearchCatalogAsync(query: "inter", category: "sans-serif", limit: 20, curatedOnly: false, CancellationToken.None);
            Assert.IsTrue(res.Offline);
            Assert.AreEqual("builtin", res.Source);
            Assert.IsTrue(res.Fonts.Any(static f => f.Id == "inter"));
        }
        finally
        {
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task ArtifactFontService_BlocksUnsafeRedirects_UnknownLicense_SchemaClobber_AndRepairsCorruptFiles()
    {
        var root = Directory.CreateTempSubdirectory("codealta-font-sec-");
        try
        {
            const string catalogJson = """
                [
                  { "id": "mystery-font", "family": "Mystery Font", "category": "sans-serif", "weights": [400, 700], "styles": ["normal"], "subsets": ["latin"], "defSubset": "latin", "variable": false },
                  { "id": "redirect-font", "family": "Redirect Font", "category": "serif", "weights": [400], "styles": ["normal"], "subsets": ["latin"], "defSubset": "latin", "variable": false, "license": "OFL-1.1" }
                ]
                """;

            using var handler = new StubHttpHandler(url =>
            {
                if (url == "https://api.fontsource.org/v1/fonts")
                    return JsonResponse(catalogJson);
                if (url == "https://cdn.jsdelivr.net/fontsource/fonts/mystery-font@latest/latin-400-normal.woff2")
                    return BinaryResponse(FakeWoff2Bytes, "font/woff2");
                if (url == "https://cdn.jsdelivr.net/fontsource/fonts/redirect-font@latest/latin-400-normal.woff2")
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                    redirect.Headers.Location = new Uri("https://evil.example/steal.woff2");
                    return redirect;
                }
                if (url == "https://evil.example/steal.woff2")
                    return BinaryResponse(FakeWoff2Bytes, "font/woff2");
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });
            using var fontService = new ArtifactFontService(Path.Combine(root.FullName, "cache"), handler);

            var artifactsPlugin = new ArtifactsPlugin();
            var artifactService = new ArtifactService(new ArtifactServiceOptions
            {
                Types = () => artifactsPlugin.GetArtifactTypes().Select(t => new ArtifactTypeRegistration(t, ArtifactsPlugin.Id)).ToArray(),
            });

            // 1. Redirect to an unapproved host MUST be rejected!
            var preview = await fontService.GetPreviewAsync("redirect-font", CancellationToken.None);
            Assert.IsNull(preview, "Redirect outside Fontsource/jsDelivr allowlist must be rejected.");

            // 2. Missing upstream license MUST preserve rights == "unknown" (never fabricate "redistributable").
            var pageFolder = Path.Combine(root.FullName, "page-1");
            await artifactService.CreateAsync(new() { Folder = pageFolder, Type = "page", Title = "Page 1" }, CancellationToken.None);
            var installed = await fontService.InstallIntoArtifactAsync(artifactService, pageFolder, "mystery-font", requestedWeights: [400], requestedStyles: ["normal"], requestedSubsets: ["latin"], projectPath: null, CancellationToken.None);
            Assert.AreEqual("unknown", installed.License);
            Assert.AreEqual("unknown", installed.Rights);

            // 3. Corrupted on-disk font file MUST be repaired on reinstall!
            var fontFile = Path.Combine(pageFolder, installed.Files[0].Replace('/', Path.DirectorySeparatorChar));
            File.WriteAllBytes(fontFile, "CORRUPTED"u8.ToArray());
            await fontService.InstallIntoArtifactAsync(artifactService, pageFolder, "mystery-font", requestedWeights: [400], requestedStyles: ["normal"], requestedSubsets: ["latin"], projectPath: null, CancellationToken.None);
            CollectionAssert.AreEqual(FakeWoff2Bytes, File.ReadAllBytes(fontFile));

            // 4. Unsupported explicit weight MUST throw ArgumentException instead of silently falling back!
            await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
                fontService.InstallIntoArtifactAsync(artifactService, pageFolder, "mystery-font", requestedWeights: [900], requestedStyles: null, requestedSubsets: null, projectPath: null, CancellationToken.None));

            // 5. Incompatible non-array `assets` schema in assets/catalog.json MUST throw without clobbering existing file!
            var customFolder = Path.Combine(root.FullName, "custom-schema");
            await artifactService.CreateAsync(new() { Folder = customFolder, Type = "page", Title = "Custom Schema" }, CancellationToken.None);
            Directory.CreateDirectory(Path.Combine(customFolder, "assets"));
            const string customCatalog = """{"schemaVersion":1,"assets":{"logo":{"path":"assets/logo.svg"}}}""";
            var customCatalogPath = Path.Combine(customFolder, "assets", "catalog.json");
            File.WriteAllText(customCatalogPath, customCatalog);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                fontService.InstallIntoArtifactAsync(artifactService, customFolder, "mystery-font", requestedWeights: [400], requestedStyles: ["normal"], requestedSubsets: ["latin"], projectPath: null, CancellationToken.None));
            Assert.AreEqual(customCatalog, File.ReadAllText(customCatalogPath), "Incompatible catalog.json must remain untouched.");
        }
        finally
        {
            try { root.Delete(recursive: true); } catch (IOException) { }
        }
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage BinaryResponse(byte[] bytes, string mediaType)
    {
        var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        resp.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        return resp;
    }

    private sealed class StubHttpHandler(Func<string, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request.RequestUri!.ToString()));
    }
}
