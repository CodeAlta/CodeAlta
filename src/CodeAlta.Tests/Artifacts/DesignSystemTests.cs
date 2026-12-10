using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Artifacts;
using CodeAlta.Plugin.DesignSystem;
using CodeAlta.Testing;

namespace CodeAlta.Tests.Artifacts;

/// <summary>Phase 1 tests for CodeAlta.Plugin.DesignSystem: DTCG 2025.10 tokens, deterministic compiler, WCAG/APCA auditor, presets, and artifact operations.</summary>
[TestClass]
public sealed class DesignSystemTests
{
    private string _root = null!;

    [TestInitialize]
    public void CreateRoot() => Directory.CreateDirectory(_root = Path.Combine(Path.GetTempPath(), "codealta-ds-tests-" + Guid.NewGuid().ToString("N")));

    [TestCleanup]
    public void DeleteRoot() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public void AllSixStarterPresets_CompileDeterministically_AndPassWcag22AAInLightAndDark()
    {
        foreach (var preset in DesignSystemPresets.All)
        {
            var folder = Path.Combine(_root, preset.Id);
            Directory.CreateDirectory(folder);
            DesignSystemPresets.Scaffold(folder, preset.DisplayName, preset);
            var first = DesignSystemCompiler.Compile(folder, preset.DisplayName, force: true);

            Assert.IsTrue(first.Model.IsValid, $"{preset.Id}: {string.Join("; ", first.Model.Diagnostics)}");
            Assert.AreEqual(0, first.Audit.WcagFailureCount,
                $"Preset `{preset.Id}` has WCAG 2.2 AA contrast failures: {string.Join("; ", first.Audit.Contrast.Where(static c => c.WcagStatus == "fail").Select(static c => $"{c.Mode}:{c.ForegroundToken}/{c.BackgroundToken}={c.WcagRatio}"))}");
            Assert.AreEqual("board", first.Board.DefaultView);
            Assert.IsTrue(first.Board.Artboards.Count >= 8, $"{preset.Id} should emit all core spatial artboards.");

            // Byte-identical rebuild check
            var firstCss = File.ReadAllBytes(Path.Combine(folder, "generated", "tokens.css"));
            var firstIndex = File.ReadAllBytes(Path.Combine(folder, "generated", "index.html"));
            var firstReceipt = File.ReadAllBytes(Path.Combine(folder, "generated", "build.json"));

            var second = DesignSystemCompiler.Compile(folder, preset.DisplayName, force: false);
            CollectionAssert.AreEqual(firstCss, File.ReadAllBytes(Path.Combine(folder, "generated", "tokens.css")), $"{preset.Id} tokens.css must be byte-deterministic.");
            CollectionAssert.AreEqual(firstIndex, File.ReadAllBytes(Path.Combine(folder, "generated", "index.html")), $"{preset.Id} generated/index.html must be byte-deterministic.");
            Assert.IsFalse(File.Exists(Path.Combine(folder, "index.html")), $"{preset.Id} must not emit root index.html.");
            CollectionAssert.AreEqual(firstReceipt, File.ReadAllBytes(Path.Combine(folder, "generated", "build.json")), $"{preset.Id} build.json must be byte-deterministic (zero timestamps).");
            Assert.IsFalse(second.DriftBeforeCompile.HasManualEdits);
        }
    }

    [TestMethod]
    public void DtcgResolver_PreservesForeignExtensions_ResolvesAliasesAndPointers_AndDetectsCyclesAndInvalidUnits()
    {
        var folder = Path.Combine(_root, "dtcg");
        Directory.CreateDirectory(Path.Combine(folder, "tokens", "modes"));
        File.WriteAllText(Path.Combine(folder, "tokens", "base.tokens.json"), """
            {
              "color": {
                "$type": "color",
                "brand": {
                  "$value": { "colorSpace": "oklch", "components": [0.55, 0.16, 250], "alpha": 1 },
                  "$extensions": { "com.figma": { "variableId": "VariableID:1:2" } }
                },
                "primary": { "$value": "{color.brand}" },
                "pointerAlias": { "$value": { "$ref": "#/color/primary/$value" } }
              },
              "space": {
                "$type": "dimension",
                "bad": { "$value": { "value": 12, "unit": "parsecs" } }
              }
            }
            """);
        File.WriteAllText(Path.Combine(folder, "tokens", "theme.resolver.json"), """
            {
              "version": "2025.10",
              "sets": { "base": { "sources": [{ "$ref": "base.tokens.json" }] } },
              "modifiers": { "mode": { "default": "light", "contexts": { "light": [] } } },
              "resolutionOrder": [{ "$ref": "#/sets/base" }, { "$ref": "#/modifiers/mode" }]
            }
            """);

        var model = DesignSystemTokens.LoadAndResolve(folder);
        var light = model.ByMode["light"];
        Assert.AreEqual("oklch(0.55 0.16 250)", light["color.brand"].CssValue);
        Assert.IsTrue(light["color.primary"].IsAlias);
        Assert.AreEqual("color.brand", light["color.primary"].AliasTarget);
        Assert.AreEqual("oklch(0.55 0.16 250)", light["color.pointerAlias"].CssValue);
        Assert.IsTrue(model.Diagnostics.Any(static d => d.Code == "ds.token.invalidUnit"));

        // Updating color.brand via SetToken must preserve foreign com.figma $extensions!
        DesignSystemTokens.SetToken(folder, "color.brand", Json("\"#1D4ED8\""), mode: "light");
        var rawAfter = File.ReadAllText(Path.Combine(folder, "tokens", "base.tokens.json"));
        Assert.Contains("com.figma", rawAfter);
        Assert.Contains("VariableID:1:2", rawAfter);
        Assert.Contains("io.codealta", rawAfter);

        // Rename color.brand -> color.cobalt rewrites {color.brand} alias cleanly!
        var (_, rewritten) = DesignSystemTokens.RenameToken(folder, "color.brand", "color.cobalt");
        Assert.AreEqual(1, rewritten);
        var afterRename = DesignSystemTokens.LoadAndResolve(folder);
        Assert.AreEqual("color.cobalt", afterRename.ByMode["light"]["color.primary"].AliasTarget);

        // Cyclic alias is detected as an error diagnostic (never StackOverflow!)
        DesignSystemTokens.SetToken(folder, "color.cobalt", Json("\"{color.primary}\""), mode: "light");
        var cyclic = DesignSystemTokens.LoadAndResolve(folder);
        Assert.IsFalse(cyclic.IsValid);
        Assert.IsTrue(cyclic.Diagnostics.Any(static d => d.Code == "ds.token.cycle"));
    }

    [TestMethod]
    public void Wcag22AA_AndAdvisoryApca_ComputeAccurateContrastAndAlphaCompositing()
    {
        Assert.IsTrue(DesignSystemAuditor.TryParseColor("#000000", out var black));
        Assert.IsTrue(DesignSystemAuditor.TryParseColor("#FFFFFF", out var white));
        Assert.IsTrue(DesignSystemAuditor.TryParseColor("rgba(0, 0, 0, 0.5)", out var halfBlack));
        Assert.IsTrue(DesignSystemAuditor.TryParseColor("oklch(0.6 0.15 240)", out var oklchBlue));

        Assert.AreEqual(21.0, Math.Round(DesignSystemAuditor.ComputeWcagContrast(black, white), 2));
        // Dark text on white has positive APCA Lc (~+106); white text on black has negative APCA Lc (~-108).
        Assert.IsGreaterThan(100.0, DesignSystemAuditor.ComputeApcaLc(black, white));
        Assert.IsLessThan(-100.0, DesignSystemAuditor.ComputeApcaLc(white, black));

        // 50% black composited over white = #808080 (~3.95:1 against white).
        var semiRatio = DesignSystemAuditor.ComputeWcagContrast(halfBlack, white);
        Assert.IsTrue(semiRatio is > 3.8 and < 4.1, $"Expected ~3.95:1 for rgba(0,0,0,0.5) over white, got {semiRatio:0.00}.");
        Assert.IsTrue(oklchBlue.B > oklchBlue.R, "OKLCH hue 240 should convert to blue-dominant sRGB.");
    }

