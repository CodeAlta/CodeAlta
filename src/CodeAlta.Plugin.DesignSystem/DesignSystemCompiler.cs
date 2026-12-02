using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeAlta.Artifacts;

namespace CodeAlta.Plugin.DesignSystem;

/// <summary>
/// Pure, byte-deterministic compiler for <c>design-system</c> artifacts.
/// Compiles canonical DTCG tokens, deck patterns, component recipes, asset catalog, and <c>DESIGN.md</c> into:
/// <list type="bullet">
///   <item><c>generated/tokens.css</c> (mode-scoped variables, typography sub-vars, local <c>@font-face</c>)</item>
///   <item><c>generated/slides.css</c> (16:9 presentation canvas &amp; chart series variables)</item>
///   <item><c>generated/board.json</c> + <c>generated/boards/*.html</c> (multi-page spatial artboards for Board View)</item>
///   <item><c>index.html</c> (standalone 7-view offline Living Specimen with Shadow DOM component previews)</item>
///   <item><c>generated/build.json</c> (input &amp; output SHA-256 receipt with zero timestamps for 3-way drift safety)</item>
/// </list>
/// </summary>
public static partial class DesignSystemCompiler
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Result of compiling a design-system artifact.</summary>
    /// <param name="Model">The resolved token model across all modes.</param>
    /// <param name="Audit">The accessibility and structural audit report.</param>
    /// <param name="Board">The generated multi-page artboard manifest.</param>
    /// <param name="Receipt">The deterministic build receipt written to <c>generated/build.json</c>.</param>
    /// <param name="WrittenFiles">All files written relative to the artifact folder.</param>
    /// <param name="DriftBeforeCompile">The 3-way drift state observed prior to writing.</param>
    public sealed record CompileResult(
        DesignSystemResolvedModel Model,
        DesignSystemAuditReport Audit,
        DesignSystemBoardManifest Board,
        DesignSystemBuildReceipt Receipt,
        IReadOnlyList<string> WrittenFiles,
        DesignSystemDriftReport DriftBeforeCompile);

    private static readonly System.Collections.Frozen.FrozenSet<string> KnownCompilerOutputs = System.Collections.Frozen.FrozenSet.ToFrozenSet(
    [
        "generated/tokens.css",
        "generated/slides.css",
        "generated/board.json",
        "generated/boards/overview.html",
        "generated/boards/colors.html",
        "generated/boards/typography.html",
        "generated/boards/spacing-elevation.html",
        "generated/boards/components-light.html",
        "generated/boards/components-dark.html",
        "generated/boards/deck-masters.html",
        "generated/boards/guidelines.html",
        "index.html",
    ], StringComparer.Ordinal);

    /// <summary>Updates only <c>generated/board.json</c> and its receipt digest in <c>generated/build.json</c>, preserving all other generated files.</summary>
    public static IReadOnlyList<string> UpdateBoardLayoutOnly(string artifactFolder, DesignSystemBoardManifest updatedBoard)
    {
        ArgumentException.ThrowIfNullOrEmpty(artifactFolder);
        ArgumentNullException.ThrowIfNull(updatedBoard);
        var boardFull = ArtifactPath.Combine(artifactFolder, "generated/board.json");
        Directory.CreateDirectory(Path.GetDirectoryName(boardFull)!);
        var boardBytes = Utf8.GetBytes(JsonSerializer.Serialize(updatedBoard, DesignSystemJsonContext.Default.DesignSystemBoardManifest) + "\n");
        File.WriteAllBytes(boardFull, boardBytes);

        var written = new List<string> { "generated/board.json" };
        var receiptPath = ArtifactPath.Combine(artifactFolder, "generated/build.json");
        var receiptInfo = new FileInfo(receiptPath);
        if (receiptInfo.Exists && receiptInfo.LinkTarget is null && (receiptInfo.Attributes & FileAttributes.ReparsePoint) == 0)
        {
            try
            {
                var receipt = JsonSerializer.Deserialize(File.ReadAllText(receiptPath, Utf8), DesignSystemJsonContext.Default.DesignSystemBuildReceipt);
                if (receipt is not null)
                {
                    var nextOutputs = new SortedDictionary<string, string>(receipt.Outputs, StringComparer.Ordinal)
                    {
                        ["generated/board.json"] = HashBytes(boardBytes),
                    };
                    var nextReceipt = receipt with { Outputs = nextOutputs };
                    File.WriteAllBytes(receiptPath, Utf8.GetBytes(JsonSerializer.Serialize(nextReceipt, DesignSystemJsonContext.Default.DesignSystemBuildReceipt) + "\n"));
                    written.Add("generated/build.json");
                }
            }
            catch (JsonException)
            {
                // Leave malformed receipt untouched.
            }
        }

        return written;
    }

    /// <summary>Checks 3-way drift between canonical inputs, <c>generated/build.json</c>, and current generated files on disk.</summary>
    public static DesignSystemDriftReport CheckDrift(string artifactFolder)
    {
        ArgumentException.ThrowIfNullOrEmpty(artifactFolder);
        var receiptPath = ArtifactPath.Combine(artifactFolder, "generated/build.json");
        var receiptInfo = new FileInfo(receiptPath);
        if (!receiptInfo.Exists || receiptInfo.LinkTarget is not null || (receiptInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            return new DesignSystemDriftReport(HasReceipt: false, InputsChanged: [], ManualEdits: [], MissingOutputs: []);

        DesignSystemBuildReceipt? receipt;
        try
        {
            receipt = JsonSerializer.Deserialize(File.ReadAllText(receiptPath, Utf8), DesignSystemJsonContext.Default.DesignSystemBuildReceipt);
        }
        catch (JsonException)
        {
            return new DesignSystemDriftReport(HasReceipt: false, InputsChanged: [], ManualEdits: [], MissingOutputs: []);
        }

        if (receipt is null)
            return new DesignSystemDriftReport(HasReceipt: false, InputsChanged: [], ManualEdits: [], MissingOutputs: []);

        var currentInputs = ComputeInputDigests(artifactFolder);
        var inputsChanged = new List<string>();
        foreach (var (path, hash) in currentInputs)
        {
            if (!receipt.Inputs.TryGetValue(path, out var recorded) || !string.Equals(recorded, hash, StringComparison.Ordinal))
                inputsChanged.Add(path);
        }

        foreach (var path in receipt.Inputs.Keys)
        {
            if (!currentInputs.ContainsKey(path)) inputsChanged.Add(path);
        }

        var manualEdits = new List<string>();
        var missingOutputs = new List<string>();
        foreach (var (path, recordedHash) in receipt.Outputs)
        {
            // Never read or hash untrusted/unknown paths supplied by a tampered build receipt.
            if (!KnownCompilerOutputs.Contains(path) || !ArtifactPath.IsSafe(path))
                continue;

            var full = ArtifactPath.Combine(artifactFolder, path);
            var info = new FileInfo(full);
            if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                missingOutputs.Add(path);
                continue;
            }

            var actualHash = HashBytes(File.ReadAllBytes(full));
            if (!string.Equals(actualHash, recordedHash, StringComparison.Ordinal))
                manualEdits.Add(path);
        }

        inputsChanged.Sort(StringComparer.Ordinal);
        manualEdits.Sort(StringComparer.Ordinal);
        missingOutputs.Sort(StringComparer.Ordinal);
        return new DesignSystemDriftReport(HasReceipt: true, inputsChanged, manualEdits, missingOutputs);
    }

    /// <summary>
    /// Compiles the design system in <paramref name="artifactFolder"/> deterministically.
    /// If <paramref name="force"/> is false and generated files were manually edited externally since the last
    /// <c>generated/build.json</c> receipt, throws <see cref="InvalidOperationException"/> rather than silently clobbering.
    /// </summary>
    public static CompileResult Compile(string artifactFolder, string title, bool force = false, DesignSystemBoardManifest? preservedBoardLayout = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(artifactFolder);
        var drift = CheckDrift(artifactFolder);
        if (!force && drift.HasManualEdits)
        {
            throw new InvalidOperationException(
                $"Generated file(s) were edited outside the compiler ({string.Join(", ", drift.ManualEdits)}). Run `sync` with `force: true` to regenerate or import the changes first.");
        }

        var model = DesignSystemTokens.LoadAndResolve(artifactFolder);
        var deck = LoadDeckPatterns(artifactFolder);
        var components = LoadComponents(artifactFolder);
        var assets = LoadAssetCatalog(artifactFolder);
        var decisions = LoadDecisions(artifactFolder);
        var audit = DesignSystemAuditor.Audit(model, assets, artifactFolder);

        // Sync DESIGN.md YAML front matter (preserving prose untouched) before computing input hashes.
        var designMdPath = Path.Combine(artifactFolder, DesignSystemMarkdown.FileName);
        var existingMd = File.Exists(designMdPath) ? File.ReadAllText(designMdPath, Utf8) : $"# {title}\n";
        var syncedMd = DesignSystemMarkdown.SyncFrontMatter(title, model, existingMd);
        var written = new List<string>();
        if (!string.Equals(existingMd.Replace("\r\n", "\n", StringComparison.Ordinal), syncedMd, StringComparison.Ordinal))
        {
            File.WriteAllText(designMdPath, syncedMd, Utf8);
            written.Add(DesignSystemMarkdown.FileName);
        }

        var proseMd = DesignSystemMarkdown.StripFrontMatter(syncedMd);
        var existingBoard = preservedBoardLayout ?? TryLoadExistingBoard(artifactFolder);
        var board = BuildBoardManifest(existingBoard);

        // Build all generated outputs in memory first so hashes & writes are 100% deterministic.
        var outputs = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["generated/tokens.css"] = Utf8.GetBytes(EmitTokensCss(model, assets, slotKey: null, assetUrlPrefix: "../")),
            ["generated/slides.css"] = Utf8.GetBytes(EmitSlidesCss(model, deck, slotKey: null)),
            ["generated/board.json"] = Utf8.GetBytes(JsonSerializer.Serialize(board, DesignSystemJsonContext.Default.DesignSystemBoardManifest) + "\n"),
            ["generated/boards/overview.html"] = Utf8.GetBytes(EmitOverviewBoard(title, model, audit, deck)),
            ["generated/boards/colors.html"] = Utf8.GetBytes(EmitColorsBoard(title, model, audit)),
            ["generated/boards/typography.html"] = Utf8.GetBytes(EmitTypographyBoard(title, model, assets)),
            ["generated/boards/spacing-elevation.html"] = Utf8.GetBytes(EmitSpacingElevationBoard(title, model)),
            ["generated/boards/components-light.html"] = Utf8.GetBytes(EmitComponentsBoard(title, components, mode: "light")),
            ["generated/boards/components-dark.html"] = Utf8.GetBytes(EmitComponentsBoard(title, components, mode: "dark")),
            ["generated/boards/deck-masters.html"] = Utf8.GetBytes(EmitDeckMastersBoard(title, model, deck)),
            ["generated/boards/guidelines.html"] = Utf8.GetBytes(EmitGuidelinesBoard(title, proseMd, decisions, audit)),
            ["index.html"] = Utf8.GetBytes(EmitStandaloneSpecimenHtml(title, model, audit, deck, components, assets, decisions, proseMd)),
        };

        var outputHashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (rel, bytes) in outputs)
        {
            var full = Path.Combine(artifactFolder, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, bytes);
            outputHashes[rel] = HashBytes(bytes);
            written.Add(rel);
        }

        var receipt = new DesignSystemBuildReceipt
        {
            SchemaVersion = 1,
            CompilerVersion = "1.0.0",
            Inputs = ComputeInputDigests(artifactFolder),
            Outputs = outputHashes,
        };
        var receiptBytes = Utf8.GetBytes(JsonSerializer.Serialize(receipt, DesignSystemJsonContext.Default.DesignSystemBuildReceipt) + "\n");
        var receiptFull = Path.Combine(artifactFolder, "generated", "build.json");
        File.WriteAllBytes(receiptFull, receiptBytes);
        written.Add("generated/build.json");

        return new CompileResult(model, audit, board, receipt, written, drift);
    }

    /// <summary>
    /// Emits <c>tokens.css</c> with mode-scoped custom properties, semantic aliases re-emitted at every mode boundary,
    /// expanded typography properties, and <c>@font-face</c> rules for local fonts.
    /// </summary>
    public static string EmitTokensCss(
        DesignSystemResolvedModel model,
        DesignSystemAssetCatalog? assets,
        string? slotKey = null,
        string assetUrlPrefix = "",
        bool redistributableFontsOnly = false)
    {
        var sb = new StringBuilder();
        sb.Append("/* Generated by CodeAlta Design System Compiler. Edit tokens/*.tokens.json and run sync. */\n\n");

        // 1. Local @font-face declarations
        if (assets is not null)
        {
            foreach (var font in assets.Assets.Where(static a => string.Equals(a.Kind, "font", StringComparison.OrdinalIgnoreCase)).OrderBy(static a => a.Path, StringComparer.Ordinal))
            {
                if (redistributableFontsOnly && !string.Equals(font.Rights, "redistributable", StringComparison.OrdinalIgnoreCase))
                    continue;
                var family = string.IsNullOrWhiteSpace(font.Family) ? Path.GetFileNameWithoutExtension(font.Path) : font.Family!;
                var weight = string.IsNullOrWhiteSpace(font.Weight) ? "400" : font.Weight!;
                var style = string.IsNullOrWhiteSpace(font.Style) ? "normal" : font.Style!;
                var format = font.Path.EndsWith(".woff2", StringComparison.OrdinalIgnoreCase) ? "woff2"
                    : font.Path.EndsWith(".woff", StringComparison.OrdinalIgnoreCase) ? "woff"
                    : font.Path.EndsWith(".otf", StringComparison.OrdinalIgnoreCase) ? "opentype"
                    : "truetype";
                sb.Append("@font-face {\n");
                sb.Append("  font-family: \"").Append(EscapeCssString(family)).Append("\";\n");
                sb.Append("  src: url(\"").Append(assetUrlPrefix).Append(font.Path).Append("\") format(\"").Append(format).Append("\");\n");
                sb.Append("  font-weight: ").Append(weight).Append(";\n");
                sb.Append("  font-style: ").Append(style).Append(";\n");
                sb.Append("  font-display: swap;\n");
                sb.Append("}\n\n");
            }
        }

        // 2. Default mode on :root and [data-ds-mode="<default>"]
        var defaultMode = model.DefaultMode;
        if (model.ByMode.TryGetValue(defaultMode, out var defaultTokens))
        {
            sb.Append(":root,\n[data-ds-mode=\"").Append(defaultMode).Append("\"] {\n");
            EmitTokenDeclarations(sb, defaultTokens, slotKey);
            sb.Append("}\n\n");
        }

        // 3. Secondary modes — emit ALL resolved tokens at each mode boundary so nested light/dark aliases never leak!
        foreach (var mode in model.Modes.Where(m => !string.Equals(m, defaultMode, StringComparison.Ordinal)))
        {
            if (!model.ByMode.TryGetValue(mode, out var modeTokens)) continue;
            var selector = string.Equals(mode, "dark", StringComparison.Ordinal)
                ? $"[data-ds-mode=\"{mode}\"],\n:root[data-codealta-theme=\"dark\"]:not([data-ds-mode])"
                : $"[data-ds-mode=\"{mode}\"]";
            sb.Append(selector).Append(" {\n");
            EmitTokenDeclarations(sb, modeTokens, slotKey);
            sb.Append("}\n\n");
        }

        return sb.ToString();
    }

    /// <summary>Emits <c>slides.css</c> for 16:9 presentation decks consuming <c>design.deck-theme/v1</c>.</summary>
    public static string EmitSlidesCss(DesignSystemResolvedModel model, DesignSystemDeckPatterns deck, string? slotKey = null)
    {
        var prefix = string.IsNullOrEmpty(slotKey) || string.Equals(slotKey, "theme", StringComparison.Ordinal)
            ? "--ds-"
            : $"--ds-{slotKey}-";
        var sb = new StringBuilder();
        sb.Append("/* Generated by CodeAlta Design System Compiler (design.deck-theme/v1). */\n");
        sb.Append(":root {\n");
        sb.Append("  ").Append(prefix).Append("slide-width: ").Append(deck.SlideWidth).Append("px;\n");
        sb.Append("  ").Append(prefix).Append("slide-height: ").Append(deck.SlideHeight).Append("px;\n");
        sb.Append("  ").Append(prefix).Append("slide-margin-x: ").Append(deck.MarginX).Append("px;\n");
        sb.Append("  ").Append(prefix).Append("slide-margin-y: ").Append(deck.MarginY).Append("px;\n");

        var defaultTokens = model.ByMode.TryGetValue(model.DefaultMode, out var def) ? def : null;
        for (var i = 0; i < deck.ChartSeries.Count; i++)
        {
            var entry = deck.ChartSeries[i];
            var cssVal = defaultTokens is not null && defaultTokens.ContainsKey(entry)
                ? $"var({DesignSystemTokens.ToCssVariable(entry, slotKey)})"
                : entry;
            sb.Append("  ").Append(prefix).Append("chart-").Append(i + 1).Append(": ").Append(cssVal).Append(";\n");
        }

        sb.Append("}\n");
        return sb.ToString();
    }

    /// <summary>Builds a flat JSON dictionary of resolved tokens per mode for runtime consumption.</summary>
    public static string EmitResolvedTokensJson(DesignSystemResolvedModel model)
    {
        var map = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var mode in model.Modes)
        {
            if (!model.ByMode.TryGetValue(mode, out var tokens)) continue;
            var modeMap = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (path, tok) in tokens.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                modeMap[path] = tok.CssValue;
            }

            map[mode] = modeMap;
        }

        return JsonSerializer.Serialize(map, DesignSystemJsonContext.Default.DictionaryStringDictionaryStringString) + "\n";
    }

    internal static DesignSystemDeckPatterns LoadDeckPatterns(string artifactFolder)
    {
        var path = Path.Combine(artifactFolder, "patterns", "deck.json");
        if (!File.Exists(path)) return new DesignSystemDeckPatterns();
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(path, Utf8), DesignSystemJsonContext.Default.DesignSystemDeckPatterns) ?? new DesignSystemDeckPatterns();
        }
        catch (JsonException)
        {
            return new DesignSystemDeckPatterns();
        }
    }

    internal static IReadOnlyList<DesignSystemComponentRecipe> LoadComponents(string artifactFolder)
    {
        var dir = Path.Combine(artifactFolder, "components");
        if (!Directory.Exists(dir)) return [];
        var list = new List<DesignSystemComponentRecipe>();
        foreach (var file in Directory.GetFiles(dir, "*.json").Order(StringComparer.Ordinal))
        {
            try
            {
                if (JsonSerializer.Deserialize(File.ReadAllText(file, Utf8), DesignSystemJsonContext.Default.DesignSystemComponentRecipe) is { } recipe)
                    list.Add(recipe);
            }
            catch (JsonException)
            {
                // Ignore malformed recipes here; ValidateAsync reports them explicitly.
            }
        }

        return list;
    }

    internal static DesignSystemAssetCatalog LoadAssetCatalog(string artifactFolder)
    {
        var path = Path.Combine(artifactFolder, "assets", "catalog.json");
        if (!File.Exists(path)) return new DesignSystemAssetCatalog();
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(path, Utf8), DesignSystemJsonContext.Default.DesignSystemAssetCatalog) ?? new DesignSystemAssetCatalog();
        }
        catch (JsonException)
        {
            return new DesignSystemAssetCatalog();
        }
    }

    internal static DesignSystemReviewDecisionSet LoadDecisions(string artifactFolder)
    {
        var path = Path.Combine(artifactFolder, "meta", "decisions.json");
        if (!File.Exists(path)) return new DesignSystemReviewDecisionSet();
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(path, Utf8), DesignSystemJsonContext.Default.DesignSystemReviewDecisionSet) ?? new DesignSystemReviewDecisionSet();
        }
        catch (JsonException)
        {
            return new DesignSystemReviewDecisionSet();
        }
    }

    internal static DesignSystemBoardManifest? TryLoadExistingBoard(string artifactFolder)
    {
        var path = Path.Combine(artifactFolder, "generated", "board.json");
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(path, Utf8), DesignSystemJsonContext.Default.DesignSystemBoardManifest);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static DesignSystemBoardManifest BuildBoardManifest(DesignSystemBoardManifest? existing)
    {
        var byId = existing?.Artboards.ToDictionary(static b => b.Id, StringComparer.Ordinal) ?? new Dictionary<string, DesignSystemArtboard>(StringComparer.Ordinal);

        DesignSystemArtboard Board(string id, string page, string title, string file, double x, double y, double w, double h, string? mode = null)
        {
            if (byId.TryGetValue(id, out var prev))
            {
                return prev with { Page = page, File = file, Mode = mode ?? prev.Mode };
            }

            return new DesignSystemArtboard
            {
                Id = id,
                Page = page,
                Title = title,
                File = file,
                X = x,
                Y = y,
                Width = w,
                Height = h,
                Sizing = "fixed",
                Background = "var(--ds-color-surface)",
                Radius = 12,
                Mode = mode,
            };
        }

        return new DesignSystemBoardManifest
        {
            SchemaVersion = 1,
            DefaultView = existing?.DefaultView ?? "board",
            CoverArtboard = existing?.CoverArtboard ?? "overview",
            Pages =
            [
                new("foundations", "Foundations"),
                new("specimens", "UI & Deck Specimens"),
                new("guidelines", "Guidelines & Audit"),
            ],
            Sections =
            [
                new("sec-foundations", "foundations", "Core Foundations", 0, -56),
                new("sec-ui", "specimens", "Light vs. Dark Component Specimens", 0, -56),
                new("sec-decks", "specimens", "Presentation Deck Masters (16:9)", 0, 740),
                new("sec-guidelines", "guidelines", "Editorial Brief & Audit", 0, -56),
            ],
            Artboards =
            [
                Board("overview", "foundations", "System Overview", "generated/boards/overview.html", 0, 0, 980, 680),
                Board("colors", "foundations", "Colors & Contrast", "generated/boards/colors.html", 1044, 0, 980, 680),
                Board("typography", "foundations", "Typography Scale", "generated/boards/typography.html", 0, 760, 980, 740),
                Board("spacing-elevation", "foundations", "Spacing, Radius & Elevation", "generated/boards/spacing-elevation.html", 1044, 760, 980, 740),
                Board("components-light", "specimens", "Components — Light Mode", "generated/boards/components-light.html", 0, 0, 960, 660, "light"),
                Board("components-dark", "specimens", "Components — Dark Mode", "generated/boards/components-dark.html", 1024, 0, 960, 660, "dark"),
                Board("deck-masters", "specimens", "Presentation Deck Masters", "generated/boards/deck-masters.html", 0, 796, 1984, 680),
                Board("guidelines", "guidelines", "Guidelines, Decisions & WCAG Audit", "generated/boards/guidelines.html", 0, 0, 1120, 760),
            ],
        };
    }

    private static void EmitTokenDeclarations(StringBuilder sb, IReadOnlyDictionary<string, ResolvedDesignToken> tokens, string? slotKey)
    {
        foreach (var token in tokens.Values.OrderBy(static t => t.Path, StringComparer.Ordinal))
        {
            var varName = DesignSystemTokens.ToCssVariable(token.Path, slotKey);
            if (string.Equals(token.Type, "typography", StringComparison.Ordinal) && token.ResolvedValue.ValueKind == JsonValueKind.Object)
            {
                // Emit individual typography sub-variables (font-family, font-size, font-weight, line-height, letter-spacing)
                var obj = token.ResolvedValue;
                if (obj.TryGetProperty("fontFamily", out var fam))
                    sb.Append("  ").Append(varName).Append("-family: ").Append(DesignSystemTokens.FormatCssValue("fontFamily", fam, token.Path)).Append(";\n");
                if (obj.TryGetProperty("fontSize", out var sz))
                    sb.Append("  ").Append(varName).Append("-size: ").Append(DesignSystemTokens.FormatCssValue("dimension", sz, token.Path)).Append(";\n");
                if (obj.TryGetProperty("fontWeight", out var wt))
                    sb.Append("  ").Append(varName).Append("-weight: ").Append(DesignSystemTokens.FormatCssValue("fontWeight", wt, token.Path)).Append(";\n");
                if (obj.TryGetProperty("lineHeight", out var lh))
                    sb.Append("  ").Append(varName).Append("-line-height: ").Append(DesignSystemTokens.FormatCssValue("number", lh, token.Path)).Append(";\n");
                if (obj.TryGetProperty("letterSpacing", out var ls))
                    sb.Append("  ").Append(varName).Append("-tracking: ").Append(DesignSystemTokens.FormatCssValue("dimension", ls, token.Path)).Append(";\n");
                sb.Append("  ").Append(varName).Append(": ").Append(token.CssValue).Append(";\n");
            }
            else if (token.IsAlias && token.AliasTarget is { } target && tokens.ContainsKey(target))
            {
                // Emit var(--ds-target) at every mode boundary so nested light/dark overrides resolve cleanly!
                sb.Append("  ").Append(varName).Append(": var(").Append(DesignSystemTokens.ToCssVariable(target, slotKey)).Append(");\n");
            }
            else
            {
                sb.Append("  ").Append(varName).Append(": ").Append(token.CssValue).Append(";\n");
            }
        }
    }

    private static SortedDictionary<string, string> ComputeInputDigests(string artifactFolder)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        void AddFile(string rel)
        {
            if (!ArtifactPath.IsSafe(rel)) return;
            var full = ArtifactPath.Combine(artifactFolder, rel);
            var info = new FileInfo(full);
            if (info.Exists && info.LinkTarget is null && (info.Attributes & FileAttributes.ReparsePoint) == 0)
                result[rel] = HashBytes(File.ReadAllBytes(full));
        }

        void WalkFolder(DirectoryInfo dir, string relPrefix)
        {
            if (!dir.Exists || dir.LinkTarget is not null || (dir.Attributes & FileAttributes.ReparsePoint) != 0) return;
            foreach (var entry in dir.EnumerateFileSystemInfos().OrderBy(static e => e.Name, StringComparer.Ordinal))
            {
                if (entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                var rel = string.IsNullOrEmpty(relPrefix) ? entry.Name : $"{relPrefix}/{entry.Name}";
                if (entry is DirectoryInfo subDir) WalkFolder(subDir, rel);
                else if (entry is FileInfo file) result[rel] = HashBytes(File.ReadAllBytes(file.FullName));
            }
        }

        void AddFolder(string relFolder)
        {
            if (!ArtifactPath.IsSafe(relFolder)) return;
            var full = ArtifactPath.Combine(artifactFolder, relFolder);
            WalkFolder(new DirectoryInfo(full), relFolder);
        }

        AddFile(DesignSystemMarkdown.FileName);
        AddFolder("tokens");
        AddFolder("patterns");
        AddFolder("components");
        AddFolder("assets");
        AddFolder("meta");
        return result;
    }

    private static string HashBytes(byte[] bytes)
        => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string EscapeCssString(string text)
        => text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}
