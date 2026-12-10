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
///   <item><c>generated/index.html</c> (standalone 7-view offline Living Specimen with Shadow DOM component previews)</item>
///   <item><c>generated/build.json</c> (input &amp; output SHA-256 receipt with zero timestamps for 3-way drift safety)</item>
/// </list>
/// </summary>
public static partial class DesignSystemCompiler
{
    /// <summary>Artifact-relative path of the compiled standalone offline Living Specimen document.</summary>
    public const string GeneratedIndexDocument = "generated/index.html";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Result of compiling a design-system artifact.</summary>
    /// <param name="Model">The resolved token model across all modes.</param>
    /// <param name="Audit">The accessibility and structural audit report.</param>
    /// <param name="Board">The generated multi-page artboard manifest.</param>
    /// <param name="Receipt">The deterministic build receipt written to <c>generated/build.json</c>.</param>
    /// <param name="WrittenFiles">All files written relative to the artifact folder.</param>
    /// <param name="DriftBeforeCompile">The 3-way drift state observed prior to writing.</param>
    /// <param name="SlidesDiagnostics">Optional non-fatal diagnostics produced while emitting <c>generated/slides.css</c>.</param>
    public sealed record CompileResult(
        DesignSystemResolvedModel Model,
        DesignSystemAuditReport Audit,
        DesignSystemBoardManifest Board,
        DesignSystemBuildReceipt Receipt,
        IReadOnlyList<string> WrittenFiles,
        DesignSystemDriftReport DriftBeforeCompile,
        IReadOnlyList<ArtifactProblem>? SlidesDiagnostics = null);

    private static bool IsKnownCompilerOutput(string path)
    {
        if (path is "generated/tokens.css" or "generated/slides.css" or "generated/board.json" or GeneratedIndexDocument or "index.html")
            return true;
        if (path.StartsWith("generated/boards/", StringComparison.Ordinal)
            && path.EndsWith(".html", StringComparison.Ordinal))
        {
            var fileName = path["generated/boards/".Length..^".html".Length];
            return fileName.Length is > 0 and <= 96
                && fileName.All(static c => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c is '-' or '_' or '.');
        }

        return false;
    }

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
            if (!IsKnownCompilerOutput(path) || !ArtifactPath.IsSafe(path))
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
        var pagesConfig = LoadPagesConfig(artifactFolder);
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

        var docs = LoadDocs(artifactFolder, title);
        var proseMd = docs.FirstOrDefault(static d => d.IsOverview)?.Markdown ?? DesignSystemMarkdown.StripFrontMatter(syncedMd);
        var customDocs = docs.Where(static d => !d.IsOverview).ToArray();
        var defaultTokens = model.ByMode.TryGetValue(model.DefaultMode, out var defDict) ? defDict : new Dictionary<string, ResolvedDesignToken>();
        var isEmpty = defaultTokens.Count == 0
            && components.Count == 0
            && deck.Masters.Count == 0
            && assets.Assets.Count == 0
            && customDocs.Length == 0
            && pagesConfig.CustomPages.Count == 0
            && pagesConfig.CustomArtboards.Count == 0;

        var existingBoard = preservedBoardLayout ?? TryLoadExistingBoard(artifactFolder);
        var board = BuildBoardManifest(existingBoard, model, components, deck, assets, customDocs, pagesConfig, isEmpty);