    [TestMethod]
    public async Task DesignSystemArtifactType_EndToEnd_OperationsDriftProtectionProjectionRightsAndPageBinding()
    {
        var service = new ArtifactService(new ArtifactServiceOptions
        {
            Types = static () =>
            [
                new(PageArtifactType.Contribution, ArtifactsPlugin.Id),
                new(DesignSystemArtifactType.Contribution, DesignSystemPlugin.Id),
            ],
        });

        var dsFolder = Path.Combine(_root, "acme-studio");
        var pageFolder = Path.Combine(_root, "q4-page");

        // 1. Create from DESIGN.md import (with both YAML front matter and prose)
        var created = await service.CreateAsync(new()
        {
            Folder = dsFolder,
            Type = DesignSystemArtifactType.TypeId,
            Title = "Acme Studio",
            Input = Json("""
                {
                  "preset": "swiss-editorial",
                  "designMd": "---\ntitle: Acme Studio\ncolors:\n  accent: \"#0F766E\"\n---\n\n# Acme Studio\n\nKeep margins generous and never stack shadows.\n"
                }
                """),
        }, CancellationToken.None);

        Assert.IsTrue((await service.CheckAsync(dsFolder, null, CancellationToken.None)).IsValid);
        var css = File.ReadAllText(Path.Combine(dsFolder, "generated", "tokens.css"));
        Assert.Contains("--ds-color-accent: #0F766E;", css);
        Assert.Contains("Keep margins generous and never stack shadows.", File.ReadAllText(Path.Combine(dsFolder, "DESIGN.md")));

        // 2. set-token is HotApply=true, updates CSS & front matter, preserves prose, and returns Undo!
        var setOutcome = await service.RunOperationAsync(dsFolder, "set-token", Json("""{ "path": "color.accent", "value": "#1E40AF", "mode": "light" }"""), created.Revision, null, CancellationToken.None);
        Assert.IsTrue(setOutcome.HotApplied);
        Assert.IsNotNull(setOutcome.Undo);
        Assert.Contains("--ds-color-accent: #1E40AF;", File.ReadAllText(Path.Combine(dsFolder, "generated", "tokens.css")));
        Assert.Contains("Keep margins generous and never stack shadows.", File.ReadAllText(Path.Combine(dsFolder, "DESIGN.md")));

        // Apply Undo payload restores #0F766E!
        var undoOutcome = await service.RunOperationAsync(dsFolder, setOutcome.Undo!.Operation, setOutcome.Undo.Input, setOutcome.Revision, null, CancellationToken.None);
        Assert.Contains("--ds-color-accent: #0F766E;", File.ReadAllText(Path.Combine(dsFolder, "generated", "tokens.css")));

        // 3. inspect returns declarative Blueprint Inspector fields with contrast metadata
        var inspected = await service.RunOperationAsync(dsFolder, "inspect", Json("""{ "selection": ["color.on-accent"], "mode": "light" }"""), null, null, CancellationToken.None);
        Assert.IsTrue(inspected.Output.HasValue);
        Assert.AreEqual("color.on-accent", inspected.Output.Value.GetProperty("title").GetString());

        // 4. 3-way drift safety: manually editing generated/tokens.css blocks sync unless force=true
        File.AppendAllText(Path.Combine(dsFolder, "generated", "tokens.css"), "\n/* manual user tweak */\n");
        var driftEx = await Assert.ThrowsExactlyAsync<CodeAlta.Plugins.Abstractions.ArtifactOperationException>(async () =>
            await service.RunOperationAsync(dsFolder, "sync", Json("""{}"""), null, null, CancellationToken.None));
        Assert.AreEqual("ds.drift.manualEdits", driftEx.Code);
        await service.RunOperationAsync(dsFolder, "sync", Json("""{ "force": true }"""), null, null, CancellationToken.None);

        // 5. Asset redistribution rights gate on projection: redistributable font copied, internal-only omitted with warning!
        Directory.CreateDirectory(Path.Combine(dsFolder, "assets", "fonts"));
        File.WriteAllBytes(Path.Combine(dsFolder, "assets", "fonts", "open.woff2"), [0x77, 0x4F, 0x46, 0x32, 0x01]);
        File.WriteAllBytes(Path.Combine(dsFolder, "assets", "fonts", "corp-secret.woff2"), [0x77, 0x4F, 0x46, 0x32, 0x02]);
        File.WriteAllText(Path.Combine(dsFolder, "assets", "catalog.json"), """
            {
              "schemaVersion": 1,
              "assets": [
                { "path": "assets/fonts/open.woff2", "kind": "font", "family": "Acme Open", "weight": "400", "rights": "redistributable" },
                { "path": "assets/fonts/corp-secret.woff2", "kind": "font", "family": "Corp Private", "weight": "700", "rights": "internal-only" }
              ]
            }
            """);

        // Bind design-system into a real page artifact!
        var page = await service.CreateAsync(new()
        {
            Folder = pageFolder,
            Type = PageArtifactType.TypeId,
            Title = "Q4 Dashboard",
            Inputs = [new() { Slot = "theme", ProviderFolder = dsFolder, ProviderKey = "acme-studio" }],
        }, CancellationToken.None);

        Assert.IsTrue(File.Exists(Path.Combine(pageFolder, "inputs", "theme", "tokens.css")));
        Assert.IsTrue(File.Exists(Path.Combine(pageFolder, "inputs", "theme", "tokens.json")));
        Assert.IsTrue(File.Exists(Path.Combine(pageFolder, "inputs", "theme", "DESIGN.md")));
        Assert.IsTrue(File.Exists(Path.Combine(pageFolder, "inputs", "theme", "assets", "fonts", "open.woff2")), "Redistributable font must be projected.");
        Assert.IsFalse(File.Exists(Path.Combine(pageFolder, "inputs", "theme", "assets", "fonts", "corp-secret.woff2")), "Internal-only font must NEVER be projected into consumer.");
        Assert.IsFalse(Directory.Exists(Path.Combine(pageFolder, "inputs", "theme", "generated")), "Specimen boards must not bloat consumer projection.");

        var preview = await service.PreviewInputAsync(pageFolder, new() { Slot = "theme", ProviderFolder = dsFolder }, null, CancellationToken.None);
        Assert.IsTrue(preview.Warnings.Any(static w => w.Contains("corp-secret.woff2", StringComparison.Ordinal)), "Projection must explicitly warn about omitted internal-only asset.");
    }

    [TestMethod]
    public async Task Review1Fixes_DataOnlyProjection_ArtboardDrift_WcagRounding_Resolver_AndMultiModeUndo()
    {
        var service = new ArtifactService(new ArtifactServiceOptions
        {
            Types = static () =>
            [
                new(PageArtifactType.Contribution, ArtifactsPlugin.Id),
                new(DesignSystemArtifactType.Contribution, DesignSystemPlugin.Id),
            ],
        });
        var dsFolder = Path.Combine(_root, "review1-ds");
        var pageFolder = Path.Combine(_root, "review1-page");

        await service.CreateAsync(new() { Folder = dsFolder, Type = DesignSystemArtifactType.TypeId, Title = "Review1 Studio", Input = Json("""{ "preset": "swiss-editorial" }""") }, CancellationToken.None);

        // 1. W3C DTCG 2025.10 Resolver emitted by default; invalid/unsupported resolver reports error diagnostic (never silently defaults).
        var resolverJson = File.ReadAllText(Path.Combine(dsFolder, "tokens", "theme.resolver.json"));
        StringAssert.Contains(resolverJson, "\"version\": \"2025.10\"");
        StringAssert.Contains(resolverJson, "\"resolutionOrder\"");
        var badDs = Path.Combine(_root, "bad-resolver");
        Directory.CreateDirectory(Path.Combine(badDs, "tokens"));
        File.WriteAllText(Path.Combine(badDs, "tokens", "theme.resolver.json"), """{ "version": "9999.0" }""");
        var badModel = DesignSystemTokens.LoadAndResolve(badDs);
        Assert.IsFalse(badModel.IsValid);
        Assert.IsTrue(badModel.Diagnostics.Any(static d => d.Code == "ds.resolver.unsupportedVersion"));

        // 2. Data-only projection refuses HTML/JS even when explicitly marked redistributable.
        Directory.CreateDirectory(Path.Combine(dsFolder, "assets", "scripts"));
        File.WriteAllText(Path.Combine(dsFolder, "assets", "scripts", "evil.js"), "alert(1)");
        File.WriteAllText(Path.Combine(dsFolder, "assets", "scripts", "evil.html"), "<script>alert(1)</script>");
        File.WriteAllText(Path.Combine(dsFolder, "assets", "catalog.json"), """
            {
              "schemaVersion": 1,
              "assets": [
                { "path": "assets/scripts/evil.js", "kind": "script", "rights": "redistributable" },
                { "path": "assets/scripts/evil.html", "kind": "page", "rights": "redistributable" }
              ]
            }
            """);
        await service.CreateAsync(new()
        {
            Folder = pageFolder,
            Type = PageArtifactType.TypeId,
            Title = "Consumer Page",
            Inputs = [new() { Slot = "theme", ProviderFolder = dsFolder }],
        }, CancellationToken.None);
        Assert.IsFalse(File.Exists(Path.Combine(pageFolder, "inputs", "theme", "assets", "scripts", "evil.js")));
        Assert.IsFalse(File.Exists(Path.Combine(pageFolder, "inputs", "theme", "assets", "scripts", "evil.html")));

        // 3. Moving an artboard preserves manually edited generated/tokens.css (no silent clobbering!).
        var tokensCssPath = Path.Combine(dsFolder, "generated", "tokens.css");
        var manualComment = "\n/* manual-override-preserved */\n";
        File.AppendAllText(tokensCssPath, manualComment);
        var moveRes = await service.RunOperationAsync(dsFolder, "move-artboard", Json("""{ "id": "colors", "x": 120, "y": 40 }"""), null, null, CancellationToken.None);
        Assert.IsTrue(File.ReadAllText(tokensCssPath).Contains("manual-override-preserved", StringComparison.Ordinal), "move-artboard must not overwrite manual edits to generated/tokens.css.");
        Assert.IsFalse(moveRes.Changed.Contains("generated/tokens.css", StringComparer.Ordinal));
        await service.RunOperationAsync(dsFolder, "sync", Json("""{ "force": true }"""), null, null, CancellationToken.None);

        // 4. apply-import with a non-empty decisions array succeeds via AOT source-generated metadata.
        var importRes = await service.RunOperationAsync(dsFolder, "apply-import", Json("""
            {
              "decisions": [
                { "id": "dec-1", "group": "colors", "title": "Accent conflict", "status": "pending" }
              ]
            }
            """), null, null, CancellationToken.None);
        Assert.IsTrue(importRes.Changed.Contains("meta/decisions.json", StringComparer.Ordinal));
        StringAssert.Contains(File.ReadAllText(Path.Combine(dsFolder, "meta", "decisions.json")), "Accent conflict");

        // 5. WCAG gate compares unrounded ratio (4.49x fails 4.5:1) and flags translucent bg without known backdrop as manual-review.
        // #767676 on #FFFFFF has ratio ~4.54 (pass); #777777 on #FFFFFF has ratio ~4.478 (fail); #767777 is ~4.499 (MUST fail 4.5!).
        var borderlineModel = new DesignSystemResolvedModel
        {
            DefaultMode = "dark",
            Modes = ["dark"],
            ByMode = new Dictionary<string, IReadOnlyDictionary<string, ResolvedDesignToken>>
            {
                ["dark"] = new Dictionary<string, ResolvedDesignToken>
                {
                    ["color.borderline-fg"] = new() { Path = "color.borderline-fg", Id = "1", Type = "color", Group = "color", CssVariable = "--ds-color-borderline-fg", CssValue = "#767777", SourceFile = "tokens/base.tokens.json", ContrastAgainst = "color.white-bg", ContrastRole = "normal-text" },
                    ["color.white-bg"] = new() { Path = "color.white-bg", Id = "2", Type = "color", Group = "color", CssVariable = "--ds-color-white-bg", CssValue = "#FFFFFF", SourceFile = "tokens/base.tokens.json" },
                    ["color.translucent-surface"] = new() { Path = "color.translucent-surface", Id = "3", Type = "color", Group = "color", CssVariable = "--ds-color-translucent-surface", CssValue = "rgba(20, 20, 30, 0.5)", SourceFile = "tokens/base.tokens.json" },
                    ["color.on-translucent"] = new() { Path = "color.on-translucent", Id = "4", Type = "color", Group = "color", CssVariable = "--ds-color-on-translucent", CssValue = "#FFFFFF", SourceFile = "tokens/base.tokens.json", ContrastAgainst = "color.translucent-surface", ContrastRole = "normal-text" },
                },
            },
        };
        var audit = DesignSystemAuditor.Audit(borderlineModel);
        var borderlineEntry = audit.Contrast.Single(static c => c.ForegroundToken == "color.borderline-fg");
        Assert.AreEqual("fail", borderlineEntry.WcagStatus, "Unrounded contrast ~4.499 must NOT round up to pass 4.5:1.");
        var translucentEntry = audit.Contrast.Single(static c => c.ForegroundToken == "color.on-translucent");
        Assert.AreEqual("manual-review", translucentEntry.WcagStatus, "Translucent background with unknown backdrop must report manual-review.");

        // 6. Cross-mode delete-token undo restores DISTINCT light and dark authored values & batch-set-tokens undo deletes newly created tokens.
        await service.RunOperationAsync(dsFolder, "set-token", Json("""{ "path": "color.brand-test", "value": "#112233", "type": "color", "mode": "light" }"""), null, null, CancellationToken.None);
        await service.RunOperationAsync(dsFolder, "set-token", Json("""{ "path": "color.brand-test", "value": "#AABBCC", "type": "color", "mode": "dark" }"""), null, null, CancellationToken.None);
        var delRes = await service.RunOperationAsync(dsFolder, "delete-token", Json("""{ "path": "color.brand-test" }"""), null, null, CancellationToken.None);
        Assert.IsNotNull(delRes.Undo);
        Assert.IsFalse(DesignSystemTokens.LoadAndResolve(dsFolder).ByMode["light"].ContainsKey("color.brand-test"));
        Assert.IsFalse(DesignSystemTokens.LoadAndResolve(dsFolder).ByMode["dark"].ContainsKey("color.brand-test"));
        await service.RunOperationAsync(dsFolder, delRes.Undo!.Operation, delRes.Undo.Input, null, null, CancellationToken.None);
        var afterUndo = DesignSystemTokens.LoadAndResolve(dsFolder);
        Assert.AreEqual("#112233", afterUndo.ByMode["light"]["color.brand-test"].CssValue);
        Assert.AreEqual("#AABBCC", afterUndo.ByMode["dark"]["color.brand-test"].CssValue);

        var batchRes = await service.RunOperationAsync(dsFolder, "batch-set-tokens", Json("""
            {
              "tokens": [
                { "path": "color.newly-added", "value": "#334455", "type": "color" },
                { "path": "color.brand-test", "value": "#000000", "mode": "light" }
              ]
            }
            """), null, null, CancellationToken.None);
        Assert.IsNotNull(batchRes.Undo);
        await service.RunOperationAsync(dsFolder, batchRes.Undo!.Operation, batchRes.Undo.Input, null, null, CancellationToken.None);
        var afterBatchUndo = DesignSystemTokens.LoadAndResolve(dsFolder);
        Assert.IsFalse(afterBatchUndo.ByMode["light"].ContainsKey("color.newly-added"), "Undoing batch-set-tokens must remove newly added tokens.");
        Assert.AreEqual("#112233", afterBatchUndo.ByMode["light"]["color.brand-test"].CssValue);
    }

