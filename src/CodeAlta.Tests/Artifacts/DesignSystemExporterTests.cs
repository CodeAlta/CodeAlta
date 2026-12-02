using System.IO.Compression;
using System.Text;
using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Artifacts;
using CodeAlta.Plugin.DesignSystem;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests.Artifacts;

[TestClass]
public sealed class DesignSystemExporterTests
{
    private string _root = null!;

    [TestInitialize]
    public void Setup()
        => _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-ds-exp-" + Guid.NewGuid().ToString("N"))).FullName;

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private ArtifactService CreateService() => new(new ArtifactServiceOptions
    {
        Types = static () =>
        [
            new(PageArtifactType.Contribution, ArtifactsPlugin.Id),
            new(DesignSystemArtifactType.Contribution, DesignSystemPlugin.Id),
        ],
        Exporters = static () => [.. DesignSystemExporters.All.Select(static e => new ArtifactExporterRegistration(e, DesignSystemPlugin.Id))],
    });

    [TestMethod]
    public async Task AllSixExporters_Validate_EmitDeterministicOutput_EnforceAssetRights_AndReportExplicitLosses()
    {
        foreach (var contribution in DesignSystemExporters.All)
        {
            Assert.IsNull(contribution.Validate(), $"Exporter `{contribution.Id}` failed Validate(): {contribution.Validate()}");
        }

        var service = CreateService();
        var dsFolder = Path.Combine(_root, "acme-studio");
        await service.CreateAsync(new()
        {
            Folder = dsFolder,
            Type = DesignSystemArtifactType.TypeId,
            Title = "Acme Studio",
            Input = Json("""{ "preset": "swiss-editorial" }"""),
        }, CancellationToken.None);

        // Add 1 redistributable font + 1 internal-only font to verify asset rights across all exporters.
        Directory.CreateDirectory(Path.Combine(dsFolder, "assets", "fonts"));
        await File.WriteAllBytesAsync(Path.Combine(dsFolder, "assets", "fonts", "acme-sans.woff2"), [0x77, 0x4F, 0x46, 0x32, 0x01]);
        await File.WriteAllBytesAsync(Path.Combine(dsFolder, "assets", "fonts", "corp-proprietary.woff2"), [0x77, 0x4F, 0x46, 0x32, 0x02]);
        await File.WriteAllTextAsync(Path.Combine(dsFolder, "assets", "catalog.json"), """
            {
              "schemaVersion": 1,
              "assets": [
                { "path": "assets/fonts/acme-sans.woff2", "kind": "font", "family": "Acme Sans", "weight": "400", "rights": "redistributable" },
                { "path": "assets/fonts/corp-proprietary.woff2", "kind": "font", "family": "Corp Serif", "weight": "700", "rights": "internal-only" }
              ]
            }
            """);

        // 1. dtcg (source-preserving lossless + includeAssets: true excludes internal-only!) + byte-for-byte determinism check
        var dtcgOut = Path.Combine(_root, "out.dtcg.zip");
        var dtcgOut2 = Path.Combine(_root, "out-2.dtcg.zip");
        var dtcgResult = await service.ExportAsync(dsFolder, "dtcg", dtcgOut, includeReview: false, Json("""{ "includeAssets": true }"""), consent: null, projectPath: null, CancellationToken.None);
        await service.ExportAsync(dsFolder, "dtcg", dtcgOut2, includeReview: false, Json("""{ "includeAssets": true }"""), consent: null, projectPath: null, CancellationToken.None);
        Assert.IsTrue(File.Exists(dtcgOut));
        CollectionAssert.AreEqual(await File.ReadAllBytesAsync(dtcgOut), await File.ReadAllBytesAsync(dtcgOut2), "DTCG ZIP export must be byte-for-byte deterministic.");
        Assert.IsTrue(dtcgResult.Losses.Any(static l => l.Code == "ds.export.assetOmitted"));
        using (var zip = ZipFile.OpenRead(dtcgOut))
        {
            Assert.IsNotNull(zip.GetEntry("tokens/base.tokens.json"));
            Assert.IsNotNull(zip.GetEntry("tokens/theme.resolver.json"));
            Assert.IsNotNull(zip.GetEntry("assets/fonts/acme-sans.woff2"));
            Assert.IsNull(zip.GetEntry("assets/fonts/corp-proprietary.woff2"), "internal-only font must NEVER be included in DTCG zip.");
        }

        // 1b. Flattened DTCG writes nested DTCG groups (never dotted root keys) and validates safe entry names
        var dtcgFlatOut = Path.Combine(_root, "out-flat.dtcg.zip");
        await service.ExportAsync(dsFolder, "dtcg", dtcgFlatOut, includeReview: false, Json("""{ "flattened": true, "mode": "light" }"""), consent: null, projectPath: null, CancellationToken.None);
        using (var flatZip = ZipFile.OpenRead(dtcgFlatOut))
        {
            var flatEntry = flatZip.GetEntry("tokens.light.tokens.json");
            Assert.IsNotNull(flatEntry);
            using var reader = new StreamReader(flatEntry.Open(), Encoding.UTF8);
            using var flatDoc = JsonDocument.Parse(await reader.ReadToEndAsync());
            Assert.IsTrue(flatDoc.RootElement.TryGetProperty("color", out var colorGroup) && colorGroup.TryGetProperty("accent", out _), "Flattened DTCG must use nested groups, not dotted keys.");
            Assert.IsFalse(flatDoc.RootElement.TryGetProperty("color.accent", out _));
        }

        // 2. css-tailwind + determinism
        var cssOut = Path.Combine(_root, "out.css");
        var cssOut2 = Path.Combine(_root, "out-2.css");
        var cssResult = await service.ExportAsync(dsFolder, "css-tailwind", cssOut, includeReview: false, null, consent: null, projectPath: null, CancellationToken.None);
        await service.ExportAsync(dsFolder, "css-tailwind", cssOut2, includeReview: false, null, consent: null, projectPath: null, CancellationToken.None);
        CollectionAssert.AreEqual(await File.ReadAllBytesAsync(cssOut), await File.ReadAllBytesAsync(cssOut2), "CSS/Tailwind export must be byte-for-byte deterministic.");
        var cssText = await File.ReadAllTextAsync(cssOut, Encoding.UTF8);
        StringAssert.Contains(cssText, "@theme inline");
        StringAssert.Contains(cssText, "--ds-color-accent:");
        Assert.IsFalse(cssText.Contains("corp-proprietary.woff2", StringComparison.Ordinal));
        Assert.IsTrue(cssResult.Losses.Any(static l => l.Code == "ds.export.proseOmitted"));
        Assert.IsTrue(cssResult.Losses.Any(static l => l.Code == "ds.export.assetOmitted"));

        // 3. design-md
        var mdOut = Path.Combine(_root, "DESIGN.export.md");
        var mdResult = await service.ExportAsync(dsFolder, "design-md", mdOut, includeReview: false, Json("""{ "mode": "light" }"""), consent: null, projectPath: null, CancellationToken.None);
        var mdText = await File.ReadAllTextAsync(mdOut, Encoding.UTF8);
        StringAssert.Contains(mdText, "---");
        StringAssert.Contains(mdText, "title: \"Acme Studio\"");
        Assert.IsTrue(mdResult.Losses.Any(static l => l.Code == "ds.export.modesDropped"));

        // 4. figma-variables (preserves VARIABLE_ALIAS bindings!) + determinism
        var figmaOut = Path.Combine(_root, "out.figma-variables.json");
        var figmaOut2 = Path.Combine(_root, "out-2.figma-variables.json");
        var figmaResult = await service.ExportAsync(dsFolder, "figma-variables", figmaOut, includeReview: false, Json("""{ "remBasePx": 16 }"""), consent: null, projectPath: null, CancellationToken.None);
        await service.ExportAsync(dsFolder, "figma-variables", figmaOut2, includeReview: false, Json("""{ "remBasePx": 16 }"""), consent: null, projectPath: null, CancellationToken.None);
        var figmaRaw = await File.ReadAllTextAsync(figmaOut);
        CollectionAssert.AreEqual(await File.ReadAllBytesAsync(figmaOut), await File.ReadAllBytesAsync(figmaOut2), "Figma Variables export must be byte-for-byte deterministic.");
        StringAssert.Contains(figmaRaw, "VARIABLE_ALIAS");
        using (var doc = JsonDocument.Parse(figmaRaw))
        {
            Assert.AreEqual("figma-variables", doc.RootElement.GetProperty("format").GetString());
            Assert.IsTrue(doc.RootElement.GetProperty("collections").GetArrayLength() >= 2);
        }

        Assert.IsTrue(figmaResult.Losses.Any(static l => l.Code == "ds.export.compositesSkipped"));
        Assert.IsTrue(figmaResult.Losses.Any(static l => l.Code == "ds.export.fontFallbacksLost"));

        // 5. tokens-studio (preserves structured composite objects!)
        var tsOut = Path.Combine(_root, "out.tokens-studio.json");
        var tsResult = await service.ExportAsync(dsFolder, "tokens-studio", tsOut, includeReview: false, null, consent: null, projectPath: null, CancellationToken.None);
        using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(tsOut)))
        {
            Assert.IsTrue(doc.RootElement.TryGetProperty("global", out var globalSet));
            Assert.IsTrue(doc.RootElement.TryGetProperty("modes/dark", out _));
            Assert.IsTrue(doc.RootElement.TryGetProperty("$themes", out _));
            Assert.IsTrue(doc.RootElement.TryGetProperty("$metadata", out _));
            Assert.AreEqual(JsonValueKind.Object, globalSet.GetProperty("typography").GetProperty("body").GetProperty("value").ValueKind, "Composite typography tokens must preserve structured objects.");
        }

        Assert.IsTrue(tsResult.Losses.Any(static l => l.Code == "ds.export.proseOmitted"));

        // 6. shadcn-theme (theme-only, zero executable components, explicit unmapped roles)
        var shOut = Path.Combine(_root, "out.shadcn-theme.json");
        var shResult = await service.ExportAsync(dsFolder, "shadcn-theme", shOut, includeReview: false, null, consent: null, projectPath: null, CancellationToken.None);
        using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(shOut)))
        {
            Assert.AreEqual("registry:theme", doc.RootElement.GetProperty("type").GetString());
            var vars = doc.RootElement.GetProperty("cssVars");
            Assert.IsTrue(vars.GetProperty("light").TryGetProperty("primary", out _));
            Assert.IsTrue(vars.GetProperty("dark").TryGetProperty("primary", out _));
        }

        Assert.IsTrue(shResult.Losses.Any(static l => l.Code == "ds.export.themeOnly"));
        Assert.IsTrue(shResult.Losses.Any(static l => l.Code == "ds.export.unmappedRoles"));
    }

    [TestMethod]
    public async Task MultiSlotDesignSystems_IsolateCssVariables_AndPackOfflineWithProvidersDeleted()
    {
        var service = CreateService();
        var brandA = Path.Combine(_root, "brand-a");
        var brandB = Path.Combine(_root, "brand-b");
        var pageFolder = Path.Combine(_root, "multi-brand-page");

        await service.CreateAsync(new() { Folder = brandA, Type = DesignSystemArtifactType.TypeId, Title = "Brand A", Input = Json("""{ "preset": "swiss-editorial" }""") }, CancellationToken.None);
        await service.CreateAsync(new() { Folder = brandB, Type = DesignSystemArtifactType.TypeId, Title = "Brand B", Input = Json("""{ "preset": "executive-deck" }""") }, CancellationToken.None);
        await service.RunOperationAsync(brandA, "set-token", Json("""{ "path": "color.accent", "value": "#0F766E", "mode": "light" }"""), null, null, CancellationToken.None);
        await service.RunOperationAsync(brandB, "set-token", Json("""{ "path": "color.accent", "value": "#B91C1C", "mode": "light" }"""), null, null, CancellationToken.None);

        // Bind brand-a into `theme` and brand-b into `partner` on the same page artifact!
        await service.CreateAsync(new()
        {
            Folder = pageFolder,
            Type = PageArtifactType.TypeId,
            Title = "Co-Branded Page",
            Inputs =
            [
                new() { Slot = "theme", ProviderFolder = brandA, ProviderKey = "brand-a" },
                new() { Slot = "partner", ProviderFolder = brandB, ProviderKey = "brand-b" },
            ],
        }, CancellationToken.None);

        var themeCss = await File.ReadAllTextAsync(Path.Combine(pageFolder, "inputs", "theme", "tokens.css"));
        var partnerCss = await File.ReadAllTextAsync(Path.Combine(pageFolder, "inputs", "partner", "tokens.css"));

        // Zero CSS cascade collision: theme uses --ds-*, partner uses --ds-partner-*!
        StringAssert.Contains(themeCss, "--ds-color-accent: #0F766E;");
        StringAssert.Contains(partnerCss, "--ds-partner-color-accent: #B91C1C;");
        Assert.IsFalse(partnerCss.Contains("--ds-color-accent:", StringComparison.Ordinal), "Partner slot must not clobber primary --ds-* custom properties.");

        // Pack consumer to .alta-artifact.zip, delete both upstream providers, unpack into a clean folder -> completely valid offline!
        var zipPath = Path.Combine(_root, "co-branded.alta-artifact.zip");
        await service.PackAsync(pageFolder, zipPath, includeReview: false, consent: null, CancellationToken.None);
        Directory.Delete(brandA, recursive: true);
        Directory.Delete(brandB, recursive: true);

        var unpacked = Path.Combine(_root, "unpacked-offline");
        using var zipStream = File.OpenRead(zipPath);
        var unpackResult = ArtifactArchive.Unpack(zipStream, unpacked);
        Assert.IsTrue(unpackResult.Succeeded, string.Join("; ", unpackResult.Problems.Select(static p => p.Message)));
        var check = await service.CheckAsync(unpacked, null, CancellationToken.None);
        Assert.IsTrue(check.IsValid, string.Join("; ", check.Problems.Select(static p => p.Message)));
        Assert.IsTrue(File.Exists(Path.Combine(unpacked, "inputs", "theme", "tokens.css")));
        Assert.IsTrue(File.Exists(Path.Combine(unpacked, "inputs", "partner", "tokens.css")));
    }

    private static JsonElement Json(string text)
    {
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }
}