        var slidesDiagnostics = new List<ArtifactProblem>();
        var slidesCss = EmitSlidesCss(model, deck, slotKey: null, slidesDiagnostics);
        // Build all generated outputs in memory first so hashes & writes are 100% deterministic.
        var outputs = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["generated/tokens.css"] = Utf8.GetBytes(EmitTokensCss(model, assets, slotKey: null, assetUrlPrefix: "../")),
            ["generated/slides.css"] = Utf8.GetBytes(slidesCss),
            ["generated/board.json"] = Utf8.GetBytes(JsonSerializer.Serialize(board, DesignSystemJsonContext.Default.DesignSystemBoardManifest) + "\n"),
            [GeneratedIndexDocument] = Utf8.GetBytes(EmitStandaloneSpecimenHtml(title, model, audit, deck, components, assets, decisions, docs, isEmpty)),
        };

        var docsById = docs.ToDictionary(static d => d.Id, StringComparer.Ordinal);
        var customArtboardsById = pagesConfig.CustomArtboards.ToDictionary(static a => a.Id, StringComparer.Ordinal);

        foreach (var artboard in board.Artboards)
        {
            if (outputs.ContainsKey(artboard.File)) continue;
            var html = artboard.Id switch
            {
                "welcome" => EmitWelcomeBoard(title),
                "overview" => EmitOverviewBoard(title, model, audit, deck, docs.Count, components.Count, assets.Assets.Count),
                "colors" => EmitColorsBoard(title, model, audit),
                "typography" => EmitTypographyBoard(title, model, assets),
                "spacing-elevation" => EmitSpacingElevationBoard(title, model),
                "components-light" => EmitComponentsBoard(title, components, mode: "light"),
                "components-dark" => EmitComponentsBoard(title, components, mode: "dark"),
                "deck-masters" => EmitDeckMastersBoard(title, model, deck),
                "assets" => EmitAssetsBoard(title, assets),
                "guidelines" => EmitGuidelinesBoard(title, proseMd, decisions, audit),
                _ when artboard.Id.StartsWith("doc-", StringComparison.Ordinal) && docsById.TryGetValue(artboard.Id["doc-".Length..], out var docEntry)
                    => EmitDocBoard(title, docEntry),
                _ when customArtboardsById.TryGetValue(artboard.Id, out var custom)
                    => EmitCustomArtboard(title, custom, model, docsById),
                _ => EmitWelcomeBoard(title),
            };
            outputs[artboard.File] = Utf8.GetBytes(html);
        }

        // Remove stale generated board HTML files from previous compiles (e.g. welcome.html once tokens are added, or deleted custom boards).
        var boardsDir = Path.Combine(artifactFolder, "generated", "boards");
        if (Directory.Exists(boardsDir))
        {
            foreach (var existingFile in Directory.GetFiles(boardsDir, "*.html"))
            {
                var rel = $"generated/boards/{Path.GetFileName(existingFile)}";
                if (!outputs.ContainsKey(rel))
                {
                    try { File.Delete(existingFile); } catch (IOException) { }
                }
            }
        }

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

        return new CompileResult(model, audit, board, receipt, written, drift, slidesDiagnostics);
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
    public static string EmitSlidesCss(DesignSystemResolvedModel model, DesignSystemDeckPatterns deck, string? slotKey = null, IList<ArtifactProblem>? diagnostics = null)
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

        // Additive --ds-slide-* role defaults mapped from validated color & font tokens (never emitting invalid values).
        EmitValidatedRoleDefault(sb, model, prefix, "slide-surface", ["color.surface", "color.bg", "color.background"], slotKey, expectColor: true);
        EmitValidatedRoleDefault(sb, model, prefix, "slide-surface-alt", ["color.surface-alt", "color.surfaceAlt", "color.panel"], slotKey, expectColor: true);
        EmitValidatedRoleDefault(sb, model, prefix, "slide-ink", ["color.ink", "color.text", "color.foreground"], slotKey, expectColor: true);
        EmitValidatedRoleDefault(sb, model, prefix, "slide-ink-muted", ["color.ink-muted", "color.muted", "color.text-muted"], slotKey, expectColor: true);
        EmitValidatedRoleDefault(sb, model, prefix, "slide-accent", ["color.accent", "color.primary", "color.brand"], slotKey, expectColor: true);
        EmitValidatedRoleDefault(sb, model, prefix, "slide-on-accent", ["color.on-accent", "color.onAccent", "color.on-primary"], slotKey, expectColor: true);
        EmitValidatedRoleDefault(sb, model, prefix, "slide-border", ["color.border", "color.line", "color.divider"], slotKey, expectColor: true);
        EmitValidatedRoleDefault(sb, model, prefix, "slide-font-display", ["font.display", "typography.display", "font.heading"], slotKey, expectColor: false);
        EmitValidatedRoleDefault(sb, model, prefix, "slide-font-body", ["font.body", "font.sans", "typography.body"], slotKey, expectColor: false);
        EmitValidatedRoleDefault(sb, model, prefix, "slide-font-mono", ["font.mono", "typography.mono"], slotKey, expectColor: false);

        for (var i = 0; i < deck.ChartSeries.Count; i++)
        {
            var entry = deck.ChartSeries[i]?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(entry)) continue;

            if (IsResolvedColorTokenAcrossModes(model, entry))
            {
                sb.Append("  ").Append(prefix).Append("chart-").Append(i + 1).Append(": var(")
                  .Append(DesignSystemTokens.ToCssVariable(entry, slotKey)).Append(");\n");
            }
            else if (IsValidCssColorLiteral(entry))
            {
                sb.Append("  ").Append(prefix).Append("chart-").Append(i + 1).Append(": ").Append(entry).Append(";\n");
            }
            else
            {
                // Omit unresolved dotted token paths or wrong-type tokens instead of emitting invalid CSS colors
                // that cause IACVT and defeat `var(--ds-chart-N, fallback)`.
                diagnostics?.Add(new ArtifactProblem(
                    "designSystem.invalidChartColor",
                    $"Chart series entry #{i + 1} (`{entry}`) does not resolve to a valid color token in all modes and is not a valid CSS color literal; omitted from slides.css.",
                    "patterns/deck.json"));
            }
        }

        sb.Append("}\n");
        return sb.ToString();
    }

    private static void EmitValidatedRoleDefault(
        StringBuilder sb,
        DesignSystemResolvedModel model,
        string prefix,
        string roleName,
        string[] candidatePaths,
        string? slotKey,
        bool expectColor)
    {
        foreach (var path in candidatePaths)
        {
            var valid = expectColor
                ? IsResolvedColorTokenAcrossModes(model, path)
                : IsResolvedNonEmptyTokenAcrossModes(model, path);
            if (!valid) continue;
            sb.Append("  ").Append(prefix).Append(roleName).Append(": var(")
              .Append(DesignSystemTokens.ToCssVariable(path, slotKey)).Append(");\n");
            return;
        }
    }

    private static bool IsResolvedColorTokenAcrossModes(DesignSystemResolvedModel model, string tokenPath)
    {
        if (model.ByMode.Count == 0) return false;
        foreach (var (_, modeTokens) in model.ByMode)
        {
            if (!modeTokens.TryGetValue(tokenPath, out var tok))
                return false;
            if (!string.Equals(tok.Type, "color", StringComparison.OrdinalIgnoreCase))
                return false;
            if (!IsValidCssColorLiteral(tok.CssValue))
                return false;
        }

        return true;
    }

    private static bool IsResolvedNonEmptyTokenAcrossModes(DesignSystemResolvedModel model, string tokenPath)
    {
        if (model.ByMode.Count == 0) return false;
        foreach (var (_, modeTokens) in model.ByMode)
        {
            if (!modeTokens.TryGetValue(tokenPath, out var tok) || string.IsNullOrWhiteSpace(tok.CssValue))
                return false;
            if (!string.Equals(tok.Type, "fontFamily", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(tok.Type, "typography", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(tok.Type, "string", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (tok.CssValue.Contains(';') || tok.CssValue.Contains('{') || tok.CssValue.Contains('}') || tok.CssValue.Contains("/*", StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    internal static bool IsValidCssColorLiteral(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        if (s.Contains(';') || s.Contains('{') || s.Contains('}') || s.Contains("/*", StringComparison.Ordinal))
            return false;
        var lower = s.ToLowerInvariant();
        if (lower is "transparent" or "currentcolor" or "black" or "white") return true;
        return DesignSystemAuditor.TryParseColor(s, out _);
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

    internal static IReadOnlyList<DesignSystemDocEntry> LoadDocs(string artifactFolder, string title)
    {
        var list = new List<DesignSystemDocEntry>();
        var mdPath = Path.Combine(artifactFolder, DesignSystemMarkdown.FileName);
        var prose = File.Exists(mdPath) ? DesignSystemMarkdown.StripFrontMatter(File.ReadAllText(mdPath, Utf8)) : $"# {title}\n";
        list.Add(new DesignSystemDocEntry("overview", "Overview (DESIGN.md)", DesignSystemMarkdown.FileName, prose, IsOverview: true));

        var docsDir = Path.Combine(artifactFolder, "docs");
        if (Directory.Exists(docsDir))
        {
            var dirInfo = new DirectoryInfo(docsDir);
            if (dirInfo.LinkTarget is null && (dirInfo.Attributes & FileAttributes.ReparsePoint) == 0)
            {
                foreach (var file in dirInfo.EnumerateFiles("*.md").OrderBy(static f => f.Name, StringComparer.Ordinal))
                {
                    if (file.LinkTarget is not null || (file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    var id = Path.GetFileNameWithoutExtension(file.Name);
                    if (!ArtifactName.IsValid(id) || string.Equals(id, "overview", StringComparison.OrdinalIgnoreCase)) continue;
                    var content = File.ReadAllText(file.FullName, Utf8).Replace("\r\n", "\n", StringComparison.Ordinal);
                    var docTitle = ExtractMarkdownTitle(content) ?? PrettifySlug(id);
                    list.Add(new DesignSystemDocEntry(id, docTitle, $"docs/{file.Name}", content, IsOverview: false));
                }
            }
        }

        return list;
    }

    internal static DesignSystemPagesConfig LoadPagesConfig(string artifactFolder)
    {
        var path = Path.Combine(artifactFolder, "meta", "pages.json");
        if (!File.Exists(path)) return new DesignSystemPagesConfig();
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(path, Utf8), DesignSystemJsonContext.Default.DesignSystemPagesConfig) ?? new DesignSystemPagesConfig();
        }
        catch (JsonException)
        {
            return new DesignSystemPagesConfig();
        }
    }

    internal static string SavePagesConfig(string artifactFolder, DesignSystemPagesConfig config)
    {
        const string rel = "meta/pages.json";
        var full = ArtifactPath.Combine(artifactFolder, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, JsonSerializer.Serialize(config, DesignSystemJsonContext.Default.DesignSystemPagesConfig) + "\n", Utf8);
        return rel;
    }

    private static string? ExtractMarkdownTitle(string markdown)
    {
        foreach (var rawLine in markdown.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                var heading = line[2..].Trim();
                return heading.Length > 0 ? heading : null;
            }
            break;
        }
        return null;
    }

    internal static string PrettifySlug(string slug)
    {
        var parts = slug.Split(['-', '_', '.'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return slug;
        return string.Join(' ', parts.Select(static p => p.Length == 0 ? p : char.ToUpperInvariant(p[0]) + p[1..]));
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

    private static DesignSystemBoardManifest BuildBoardManifest(
        DesignSystemBoardManifest? existing,
        DesignSystemResolvedModel model,
        IReadOnlyList<DesignSystemComponentRecipe> components,
        DesignSystemDeckPatterns deck,
        DesignSystemAssetCatalog assets,
        IReadOnlyList<DesignSystemDocEntry> customDocs,
        DesignSystemPagesConfig pagesConfig,
        bool isEmpty)
    {
        var byId = existing?.Artboards.ToDictionary(static b => b.Id, StringComparer.Ordinal) ?? new Dictionary<string, DesignSystemArtboard>(StringComparer.Ordinal);
        var hidden = new HashSet<string>(pagesConfig.HiddenBuiltInArtboards, StringComparer.Ordinal);
        var artboardPages = pagesConfig.ArtboardPages ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var movedInPages = new HashSet<string>(artboardPages.Values, StringComparer.Ordinal);

        string PageName(string id, string defaultName)
            => pagesConfig.PageRenames.TryGetValue(id, out var renamed) && !string.IsNullOrWhiteSpace(renamed) ? renamed : defaultName;

        string EffectivePage(string id, string defaultPage)
            => artboardPages.TryGetValue(id, out var overridePage) && !string.IsNullOrWhiteSpace(overridePage) ? overridePage : defaultPage;

        DesignSystemArtboard Board(
            string id,
            string page,
            string defaultTitle,
            string file,
            double x,
            double y,
            double w,
            double h,
            string? mode = null,
            string? docId = null,
            string? docPath = null,
            string? docKind = null)
        {
            var effectivePage = EffectivePage(id, page);
            var title = pagesConfig.ArtboardRenames.TryGetValue(id, out var renamed) && !string.IsNullOrWhiteSpace(renamed) ? renamed : defaultTitle;
            if (byId.TryGetValue(id, out var prev))
            {
                return prev with { Page = effectivePage, Title = title, File = file, Mode = mode ?? prev.Mode, DocId = docId, DocPath = docPath, DocKind = docKind };
            }

            return new DesignSystemArtboard
            {
                Id = id,
                Page = effectivePage,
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
                DocId = docId,
                DocPath = docPath,
                DocKind = docKind,
            };
        }

        if (isEmpty)
        {
            return new DesignSystemBoardManifest
            {
                SchemaVersion = 1,
                DefaultView = existing?.DefaultView ?? "board",
                CoverArtboard = "welcome",
                Pages = [new("overview", PageName("overview", "Overview"))],
                Sections = [],
                Artboards = [Board("welcome", "overview", "Getting Started", "generated/boards/welcome.html", 0, 0, 1020, 700)],
            };
        }

        var def = model.ByMode.TryGetValue(model.DefaultMode, out var d) ? d : new Dictionary<string, ResolvedDesignToken>();
        var hasColors = def.Values.Any(static t => t.Type == "color");
        var hasTypography = def.Values.Any(static t => t.Type is "fontFamily" or "typography");
        var hasScales = def.Values.Any(static t => t.Type is not ("color" or "fontFamily" or "typography"));
        var hasComponents = components.Count > 0;
        var hasDecks = deck.Masters.Count > 0;
        var hasAssets = assets.Assets.Count > 0;

        var pages = new List<DesignSystemBoardPage>();
        var sections = new List<DesignSystemBoardSection>();
        var artboards = new List<DesignSystemArtboard>();

        // 1. Foundations page
        var foundationBoards = new List<DesignSystemArtboard>();
        var occupiedFoundations = new List<DesignSystemArtboard>();
        foreach (var candidateId in new[] { "overview", "colors", "typography", "spacing-elevation" })
        {
            if (!hidden.Contains(candidateId) && byId.TryGetValue(candidateId, out var saved))
                occupiedFoundations.Add(saved with { Page = EffectivePage(candidateId, "foundations") });
        }

        void AddFoundation(string id, string title, string file, double w, double h)
        {
            var effectivePage = EffectivePage(id, "foundations");
            var isExisting = byId.ContainsKey(id);
            var (px, py) = isExisting ? (0.0, 0.0) : PlaceArtboard(occupiedFoundations, effectivePage, w, h);
            var board = Board(id, "foundations", title, file, px, py, w, h);
            foundationBoards.Add(board);
            if (!isExisting) occupiedFoundations.Add(board);
        }

        if (!hidden.Contains("overview"))
            AddFoundation("overview", "System Overview", "generated/boards/overview.html", 980, 680);
        if (hasColors && !hidden.Contains("colors"))
            AddFoundation("colors", "Colors & Contrast", "generated/boards/colors.html", 980, 680);
        if (hasTypography && !hidden.Contains("typography"))
            AddFoundation("typography", "Typography Scale", "generated/boards/typography.html", 980, 740);
        if (hasScales && !hidden.Contains("spacing-elevation"))
            AddFoundation("spacing-elevation", "Spacing, Radius & Scales", "generated/boards/spacing-elevation.html", 980, 740);

        if (foundationBoards.Count > 0 || pagesConfig.CustomArtboards.Any(static a => a.Page == "foundations") || movedInPages.Contains("foundations"))
        {
            pages.Add(new("foundations", PageName("foundations", "Foundations")));
            sections.Add(new("sec-foundations", "foundations", "Core Foundations", 0, -56));
            artboards.AddRange(foundationBoards);
        }

        // 2. Specimens & Assets page (Components, Deck Masters, Assets)
        var specimenBoards = new List<DesignSystemArtboard>();
        double nextSpecY = 0;
        const double specimenSectionGap = 136.0;
        if (hasComponents)
        {
            var componentBoards = new List<DesignSystemArtboard>();
            if (!hidden.Contains("components-light"))
                componentBoards.Add(Board("components-light", "specimens", "Components — Light Mode", "generated/boards/components-light.html", 0, nextSpecY, 960, 660, "light"));
            if (!hidden.Contains("components-dark"))
                componentBoards.Add(Board("components-dark", "specimens", "Components — Dark Mode", "generated/boards/components-dark.html", 1024, nextSpecY, 960, 660, "dark"));
            if (componentBoards.Count > 0)
            {
                specimenBoards.AddRange(componentBoards);
                var onSpecimens = componentBoards.Where(static b => string.Equals(b.Page, "specimens", StringComparison.Ordinal)).ToArray();
                if (onSpecimens.Length > 0)
                {
                    sections.Add(new("sec-ui", "specimens", "Light vs. Dark Component Specimens", onSpecimens.Min(static b => b.X), onSpecimens.Min(static b => b.Y) - 56));
                    nextSpecY = Math.Max(nextSpecY, onSpecimens.Max(static b => b.Y + b.Height) + specimenSectionGap);
                }
            }
        }
        if (hasDecks && !hidden.Contains("deck-masters"))
        {
            var deckBoard = Board("deck-masters", "specimens", "Presentation Deck Masters", "generated/boards/deck-masters.html", 0, nextSpecY, 1984, 680);
            specimenBoards.Add(deckBoard);
            if (string.Equals(deckBoard.Page, "specimens", StringComparison.Ordinal))
            {
                sections.Add(new("sec-decks", "specimens", "Presentation Deck Masters (16:9)", deckBoard.X, deckBoard.Y - 56));
                nextSpecY = Math.Max(nextSpecY, deckBoard.Y + deckBoard.Height + specimenSectionGap);
            }
        }
        if (hasAssets && !hidden.Contains("assets"))
        {
            var assetsBoard = Board("assets", "specimens", "Assets & Media", "generated/boards/assets.html", 0, nextSpecY, 1120, 680);
            specimenBoards.Add(assetsBoard);
            if (string.Equals(assetsBoard.Page, "specimens", StringComparison.Ordinal))
            {
                sections.Add(new("sec-assets", "specimens", "Brand Assets & Fonts", assetsBoard.X, assetsBoard.Y - 56));
            }
        }
        if (specimenBoards.Count > 0 || pagesConfig.CustomArtboards.Any(static a => a.Page == "specimens") || movedInPages.Contains("specimens"))
        {
            pages.Add(new("specimens", PageName("specimens", "UI & Deck Specimens")));
            artboards.AddRange(specimenBoards);
        }

        // 3. Docs & Guidelines page (DESIGN.md + every custom Markdown doc in docs/*.md not explicitly mounted on a custom board)
        var explicitlyMountedDocs = new HashSet<string>(
            pagesConfig.CustomArtboards.Where(static a => a.Kind == "doc" && !string.IsNullOrWhiteSpace(a.DocId)).Select(static a => a.DocId!),
            StringComparer.Ordinal);
        var guidelineBoards = new List<DesignSystemArtboard>();
        // Reserve all surviving saved positions on the guidelines page first so adding a new doc whose filename sorts
        // before existing docs never collides with a previously placed or hand-positioned guideline board.
        var occupiedGuidelines = new List<DesignSystemArtboard>(artboards);
        if (!hidden.Contains("guidelines") && byId.TryGetValue("guidelines", out var savedGuidelines))
            occupiedGuidelines.Add(savedGuidelines with { Page = EffectivePage("guidelines", "guidelines") });
        foreach (var doc in customDocs)
        {
            if (explicitlyMountedDocs.Contains(doc.Id)) continue;
            var id = $"doc-{doc.Id}";
            if (!hidden.Contains(id) && byId.TryGetValue(id, out var savedDoc))
                occupiedGuidelines.Add(savedDoc with { Page = EffectivePage(id, "guidelines") });
        }

        foreach (var ca in pagesConfig.CustomArtboards)
        {
            if (byId.TryGetValue(ca.Id, out var savedCustom))
                occupiedGuidelines.Add(savedCustom with { Page = EffectivePage(ca.Id, ca.Page) });
        }

        void AddGuideline(string id, string title, string file, string docId, string docPath)
        {
            var effectivePage = EffectivePage(id, "guidelines");
            var isExisting = byId.ContainsKey(id);
            var (px, py) = isExisting ? (0.0, 0.0) : PlaceArtboard(occupiedGuidelines, effectivePage, 1120, 760);
            var board = Board(id, "guidelines", title, file, px, py, 1120, 760, docId: docId, docPath: docPath, docKind: "doc");
            guidelineBoards.Add(board);
            if (!isExisting) occupiedGuidelines.Add(board);
        }

        if (!hidden.Contains("guidelines"))
            AddGuideline("guidelines", "Guidelines, Decisions & WCAG Audit", "generated/boards/guidelines.html", "overview", DesignSystemMarkdown.FileName);
        for (var i = 0; i < customDocs.Count; i++)
        {
            var doc = customDocs[i];
            if (explicitlyMountedDocs.Contains(doc.Id)) continue;
            var id = $"doc-{doc.Id}";
            if (hidden.Contains(id)) continue;
            AddGuideline(id, doc.Title, $"generated/boards/{id}.html", doc.Id, doc.Path);
        }
        if (guidelineBoards.Count > 0 || pagesConfig.CustomArtboards.Any(static a => a.Page == "guidelines") || movedInPages.Contains("guidelines"))
        {
            pages.Add(new("guidelines", PageName("guidelines", "Guidelines & Audit")));
            sections.Add(new("sec-guidelines", "guidelines", "Editorial Brief & Docs", 0, -56));
            artboards.AddRange(guidelineBoards);
        }

        // 4. Custom Pages & Custom Artboards from meta/pages.json
        var pageIds = new HashSet<string>(pages.Select(static p => p.Id), StringComparer.Ordinal);
        foreach (var cp in pagesConfig.CustomPages)
        {
            if (pageIds.Add(cp.Id))
                pages.Add(new(cp.Id, PageName(cp.Id, cp.Name)));
        }

        var customDocById = customDocs.ToDictionary(static d => d.Id, StringComparer.Ordinal);
        // Reserve all surviving saved positions before placing brand-new custom artboards so prepending a new entry
        // in meta/pages.json never takes the origin occupied by a later existing custom artboard.
        var occupied = new List<DesignSystemArtboard>(artboards);
        foreach (var ca in pagesConfig.CustomArtboards)
        {
            if (byId.TryGetValue(ca.Id, out var saved))
                occupied.Add(saved with { Page = EffectivePage(ca.Id, ca.Page) });
        }

        foreach (var ca in pagesConfig.CustomArtboards)
        {
            var effectivePage = EffectivePage(ca.Id, ca.Page);
            if (!pageIds.Contains(effectivePage))
            {
                pageIds.Add(effectivePage);
                pages.Add(new(effectivePage, PageName(effectivePage, PrettifySlug(effectivePage))));
            }

            string? caDocId = null;
            string? caDocPath = null;
            string? caDocKind = null;
            if (string.Equals(ca.Kind, "doc", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(ca.DocId))
            {
                caDocId = ca.DocId;
                caDocPath = string.Equals(ca.DocId, "overview", StringComparison.Ordinal)
                    ? DesignSystemMarkdown.FileName
                    : (customDocById.TryGetValue(ca.DocId, out var linked) ? linked.Path : $"docs/{ca.DocId}.md");
                caDocKind = "doc";
            }
            else if (!string.Equals(ca.Kind, "tokens", StringComparison.OrdinalIgnoreCase))
            {
                caDocId = ca.Id;
                caDocPath = $"meta/pages.json#{ca.Id}";
                caDocKind = "notes";
            }

            var isExisting = byId.ContainsKey(ca.Id);
            var (placeX, placeY) = isExisting ? (0.0, 0.0) : PlaceArtboard(occupied, effectivePage, ca.Width, ca.Height);
            var placed = Board(ca.Id, ca.Page, ca.Title, $"generated/boards/custom-{ca.Id}.html", placeX, placeY, ca.Width, ca.Height, ca.Mode, caDocId, caDocPath, caDocKind);
            artboards.Add(placed);
            if (!isExisting) occupied.Add(placed);
        }

        // Ensure any target page referenced by an artboard page override exists in pages.
        foreach (var b in artboards)
        {
            if (pageIds.Add(b.Page))
                pages.Add(new(b.Page, PageName(b.Page, PrettifySlug(b.Page))));
        }

        // Guarantee at least one page and artboard so board.json is always valid.
        if (artboards.Count == 0)
        {
            if (pages.Count == 0) pages.Add(new("overview", PageName("overview", "Overview")));
            artboards.Add(Board("welcome", pages[0].Id, "Getting Started", "generated/boards/welcome.html", 0, 0, 1020, 700));
        }

        // Apply non-overlapping placement for artboards that just moved to a different page.
        for (var i = 0; i < artboards.Count; i++)
        {
            var b = artboards[i];
            if (byId.TryGetValue(b.Id, out var prev) && !string.Equals(prev.Page, b.Page, StringComparison.Ordinal))
            {
                var peers = artboards.Where(other => other.Id != b.Id && string.Equals(other.Page, b.Page, StringComparison.Ordinal)).ToList();
                var nextX = peers.Count == 0 ? 0.0 : Math.Round(peers.Max(static p => p.X + p.Width) + 64, 1);
                var nextY = peers.Count == 0 ? 0.0 : Math.Round(peers.Min(static p => p.Y), 1);
                artboards[i] = b with { X = nextX, Y = nextY };
            }
        }

        // Apply explicit PageOrder from meta/pages.json.
        if (pagesConfig.PageOrder is { Count: > 0 })
        {
            var orderIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < pagesConfig.PageOrder.Count; i++)
                orderIndex.TryAdd(pagesConfig.PageOrder[i], i);
            pages = [.. pages
                .Select((p, idx) => (Page: p, Order: orderIndex.TryGetValue(p.Id, out var o) ? o : int.MaxValue, Original: idx))
                .OrderBy(static item => item.Order)
                .ThenBy(static item => item.Original)
                .Select(static item => item.Page)];
        }

        // Apply explicit per-page ArtboardOrder from meta/pages.json.
        if (pagesConfig.ArtboardOrder is { Count: > 0 })
        {
            var orderedArtboards = new List<DesignSystemArtboard>(artboards.Count);
            var handled = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in pages)
            {
                var pageItems = artboards.Where(b => string.Equals(b.Page, p.Id, StringComparison.Ordinal)).ToList();
                if (pagesConfig.ArtboardOrder.TryGetValue(p.Id, out var desired) && desired is { Count: > 0 })
                {
                    var orderIndex = new Dictionary<string, int>(StringComparer.Ordinal);
                    for (var i = 0; i < desired.Count; i++)
                        orderIndex.TryAdd(desired[i], i);
                    pageItems = [.. pageItems
                        .Select((b, idx) => (Board: b, Order: orderIndex.TryGetValue(b.Id, out var o) ? o : int.MaxValue, Original: idx))
                        .OrderBy(static item => item.Order)
                        .ThenBy(static item => item.Original)
                        .Select(static item => item.Board)];
                }
                foreach (var b in pageItems)
                {
                    if (handled.Add(b.Id)) orderedArtboards.Add(b);
                }
            }
            foreach (var b in artboards)
            {
                if (handled.Add(b.Id)) orderedArtboards.Add(b);
            }
            artboards = orderedArtboards;
        }

        var cover = existing?.CoverArtboard is { Length: > 0 } prevCover && artboards.Any(a => string.Equals(a.Id, prevCover, StringComparison.Ordinal))
            ? prevCover
            : artboards[0].Id;

        var manifest = new DesignSystemBoardManifest
        {
            SchemaVersion = 1,
            DefaultView = existing?.DefaultView ?? "board",
            CoverArtboard = cover,
            Pages = pages,
            Sections = sections,
            Artboards = artboards,
        };
        return SyncSectionLabels(manifest);
    }

    /// <summary>
    /// Repositions built-in section labels so they follow their anchored artboards and never collide with
    /// adjacent artboards after moves, resizes, or recompilation.
    /// </summary>
    internal static DesignSystemBoardManifest SyncSectionLabels(DesignSystemBoardManifest board)
    {
        if (board.Sections.Count == 0) return board;

        var byId = board.Artboards.ToDictionary(static b => b.Id, StringComparer.Ordinal);
        var updated = new List<DesignSystemBoardSection>(board.Sections.Count);

        foreach (var sec in board.Sections)
        {
            IReadOnlyList<DesignSystemArtboard> anchors = sec.Id switch
            {
                "sec-ui" => SelectPresent(byId, sec.Page, "components-light", "components-dark"),
                "sec-decks" => SelectPresent(byId, sec.Page, "deck-masters"),
                "sec-assets" => SelectPresent(byId, sec.Page, "assets"),
                "sec-foundations" => board.Artboards.Where(b => string.Equals(b.Page, sec.Page, StringComparison.Ordinal)).ToArray(),
                "sec-guidelines" => board.Artboards.Where(b => string.Equals(b.Page, sec.Page, StringComparison.Ordinal)).ToArray(),
                _ => [],
            };

            if (sec.Id is "sec-ui" or "sec-decks" or "sec-assets")
            {
                if (anchors.Count == 0) continue;
                var anchorX = anchors.Min(static b => b.X);
                var anchorY = anchors.Min(static b => b.Y);
                var labelY = ChooseNonOverlappingSectionY(board.Artboards, sec.Page, anchorX, anchorY);
                updated.Add(sec with { X = Math.Round(anchorX, 1), Y = Math.Round(labelY, 1) });
            }
            else if (sec.Id is "sec-foundations" or "sec-guidelines")
            {
                if (anchors.Count == 0)
                {
                    updated.Add(sec);
                    continue;
                }

                var anchorX = anchors.Min(static b => b.X);
                var anchorY = anchors.Min(static b => b.Y);
                var labelY = ChooseNonOverlappingSectionY(board.Artboards, sec.Page, anchorX, anchorY);
                updated.Add(sec with { X = Math.Round(anchorX, 1), Y = Math.Round(labelY, 1) });
            }
            else
            {
                updated.Add(sec);
            }
        }

        return board with { Sections = updated };

        static DesignSystemArtboard[] SelectPresent(Dictionary<string, DesignSystemArtboard> lookup, string page, params string[] ids)
        {
            var found = new List<DesignSystemArtboard>(ids.Length);
            foreach (var id in ids)
            {
                if (lookup.TryGetValue(id, out var b) && string.Equals(b.Page, page, StringComparison.Ordinal))
                    found.Add(b);
            }

            return [.. found];
        }

        static double ChooseNonOverlappingSectionY(IReadOnlyList<DesignSystemArtboard> allBoards, string page, double secX, double anchorY)
        {
            // Matches ArtifactBoardCheck collision bounds exactly:
            // label occupies [secY - 40, secY - 4] horizontally in [secX, secX + 320];
            // artboard occupies [b.Y - 28, b.Y + b.Height].
            // A collision occurs iff secY > b.Y - 24 && secY < b.Y + b.Height + 40.
            const double labelWidth = 320.0;
            const double labelTopOffset = 40.0;
            const double labelBottomOffset = 4.0;
            const double artboardTitleHeight = 28.0;
            const double minGapFromAnchor = artboardTitleHeight - labelBottomOffset; // 24px
            var preferredY = anchorY - 56.0;
            var maxAllowedY = anchorY - minGapFromAnchor;

            var forbidden = new List<(double Start, double End)>();
            foreach (var b in allBoards)
            {
                if (!string.Equals(b.Page, page, StringComparison.Ordinal)) continue;
                if (b.X < secX + labelWidth && b.X + b.Width > secX)
                {
                    forbidden.Add((b.Y - minGapFromAnchor, b.Y + b.Height + labelTopOffset));
                }
            }

            bool Collides(double y)
            {
                foreach (var (start, end) in forbidden)
                {
                    if (y > start && y < end) return true;
                }

                return false;
            }

            if (!Collides(preferredY)) return preferredY;

            // Collect exact boundary candidates in [minCandidate, maxAllowedY] — every valid non-colliding interval
            // touching preferredY has an endpoint at maxAllowedY or at a forbidden interval's Start/End.
            double? bestY = null;
            var bestDistance = double.PositiveInfinity;

            void Consider(double candidate)
            {
                if (candidate > maxAllowedY || Collides(candidate)) return;
                var dist = Math.Abs(candidate - preferredY);
                if (dist < bestDistance)
                {
                    bestDistance = dist;
                    bestY = candidate;
                }
            }

            Consider(maxAllowedY);
            foreach (var (start, end) in forbidden)
            {
                Consider(end);
                Consider(start);
            }

            return bestY ?? preferredY;
        }
    }

    /// <summary>
    /// Computes a non-overlapping 2-column canvas position for a newly added artboard on <paramref name="page"/>,
    /// respecting the actual bottoms and widths of occupied artboards plus the 40px header-bar headroom.
    /// </summary>
    private static (double X, double Y) PlaceArtboard(
        IReadOnlyList<DesignSystemArtboard> existingArtboards,
        string page,
        double width,
        double height)
    {
        const double columnGap = 64.0;
        const double rowGap = 80.0;
        const double headerHeadroom = 40.0;

        var onPage = new List<DesignSystemArtboard>();
        for (var i = 0; i < existingArtboards.Count; i++)
        {
            if (string.Equals(existingArtboards[i].Page, page, StringComparison.Ordinal))
                onPage.Add(existingArtboards[i]);
        }

        if (onPage.Count == 0)
            return (0.0, 0.0);

        var lastRowY = onPage.Max(static b => b.Y);
        var lastRow = onPage.Where(b => Math.Abs(b.Y - lastRowY) <= 1.0).OrderBy(static b => b.X).ToList();
        if (lastRow.Count == 1)
        {
            var left = lastRow[0];
            var candidateX = Math.Round(left.X + left.Width + columnGap, 1);
            var candidateY = Math.Round(lastRowY, 1);
            var collides = onPage.Any(b =>
            {
                var horiz = Math.Min(b.X + b.Width, candidateX + width) - Math.Max(b.X, candidateX);
                if (horiz <= 0) return false;
                var upperBottom = b.Y <= candidateY ? b.Y + b.Height : candidateY + height;
                var lowerTop = b.Y <= candidateY ? candidateY : b.Y;
                return lowerTop < upperBottom + headerHeadroom;
            });
            if (!collides)
                return (candidateX, candidateY);
        }

        var nextY = Math.Round(onPage.Max(static b => b.Y + b.Height) + rowGap, 1);
        return (0.0, nextY);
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
        AddFolder("docs");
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