    [TestMethod]
    public async Task EmptyByDefault_OnboardingArtboard_DocsCustomGroupsPagesAndApplyPreset()
    {
        var service = new ArtifactService(new ArtifactServiceOptions
        {
            Types = static () =>
            [
                new(PageArtifactType.Contribution, ArtifactsPlugin.Id),
                new(DesignSystemArtifactType.Contribution, DesignSystemPlugin.Id),
            ],
        });
        var dsFolder = Path.Combine(_root, "blank-ds");

        // 1. Default creation (no preset) creates an empty design system with a single Overview/Getting Started onboarding artboard.
        await service.CreateAsync(new() { Folder = dsFolder, Type = DesignSystemArtifactType.TypeId, Title = "Plinth Lab" }, CancellationToken.None);
        Assert.IsTrue((await service.CheckAsync(dsFolder, null, CancellationToken.None)).IsValid);

        var initialModel = await service.RunOperationAsync(dsFolder, "get-model", Json("""{}"""), null, null, CancellationToken.None);
        var modelObj = initialModel.Output!.Value;
        Assert.IsTrue(modelObj.GetProperty("isEmpty").GetBoolean());
        Assert.AreEqual(0, modelObj.GetProperty("tokensByMode").GetProperty("light").GetArrayLength());
        Assert.AreEqual(6, modelObj.GetProperty("presets").GetArrayLength());
        var initialBoard = modelObj.GetProperty("board");
        Assert.AreEqual(1, initialBoard.GetProperty("artboards").GetArrayLength());
        Assert.AreEqual("welcome", initialBoard.GetProperty("artboards")[0].GetProperty("id").GetString());
        var welcomeHtml = File.ReadAllText(Path.Combine(dsFolder, "generated", "boards", "welcome.html"));
        StringAssert.Contains(welcomeHtml, "Ask CodeAlta in a Session");
        StringAssert.Contains(welcomeHtml, "Extract from Existing Files");

        // 2. Adding a custom token group (`size.control-md`) with usage notes compiles cleanly onto the Scales & Tokens board.
        await service.RunOperationAsync(dsFolder, "set-token", Json("""
            {
              "path": "size.control-md",
              "value": "36px",
              "type": "dimension",
              "description": "Default height of buttons, inputs, and selects."
            }
            """), null, null, CancellationToken.None);
        var scalesHtml = File.ReadAllText(Path.Combine(dsFolder, "generated", "boards", "spacing-elevation.html"));
        StringAssert.Contains(scalesHtml, "control-md");
        StringAssert.Contains(scalesHtml, "Default height of buttons, inputs, and selects.");

        // 3. Markdown docs (`upsert-doc` / `delete-doc`): creates docs/writing.md, renders formatted Markdown (HTML-escaped), and supports Undo!
        var docRes = await service.RunOperationAsync(dsFolder, "upsert-doc", Json("""
            {
              "id": "writing",
              "title": "Writing & Voice",
              "markdown": "# Writing & Voice\n\nWrite **plain**, direct copy. Avoid `<script>alert(1)</script>`.\n\n- Lead with the object\n- Keep sentences short\n"
            }
            """), null, null, CancellationToken.None);
        Assert.IsNotNull(docRes.Undo);
        Assert.IsTrue(File.Exists(Path.Combine(dsFolder, "docs", "writing.md")));
        var docBoardHtml = File.ReadAllText(Path.Combine(dsFolder, "generated", "boards", "doc-writing.html"));
        StringAssert.Contains(docBoardHtml, "<strong>plain</strong>");
        StringAssert.Contains(docBoardHtml, "&lt;script&gt;alert(1)&lt;/script&gt;");
        Assert.IsFalse(docBoardHtml.Contains("<script>alert(1)</script>", StringComparison.Ordinal));

        // 4. Custom pages & custom artboards (`upsert-page`, `upsert-artboard`, `delete-artboard`, `delete-page`)
        var pageRes = await service.RunOperationAsync(dsFolder, "upsert-page", Json("""{ "name": "Brand Book" }"""), null, null, CancellationToken.None);
        var pageId = pageRes.Output!.Value.GetProperty("id").GetString()!;
        Assert.AreEqual("brand-book", pageId);
        var boardRes = await service.RunOperationAsync(dsFolder, "upsert-artboard", Json("""
            { "page": "brand-book", "title": "Control Sizes", "kind": "tokens", "group": "size" }
            """), null, null, CancellationToken.None);
        var customBoardId = boardRes.Output!.Value.GetProperty("id").GetString()!;
        var customBoardHtml = File.ReadAllText(Path.Combine(dsFolder, "generated", "boards", $"custom-{customBoardId}.html"));
        StringAssert.Contains(customBoardHtml, "control-md");

        await service.RunOperationAsync(dsFolder, "delete-page", Json("""{ "id": "brand-book" }"""), null, null, CancellationToken.None);
        await service.RunOperationAsync(dsFolder, "delete-doc", Json("""{ "id": "writing" }"""), null, null, CancellationToken.None);
        Assert.IsFalse(File.Exists(Path.Combine(dsFolder, "docs", "writing.md")));

        // 4b. Creating a custom doc artboard and deleting its doc prunes both docs/<id>.md and the mounted artboard cleanly.
        var customDocRes = await service.RunOperationAsync(dsFolder, "upsert-artboard", Json("""
            { "page": "foundations", "title": "Voice Guide", "kind": "doc" }
            """), null, null, CancellationToken.None);
        var customDocId = customDocRes.Output!.Value.GetProperty("id").GetString()!;
        Assert.IsTrue(File.Exists(Path.Combine(dsFolder, "docs", $"{customDocId}.md")));
        await service.RunOperationAsync(dsFolder, "delete-doc", Json($$"""{ "id": "{{customDocId}}" }"""), null, null, CancellationToken.None);
        Assert.IsFalse(File.Exists(Path.Combine(dsFolder, "docs", $"{customDocId}.md")));
        var boardAfterDeleteDoc = DesignSystemCompiler.TryLoadExistingBoard(dsFolder);
        Assert.IsNotNull(boardAfterDeleteDoc);
        Assert.IsFalse(boardAfterDeleteDoc.Artboards.Any(a => a.Id == customDocId || a.DocId == customDocId));

        // 5. apply-preset seeds an empty/partial system cleanly with zero WCAG failures.
        var presetRes = await service.RunOperationAsync(dsFolder, "apply-preset", Json("""{ "preset": "warm-paper" }"""), null, null, CancellationToken.None);
        Assert.AreEqual(0, presetRes.Output!.Value.GetProperty("wcagFailures").GetInt32());
        Assert.IsGreaterThan(20, presetRes.Output!.Value.GetProperty("tokens").GetInt32());
        Assert.IsTrue((await service.CheckAsync(dsFolder, null, CancellationToken.None)).IsValid);
    }

    [TestMethod]
    public async Task StagedOperations_ApplyPresetAndSetToken_SucceedWhileSessionProcessRunsInArtifactFolder()
    {
        var service = new ArtifactService(new ArtifactServiceOptions
        {
            Types = static () =>
            [
                new(PageArtifactType.Contribution, ArtifactsPlugin.Id),
                new(DesignSystemArtifactType.Contribution, DesignSystemPlugin.Id),
            ],
        });
        var dsFolder = Path.Combine(_root, "my-design-system1");
        await service.CreateAsync(new() { Folder = dsFolder, Type = DesignSystemArtifactType.TypeId, Title = "my-design-system1" }, CancellationToken.None);

        using Microsoft.Win32.SafeHandles.SafeFileHandle nullHandle = File.OpenNullHandle();
        var startInfo = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/D /Q /C \"echo READY & set /p _= & type generated\\tokens.css\"") { WorkingDirectory = dsFolder, RedirectStandardInput = true, RedirectStandardOutput = true, StandardErrorHandle = nullHandle, CreateNoWindow = true, InheritedHandles = [] }
            : new ProcessStartInfo("/bin/sh", ["-c", "echo READY; read _; cat generated/tokens.css"]) { WorkingDirectory = dsFolder, RedirectStandardInput = true, RedirectStandardOutput = true, StandardErrorHandle = nullHandle, CreateNoWindow = true, InheritedHandles = [] };

