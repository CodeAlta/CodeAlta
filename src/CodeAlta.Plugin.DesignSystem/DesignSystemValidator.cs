using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeAlta.Artifacts;

namespace CodeAlta.Plugin.DesignSystem;

/// <summary>
/// Static diagnostics for <c>design-system</c> artifacts surfaced through <see cref="DesignSystemArtifactType.ValidateAsync"/>:
/// blocking errors (token schema/cycles, missing <c>DESIGN.md</c> or <c>generated/tokens.css</c>) plus actionable
/// non-blocking warnings (WCAG 2.2 AA failures, advisory APCA contrast, 3-way compiler drift, missing assets,
/// empty custom token groups, broken doc artboards, and Shadow-DOM component recipe bugs).
/// </summary>
internal static partial class DesignSystemValidator
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private const double AdvisoryApcaNormalTextThreshold = 60.0;
    private const int MaximumComponentVarWarnings = 24;
    private const int MaximumRecipeBytes = 1024 * 1024;

    private static readonly System.Collections.Frozen.FrozenSet<string> BuiltInFallbackVariables = System.Collections.Frozen.FrozenSet.ToFrozenSet(
    [
        "--ds-fallback-surface",
        "--ds-fallback-surface-elevated",
        "--ds-fallback-surface-subtle",
        "--ds-fallback-ink",
        "--ds-fallback-ink-muted",
        "--ds-fallback-accent",
        "--ds-fallback-on-accent",
        "--ds-fallback-border",
        "--ds-fallback-border-strong",
        "--ds-fallback-success",
        "--ds-fallback-warning",
        "--ds-fallback-danger",
    ], StringComparer.Ordinal);

    public static IReadOnlyList<ArtifactProblem> Validate(string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        var problems = new List<ArtifactProblem>();

        var model = DesignSystemTokens.LoadAndResolve(folder);
        var assets = DesignSystemCompiler.LoadAssetCatalog(folder);
        var audit = DesignSystemAuditor.Audit(model, assets, folder);

        // 1. Model + asset diagnostics from resolver and auditor (errors block; warnings/info advise).
        foreach (var diag in audit.Diagnostics)
        {
            var severity = diag.Severity.ToLowerInvariant() switch
            {
                "error" => ArtifactProblemSeverity.Error,
                "info" => ArtifactProblemSeverity.Info,
                _ => ArtifactProblemSeverity.Warning,
            };
            var hint = diag.Code switch
            {
                "ds.token.cycle" => "Break the circular token alias in `tokens/*.tokens.json`.",
                "ds.token.invalidUnit" => "Use a valid CSS dimension unit (`px`, `rem`, `em`, `%`, `vw`, `vh`) in the token `$value`.",
                "ds.asset.missing" => "Add the missing asset file under `assets/` or remove the stale entry from `assets/catalog.json`.",
                _ => null,
            };
            problems.Add(new(diag.Code, diag.Message, diag.Path, severity, hint));
        }

        // 2. Blocking structural files.
        var hasDesignMd = File.Exists(Path.Combine(folder, DesignSystemMarkdown.FileName));
        if (!hasDesignMd)
        {
            problems.Add(new(
                "ds.guidelines.missing",
                "`DESIGN.md` is missing at the root of the design system artifact.",
                DesignSystemMarkdown.FileName,
                ArtifactProblemSeverity.Error,
                "Create `DESIGN.md` or run `alta artifact op <ref> upsert-doc` with `{\"id\":\"overview\",\"markdown\":\"...\"}`."));
        }

        var hasTokensCss = File.Exists(Path.Combine(folder, "generated", "tokens.css"));
        if (!hasTokensCss)
        {
            problems.Add(new(
                "ds.generated.missing",
                "`generated/tokens.css` is missing. Run `alta artifact op <ref> sync` to compile it.",
                "generated/tokens.css",
                ArtifactProblemSeverity.Error,
                "Run `alta artifact op <ref> sync` to compile generated outputs."));
        }

        // 3. WCAG 2.2 AA contrast failures, manual-review pairs, and advisory APCA readability notes.
        foreach (var entry in audit.Contrast)
        {
            if (string.Equals(entry.WcagStatus, "fail", StringComparison.OrdinalIgnoreCase))
            {
                var ratioText = entry.WcagRatio.HasValue
                    ? entry.WcagRatio.Value.ToString("0.00", CultureInfo.InvariantCulture)
                    : "n/a";
                var requiredText = entry.RequiredRatio.ToString("0.0", CultureInfo.InvariantCulture);
                problems.Add(new(
                    "ds.contrast.wcagFail",
                    $"WCAG 2.2 AA contrast failure in `{entry.Mode}` mode: `{entry.ForegroundToken}` ({entry.ForegroundColor}) on `{entry.BackgroundToken}` ({entry.BackgroundColor}) is {ratioText}:1 (requires >= {requiredText}:1 for `{entry.Role}`).",
                    "tokens/",
                    ArtifactProblemSeverity.Warning,
                    $"Use `set-token` to darken/lighten `{entry.ForegroundToken}` or `{entry.BackgroundToken}` in `{entry.Mode}` mode until contrast reaches >= {requiredText}:1."));
            }
            else if (string.Equals(entry.WcagStatus, "manual-review", StringComparison.OrdinalIgnoreCase))
            {
                problems.Add(new(
                    "ds.contrast.manualReview",
                    $"Contrast pair `{entry.ForegroundToken}` ({entry.ForegroundColor}) on `{entry.BackgroundToken}` ({entry.BackgroundColor}) in `{entry.Mode}` mode requires manual review: {entry.Note}",
                    "tokens/",
                    ArtifactProblemSeverity.Warning,
                    $"Use opaque sRGB/OKLCH colors or verify `{entry.ForegroundToken}` against an explicit opaque surface token."));
            }
            else if (string.Equals(entry.Role, "normal-text", StringComparison.OrdinalIgnoreCase)
                && entry.ApcaLc is { } lc
                && Math.Abs(lc) < AdvisoryApcaNormalTextThreshold)
            {
                problems.Add(new(
                    "ds.contrast.apcaLow",
                    $"Advisory APCA contrast in `{entry.Mode}` mode is low for normal text: `{entry.ForegroundToken}` on `{entry.BackgroundToken}` has Lc {Math.Abs(lc):0.0} (recommended >= {AdvisoryApcaNormalTextThreshold:0}).",
                    "tokens/",
                    ArtifactProblemSeverity.Info,
                    $"Consider increasing perceptual contrast between `{entry.ForegroundToken}` and `{entry.BackgroundToken}` in `{entry.Mode}` mode."));
            }
        }

        // 4. 3-way compiler drift (only when tokens.css exists so missing-build errors aren't duplicated).
        if (hasTokensCss)
        {
            var drift = DesignSystemCompiler.CheckDrift(folder);
            if (drift.HasManualEdits)
            {
                problems.Add(new(
                    "ds.drift.manualEdits",
                    $"Generated file(s) were modified outside the compiler: `{string.Join("`, `", drift.ManualEdits)}`.",
                    drift.ManualEdits[0],
                    ArtifactProblemSeverity.Warning,
                    "Run `alta artifact op <ref> sync` with `{\"force\":true}` to regenerate, or fold manual edits back into canonical source files."));
            }
            else if (drift.NeedsRebuild)
            {
                var detail = drift.InputsChanged.Count > 0
                    ? $"Canonical input(s) changed since last compile: `{string.Join("`, `", drift.InputsChanged.Take(4))}`."
                    : drift.MissingOutputs.Count > 0
                        ? $"Generated output(s) missing: `{string.Join("`, `", drift.MissingOutputs.Take(4))}`."
                        : "Build receipt `generated/build.json` is missing.";
                problems.Add(new(
                    "ds.drift.needsRebuild",
                    $"Design system generated outputs are out of date. {detail}",
                    "generated/build.json",
                    ArtifactProblemSeverity.Warning,
                    "Run `alta artifact op <ref> sync` to recompile tokens, specimens, and board layout."));
            }
        }

        // 5. Custom artboard structural checks from meta/pages.json.
        ValidateCustomArtboards(folder, model, problems);

        // 6. Shadow-DOM component recipe checks (JSON validity, defined --ds-* variables, allowlisted tags & attributes).
        ValidateComponents(folder, model, problems);

        return problems;
    }

    private static void ValidateCustomArtboards(string folder, DesignSystemResolvedModel model, List<ArtifactProblem> problems)
    {
        var pagesConfig = DesignSystemCompiler.LoadPagesConfig(folder);
        if (pagesConfig.CustomArtboards.Count == 0) return;

        var docs = DesignSystemCompiler.LoadDocs(folder, "Design System");
        var docIds = new HashSet<string>(docs.Select(static d => d.Id), StringComparer.Ordinal);

        foreach (var ca in pagesConfig.CustomArtboards)
        {
            if (string.Equals(ca.Kind, "tokens", StringComparison.OrdinalIgnoreCase))
            {
                var mode = ca.Mode ?? model.DefaultMode;
                var modeTokens = model.ByMode.TryGetValue(mode, out var m)
                    ? m
                    : (model.ByMode.TryGetValue(model.DefaultMode, out var def) ? def : null);
                var count = !string.IsNullOrWhiteSpace(ca.Group) && modeTokens is not null
                    ? modeTokens.Values.Count(t => string.Equals(t.Group, ca.Group, StringComparison.OrdinalIgnoreCase))
                    : 0;
                if (count == 0)
                {
                    var groupLabel = string.IsNullOrWhiteSpace(ca.Group) ? "(none)" : ca.Group;
                    problems.Add(new(
                        "ds.artboard.emptyTokenGroup",
                        $"Custom tokens artboard `{ca.Id}` (`{ca.Title}`) targets group `{groupLabel}`, which has 0 tokens in `{mode}` mode.",
                        "meta/pages.json",
                        ArtifactProblemSeverity.Warning,
                        $"Add tokens under `{groupLabel}.*` via `set-token`/`batch-set-tokens`, change the artboard's `group`, or delete `{ca.Id}` with `delete-artboard`."));
                }
            }
            else if (string.Equals(ca.Kind, "doc", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(ca.DocId) || !docIds.Contains(ca.DocId))
                {
                    var docLabel = string.IsNullOrWhiteSpace(ca.DocId) ? "(none)" : ca.DocId;
                    problems.Add(new(
                        "ds.artboard.missingDoc",
                        $"Custom doc artboard `{ca.Id}` (`{ca.Title}`) references missing document `{docLabel}`.",
                        "meta/pages.json",
                        ArtifactProblemSeverity.Warning,
                        $"Create `docs/{docLabel}.md` via `upsert-doc` or update/remove `{ca.Id}`."));
                }
            }
        }
    }

    private static void ValidateComponents(
        string folder,
        DesignSystemResolvedModel model,
        List<ArtifactProblem> problems)
    {
        var dir = Path.Combine(folder, "components");
        var dirInfo = new DirectoryInfo(dir);
        if (!dirInfo.Exists || dirInfo.LinkTarget is not null || (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            return;

        var definedVars = CollectDefinedComponentCssVariables(model);
        var varWarningCount = 0;

        foreach (var fileInfo in dirInfo.EnumerateFiles("*.json").OrderBy(static f => f.Name, StringComparer.Ordinal))
        {
            var relPath = $"components/{fileInfo.Name}";
            if (fileInfo.LinkTarget is not null || (fileInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                problems.Add(new(
                    "ds.component.invalid",
                    $"Component recipe `{relPath}` is a symbolic link and was skipped.",
                    relPath,
                    ArtifactProblemSeverity.Warning,
                    $"Replace `{relPath}` with a regular JSON file inside `components/`."));
                continue;
            }

            if (fileInfo.Length > MaximumRecipeBytes)
            {
                problems.Add(new(
                    "ds.component.invalid",
                    $"Component recipe `{relPath}` exceeds the {MaximumRecipeBytes / 1024} KiB limit and was skipped.",
                    relPath,
                    ArtifactProblemSeverity.Warning,
                    $"Reduce the size of `{relPath}` below {MaximumRecipeBytes / 1024} KiB."));
                continue;
            }

            DesignSystemComponentRecipe? recipe;
            try
            {
                recipe = JsonSerializer.Deserialize(File.ReadAllText(fileInfo.FullName, Utf8), DesignSystemJsonContext.Default.DesignSystemComponentRecipe);
            }
            catch (JsonException ex)
            {
                problems.Add(new(
                    "ds.component.invalid",
                    $"Component recipe `{relPath}` is not valid JSON: {ex.Message}",
                    relPath,
                    ArtifactProblemSeverity.Warning,
                    $"Fix the JSON syntax in `{relPath}` or rewrite it via `upsert-component`."));
                continue;
            }

            if (recipe is null || string.IsNullOrWhiteSpace(recipe.Id) || recipe.Variants is null)
            {
                problems.Add(new(
                    "ds.component.invalid",
                    $"Component recipe `{relPath}` is missing required `id` or `variants` fields.",
                    relPath,
                    ArtifactProblemSeverity.Warning,
                    $"Rewrite `{relPath}` via `upsert-component` with a valid `id` and `variants` array."));
                continue;
            }

            // Check var(--ds-...) references against variables actually loaded on component boards (tokens.css + fallbacks + local CSS).
            if (!string.IsNullOrWhiteSpace(recipe.Css) && varWarningCount < MaximumComponentVarWarnings)
            {
                var strippedCss = StripCssComments(recipe.Css);
                var localVars = new HashSet<string>(StringComparer.Ordinal);
                foreach (Match decl in CssVarDeclRegex().Matches(strippedCss))
                {
                    localVars.Add(decl.Groups[1].Value);
                }

                var reportedForRecipe = new HashSet<string>(StringComparer.Ordinal);
                foreach (Match usage in CssVarRefRegex().Matches(strippedCss))
                {
                    var varName = usage.Groups[1].Value;
                    if (definedVars.Contains(varName) || localVars.Contains(varName) || !reportedForRecipe.Add(varName))
                        continue;

                    varWarningCount++;
                    problems.Add(new(
                        "ds.component.undefinedVar",
                        $"Component `{recipe.Id}` references undefined CSS variable `{varName}`.",
                        relPath,
                        ArtifactProblemSeverity.Warning,
                        $"Define the corresponding token via `set-token` or replace `{varName}` with an existing `--ds-*` variable from `generated/tokens.css`."));
                    if (varWarningCount >= MaximumComponentVarWarnings) break;
                }
            }

            // Check declarative variant nodes for null entries and disallowed HTML tags or attributes that the compiler silently strips/downgrades.
            var disallowedTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var disallowedAttrs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hasMalformedVariant = false;
            foreach (var variant in recipe.Variants)
            {
                if (variant is null || variant.Root is null)
                {
                    hasMalformedVariant = true;
                    continue;
                }

                WalkRecipeNode(variant.Root, disallowedTags, disallowedAttrs);
            }

            if (hasMalformedVariant)
            {
                problems.Add(new(
                    "ds.component.invalid",
                    $"Component `{recipe.Id}` contains a null variant or a variant missing a `root` node.",
                    relPath,
                    ArtifactProblemSeverity.Warning,
                    $"Ensure every entry in `variants` has a valid `root` node in `{relPath}`."));
            }

            foreach (var tag in disallowedTags.Order(StringComparer.OrdinalIgnoreCase))
            {
                problems.Add(new(
                    "ds.component.disallowedTag",
                    $"Component `{recipe.Id}` uses disallowed HTML tag `<{tag}>`, which the compiler downgrades to `<div>`.",
                    relPath,
                    ArtifactProblemSeverity.Warning,
                    $"Replace `<{tag}>` with an allowlisted tag (`div`, `span`, `button`, `input`, `label`, `p`, `h1`-`h6`, `ul`, `ol`, `li`, `small`, `strong`, `em`, `code`, `section`, `article`, `header`, `footer`)."));
            }

            foreach (var attr in disallowedAttrs.Order(StringComparer.OrdinalIgnoreCase))
            {
                problems.Add(new(
                    "ds.component.disallowedAttribute",
                    $"Component `{recipe.Id}` uses disallowed attribute `{attr}`, which the compiler strips when rendering.",
                    relPath,
                    ArtifactProblemSeverity.Warning,
                    $"Remove `{attr}` or use an allowlisted attribute (`type`, `value`, `placeholder`, `disabled`, `readonly`, `checked`, `name`, `aria-label`, `aria-invalid`, `aria-describedby`, `role`, `data-state`, `tabindex`)."));
            }
        }
    }

    private static void WalkRecipeNode(DesignSystemRecipeNode? node, HashSet<string> disallowedTags, HashSet<string> disallowedAttrs)
    {
        if (node is null) return;
        if (!DesignSystemCompiler.IsAllowedRecipeTag(node.Tag))
            disallowedTags.Add(string.IsNullOrWhiteSpace(node.Tag) ? "(empty)" : node.Tag);

        if (node.Attributes is not null)
        {
            foreach (var key in node.Attributes.Keys)
            {
                if (!DesignSystemCompiler.IsAllowedRecipeAttribute(key))
                    disallowedAttrs.Add(key);
            }
        }

        if (node.Children is not null)
        {
            foreach (var child in node.Children)
                WalkRecipeNode(child, disallowedTags, disallowedAttrs);
        }
    }

    private static HashSet<string> CollectDefinedComponentCssVariables(DesignSystemResolvedModel model)
    {
        // Component boards load `generated/tokens.css` + shared fallback variables (NOT `slides.css`).
        var defined = new HashSet<string>(BuiltInFallbackVariables, StringComparer.Ordinal);

        foreach (var modeTokens in model.ByMode.Values)
        {
            foreach (var token in modeTokens.Values)
            {
                var varName = DesignSystemTokens.ToCssVariable(token.Path, slotKey: null);
                defined.Add(varName);
                if (string.Equals(token.Type, "typography", StringComparison.Ordinal) && token.ResolvedValue.ValueKind == JsonValueKind.Object)
                {
                    var obj = token.ResolvedValue;
                    if (obj.TryGetProperty("fontFamily", out _)) defined.Add(varName + "-family");
                    if (obj.TryGetProperty("fontSize", out _)) defined.Add(varName + "-size");
                    if (obj.TryGetProperty("fontWeight", out _)) defined.Add(varName + "-weight");
                    if (obj.TryGetProperty("lineHeight", out _)) defined.Add(varName + "-line-height");
                    if (obj.TryGetProperty("letterSpacing", out _)) defined.Add(varName + "-tracking");
                }
            }
        }

        return defined;
    }

    private static string StripCssComments(string css)
        => CssCommentRegex().Replace(css, string.Empty);

    [GeneratedRegex(@"/\*[\s\S]*?\*/", RegexOptions.CultureInvariant)]
    private static partial Regex CssCommentRegex();

    [GeneratedRegex(@"(--ds-[a-zA-Z0-9_-]+)\s*:", RegexOptions.CultureInvariant)]
    private static partial Regex CssVarDeclRegex();

    [GeneratedRegex(@"var\(\s*(--ds-[a-zA-Z0-9_-]+)\b", RegexOptions.CultureInvariant)]
    private static partial Regex CssVarRefRegex();
}