        using var process = Process.Start(startInfo)!;
        try
        {
            var readyLine = await process.StandardOutput.ReadLineAsync().WithinAsync(TestTime.Seconds(10));
            Assert.AreEqual("READY", readyLine?.Trim());

            var presetRes = await service.RunOperationAsync(dsFolder, "apply-preset", Json("""{ "preset": "warm-paper" }"""), null, null, CancellationToken.None);
            Assert.AreEqual(0, presetRes.Output!.Value.GetProperty("wcagFailures").GetInt32());

            var setRes = await service.RunOperationAsync(dsFolder, "set-token", Json("""{ "path": "color.accent", "value": "#1E40AF", "mode": "light" }"""), presetRes.Revision, null, CancellationToken.None);
            Assert.IsTrue(setRes.HotApplied);
            Assert.Contains("--ds-color-accent: #1E40AF;", File.ReadAllText(Path.Combine(dsFolder, "generated", "tokens.css")));
            Assert.IsTrue((await service.CheckAsync(dsFolder, null, CancellationToken.None)).IsValid);

            await process.StandardInput.WriteLineAsync("go");
            await process.StandardInput.FlushAsync();
            process.StandardInput.Close();
            var cssFromChild = await process.StandardOutput.ReadToEndAsync().WithinAsync(TestTime.Seconds(10));
            await process.WaitForExitStatusAsync().WithinAsync(TestTime.Seconds(10));
            StringAssert.Contains(cssFromChild, "--ds-color-accent: #1E40AF;");
        }
        finally
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            await process.WaitForExitStatusAsync();
        }
    }

    [TestMethod]
    public async Task CompiledBoardManifest_IncludesDocMetadata_ForGuidelinesDocsAndCustomArtboards()
    {
        var service = new ArtifactService(new ArtifactServiceOptions
        {
            Types = static () =>
            [
                new(PageArtifactType.Contribution, ArtifactsPlugin.Id),
                new(DesignSystemArtifactType.Contribution, DesignSystemPlugin.Id),
            ],
        });
        var dsFolder = Path.Combine(_root, "doc-metadata-test");
        await service.CreateAsync(new() { Folder = dsFolder, Type = DesignSystemArtifactType.TypeId, Title = "Doc Metadata" }, CancellationToken.None);

        var addDocRes = await service.RunOperationAsync(dsFolder, "upsert-doc", Json("""{ "title": "Accessibility", "markdown": "# Accessibility\n\nContrast rules." }"""), null, null, CancellationToken.None);
        var docId = addDocRes.Output!.Value.GetProperty("id").GetString()!;

        var addOverviewBoard = await service.RunOperationAsync(dsFolder, "upsert-artboard", Json("""{ "page": "guidelines", "title": "Overview Copy", "kind": "doc", "docId": "overview" }"""), addDocRes.Revision, null, CancellationToken.None);
        var addNotesBoard = await service.RunOperationAsync(dsFolder, "upsert-artboard", Json("""{ "page": "guidelines", "title": "Scratch Notes", "kind": "notes", "width": 720, "height": 540, "markdown": "# Notes\n\nHello." }"""), addOverviewBoard.Revision, null, CancellationToken.None);
        var notesId = addNotesBoard.Output!.Value.GetProperty("id").GetString()!;

        var boardJson = File.ReadAllText(Path.Combine(dsFolder, "generated", "board.json"));
        var board = JsonSerializer.Deserialize(boardJson, DesignSystemJsonContext.Default.DesignSystemBoardManifest)!;

        var guidelines = board.Artboards.Single(static a => a.Id == "guidelines");
        Assert.AreEqual("overview", guidelines.DocId);
        Assert.AreEqual("DESIGN.md", guidelines.DocPath);
        Assert.AreEqual("doc", guidelines.DocKind);

        var docBoard = board.Artboards.Single(a => a.Id == $"doc-{docId}");
        Assert.AreEqual(docId, docBoard.DocId);
        Assert.AreEqual($"docs/{docId}.md", docBoard.DocPath);
        Assert.AreEqual("doc", docBoard.DocKind);

        var overviewCustom = board.Artboards.Single(static a => a.Title == "Overview Copy");
        Assert.AreEqual("overview", overviewCustom.DocId);
        Assert.AreEqual("DESIGN.md", overviewCustom.DocPath);
        Assert.AreEqual("doc", overviewCustom.DocKind);

        var notesBoard = board.Artboards.Single(a => a.Id == notesId);
        Assert.AreEqual(notesId, notesBoard.DocId);
        Assert.AreEqual($"meta/pages.json#{notesId}", notesBoard.DocPath);
        Assert.AreEqual("notes", notesBoard.DocKind);
        Assert.AreEqual(720, notesBoard.Width);
        Assert.AreEqual(540, notesBoard.Height);
    }

    [TestMethod]
    public async Task MoveArtboards_BatchMovesAndUndoesAtomically()
    {
        var service = new ArtifactService(new ArtifactServiceOptions
        {
            Types = static () =>
            [
                new(PageArtifactType.Contribution, ArtifactsPlugin.Id),
                new(DesignSystemArtifactType.Contribution, DesignSystemPlugin.Id),
            ],
        });
        var dsFolder = Path.Combine(_root, "batch-move-test");
        await service.CreateAsync(new() { Folder = dsFolder, Type = DesignSystemArtifactType.TypeId, Title = "Batch Move", Input = Json("""{ "preset": "warm-paper" }""") }, CancellationToken.None);

        var initial = DesignSystemCompiler.TryLoadExistingBoard(dsFolder)!;
        var first = initial.Artboards[0];
        var second = initial.Artboards[1];

        var moveRes = await service.RunOperationAsync(dsFolder, "move-artboards", Json($$"""
            { "moves": [{ "id": "{{first.Id}}", "x": 120, "y": 240 }, { "id": "{{second.Id}}", "x": 1400, "y": 240 }] }
            """), null, null, CancellationToken.None);
        Assert.IsTrue(moveRes.HotApplied);
        Assert.IsNotNull(moveRes.Undo);
        Assert.AreEqual("move-artboards", moveRes.Undo.Operation);

        var afterMove = DesignSystemCompiler.TryLoadExistingBoard(dsFolder)!;
        var firstMoved = afterMove.Artboards.Single(a => a.Id == first.Id);
        var secondMoved = afterMove.Artboards.Single(a => a.Id == second.Id);
        Assert.AreEqual(120, firstMoved.X);
        Assert.AreEqual(240, firstMoved.Y);
        Assert.AreEqual(1400, secondMoved.X);
        Assert.AreEqual(240, secondMoved.Y);

        var undoRes = await service.RunOperationAsync(dsFolder, moveRes.Undo.Operation, moveRes.Undo.Input, moveRes.Revision, null, CancellationToken.None);
        Assert.IsTrue(undoRes.HotApplied);
        var afterUndo = DesignSystemCompiler.TryLoadExistingBoard(dsFolder)!;
        Assert.AreEqual(first.X, afterUndo.Artboards.Single(a => a.Id == first.Id).X);
        Assert.AreEqual(first.Y, afterUndo.Artboards.Single(a => a.Id == first.Id).Y);
        Assert.AreEqual(second.X, afterUndo.Artboards.Single(a => a.Id == second.Id).X);
        Assert.AreEqual(second.Y, afterUndo.Artboards.Single(a => a.Id == second.Id).Y);
    }

    [TestMethod]
    public async Task ReorderPagesAndOrganizeArtboard_PersistsOrderCrossPageMovesAndCustomRename()
    {
        var service = new ArtifactService(new ArtifactServiceOptions
        {
            Types = static () =>
            [
                new(PageArtifactType.Contribution, ArtifactsPlugin.Id),
                new(DesignSystemArtifactType.Contribution, DesignSystemPlugin.Id),
            ],
        });
        var dsFolder = Path.Combine(_root, "organize-test");
        await service.CreateAsync(new() { Folder = dsFolder, Type = DesignSystemArtifactType.TypeId, Title = "Organize", Input = Json("""{ "preset": "warm-paper" }""") }, CancellationToken.None);

        var initial = DesignSystemCompiler.TryLoadExistingBoard(dsFolder)!;
        var originalPageIds = initial.Pages.Select(static p => p.Id).ToList();
        var reversedPageIds = originalPageIds.AsEnumerable().Reverse().ToList();

        // 1. Reorder pages and verify Undo restores original order.
        var reorderInput = JsonSerializer.Serialize(new { pageIds = reversedPageIds });
        var reorderRes = await service.RunOperationAsync(dsFolder, "reorder-pages", Json(reorderInput), null, null, CancellationToken.None);
        Assert.IsTrue(reorderRes.HotApplied);
        Assert.IsNotNull(reorderRes.Undo);
        var afterReorder = DesignSystemCompiler.TryLoadExistingBoard(dsFolder)!;
        CollectionAssert.AreEqual(reversedPageIds, afterReorder.Pages.Select(static p => p.Id).ToList());

        var undoReorderRes = await service.RunOperationAsync(dsFolder, reorderRes.Undo.Operation, reorderRes.Undo.Input, reorderRes.Revision, null, CancellationToken.None);
        var afterUndoReorder = DesignSystemCompiler.TryLoadExistingBoard(dsFolder)!;
        CollectionAssert.AreEqual(originalPageIds, afterUndoReorder.Pages.Select(static p => p.Id).ToList());

        // 2. Reorder artboards within Foundations.
        var foundationsBoards = afterUndoReorder.Artboards.Where(static a => a.Page == "foundations").Select(static a => a.Id).ToList();
        Assert.IsTrue(foundationsBoards.Count >= 2);
        var moveWithinRes = await service.RunOperationAsync(dsFolder, "organize-artboard", Json($$"""
            { "id": "{{foundationsBoards[1]}}", "targetPage": "foundations", "beforeId": "{{foundationsBoards[0]}}" }
            """), undoReorderRes.Revision, null, CancellationToken.None);
        Assert.IsTrue(moveWithinRes.HotApplied);
        var afterWithin = DesignSystemCompiler.TryLoadExistingBoard(dsFolder)!;
        var foundationsAfter = afterWithin.Artboards.Where(static a => a.Page == "foundations").Select(static a => a.Id).ToList();
        Assert.AreEqual(foundationsBoards[1], foundationsAfter[0]);
        Assert.AreEqual(foundationsBoards[0], foundationsAfter[1]);

        // 3. Move a built-in artboard across pages and verify non-overlapping placement + Undo.
        var moveAcrossRes = await service.RunOperationAsync(dsFolder, "organize-artboard", Json($$"""
            { "id": "{{foundationsBoards[0]}}", "targetPage": "guidelines" }
            """), moveWithinRes.Revision, null, CancellationToken.None);
        var afterAcross = DesignSystemCompiler.TryLoadExistingBoard(dsFolder)!;
        var movedBoard = afterAcross.Artboards.Single(a => a.Id == foundationsBoards[0]);
        var guidelinesBoard = afterAcross.Artboards.Single(static a => a.Id == "guidelines");
        Assert.AreEqual("guidelines", movedBoard.Page);
        Assert.IsTrue(movedBoard.X >= guidelinesBoard.X + guidelinesBoard.Width, "Moved artboard should be placed without overlapping existing artboards on target page.");

        Assert.IsNotNull(moveAcrossRes.Undo);
        var undoAcrossRes = await service.RunOperationAsync(dsFolder, moveAcrossRes.Undo.Operation, moveAcrossRes.Undo.Input, moveAcrossRes.Revision, null, CancellationToken.None);
        var afterUndoAcross = DesignSystemCompiler.TryLoadExistingBoard(dsFolder)!;
        Assert.AreEqual("foundations", afterUndoAcross.Artboards.Single(a => a.Id == foundationsBoards[0]).Page);

        // 4. Rename a custom doc artboard with only { id, title } and verify page/kind/docId are preserved, then move it across pages.
        var addCustomRes = await service.RunOperationAsync(dsFolder, "upsert-artboard", Json("""
            { "page": "foundations", "title": "Token Notes", "kind": "doc" }
            """), undoAcrossRes.Revision, null, CancellationToken.None);
        var customId = addCustomRes.Output!.Value.GetProperty("id").GetString()!;
        var renameRes = await service.RunOperationAsync(dsFolder, "upsert-artboard", Json($$"""
            { "id": "{{customId}}", "title": "Token Rules" }
            """), addCustomRes.Revision, null, CancellationToken.None);
        var afterRename = DesignSystemCompiler.TryLoadExistingBoard(dsFolder)!;
        var renamedCustom = afterRename.Artboards.Single(a => a.Id == customId);
        Assert.AreEqual("Token Rules", renamedCustom.Title);
        Assert.AreEqual("foundations", renamedCustom.Page);
        Assert.AreEqual("doc", renamedCustom.DocKind);
        Assert.AreEqual(customId, renamedCustom.DocId);

        await service.RunOperationAsync(dsFolder, "organize-artboard", Json($$"""
            { "id": "{{customId}}", "targetPage": "guidelines" }
            """), renameRes.Revision, null, CancellationToken.None);
        var afterCustomMove = DesignSystemCompiler.TryLoadExistingBoard(dsFolder)!;
        Assert.AreEqual("guidelines", afterCustomMove.Artboards.Single(a => a.Id == customId).Page);
    }

    [TestMethod]
    public async Task CustomArtboardAutoLayout_AvoidsOverlapsOnFoundationsAndMixedHeightCustomPages()
    {
        var service = new ArtifactService(new ArtifactServiceOptions
        {
            Types = static () =>
            [
                new(PageArtifactType.Contribution, ArtifactsPlugin.Id),
                new(DesignSystemArtifactType.Contribution, DesignSystemPlugin.Id),
            ],
        });

        var dsFolder = Path.Combine(_root, "autolayout-ds");
        await service.CreateAsync(new() { Folder = dsFolder, Type = DesignSystemArtifactType.TypeId, Title = "AutoLayout", Input = Json("""{ "preset": "warm-paper" }""") }, CancellationToken.None);

        // Starter preset must pass static check with zero blocking errors and zero warning-severity problems.
        var initialCheck = await service.CheckAsync(dsFolder, null, CancellationToken.None);
        Assert.IsTrue(initialCheck.IsValid);
        var initialWarnings = initialCheck.Warnings.Where(static w => w.Severity == ArtifactProblemSeverity.Warning).ToList();
        Assert.AreEqual(0, initialWarnings.Count, $"Unexpected initial warnings: {string.Join("; ", initialWarnings.Select(static w => $"{w.Code}: {w.Message}"))}");

        // Adding custom artboards to `foundations` (whose row 1 ends at y=1500) must place them below y=1580 with zero overlaps.
        await service.RunOperationAsync(dsFolder, "upsert-artboard", Json("""
            { "page": "foundations", "title": "High-Contrast Palette", "kind": "notes", "width": 980, "height": 660, "markdown": "# High Contrast\n\nNotes." }
            """), null, null, CancellationToken.None);
        await service.RunOperationAsync(dsFolder, "upsert-artboard", Json("""
            { "page": "foundations", "title": "Elevation Rules", "kind": "notes", "width": 980, "height": 660, "markdown": "# Elevation\n\nNotes." }
            """), null, null, CancellationToken.None);

        // Adding mixed-width/height artboards to a custom page must never overlap.
        await service.RunOperationAsync(dsFolder, "upsert-page", Json("""{ "name": "Showcase" }"""), null, null, CancellationToken.None);
        await service.RunOperationAsync(dsFolder, "upsert-artboard", Json("""
            { "page": "showcase", "title": "Tall Left", "kind": "notes", "width": 1120, "height": 900, "markdown": "# Tall" }
            """), null, null, CancellationToken.None);
        await service.RunOperationAsync(dsFolder, "upsert-artboard", Json("""
            { "page": "showcase", "title": "Narrow Right", "kind": "notes", "width": 640, "height": 540, "markdown": "# Narrow" }
            """), null, null, CancellationToken.None);
        await service.RunOperationAsync(dsFolder, "upsert-artboard", Json("""
            { "page": "showcase", "title": "Second Row", "kind": "notes", "width": 800, "height": 500, "markdown": "# Row 2" }
            """), null, null, CancellationToken.None);

        var check = await service.CheckAsync(dsFolder, null, CancellationToken.None);
        Assert.IsTrue(check.IsValid);
        var warnings = check.Warnings.Where(static w => w.Severity == ArtifactProblemSeverity.Warning).ToList();
        Assert.AreEqual(0, warnings.Count, $"Expected zero layout/static warnings, got: {string.Join("; ", warnings.Select(static w => $"{w.Code}: {w.Message}"))}");

        var board = DesignSystemCompiler.TryLoadExistingBoard(dsFolder)!;
        var hc = board.Artboards.Single(static a => a.Title == "High-Contrast Palette");
        Assert.IsTrue(hc.Y >= 1580, $"Expected custom board on foundations at y >= 1580, got y={hc.Y}.");
        var narrowRight = board.Artboards.Single(static a => a.Title == "Narrow Right");
        Assert.IsTrue(narrowRight.X >= 1184, $"Expected right sibling past wide left board (x >= 1184), got x={narrowRight.X}.");
        var secondRow = board.Artboards.Single(static a => a.Title == "Second Row");
        Assert.IsTrue(secondRow.Y >= 980, $"Expected row 2 below tall left board (y >= 980), got y={secondRow.Y}.");
    }

    [TestMethod]
    public async Task StaticDiagnostics_ReportContrastDriftEmptyGroupMissingDocAndComponentIssuesAsWarnings()
    {
        var service = new ArtifactService(new ArtifactServiceOptions
        {
            Types = static () =>
            [
                new(PageArtifactType.Contribution, ArtifactsPlugin.Id),
                new(DesignSystemArtifactType.Contribution, DesignSystemPlugin.Id),
            ],
        });

        var dsFolder = Path.Combine(_root, "diag-ds");
        await service.CreateAsync(new() { Folder = dsFolder, Type = DesignSystemArtifactType.TypeId, Title = "Diagnostics DS", Input = Json("""{ "preset": "warm-paper" }""") }, CancellationToken.None);

        // 1. Trigger a WCAG 2.2 AA contrast failure (light gray text on light paper surface).
        await service.RunOperationAsync(dsFolder, "set-token", Json("""{ "path": "color.ink-muted", "value": "#D8D2C8", "mode": "light" }"""), null, null, CancellationToken.None);

        // 2. Trigger an empty custom tokens artboard and a broken doc reference in meta/pages.json.
        await service.RunOperationAsync(dsFolder, "upsert-artboard", Json("""{ "page": "foundations", "title": "Empty Scale", "kind": "tokens", "group": "nonexistent-scale" }"""), null, null, CancellationToken.None);
        var pagesConfig = DesignSystemCompiler.LoadPagesConfig(dsFolder);
        pagesConfig = pagesConfig with
        {
            CustomArtboards =
            [
                .. pagesConfig.CustomArtboards,
                new DesignSystemCustomArtboard
                {
                    Id = "broken-doc-board",
                    Page = "guidelines",
                    Title = "Missing Guide",
                    Kind = "doc",
                    DocId = "does-not-exist",
                },
            ],
        };
        DesignSystemCompiler.SavePagesConfig(dsFolder, pagesConfig);

        // 3. Trigger component warnings: undefined --ds-* variable, disallowed tag (<iframe>), disallowed attribute (onclick),
        //    while verifying a locally declared --ds-local-pad variable is NOT flagged.
        await service.RunOperationAsync(dsFolder, "upsert-component", Json("""
            {
              "recipe": {
                "id": "alert-banner",
                "name": "Alert Banner",
                "category": "Feedback",
                "css": ":host { --ds-local-pad: 12px; padding: var(--ds-local-pad); color: var(--ds-color-ink); background: var(--ds-color-nonexistent); }",
                "variants": [
                  {
                    "id": "default",
                    "label": "Default",
                    "root": {
                      "tag": "div",
                      "children": [
                        { "tag": "iframe", "text": "Nope", "attributes": { "onclick": "alert(1)", "role": "status" } }
                      ]
                    }
                  }
                ]
              }
            }
            """), null, null, CancellationToken.None);

        // 4. Trigger drift (manual edit to generated/tokens.css).
        File.AppendAllText(Path.Combine(dsFolder, "generated", "tokens.css"), "\n/* manual edit */\n");

        var check = await service.CheckAsync(dsFolder, null, CancellationToken.None);
        Assert.IsTrue(check.IsValid, "Warnings must keep IsValid == true.");
        Assert.AreEqual(0, check.Errors.Count);

        var warningCodes = check.Warnings.Select(static w => w.Code).ToHashSet(StringComparer.Ordinal);
        Assert.IsTrue(warningCodes.Contains("ds.contrast.wcagFail"), "Expected ds.contrast.wcagFail warning.");
        Assert.IsTrue(warningCodes.Contains("ds.artboard.emptyTokenGroup"), "Expected ds.artboard.emptyTokenGroup warning.");
        Assert.IsTrue(warningCodes.Contains("ds.artboard.missingDoc"), "Expected ds.artboard.missingDoc warning.");
        Assert.IsTrue(warningCodes.Contains("ds.component.undefinedVar"), "Expected ds.component.undefinedVar warning.");
        Assert.IsTrue(warningCodes.Contains("ds.component.disallowedTag"), "Expected ds.component.disallowedTag warning.");
        Assert.IsTrue(warningCodes.Contains("ds.component.disallowedAttribute"), "Expected ds.component.disallowedAttribute warning.");
        Assert.IsTrue(warningCodes.Contains("ds.drift.manualEdits"), "Expected ds.drift.manualEdits warning.");

        // Locally declared --ds-local-pad must NOT be flagged as undefined.
        Assert.IsFalse(check.Warnings.Any(static w => w.Code == "ds.component.undefinedVar" && w.Message.Contains("--ds-local-pad", StringComparison.Ordinal)));
        // Every warning must include an actionable hint.
        Assert.IsTrue(check.Warnings.All(static w => !string.IsNullOrWhiteSpace(w.Hint)));

        // 5. Moving an artboard onto another artboard surfaces board.overlap immediately in outcome.Diagnostics, and moving it clear removes it.
        var overlapMove = await service.RunOperationAsync(dsFolder, "move-artboard", Json("""{ "id": "colors", "x": 100, "y": 100 }"""), null, null, CancellationToken.None);
        Assert.IsNotNull(overlapMove.Diagnostics);
        Assert.IsTrue(overlapMove.Diagnostics.Any(static d => d.Code == "board.overlap" && d.Hint is { Length: > 0 } && d.Hint.Contains("Move artboard", StringComparison.Ordinal)));

        var fixedMove = await service.RunOperationAsync(dsFolder, "move-artboard", Json("""{ "id": "colors", "x": 1044, "y": 0 }"""), overlapMove.Revision, null, CancellationToken.None);
        Assert.IsFalse(fixedMove.Diagnostics?.Any(static d => d.Code == "board.overlap") ?? false);

        // 6. Prepending a new custom artboard in meta/pages.json reserves existing saved custom positions so zero overlap occurs on sync.
        await service.RunOperationAsync(dsFolder, "sync", Json("""{ "force": true }"""), null, null, CancellationToken.None);
        await service.RunOperationAsync(dsFolder, "upsert-page", Json("""{ "name": "Prepend Page" }"""), null, null, CancellationToken.None);
        await service.RunOperationAsync(dsFolder, "upsert-artboard", Json("""{ "page": "prepend-page", "title": "Existing First", "kind": "notes", "markdown": "# First" }"""), null, null, CancellationToken.None);
        var prependPages = DesignSystemCompiler.LoadPagesConfig(dsFolder);
        prependPages = prependPages with
        {
            CustomArtboards =
            [
                new DesignSystemCustomArtboard
                {
                    Id = "prepended-board",
                    Page = "prepend-page",
                    Title = "Prepended Board",
                    Kind = "notes",
                    Markdown = "# Prepended",
                },
                .. prependPages.CustomArtboards,
            ],
        };
        DesignSystemCompiler.SavePagesConfig(dsFolder, prependPages);
        await service.RunOperationAsync(dsFolder, "sync", Json("""{ "force": true }"""), null, null, CancellationToken.None);
        var prependCheck = await service.CheckAsync(dsFolder, null, CancellationToken.None);
        Assert.IsFalse(prependCheck.Warnings.Any(static w => w.Code == "board.overlap"), "Prepended custom artboard must not collide with existing saved custom artboard.");

        // 7. Malformed component recipe (null variant) and slide-only var (--ds-chart-1) in component CSS report warnings without throwing.
        File.WriteAllText(Path.Combine(dsFolder, "components", "broken-variant.json"), """
            {
              "id": "broken-variant",
              "name": "Broken",
              "category": "Test",
              "css": ".x { color: var(--ds-chart-1); }",
              "variants": [null]
            }
            """);
        var recipeCheck = await service.CheckAsync(dsFolder, null, CancellationToken.None);
        Assert.IsTrue(recipeCheck.Warnings.Any(static w => w.Code == "ds.component.invalid" && w.Path == "components/broken-variant.json"));
        Assert.IsTrue(recipeCheck.Warnings.Any(static w => w.Code == "ds.component.undefinedVar" && w.Message.Contains("--ds-chart-1", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task OutOfOrderDocsAndFoundations_PreserveSavedPositionsAndNeverOverlap()
    {
        var service = new ArtifactService(new ArtifactServiceOptions
        {
            Types = static () =>
            [
                new(PageArtifactType.Contribution, ArtifactsPlugin.Id),
                new(DesignSystemArtifactType.Contribution, DesignSystemPlugin.Id),
            ],
        });

        var dsFolder = Path.Combine(_root, "nv83-ds");
        await service.CreateAsync(new() { Folder = dsFolder, Type = DesignSystemArtifactType.TypeId, Title = "Guideline Order" }, CancellationToken.None);

        // 1. Out-of-order foundations: add a scale first, then add color (which sorts before spacing-elevation).
        await service.RunOperationAsync(dsFolder, "set-token", Json("""{ "path": "space.md", "value": "16px", "type": "dimension" }"""), null, null, CancellationToken.None);
        await service.RunOperationAsync(dsFolder, "set-token", Json("""{ "path": "color.surface", "value": "#FAF8F4", "type": "color" }"""), null, null, CancellationToken.None);
        var foundationsCheck = await service.CheckAsync(dsFolder, null, CancellationToken.None);
        Assert.IsFalse(foundationsCheck.Warnings.Any(static w => w.Code == "board.overlap"), "Adding colors after scales must not overlap saved foundation artboards.");

        // 2. Out-of-order guideline docs: add brand & writing, hand-position doc-brand, then add accessibility (sorts before brand), layout, and data-visualization.
        await service.RunOperationAsync(dsFolder, "upsert-doc", Json("""{ "id": "brand", "title": "Brand", "markdown": "# Brand\n\nIdentity." }"""), null, null, CancellationToken.None);
        await service.RunOperationAsync(dsFolder, "upsert-doc", Json("""{ "id": "writing", "title": "Writing", "markdown": "# Writing\n\nVoice." }"""), null, null, CancellationToken.None);
        await service.RunOperationAsync(dsFolder, "move-artboard", Json("""{ "id": "doc-brand", "x": 1400, "y": 100 }"""), null, null, CancellationToken.None);
        await service.RunOperationAsync(dsFolder, "upsert-doc", Json("""{ "id": "accessibility", "title": "Accessibility", "markdown": "# Accessibility\n\nWCAG." }"""), null, null, CancellationToken.None);
        await service.RunOperationAsync(dsFolder, "upsert-doc", Json("""{ "id": "layout", "title": "Layout", "markdown": "# Layout\n\nGrid." }"""), null, null, CancellationToken.None);
        await service.RunOperationAsync(dsFolder, "upsert-doc", Json("""{ "id": "data-visualization", "title": "Data Visualization", "markdown": "# Data Viz\n\nCharts." }"""), null, null, CancellationToken.None);

        var board = DesignSystemCompiler.TryLoadExistingBoard(dsFolder)!;
        var docBrand = board.Artboards.Single(static a => a.Id == "doc-brand");
        Assert.AreEqual(1400, docBrand.X, "Hand-positioned doc-brand X must be preserved.");
        Assert.AreEqual(100, docBrand.Y, "Hand-positioned doc-brand Y must be preserved.");

        var check = await service.CheckAsync(dsFolder, null, CancellationToken.None);
        Assert.IsFalse(
            check.Warnings.Any(static w => w.Code == "board.overlap"),
            $"Expected zero board.overlap warnings after out-of-order doc additions, got: {string.Join("; ", check.Warnings.Where(static w => w.Code == "board.overlap").Select(static w => w.Message))}");
    }

    [TestMethod]
    public async Task LivingSpecimenToolbar_ExposesEveryDeclaredModeAndInitializesFromDefaultMode()
    {
        var service = new ArtifactService(new ArtifactServiceOptions
        {
            Types = static () =>
            [
                new(PageArtifactType.Contribution, ArtifactsPlugin.Id),
                new(DesignSystemArtifactType.Contribution, DesignSystemPlugin.Id),
            ],
        });

        var dsFolder = Path.Combine(_root, "modes-specimen-ds");
        await service.CreateAsync(new() { Folder = dsFolder, Type = DesignSystemArtifactType.TypeId, Title = "Modes Specimen", Input = Json("""{ "preset": "warm-paper" }""") }, CancellationToken.None);
        await service.RunOperationAsync(dsFolder, "set-mode", Json("""{ "mode": "high-contrast" }"""), null, null, CancellationToken.None);

        var indexHtml = File.ReadAllText(Path.Combine(dsFolder, "generated", "index.html"));
        StringAssert.Contains(indexHtml, """data-ds-mode-btn="light" aria-pressed="true">Light</button>""");
        StringAssert.Contains(indexHtml, """data-ds-mode-btn="dark" aria-pressed="false">Dark</button>""");
        StringAssert.Contains(indexHtml, """data-ds-mode-btn="high-contrast" aria-pressed="false">High Contrast</button>""");
        StringAssert.Contains(indexHtml, """<html lang="en" data-ds-mode="light">""");

        // Switch default mode in theme.resolver.json to "dark" and verify specimen initializes dark as pressed and active.
        var resolverPath = Path.Combine(dsFolder, "tokens", "theme.resolver.json");
        File.WriteAllText(resolverPath, File.ReadAllText(resolverPath).Replace("\"default\": \"light\"", "\"default\": \"dark\"", StringComparison.Ordinal));
        await service.RunOperationAsync(dsFolder, "sync", Json("""{ "force": true }"""), null, null, CancellationToken.None);

        var darkDefaultHtml = File.ReadAllText(Path.Combine(dsFolder, "generated", "index.html"));
        StringAssert.Contains(darkDefaultHtml, """<html lang="en" data-ds-mode="dark">""");
        StringAssert.Contains(darkDefaultHtml, """data-ds-mode-btn="dark" aria-pressed="true">Dark</button>""");
        StringAssert.Contains(darkDefaultHtml, """data-ds-mode-btn="light" aria-pressed="false">Light</button>""");
        StringAssert.Contains(darkDefaultHtml, """data-ds-mode-btn="high-contrast" aria-pressed="false">High Contrast</button>""");
    }

    [TestMethod]
    public async Task RunOperation_ReturnsCommittedOutcomeWhenValidatorThrowsOrCancels_AndNeverDowngradesSeverity()
    {
        var throwOnValidate = false;
        var emitErrorFromValidate = false;
        var validateInvoked = false;
        var customType = new CodeAlta.Plugins.Abstractions.ArtifactTypeContribution
        {
            Id = "diag-test-type",
            DisplayName = "Diagnostic Test Type",
            Description = "Test type for post-op diagnostic resilience and severity merging.",
            Handler = new DiagnosticTestArtifactType(
                () =>
                {
                    validateInvoked = true;
                    if (throwOnValidate) throw new InvalidOperationException("validator boom");
                    return emitErrorFromValidate
                        ? [new ArtifactProblem("dup.code", "Same finding", "index.html", ArtifactProblemSeverity.Error, "Error hint")]
                        : [];
                }),
        };

        var service = new ArtifactService(new ArtifactServiceOptions
        {
            Types = () => [new(customType, "test-plugin")],
        });

        var folder = Path.Combine(_root, "resilience-artifact");
        await service.CreateAsync(new() { Folder = folder, Type = "diag-test-type", Title = "Resilience" }, CancellationToken.None);

        // 1. Committed staged mutation still returns Revision, Undo, and check.incomplete warning if validator throws.
        throwOnValidate = true;
        var res = await service.RunOperationAsync(folder, "mutate", null, null, null, CancellationToken.None);
        Assert.AreEqual("mutated", File.ReadAllText(Path.Combine(folder, "state.txt")));
        Assert.IsNotNull(res.Undo);
        Assert.IsTrue(res.Diagnostics?.Any(static d => d.Code == "check.incomplete" && d.Severity == ArtifactProblemSeverity.Warning) ?? false);

        // 2. Operation emits Warning, validator emits Error for the same finding -> merged outcome preserves Error severity!
        throwOnValidate = false;
        emitErrorFromValidate = true;
        var merged = await service.RunOperationAsync(folder, "mutate", null, res.Revision, null, CancellationToken.None);
        var dup = merged.Diagnostics!.Single(static d => d.Code == "dup.code");
        Assert.AreEqual(ArtifactProblemSeverity.Error, dup.Severity, "Error must never be downgraded to Warning.");
        Assert.AreEqual("Error hint", dup.Hint);

        // 3. Unsafe tree (symlink) skips calling plugin ValidateAsync altogether.
        emitErrorFromValidate = false;
        validateInvoked = false;
        var outside = Path.Combine(_root, "outside-secret.txt");
        File.WriteAllText(outside, "secret");
        try
        {
            File.CreateSymbolicLink(Path.Combine(folder, "linked.txt"), outside);
            var linkCheck = await service.CheckAsync(folder, null, CancellationToken.None);
            Assert.IsFalse(linkCheck.IsValid);
            Assert.IsTrue(linkCheck.Errors.Any(static e => e.Code == "archive.link"));
            Assert.IsFalse(validateInvoked, "Plugin ValidateAsync must not run on an artifact tree containing symlinks.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Symlink creation may require Developer Mode on some Windows hosts; skip only the symlink sub-check.
        }
    }

    [TestMethod]
    public void EmitSlidesCss_ValidatesChartSeriesColorsAcrossModes_AndEmitsSlideRoleDefaults()
    {
        var folder = Path.Combine(_root, "rrkw-ds");
        Directory.CreateDirectory(folder);
        DesignSystemPresets.Scaffold(folder, "Chart Check", DesignSystemPresets.Find("swiss-editorial"));

        // Configure patterns/deck.json chartSeries with: one valid color token, one unresolved dotted path, one wrong-type (dimension) token, and one hex literal.
        var deckJsonPath = Path.Combine(folder, "patterns", "deck.json");
        var deckNode = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(deckJsonPath))!.AsObject();
        var chartSeries = new System.Text.Json.Nodes.JsonArray
        {
            "color.accent",
            "color.does.not.exist",
            "space.4",
            "#10B981",
            "rgb(bogus)",
        };
        deckNode["chartSeries"] = chartSeries;
        File.WriteAllText(deckJsonPath, deckNode.ToJsonString());

        var compiled = DesignSystemCompiler.Compile(folder, "Chart Check", force: true);
        var slidesCss = File.ReadAllText(Path.Combine(folder, "generated", "slides.css"));

        // Valid color token and raw hex color are emitted; invalid dotted path, dimension token, and rgb(bogus) are omitted (never IACVT).
        StringAssert.Contains(slidesCss, "--ds-chart-1:");
        StringAssert.Contains(slidesCss, "--ds-chart-4: #10B981;");
        Assert.IsFalse(slidesCss.Contains("color.does.not.exist", StringComparison.Ordinal), "Unresolved dotted token path must not be emitted into slides.css.");
        Assert.IsFalse(slidesCss.Contains("--ds-chart-2:", StringComparison.Ordinal), "Unresolved chart color entry must be omitted.");
        Assert.IsFalse(slidesCss.Contains("--ds-chart-3:", StringComparison.Ordinal), "Non-color token entry must be omitted.");
        Assert.IsFalse(slidesCss.Contains("rgb(bogus)", StringComparison.Ordinal), "Malformed rgb(bogus) literal must be omitted.");

        // Additive --ds-slide-* role defaults are emitted.
        StringAssert.Contains(slidesCss, "--ds-slide-surface:");
        StringAssert.Contains(slidesCss, "--ds-slide-ink:");
        StringAssert.Contains(slidesCss, "--ds-slide-accent:");

        // Explicit diagnostic warnings are recorded for all 3 invalid chartSeries entries.
        var chartDiags = (compiled.SlidesDiagnostics ?? []).Where(static d => d.Code == "designSystem.invalidChartColor").ToList();
        Assert.IsGreaterThanOrEqualTo(3, chartDiags.Count, "Expected invalidChartColor diagnostics for unresolved path, non-color token, and rgb(bogus).");
    }

    [TestMethod]
    public async Task ComponentBoards_SupportTallHeights_ResponsiveGrid_ClampingDiagnostics_AndDynamicSectionLabels()
    {
        var folder = Path.Combine(_root, "tall-boards");
        Directory.CreateDirectory(folder);
        DesignSystemPresets.Scaffold(folder, "Tall DS", DesignSystemPresets.Find("swiss-editorial"));
        Directory.CreateDirectory(Path.Combine(folder, "assets"));
        File.WriteAllText(Path.Combine(folder, "assets", "logo.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 10 10\"></svg>");
        File.WriteAllText(Path.Combine(folder, "assets", "catalog.json"), """{"schemaVersion":1,"assets":[{"path":"assets/logo.svg","kind":"logo","rights":"redistributable"}]}""");
        var manifest = new ArtifactManifest
        {
            SchemaVersion = 1,
            Id = "01a2528c-1111-7000-8000-000000000002",
            Type = DesignSystemArtifactType.TypeId,
            TypeVersion = 1,
            BridgeVersion = "1.0",
            Entry = DesignSystemCompiler.GeneratedIndexDocument,
            Card = new ArtifactCard { Title = "Tall DS" },
        };
        File.WriteAllText(Path.Combine(folder, ArtifactManifest.FileName), JsonSerializer.Serialize(manifest));
        DesignSystemCompiler.Compile(folder, "Tall DS", force: true);

        var dsType = new DesignSystemArtifactType();
        var resizeOp = dsType.Operations.Single(static o => o.Name == "resize-artboard");
        var moveOp = dsType.Operations.Single(static o => o.Name == "move-artboards");
        var upsertBoardOp = dsType.Operations.Single(static o => o.Name == "upsert-artboard");

        // 1. Component boards use the responsive multi-column .ds-comp-grid class.
        var compLightHtml = File.ReadAllText(Path.Combine(folder, "generated", "boards", "components-light.html"));
        StringAssert.Contains(compLightHtml, "ds-comp-grid");

        // 2. Resizing components-light past 4096px (e.g. 7600px) succeeds without clamping.
        var tallResult = await resizeOp.Handler(new CodeAlta.Plugins.Abstractions.ArtifactOperationContext(
            folder,
            manifest,
            Json("""{"id":"components-light","width":1440,"height":7600}""")), CancellationToken.None);
        Assert.IsNotNull(tallResult.Output);
        Assert.AreEqual(1440, tallResult.Output.Value.GetProperty("width").GetDouble());
        Assert.AreEqual(7600, tallResult.Output.Value.GetProperty("height").GetDouble());
        Assert.IsFalse(tallResult.Output.Value.TryGetProperty("clamped", out _), "Height 7600 is within range and must not clamp.");

        // 3. Moving deck-masters and assets below the tall component board moves sec-decks and sec-assets cleanly with zero sectionOverlap.
        await moveOp.Handler(new CodeAlta.Plugins.Abstractions.ArtifactOperationContext(
            folder,
            manifest,
            Json("""{"moves":[{"id":"components-dark","x":1504,"y":0},{"id":"deck-masters","x":0,"y":7760},{"id":"assets","x":0,"y":8600}]}""")), CancellationToken.None);

        var boardAfterMove = DesignSystemCompiler.TryLoadExistingBoard(folder)!;
        var secUi = boardAfterMove.Sections.Single(static s => s.Id == "sec-ui");
        var secDecks = boardAfterMove.Sections.Single(static s => s.Id == "sec-decks");
        Assert.AreEqual(-56, secUi.Y);
        Assert.AreEqual(7704, secDecks.Y);

        var check = ArtifactCheck.Run(folder);
        Assert.IsFalse(check.Warnings.Any(static w => w.Code == "board.invalidSize"), string.Join("; ", check.Warnings.Select(static w => w.Message)));
        Assert.IsFalse(check.Warnings.Any(static w => w.Code == "board.sectionOverlap"), string.Join("; ", check.Warnings.Select(static w => w.Message)));
        Assert.IsFalse(check.Warnings.Any(static w => w.Code == "board.overlap"), string.Join("; ", check.Warnings.Select(static w => w.Message)));

        // 4. Requesting a height above MaxArtboardHeight (16384) clamps AND reports diagnostics in output.
        var clampedResize = await resizeOp.Handler(new CodeAlta.Plugins.Abstractions.ArtifactOperationContext(
            folder,
            manifest,
            Json("""{"id":"components-light","height":25000}""")), CancellationToken.None);
        Assert.AreEqual(DesignSystemArtifactType.MaxArtboardHeight, clampedResize.Output!.Value.GetProperty("height").GetDouble());
        Assert.AreEqual("height", clampedResize.Output.Value.GetProperty("clamped")[0].GetString());
        StringAssert.Contains(clampedResize.Output.Value.GetProperty("warnings")[0].GetString()!, "clamped to 16384");

        // 5. upsert-artboard also accepts tall heights, updates existing board.json dimensions when supplied, preserves omitted ones, and reports clamping.
        var clampedUpsert = await upsertBoardOp.Handler(new CodeAlta.Plugins.Abstractions.ArtifactOperationContext(
            folder,
            manifest,
            Json("""{"id":"giant-notes","page":"foundations","title":"Giant Notes","kind":"notes","markdown":"# Hi","height":20000}""")), CancellationToken.None);
        Assert.AreEqual(DesignSystemArtifactType.MaxArtboardHeight, clampedUpsert.Output!.Value.GetProperty("height").GetDouble());
        Assert.AreEqual("height", clampedUpsert.Output.Value.GetProperty("clamped")[0].GetString());
        Assert.AreEqual(DesignSystemArtifactType.MaxArtboardHeight, DesignSystemCompiler.TryLoadExistingBoard(folder)!.Artboards.Single(static b => b.Id == "giant-notes").Height);

        var updatedExistingHeight = await upsertBoardOp.Handler(new CodeAlta.Plugins.Abstractions.ArtifactOperationContext(
            folder,
            manifest,
            Json("""{"id":"giant-notes","page":"foundations","title":"Giant Notes v2","kind":"notes","markdown":"# Hi 2","height":7600}""")), CancellationToken.None);
        Assert.AreEqual(7600, updatedExistingHeight.Output!.Value.GetProperty("height").GetDouble());
        Assert.AreEqual(7600, DesignSystemCompiler.TryLoadExistingBoard(folder)!.Artboards.Single(static b => b.Id == "giant-notes").Height);

        var omittedHeight = await upsertBoardOp.Handler(new CodeAlta.Plugins.Abstractions.ArtifactOperationContext(
            folder,
            manifest,
            Json("""{"id":"giant-notes","page":"foundations","title":"Giant Notes v3","kind":"notes","markdown":"# Hi 3"}""")), CancellationToken.None);
        Assert.AreEqual(7600, omittedHeight.Output!.Value.GetProperty("height").GetDouble());
        Assert.AreEqual(7600, DesignSystemCompiler.TryLoadExistingBoard(folder)!.Artboards.Single(static b => b.Id == "giant-notes").Height);

        // 6. Tight 64px vertical gap between aligned specimen boards still places sec-decks cleanly at anchorY - 24 with zero sectionOverlap.
        await resizeOp.Handler(new CodeAlta.Plugins.Abstractions.ArtifactOperationContext(
            folder,
            manifest,
            Json("""{"id":"components-light","width":960,"height":700}""")), CancellationToken.None);
        await moveOp.Handler(new CodeAlta.Plugins.Abstractions.ArtifactOperationContext(
            folder,
            manifest,
            Json("""{"moves":[{"id":"deck-masters","x":0,"y":764},{"id":"assets","x":0,"y":1600}]}""")), CancellationToken.None);
        var tightBoard = DesignSystemCompiler.TryLoadExistingBoard(folder)!;
        Assert.AreEqual(740, tightBoard.Sections.Single(static s => s.Id == "sec-decks").Y);
        var tightCheck = ArtifactCheck.Run(folder);
        Assert.IsFalse(tightCheck.Warnings.Any(static w => w.Code == "board.sectionOverlap"), string.Join("; ", tightCheck.Warnings.Select(static w => w.Message)));
    }

    [TestMethod]
    public async Task GeneratedIndex_EnsureGenerated_Remix_Pack_AndLegacySyncMigration_WorkEndToEnd()
    {
        var service = new ArtifactService(new ArtifactServiceOptions
        {
            Types = static () =>
            [
                new(PageArtifactType.Contribution, ArtifactsPlugin.Id),
                new(DesignSystemArtifactType.Contribution, DesignSystemPlugin.Id),
            ],
            Exporters = static () =>
            [
                new(SingleHtmlArtifactExporter.Contribution, ArtifactsPlugin.Id),
            ],
        });

        var dsFolder = Path.Combine(_root, "gen-index-ds");
        var created = await service.CreateAsync(new()
        {
            Folder = dsFolder,
            Type = DesignSystemArtifactType.TypeId,
            Title = "Generated Index DS",
            Input = Json("""{ "preset": "warm-paper" }"""),
        }, CancellationToken.None);
        Assert.AreEqual(DesignSystemCompiler.GeneratedIndexDocument, created.Manifest.Manifest!.Entry);
        Assert.IsTrue(File.Exists(Path.Combine(dsFolder, "generated", "index.html")));
        Assert.IsFalse(File.Exists(Path.Combine(dsFolder, "index.html")));

        var specimenHtml = File.ReadAllText(Path.Combine(dsFolder, "generated", "index.html"));
        StringAssert.Contains(specimenHtml, """href="tokens.css" data-ds-tokens="1">""");
        StringAssert.Contains(specimenHtml, """href="slides.css">""");

        // Simulate a source-only git checkout with generated/ absent.
        Directory.Delete(Path.Combine(dsFolder, "generated"), recursive: true);
        Assert.IsFalse(Directory.Exists(Path.Combine(dsFolder, "generated")));

        // Export and Pack work from source-only folder without mutating it.
        var exportedHtml = Path.Combine(_root, "ds-standalone.html");
        await service.ExportAsync(dsFolder, SingleHtmlArtifactExporter.FormatId, exportedHtml, false, null, null, null, CancellationToken.None);
        Assert.IsTrue(File.Exists(exportedHtml));
        Assert.IsFalse(Directory.Exists(Path.Combine(dsFolder, "generated")), "ExportAsync must not mutate the source folder.");

        var packedZip = Path.Combine(_root, "ds-packed.alta-artifact.zip");
        await service.PackAsync(dsFolder, packedZip, false, null, CancellationToken.None);
        Assert.IsTrue(File.Exists(packedZip));
        Assert.IsFalse(Directory.Exists(Path.Combine(dsFolder, "generated")), "PackAsync must not mutate the source folder.");

        // Remixing a source-only design system compiles generated/ in the new copy automatically.
        var remixedFolder = Path.Combine(_root, "gen-index-ds-remix");
        var remixed = await service.RemixAsync(dsFolder, remixedFolder, "Remixed DS", null, false, CancellationToken.None);
        Assert.IsTrue(File.Exists(Path.Combine(remixedFolder, "generated", "index.html")));
        Assert.AreEqual(DesignSystemCompiler.GeneratedIndexDocument, remixed.Manifest.Manifest!.Entry);

        // EnsureGeneratedAsync compiles missing generated/ on demand for opening a source-only checkout.
        Assert.IsTrue(await service.EnsureGeneratedAsync(dsFolder, null, CancellationToken.None));
        Assert.IsTrue(File.Exists(Path.Combine(dsFolder, "generated", "index.html")));
        Assert.IsFalse(await service.EnsureGeneratedAsync(dsFolder, null, CancellationToken.None), "Second call must be a no-op once generated/ exists.");

        // Legacy sync migration: an older manifest with entry="index.html" migrates cleanly to generated/index.html and removes root index.html.
        var manifestPath = Path.Combine(dsFolder, ArtifactManifest.FileName);
        File.WriteAllText(manifestPath, File.ReadAllText(manifestPath).Replace(DesignSystemCompiler.GeneratedIndexDocument, "index.html", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(dsFolder, "index.html"), "<html>legacy</html>");
        await service.RunOperationAsync(dsFolder, "sync", Json("""{ "force": true }"""), null, null, CancellationToken.None);
        Assert.AreEqual(DesignSystemCompiler.GeneratedIndexDocument, service.Open(dsFolder).Manifest.Manifest!.Entry);
        Assert.IsFalse(File.Exists(Path.Combine(dsFolder, "index.html")));
        Assert.IsTrue(File.Exists(Path.Combine(dsFolder, "generated", "index.html")));
    }

    private sealed class DiagnosticTestArtifactType(Func<IReadOnlyList<ArtifactProblem>> onValidate) : CodeAlta.Plugins.Abstractions.IArtifactType
    {
        public IReadOnlyList<CodeAlta.Plugins.Abstractions.ArtifactOperation> Operations =>
        [
            new()
            {
                Name = "mutate",
                Description = "Mutates state.txt",
                Staged = true,
                Handler = static (ctx, _) =>
                {
                    File.WriteAllText(Path.Combine(ctx.Folder, "state.txt"), "mutated");
                    return new ValueTask<CodeAlta.Plugins.Abstractions.ArtifactOperationResult>(new CodeAlta.Plugins.Abstractions.ArtifactOperationResult
                    {
                        Changed = ["state.txt"],
                        Undo = new("mutate"),
                        Diagnostics = [new ArtifactProblem("dup.code", "Same finding", "index.html", ArtifactProblemSeverity.Warning, "Warning hint")],
                    });
                },
            },
        ];

        public ValueTask<ArtifactManifest> CreateAsync(CodeAlta.Plugins.Abstractions.ArtifactCreateContext context, CancellationToken cancellationToken)
        {
            File.WriteAllText(Path.Combine(context.Folder, "index.html"), "<!doctype html><html><body>ok</body></html>");
            return new(context.Manifest with { Entry = "index.html" });
        }

        public ValueTask<IReadOnlyList<ArtifactProblem>> ValidateAsync(CodeAlta.Plugins.Abstractions.ArtifactTypeContext context, CancellationToken cancellationToken)
            => new(onValidate());
    }

    private static JsonElement Json(string text)
    {
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }
}
