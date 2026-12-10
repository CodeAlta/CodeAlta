using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Artifacts;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.DesignSystem;

/// <summary>
/// Built-in <c>design-system</c> artifact type: canonical W3C DTCG 2025.10 tokens, <c>DESIGN.md</c> guidelines,
/// declarative Shadow-DOM component recipes, presentation deck patterns, deterministic CSS + multi-page artboard
/// compiler, WCAG 2.2 AA + advisory APCA auditor, and <c>design.tokens/v1</c> / <c>design.deck-theme/v1</c> projection.
/// </summary>
public sealed class DesignSystemArtifactType : IArtifactType
{
    /// <summary>The artifact type id (<c>design-system</c>).</summary>
    public const string TypeId = "design-system";

    /// <summary>Protocol id for design tokens and CSS custom properties.</summary>
    public const string TokensProtocol = "design.tokens/v1";

    /// <summary>Protocol id for 16:9 presentation deck layout and chart themes.</summary>
    public const string DeckThemeProtocol = "design.deck-theme/v1";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Gets the registered <see cref="ArtifactTypeContribution"/> for <c>design-system</c>.</summary>
    public static ArtifactTypeContribution Contribution { get; } = new()
    {
        Id = TypeId,
        DisplayName = "Design System",
        Description = "Reusable W3C DTCG 2025.10 design tokens, typography, WCAG 2.2 AA contrast audit, Shadow-DOM component specimens, deck masters, and DESIGN.md.",
        Icon = "palette",
        Color = "#7c3aed",
        SlashCommand = "design-system",
        SkillName = "artifact-design-system",
        AgentPromptName = "artifact-design-system",
        Editor = PluginScript.App("artifact-design-system-editor"),
        OfferedProtocols =
        [
            new()
            {
                Protocol = TokensProtocol,
                DisplayName = "Design Tokens",
                Description = "Scoped CSS custom properties (tokens.css), resolved tokens.json, DESIGN.md, and redistributable local fonts.",
            },
            new()
            {
                Protocol = DeckThemeProtocol,
                DisplayName = "Deck Theme",
                Description = "Design tokens plus 16:9 presentation slide dimensions, margins, chart series (slides.css), and deck masters (deck.json).",
            },
        ],
        CreateInputSchema = """{"type":"object","properties":{"preset":{"type":"string","enum":["blank","swiss-editorial","technical-dark","warm-paper","high-contrast-mono","executive-deck","clean-product"],"description":"Starter template. Omit or pass 'blank' to start with an empty design system, or choose one of the 6 curated sample presets."},"designMd":{"type":"string","description":"Optional DESIGN.md content (YAML front matter and/or prose) to import as initial tokens and guidelines."}},"additionalProperties":false}""",
        Handler = new DesignSystemArtifactType(),
    };

    /// <inheritdoc />
    public IReadOnlyList<ArtifactOperation> Operations { get; } =
    [
        new()
        {
            Name = "inspect",
            Description = "Returns declarative Blueprint Inspector sections and 4-state authored/resolved values for selected data-alta-id elements or artboards.",
            ReadOnly = true,
            InputSchema = """{"type":"object","properties":{"selection":{"type":"array","items":{"type":"string"}},"mode":{"type":"string"}},"additionalProperties":false}""",
            Handler = InspectAsync,
        },
        new()
        {
            Name = "get-model",
            Description = "Returns the full resolved token model across modes, audit report, components, deck patterns, assets, decisions, board manifest, and drift status.",
            ReadOnly = true,
            Handler = GetModelAsync,
        },
        new()
        {
            Name = "describe-role",
            Description = "Explains a semantic token path, its alias chain, resolved values across modes, and contrast metrics.",
            ReadOnly = true,
            InputSchema = """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"],"additionalProperties":false}""",
            Handler = DescribeRoleAsync,
        },
        new()
        {
            Name = "audit",
            Description = "Runs the normative WCAG 2.2 AA contrast audit, advisory APCA calculator, and token/asset structural checks.",
            ReadOnly = true,
            Handler = AuditAsync,
        },
        new()
        {
            Name = "export-format",
            Description = "Renders a text export preview (css, tailwind, tailwind-v4, dtcg, design-md, shadcn, tokens-json) with an explicit conversion loss report.",
            ReadOnly = true,
            InputSchema = """{"type":"object","properties":{"format":{"type":"string","enum":["css","tailwind","tailwind-v4","dtcg","design-md","shadcn","tokens-json"]},"mode":{"type":"string"}},"required":["format"],"additionalProperties":false}""",
            Handler = ExportFormatPreviewAsync,
        },
        new()
        {
            Name = "apply-preset",
            Description = "Populates the design system from one of the 6 curated WCAG 2.2 AA sample presets and recompiles.",
            Staged = true,
            InputSchema = """{"type":"object","properties":{"preset":{"type":"string","enum":["swiss-editorial","technical-dark","warm-paper","high-contrast-mono","executive-deck","clean-product"]},"force":{"type":"boolean"}},"required":["preset"],"additionalProperties":false}""",
            Handler = ApplyPresetAsync,
        },
        new()
        {
            Name = "upsert-doc",
            Description = "Creates or updates DESIGN.md (id 'overview') or a custom Markdown guide under docs/<id>.md and recompiles.",
            Staged = true,
            InputSchema = """{"type":"object","properties":{"id":{"type":"string"},"title":{"type":"string"},"markdown":{"type":"string"},"force":{"type":"boolean"}},"required":["markdown"],"additionalProperties":false}""",
            Handler = UpsertDocAsync,
        },
        new()
        {
            Name = "delete-doc",
            Description = "Deletes a custom Markdown guide under docs/<id>.md (cannot delete DESIGN.md overview) and recompiles.",
            Staged = true,
            InputSchema = """{"type":"object","properties":{"id":{"type":"string"},"force":{"type":"boolean"}},"required":["id"],"additionalProperties":false}""",
            Handler = DeleteDocAsync,
        },
        new()
        {
            Name = "upsert-page",
            Description = "Creates a custom board page or renames an existing page in meta/pages.json and recompiles.",
            Staged = true,
            InputSchema = """{"type":"object","properties":{"id":{"type":"string"},"name":{"type":"string"},"force":{"type":"boolean"}},"required":["name"],"additionalProperties":false}""",
            Handler = UpsertPageAsync,
        },
        new()
        {
            Name = "delete-page",
            Description = "Deletes a custom board page and its custom artboards from meta/pages.json and recompiles.",
            Staged = true,
            InputSchema = """{"type":"object","properties":{"id":{"type":"string"},"force":{"type":"boolean"}},"required":["id"],"additionalProperties":false}""",
            Handler = DeletePageAsync,
        },
        new()
        {
            Name = "upsert-artboard",
            Description = "Creates or updates a custom artboard (doc, tokens, or notes) or renames a built-in artboard in meta/pages.json and recompiles.",
            Staged = true,
            InputSchema = """{"type":"object","properties":{"id":{"type":"string"},"page":{"type":"string"},"title":{"type":"string"},"kind":{"type":"string","enum":["doc","tokens","notes"]},"docId":{"type":"string"},"group":{"type":"string"},"markdown":{"type":"string"},"width":{"type":"number"},"height":{"type":"number"},"mode":{"type":"string"},"force":{"type":"boolean"}},"required":["title"],"additionalProperties":false}""",
            Handler = UpsertArtboardAsync,
        },
        new()
        {
            Name = "delete-artboard",
            Description = "Deletes a custom artboard or hides a built-in artboard in meta/pages.json and recompiles.",
            Staged = true,
            InputSchema = """{"type":"object","properties":{"id":{"type":"string"},"force":{"type":"boolean"}},"required":["id"],"additionalProperties":false}""",
            Handler = DeleteArtboardAsync,
        },
        new()
        {
            Name = "set-token",
            Description = "Creates or updates a canonical DTCG token in the target mode and deterministically recompiles generated outputs.",
            Staged = true,
            HotApply = true,
            InputSchema = """{"type":"object","properties":{"path":{"type":"string"},"value":{},"type":{"type":"string"},"mode":{"type":"string"},"description":{"type":"string"},"provenance":{"type":"string"},"contrastAgainst":{"type":"string"},"contrastRole":{"type":"string"},"force":{"type":"boolean"}},"required":["path","value"],"additionalProperties":false}""",
            Handler = SetTokenAsync,
        },
        new()
        {
            Name = "batch-set-tokens",
            Description = "Updates multiple DTCG tokens in one atomic staged transaction and recompiles once.",
            Staged = true,
            HotApply = true,
            InputSchema = """{"type":"object","properties":{"tokens":{"type":"array","items":{"type":"object","properties":{"path":{"type":"string"},"value":{},"type":{"type":"string"},"mode":{"type":"string"},"description":{"type":"string"},"provenance":{"type":"string"}},"required":["path","value"]}},"force":{"type":"boolean"}},"required":["tokens"],"additionalProperties":false}""",
            Handler = BatchSetTokensAsync,
        },
        new()
        {
            Name = "rename-token",
            Description = "Renames a token across all DTCG files while preserving its stable internal ID and rewriting alias references.",
            Staged = true,
            InputSchema = """{"type":"object","properties":{"oldPath":{"type":"string"},"newPath":{"type":"string"},"force":{"type":"boolean"}},"required":["oldPath","newPath"],"additionalProperties":false}""",
            Handler = RenameTokenAsync,
        },
        new()
        {
            Name = "delete-token",
            Description = "Deletes a token from a mode (or all modes when mode is omitted) and recompiles.",
            Staged = true,
            InputSchema = """{"type":"object","properties":{"path":{"type":"string"},"mode":{"type":"string"},"force":{"type":"boolean"}},"required":["path"],"additionalProperties":false}""",
            Handler = DeleteTokenAsync,
        },
        new()
        {
            Name = "set-typography-style",
            Description = "Creates or updates a composite typography token (fontFamily, fontSize, fontWeight, lineHeight, letterSpacing) and recompiles.",
            Staged = true,
            HotApply = true,
            InputSchema = """{"type":"object","properties":{"name":{"type":"string"},"fontFamily":{"type":"string"},"fontSize":{"type":"string"},"fontWeight":{"type":"number"},"lineHeight":{"type":"number"},"letterSpacing":{"type":"string"},"mode":{"type":"string"},"description":{"type":"string"},"force":{"type":"boolean"}},"required":["name"],"additionalProperties":false}""",
            Handler = SetTypographyStyleAsync,
        },
        new()
        {
            Name = "set-mode",
            Description = "Ensures a theme mode exists in tokens/theme.resolver.json and recompiles.",
            Staged = true,
            InputSchema = """{"type":"object","properties":{"mode":{"type":"string"},"force":{"type":"boolean"}},"required":["mode"],"additionalProperties":false}""",
            Handler = SetModeAsync,
        },
        new()
        {
            Name = "upsert-component",
            Description = "Creates or updates a declarative Shadow-DOM component recipe under components/<id>.json and recompiles.",
            Staged = true,
            InputSchema = """{"type":"object","properties":{"recipe":{"type":"object"},"force":{"type":"boolean"}},"required":["recipe"],"additionalProperties":false}""",
            Handler = UpsertComponentAsync,
        },
        new()
        {
            Name = "upsert-deck-pattern",
            Description = "Updates presentation deck dimensions, chart series, or masters in patterns/deck.json and recompiles.",
            Staged = true,
            InputSchema = """{"type":"object","properties":{"deck":{"type":"object"},"force":{"type":"boolean"}},"required":["deck"],"additionalProperties":false}""",
            Handler = UpsertDeckPatternAsync,
        },
        new()
        {
            Name = "update-guidelines",
            Description = "Replaces the human/agent Markdown prose body of DESIGN.md while preserving the synced YAML front matter.",
            Staged = true,
            InputSchema = """{"type":"object","properties":{"markdown":{"type":"string"},"force":{"type":"boolean"}},"required":["markdown"],"additionalProperties":false}""",
            Handler = UpdateGuidelinesAsync,
        },
        new()
        {
            Name = "apply-import",
            Description = "Applies accepted candidate tokens and review decisions in one atomic transaction without overwriting existing locally overridden tokens unless forced.",
            Staged = true,
            InputSchema = """{"type":"object","properties":{"tokens":{"type":"array","items":{"type":"object"}},"decisions":{"type":"array","items":{"type":"object"}},"overwriteLocal":{"type":"boolean"},"force":{"type":"boolean"}},"additionalProperties":false}""",
            Handler = ApplyImportAsync,
        },
        new()
        {
            Name = "sync",
            Description = "Deterministically recompiles generated/tokens.css, generated/slides.css, generated/board.json, artboards, generated/index.html, and generated/build.json. Refuses to clobber manually edited generated files unless force is true.",
            Staged = true,
            InputSchema = """{"type":"object","properties":{"force":{"type":"boolean"}},"additionalProperties":false}""",
            Handler = SyncAsync,
        },
        new()
        {
            Name = "move-artboard",
            Description = "Moves an artboard on generated/board.json to new world-space X/Y coordinates.",
            Staged = true,
            HotApply = true,
            InputSchema = """{"type":"object","properties":{"id":{"type":"string"},"x":{"type":"number"},"y":{"type":"number"}},"required":["id","x","y"],"additionalProperties":false}""",
            Handler = MoveArtboardAsync,
        },
        new()
        {
            Name = "move-artboards",
            Description = "Moves one or more artboards on generated/board.json to new world-space X/Y coordinates in a single atomic undoable step.",
            Staged = true,
            HotApply = true,
            InputSchema = """{"type":"object","properties":{"moves":{"type":"array","items":{"type":"object","properties":{"id":{"type":"string"},"x":{"type":"number"},"y":{"type":"number"}},"required":["id","x","y"],"additionalProperties":false}}},"required":["moves"],"additionalProperties":false}""",
            Handler = MoveArtboardsAsync,
        },
        new()
        {
            Name = "reorder-pages",
            Description = "Persists the display order of pages in meta/pages.json and updates generated/board.json.",
            Staged = true,
            HotApply = true,
            InputSchema = """{"type":"object","properties":{"pageIds":{"type":"array","items":{"type":"string"}},"force":{"type":"boolean"}},"required":["pageIds"],"additionalProperties":false}""",
            Handler = ReorderPagesAsync,
        },
        new()
        {
            Name = "organize-artboard",
            Description = "Reorders an artboard within a page or moves it to another page in meta/pages.json and recompiles generated/board.json.",
            Staged = true,
            HotApply = true,
            InputSchema = """{"type":"object","properties":{"id":{"type":"string"},"targetPage":{"type":"string"},"beforeId":{"type":"string"},"index":{"type":"integer"},"force":{"type":"boolean"}},"required":["id","targetPage"],"additionalProperties":false}""",
            Handler = OrganizeArtboardAsync,
        },
        new()
        {
            Name = "resize-artboard",
            Description = "Resizes or updates sizing/radius/mode properties of an artboard in generated/board.json.",
            Staged = true,
            HotApply = true,
            InputSchema = """{"type":"object","properties":{"id":{"type":"string"},"width":{"type":"number"},"height":{"type":"number"},"sizing":{"type":"string","enum":["fixed","flow"]},"radius":{"type":"number"},"mode":{"type":"string"}},"required":["id"],"additionalProperties":false}""",
            Handler = ResizeArtboardAsync,
        },
    ];

    /// <inheritdoc />
    public ValueTask<ArtifactManifest> CreateAsync(ArtifactCreateContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var presetId = GetString(context.Input, "preset");
        var designMd = GetString(context.Input, "designMd");
        var imported = !string.IsNullOrWhiteSpace(designMd) ? DesignSystemMarkdown.ParseImport(designMd) : null;

        string title;
        string accentHex;
        if (DesignSystemPresets.IsBlank(presetId))
        {
            title = context.Manifest.Card?.Title ?? imported?.Title ?? "Design System";
            accentHex = context.Manifest.Card?.Color ?? "#7c3aed";
            DesignSystemPresets.ScaffoldEmpty(context.Folder, title, imported);
        }
        else
        {
            var preset = DesignSystemPresets.Find(presetId);
            title = context.Manifest.Card?.Title ?? imported?.Title ?? preset.DisplayName;
            accentHex = context.Manifest.Card?.Color ?? preset.AccentHex;
            DesignSystemPresets.Scaffold(context.Folder, title, preset, imported);
        }

        DesignSystemCompiler.Compile(context.Folder, title, force: true);

        var card = (context.Manifest.Card ?? new ArtifactCard()) with
        {
            Title = title,
            Color = accentHex,
        };
        return new(context.Manifest with { Entry = DesignSystemCompiler.GeneratedIndexDocument, Card = card });
    }

    /// <inheritdoc />
    public ValueTask<bool> EnsureGeneratedAsync(ArtifactTypeContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (File.Exists(ArtifactPath.Combine(context.Folder, DesignSystemCompiler.GeneratedIndexDocument))
            && File.Exists(ArtifactPath.Combine(context.Folder, "generated/tokens.css"))
            && File.Exists(ArtifactPath.Combine(context.Folder, "generated/board.json"))
            && File.Exists(ArtifactPath.Combine(context.Folder, "generated/build.json")))
        {
            return new(false);
        }

        var drift = DesignSystemCompiler.CheckDrift(context.Folder);
        if (drift.HasManualEdits)
            return new(false);

        var compiled = DesignSystemCompiler.Compile(context.Folder, context.Manifest.Card?.Title ?? "Design System", force: false);
        return new(compiled.WrittenFiles.Count > 0);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ArtifactProblem>> ValidateAsync(ArtifactTypeContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new(DesignSystemValidator.Validate(context.Folder));
    }

    /// <inheritdoc />
    public ValueTask<string?> DescribeAsync(ArtifactTypeContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var model = DesignSystemTokens.LoadAndResolve(context.Folder);
        var assets = DesignSystemCompiler.LoadAssetCatalog(context.Folder);
        var audit = DesignSystemAuditor.Audit(model, assets, context.Folder);
        var drift = DesignSystemCompiler.CheckDrift(context.Folder);
        var def = model.ByMode.TryGetValue(model.DefaultMode, out var d) ? d : new Dictionary<string, ResolvedDesignToken>();

        var sb = new StringBuilder();
        sb.Append("Design system with **").Append(def.Count).Append("** tokens across modes `")
            .Append(string.Join("`, `", model.Modes)).Append("`.\n");
        var keyColors = new[] { "color.surface", "color.ink", "color.accent", "color.secondary", "color.danger" }
            .Where(def.ContainsKey)
            .Select(k => $"`{k}`={def[k].CssValue}")
            .ToArray();
        if (keyColors.Length > 0) sb.Append("- Key colors (").Append(model.DefaultMode).Append("): ").Append(string.Join(", ", keyColors)).Append('\n');
        sb.Append("- WCAG 2.2 AA audit: ").Append(audit.WcagFailureCount == 0 ? "all checked pairs pass" : $"{audit.WcagFailureCount} failure(s)").Append('\n');
        if (drift.HasManualEdits) sb.Append("- Warning: generated file(s) modified externally: `").Append(string.Join("`, `", drift.ManualEdits)).Append("`\n");
        sb.Append("- Offered protocols: `design.tokens/v1`, `design.deck-theme/v1`\n");
        return new(sb.ToString());
    }

    /// <inheritdoc />
    public ValueTask<ArtifactProjectionResult> ProjectAsync(ArtifactProjectContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Protocol is not (TokensProtocol or DeckThemeProtocol))
            throw new NotSupportedException($"Design system does not offer protocol `{context.Protocol}`.");

        var model = DesignSystemTokens.LoadAndResolve(context.Folder);
        var assets = DesignSystemCompiler.LoadAssetCatalog(context.Folder);
        var deck = DesignSystemCompiler.LoadDeckPatterns(context.Folder);
        var files = new List<ArtifactProjectedFile>();
        var warnings = new List<string>();

        // 1. Namespaced tokens.css (primary `theme` -> --ds-*, secondary e.g. `partner` -> --ds-partner-*)
        var css = DesignSystemCompiler.EmitTokensCss(model, assets, slotKey: context.Slot, assetUrlPrefix: "", redistributableFontsOnly: true);
        files.Add(new("tokens.css", Utf8.GetBytes(css)));

        // 2. Flat resolved tokens.json per mode
        files.Add(new("tokens.json", Utf8.GetBytes(DesignSystemCompiler.EmitResolvedTokensJson(model))));

        // 3. DESIGN.md agent brief (bounded inside artifact folder; never follow symlinks)
        var designMdFull = ArtifactPath.Combine(context.Folder, DesignSystemMarkdown.FileName);
        var designMdInfo = new FileInfo(designMdFull);
        if (designMdInfo.Exists && designMdInfo.LinkTarget is null && (designMdInfo.Attributes & FileAttributes.ReparsePoint) == 0)
            files.Add(new(DesignSystemMarkdown.FileName, File.ReadAllBytes(designMdFull)));

        // 4. Deck theme extras when requested
        if (string.Equals(context.Protocol, DeckThemeProtocol, StringComparison.Ordinal))
        {
            var slidesDiags = new List<ArtifactProblem>();
            files.Add(new("slides.css", Utf8.GetBytes(DesignSystemCompiler.EmitSlidesCss(model, deck, slotKey: context.Slot, slidesDiags))));
            foreach (var d in slidesDiags) warnings.Add(d.Message);
            var deckJson = JsonSerializer.Serialize(deck, DesignSystemJsonContext.Default.DesignSystemDeckPatterns) + "\n";
            files.Add(new("deck.json", Utf8.GetBytes(deckJson)));
        }

        // 5. Allowlisted redistributable data/media assets under `assets/` (never internal-only fonts or active HTML/JS!)
        var projectedCatalogAssets = new List<DesignSystemAssetEntry>();
        foreach (var asset in assets.Assets.OrderBy(static a => a.Path, StringComparer.Ordinal))
        {
            if (!ArtifactPath.IsSafe(asset.Path) || !ArtifactPath.IsUnder(asset.Path, "assets")
                || ArtifactPath.IsReserved(asset.Path) || ArtifactPath.ForbiddenReason(asset.Path) is not null)
            {
                warnings.Add($"Asset `{asset.Path}` is outside `assets/` or disallowed and was omitted from projection.");
                continue;
            }

            var ext = Path.GetExtension(asset.Path);
            if (!AllowedProjectedAssetExtensions.Contains(ext))
            {
                warnings.Add($"Asset `{asset.Path}` has unsupported or active extension `{ext}` and was omitted from data-only projection.");
                continue;
            }

            if (!string.Equals(asset.Rights, "redistributable", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"Asset `{asset.Path}` has rights `{asset.Rights}` and was omitted from projection; fallback stack will be used.");
                continue;
            }

            var full = ArtifactPath.Combine(context.Folder, asset.Path);
            var assetInfo = new FileInfo(full);
            if (!assetInfo.Exists || assetInfo.LinkTarget is not null || (assetInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                warnings.Add($"Asset `{asset.Path}` is missing or a symbolic link and was omitted from projection.");
                continue;
            }

            files.Add(new(asset.Path, File.ReadAllBytes(full)));
            projectedCatalogAssets.Add(asset with { Rights = "redistributable" });
        }

        if (projectedCatalogAssets.Count > 0)
        {
            var projectedCatalog = new DesignSystemAssetCatalog { SchemaVersion = 1, Assets = projectedCatalogAssets };
            files.Add(new("assets/catalog.json", Utf8.GetBytes(JsonSerializer.Serialize(projectedCatalog, DesignSystemJsonContext.Default.DesignSystemAssetCatalog) + "\n")));
        }

        return new(new ArtifactProjectionResult
        {
            Files = files,
            Warnings = warnings,
        });
    }

    private static ValueTask<ArtifactOperationResult> InspectAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var model = DesignSystemTokens.LoadAndResolve(context.Folder);
        var mode = GetString(context.Input, "mode") ?? model.DefaultMode;
        if (!model.ByMode.TryGetValue(mode, out var tokens))
        {
            mode = model.DefaultMode;
            tokens = model.ByMode[mode];
        }

        var selection = GetStringArray(context.Input, "selection");
        var board = DesignSystemCompiler.TryLoadExistingBoard(context.Folder);

        // Build declarative Inspector descriptor matching Plan Section 2.5
        var root = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["mode"] = mode,
            ["modes"] = new JsonArray([.. model.Modes.Select(static m => JsonValue.Create(m))]),
            ["selection"] = new JsonArray([.. selection.Select(static s => JsonValue.Create(s))]),
        };

        var sections = new JsonArray();
        if (selection.Length == 1 && selection[0].StartsWith("board:", StringComparison.Ordinal) && board is not null)
        {
            var boardId = selection[0]["board:".Length..];
            var artboard = board.Artboards.FirstOrDefault(b => string.Equals(b.Id, boardId, StringComparison.Ordinal));
            if (artboard is not null)
            {
                root["title"] = artboard.Title;
                root["subtitle"] = $"Artboard · {artboard.Page}";
                sections.Add(BuildArtboardInspectSection(artboard));
            }
        }
        else if (selection.Length == 1 && tokens.TryGetValue(selection[0], out var singleToken))
        {
            root["title"] = singleToken.Path;
            root["subtitle"] = $"{Capitalize(singleToken.Type)} · {Capitalize(mode)}";
            sections.Add(BuildTokenInspectSection(singleToken, mode, tokens));
        }
        else if (selection.Length > 1)
        {
            var matched = selection.Where(tokens.ContainsKey).Select(s => tokens[s]).ToArray();
            root["title"] = $"{selection.Length} items selected";
            root["subtitle"] = matched.Length > 0 ? $"Multi-selection · {Capitalize(mode)}" : "Selection";
            if (matched.Length > 0 && matched.All(t => t.Type == matched[0].Type))
            {
                var allSame = matched.All(t => string.Equals(t.CssValue, matched[0].CssValue, StringComparison.Ordinal));
                var fields = new JsonArray
                {
                    new JsonObject
                    {
                        ["id"] = "value",
                        ["label"] = Capitalize(matched[0].Type),
                        ["kind"] = matched[0].Type == "color" ? "paint" : matched[0].Type == "dimension" ? "number" : "text",
                        ["state"] = allSame ? "single" : "mixed",
                        ["resolved"] = new JsonObject { ["value"] = allSame ? matched[0].CssValue : null, ["mode"] = mode },
                        ["operation"] = "batch-set-tokens",
                    },
                };
                sections.Add(new JsonObject { ["id"] = "multi", ["label"] = "Shared Properties", ["fields"] = fields });
            }
        }
        else
        {
            root["title"] = context.Manifest.Card?.Title ?? "Design System";
            root["subtitle"] = $"System Overview · {Capitalize(mode)}";
            // Quick-edit key brand tokens when nothing specific is selected
            var quickFields = new JsonArray();
            foreach (var key in new[] { "color.surface", "color.surface-elevated", "color.ink", "color.accent", "color.secondary", "radius.md", "space.md" })
            {
                if (!tokens.TryGetValue(key, out var tok)) continue;
                quickFields.Add(BuildTokenField(tok, mode, tokens));
            }

            sections.Add(new JsonObject { ["id"] = "quick-tokens", ["label"] = "Core Tokens", ["fields"] = quickFields });
        }

        root["sections"] = sections;
        return new(new ArtifactOperationResult { Output = ToElement(root) });
    }

    internal const double MinArtboardWidth = 240.0;
    internal const double MaxArtboardWidth = 4096.0;
    internal const double MinArtboardHeight = 200.0;
    internal const double MaxArtboardHeight = 16384.0;
    internal const double MinCustomArtboardWidth = 320.0;
    internal const double MinCustomArtboardHeight = 240.0;

    private static JsonObject BuildArtboardInspectSection(DesignSystemArtboard artboard)
    {
        var fields = new JsonArray
        {
            new JsonObject
            {
                ["id"] = "width", ["label"] = "Width", ["kind"] = "number", ["unit"] = "px", ["min"] = MinCustomArtboardWidth, ["max"] = MaxArtboardWidth, ["step"] = 8,
                ["authored"] = new JsonObject { ["kind"] = "literal", ["value"] = artboard.Width },
                ["operation"] = "resize-artboard", ["artboardId"] = artboard.Id,
            },
            new JsonObject
            {
                ["id"] = "height", ["label"] = "Height", ["kind"] = "number", ["unit"] = "px", ["min"] = MinCustomArtboardHeight, ["max"] = MaxArtboardHeight, ["step"] = 8,
                ["authored"] = new JsonObject { ["kind"] = "literal", ["value"] = artboard.Height },
                ["operation"] = "resize-artboard", ["artboardId"] = artboard.Id,
            },
            new JsonObject
            {
                ["id"] = "sizing", ["label"] = "Sizing", ["kind"] = "segmented",
                ["options"] = new JsonArray("fixed", "flow"),
                ["authored"] = new JsonObject { ["kind"] = "literal", ["value"] = artboard.Sizing },
                ["operation"] = "resize-artboard", ["artboardId"] = artboard.Id,
            },
            new JsonObject
            {
                ["id"] = "radius", ["label"] = "Radius", ["kind"] = "number", ["unit"] = "px", ["min"] = 0, ["max"] = 48, ["step"] = 1,
                ["authored"] = new JsonObject { ["kind"] = "literal", ["value"] = artboard.Radius },
                ["operation"] = "resize-artboard", ["artboardId"] = artboard.Id,
            },
        };
        return new JsonObject { ["id"] = "artboard", ["label"] = "Artboard", ["fields"] = fields };
    }

    private static JsonObject BuildTokenInspectSection(ResolvedDesignToken token, string mode, IReadOnlyDictionary<string, ResolvedDesignToken> allTokens)
    {
        var fields = new JsonArray();
        if (string.Equals(token.Type, "typography", StringComparison.Ordinal) && token.ResolvedValue.ValueKind == JsonValueKind.Object)
        {
            var obj = token.ResolvedValue;
            fields.Add(new JsonObject
            {
                ["id"] = "fontFamily", ["label"] = "Font", ["kind"] = "font", ["tokenPath"] = token.Path,
                ["authored"] = new JsonObject { ["kind"] = "literal", ["value"] = obj.TryGetProperty("fontFamily", out var ff) ? DesignSystemTokens.FormatCssValue("fontFamily", ff, token.Path) : "" },
                ["operation"] = "set-typography-style",
            });
            fields.Add(new JsonObject
            {
                ["id"] = "fontSize", ["label"] = "Size", ["kind"] = "number", ["unit"] = "px", ["min"] = 8, ["max"] = 160, ["step"] = 1, ["tokenPath"] = token.Path,
                ["authored"] = new JsonObject { ["kind"] = "literal", ["value"] = obj.TryGetProperty("fontSize", out var fs) ? DesignSystemTokens.FormatCssValue("dimension", fs, token.Path) : "16px" },
                ["operation"] = "set-typography-style",
            });
            fields.Add(new JsonObject
            {
                ["id"] = "fontWeight", ["label"] = "Weight", ["kind"] = "number", ["min"] = 100, ["max"] = 900, ["step"] = 100, ["tokenPath"] = token.Path,
                ["authored"] = new JsonObject { ["kind"] = "literal", ["value"] = obj.TryGetProperty("fontWeight", out var fw) && fw.ValueKind == JsonValueKind.Number ? fw.GetDouble() : 400 },
                ["operation"] = "set-typography-style",
            });
            fields.Add(new JsonObject
            {
                ["id"] = "lineHeight", ["label"] = "Line Height", ["kind"] = "number", ["min"] = 0.8, ["max"] = 2.6, ["step"] = 0.05, ["tokenPath"] = token.Path,
                ["authored"] = new JsonObject { ["kind"] = "literal", ["value"] = obj.TryGetProperty("lineHeight", out var lh) && lh.ValueKind == JsonValueKind.Number ? lh.GetDouble() : 1.5 },
                ["operation"] = "set-typography-style",
            });
        }
        else
        {
            fields.Add(BuildTokenField(token, mode, allTokens));
        }

        return new JsonObject { ["id"] = token.Group, ["label"] = Capitalize(token.Group), ["fields"] = fields };
    }

    private static JsonObject BuildTokenField(ResolvedDesignToken token, string mode, IReadOnlyDictionary<string, ResolvedDesignToken> allTokens)
    {
        var authored = token.IsAlias && token.AliasTarget is not null
            ? new JsonObject { ["kind"] = "token", ["slot"] = "self", ["tokenId"] = token.AliasTarget }
            : new JsonObject { ["kind"] = "literal", ["value"] = token.CssValue };
        var resolved = new JsonObject
        {
            ["path"] = token.Path,
            ["cssVariable"] = token.CssVariable,
            ["swatch"] = token.Type == "color" ? token.CssValue : null,
            ["value"] = token.CssValue,
            ["mode"] = mode,
            ["aliasChain"] = new JsonArray([.. token.AliasChain.Select(static s => JsonValue.Create(s))]),
        };

        var field = new JsonObject
        {
            ["id"] = token.Path,
            ["label"] = token.Path.Contains('.') ? token.Path[(token.Path.IndexOf('.') + 1)..] : token.Path,
            ["tokenPath"] = token.Path,
            ["cssVariable"] = token.CssVariable,
            ["kind"] = token.Type switch
            {
                "color" => "paint",
                "dimension" => "number",
                "fontFamily" => "font",
                _ => "text",
            },
            ["authored"] = authored,
            ["resolved"] = resolved,
            ["description"] = token.Description,
            ["provenance"] = token.Provenance,
            ["operation"] = "set-token",
            ["actions"] = new JsonArray("bind", "detach", "set-literal", "reset"),
        };

        if (token.Type == "color" && token.ContrastAgainst is { } bgPath && allTokens.TryGetValue(bgPath, out var bgTok))
        {
            field["contrastAgainst"] = new JsonObject
            {
                ["path"] = bgTok.Path,
                ["swatch"] = bgTok.CssValue,
                ["role"] = token.ContrastRole ?? "normal-text",
            };
        }

        return field;
    }

    private static ValueTask<ArtifactOperationResult> GetModelAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var title = context.Manifest.Card?.Title ?? "Design System";
        var model = DesignSystemTokens.LoadAndResolve(context.Folder);
        var assets = DesignSystemCompiler.LoadAssetCatalog(context.Folder);
        var deck = DesignSystemCompiler.LoadDeckPatterns(context.Folder);
        var components = DesignSystemCompiler.LoadComponents(context.Folder);
        var decisions = DesignSystemCompiler.LoadDecisions(context.Folder);
        var pagesConfig = DesignSystemCompiler.LoadPagesConfig(context.Folder);
        var board = DesignSystemCompiler.TryLoadExistingBoard(context.Folder);
        var audit = DesignSystemAuditor.Audit(model, assets, context.Folder);
        var drift = DesignSystemCompiler.CheckDrift(context.Folder);
        var docs = DesignSystemCompiler.LoadDocs(context.Folder, title);
        var prose = docs.FirstOrDefault(static d => d.IsOverview)?.Markdown ?? string.Empty;
        var defTokens = model.ByMode.TryGetValue(model.DefaultMode, out var d0) ? d0 : new Dictionary<string, ResolvedDesignToken>();
        var isEmpty = defTokens.Count == 0 && components.Count == 0 && deck.Masters.Count == 0 && assets.Assets.Count == 0 && docs.Count <= 1;

        var byModeObj = new JsonObject();
        foreach (var (mode, dict) in model.ByMode)
        {
            var modeArr = new JsonArray();
            foreach (var tok in dict.Values.OrderBy(static t => t.Path, StringComparer.Ordinal))
            {
                modeArr.Add(new JsonObject
                {
                    ["path"] = tok.Path,
                    ["id"] = tok.Id,
                    ["type"] = tok.Type,
                    ["group"] = tok.Group,
                    ["cssVariable"] = tok.CssVariable,
                    ["cssValue"] = tok.CssValue,
                    ["isAlias"] = tok.IsAlias,
                    ["aliasTarget"] = tok.AliasTarget,
                    ["aliasChain"] = new JsonArray([.. tok.AliasChain.Select(static s => JsonValue.Create(s))]),
                    ["description"] = tok.Description,
                    ["provenance"] = tok.Provenance,
                    ["contrastAgainst"] = tok.ContrastAgainst,
                    ["contrastRole"] = tok.ContrastRole,
                    ["sourceFile"] = tok.SourceFile,
                });
            }

            byModeObj[mode] = modeArr;
        }

        var docsArr = new JsonArray();
        foreach (var doc in docs)
        {
            docsArr.Add(new JsonObject
            {
                ["id"] = doc.Id,
                ["title"] = doc.Title,
                ["path"] = doc.Path,
                ["markdown"] = doc.Markdown,
                ["isOverview"] = doc.IsOverview,
            });
        }

        var presetsArr = new JsonArray();
        foreach (var preset in DesignSystemPresets.All)
        {
            presetsArr.Add(new JsonObject
            {
                ["id"] = preset.Id,
                ["displayName"] = preset.DisplayName,
                ["summary"] = preset.Summary,
                ["mood"] = preset.Mood,
                ["accentHex"] = preset.AccentHex,
            });
        }

        var root = new JsonObject
        {
            ["title"] = title,
            ["isEmpty"] = isEmpty,
            ["defaultMode"] = model.DefaultMode,
            ["modes"] = new JsonArray([.. model.Modes.Select(static m => JsonValue.Create(m))]),
            ["tokensByMode"] = byModeObj,
            ["audit"] = JsonNode.Parse(JsonSerializer.Serialize(audit, DesignSystemJsonContext.Default.DesignSystemAuditReport)),
            ["drift"] = JsonNode.Parse(JsonSerializer.Serialize(drift, DesignSystemJsonContext.Default.DesignSystemDriftReport)),
            ["deck"] = JsonNode.Parse(JsonSerializer.Serialize(deck, DesignSystemJsonContext.Default.DesignSystemDeckPatterns)),
            ["assets"] = JsonNode.Parse(JsonSerializer.Serialize(assets, DesignSystemJsonContext.Default.DesignSystemAssetCatalog)),
            ["decisions"] = JsonNode.Parse(JsonSerializer.Serialize(decisions, DesignSystemJsonContext.Default.DesignSystemReviewDecisionSet)),
            ["board"] = board is null ? null : JsonNode.Parse(JsonSerializer.Serialize(board, DesignSystemJsonContext.Default.DesignSystemBoardManifest)),
            ["pagesConfig"] = JsonNode.Parse(JsonSerializer.Serialize(pagesConfig, DesignSystemJsonContext.Default.DesignSystemPagesConfig)),
            ["components"] = new JsonArray([.. components.Select(static c => JsonNode.Parse(JsonSerializer.Serialize(c, DesignSystemJsonContext.Default.DesignSystemComponentRecipe)))]),
            ["docs"] = docsArr,
            ["presets"] = presetsArr,
            ["guidelines"] = prose,
        };

        return new(new ArtifactOperationResult { Output = ToElement(root) });
    }

    private static ValueTask<ArtifactOperationResult> DescribeRoleAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var path = RequireString(context.Input, "path");
        var model = DesignSystemTokens.LoadAndResolve(context.Folder);
        var audit = DesignSystemAuditor.Audit(model);
        var valuesByMode = new JsonObject();
        ResolvedDesignToken? sample = null;
        foreach (var mode in model.Modes)
        {
            if (model.ByMode.TryGetValue(mode, out var dict) && dict.TryGetValue(path, out var tok))
            {
                sample ??= tok;
                valuesByMode[mode] = new JsonObject
                {
                    ["cssValue"] = tok.CssValue,
                    ["isAlias"] = tok.IsAlias,
                    ["aliasChain"] = new JsonArray([.. tok.AliasChain.Select(static s => JsonValue.Create(s))]),
                };
            }
        }

        if (sample is null)
            throw new ArtifactOperationException("token.notFound", $"Design system has no token `{path}`.");

        var contrast = audit.Contrast.Where(c => string.Equals(c.ForegroundToken, path, StringComparison.Ordinal) || string.Equals(c.BackgroundToken, path, StringComparison.Ordinal)).ToArray();
        var root = new JsonObject
        {
            ["path"] = sample.Path,
            ["id"] = sample.Id,
            ["type"] = sample.Type,
            ["cssVariable"] = sample.CssVariable,
            ["description"] = sample.Description,
            ["provenance"] = sample.Provenance,
            ["modes"] = valuesByMode,
            ["contrast"] = new JsonArray([.. contrast.Select(static c => new JsonObject
            {
                ["mode"] = c.Mode,
                ["foreground"] = c.ForegroundToken,
                ["background"] = c.BackgroundToken,
                ["role"] = c.Role,
                ["wcagRatio"] = c.WcagRatio,
                ["wcagStatus"] = c.WcagStatus,
                ["apcaLc"] = c.ApcaLc,
            })]),
        };

        return new(new ArtifactOperationResult { Output = ToElement(root) });
    }

    private static ValueTask<ArtifactOperationResult> AuditAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var model = DesignSystemTokens.LoadAndResolve(context.Folder);
        var assets = DesignSystemCompiler.LoadAssetCatalog(context.Folder);
        var audit = DesignSystemAuditor.Audit(model, assets, context.Folder);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(audit, DesignSystemJsonContext.Default.DesignSystemAuditReport));
        return new(new ArtifactOperationResult { Output = doc.RootElement.Clone() });
    }

    private static ValueTask<ArtifactOperationResult> ExportFormatPreviewAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var format = RequireString(context.Input, "format");
        var model = DesignSystemTokens.LoadAndResolve(context.Folder);
        var assets = DesignSystemCompiler.LoadAssetCatalog(context.Folder);
        var mode = GetString(context.Input, "mode") ?? model.DefaultMode;
        var title = context.Manifest.Card?.Title ?? "Design System";
        var losses = new JsonArray();
        string content;

        switch (format)
        {
            case "css":
                content = DesignSystemCompiler.EmitTokensCss(model, assets, redistributableFontsOnly: true);
                break;
            case "tailwind":
            case "tailwind-v4":
                content = EmitTailwindV4Theme(model, mode);
                if (model.Modes.Count > 1) losses.Add("Tailwind @theme snippet shows the active mode; pair with tokens.css for multi-mode switching.");
                break;
            case "tokens-json":
                content = DesignSystemCompiler.EmitResolvedTokensJson(model);
                break;
            case "dtcg":
                var basePath = Path.Combine(context.Folder, "tokens", "base.tokens.json");
                content = File.Exists(basePath) ? File.ReadAllText(basePath, Utf8) : "{}";
                break;
            case "design-md":
                var mdPath = Path.Combine(context.Folder, DesignSystemMarkdown.FileName);
                content = File.Exists(mdPath) ? File.ReadAllText(mdPath, Utf8) : $"# {title}\n";
                if (model.Modes.Count > 1) losses.Add("DESIGN.md front matter summarizes the default mode; secondary mode tokens live in tokens/modes/*.tokens.json.");
                break;
            case "shadcn":
                content = EmitShadcnThemeJson(title, model);
                losses.Add("Theme-only JSON (light/dark cssVars); custom non-shadcn roles and component recipes are omitted.");
                break;
            default:
                throw new ArgumentException($"Unsupported export preview format `{format}`.");
        }

        var root = new JsonObject
        {
            ["format"] = format,
            ["content"] = content,
            ["losses"] = losses,
        };
        return new(new ArtifactOperationResult { Output = ToElement(root) });
    }

    private static ValueTask<ArtifactOperationResult> SetTokenAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var path = RequireString(context.Input, "path");
        if (context.Input is not { ValueKind: JsonValueKind.Object } obj || !obj.TryGetProperty("value", out var value))
            throw new ArgumentException("`value` is required.");
        var mode = GetString(context.Input, "mode");
        var explicitType = GetString(context.Input, "type");
        var description = GetString(context.Input, "description");
        var provenance = GetString(context.Input, "provenance");
        var contrastAgainst = GetString(context.Input, "contrastAgainst");
        var contrastRole = GetString(context.Input, "contrastRole");
        var force = GetBool(context.Input, "force");

        var (file, prevValue, prevType) = DesignSystemTokens.SetToken(context.Folder, path, value, explicitType, mode, description, provenance, contrastAgainst, contrastRole);
        var compiled = DesignSystemCompiler.Compile(context.Folder, context.Manifest.Card?.Title ?? "Design System", force);

        ArtifactUndoOperation undo;
        if (prevValue is { } prev)
        {
            var undoInput = new JsonObject { ["path"] = path, ["value"] = JsonNode.Parse(prev.GetRawText()), ["force"] = true };
            if (mode is not null) undoInput["mode"] = mode;
            if (prevType is not null) undoInput["type"] = prevType;
            undo = new("set-token", ToElement(undoInput), $"Set {path}");
        }
        else
        {
            var undoInput = new JsonObject { ["path"] = path, ["force"] = true };
            if (mode is not null) undoInput["mode"] = mode;
            undo = new("delete-token", ToElement(undoInput), $"Add {path}");
        }

        return new(new ArtifactOperationResult
        {
            Changed = [file, .. compiled.WrittenFiles],
            Undo = undo,
            Output = ToElement(new JsonObject { ["path"] = path, ["mode"] = mode ?? compiled.Model.DefaultMode, ["wcagFailures"] = compiled.Audit.WcagFailureCount }),
        });
    }

    private static readonly System.Collections.Frozen.FrozenSet<string> AllowedProjectedAssetExtensions = System.Collections.Frozen.FrozenSet.ToFrozenSet(
    [
        ".woff2", ".woff", ".ttf", ".otf",
        ".svg", ".png", ".jpg", ".jpeg", ".webp",
        ".json",
    ], StringComparer.OrdinalIgnoreCase);

    private static ValueTask<ArtifactOperationResult> BatchSetTokensAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var force = GetBool(context.Input, "force");
        var changedFiles = new HashSet<string>(StringComparer.Ordinal);

        // Exact per-file authored node restore path used by Undo for multi-mode deletes and batch edits.
        if (context.Input is { ValueKind: JsonValueKind.Object } restoreRoot
            && restoreRoot.TryGetProperty("restore", out var restoreArr)
            && restoreArr.ValueKind == JsonValueKind.Array)
        {
            var restoreList = new List<(string File, string Path, JsonObject? Node)>();
            var forwardUndo = new JsonArray();
            foreach (var entry in restoreArr.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                var file = RequireString(entry, "file");
                var path = RequireString(entry, "path");
                JsonObject? node = entry.TryGetProperty("node", out var nEl) && nEl.ValueKind == JsonValueKind.Object
                    ? JsonNode.Parse(nEl.GetRawText()) as JsonObject
                    : null;

                // Capture current state before restoring so Redo works cleanly too.
                var beforeNow = DesignSystemTokens.CaptureAuthoredState(context.Folder, path).FirstOrDefault(s => string.Equals(s.File, file, StringComparison.Ordinal));
                var fwd = new JsonObject { ["file"] = file, ["path"] = path, ["node"] = beforeNow.Node is { } bn ? JsonNode.Parse(bn.ToJsonString()) : null };
                forwardUndo.Add(fwd);
                restoreList.Add((file, path, node));
            }

            foreach (var f in DesignSystemTokens.RestoreAuthoredState(context.Folder, restoreList)) changedFiles.Add(f);
            var restoredCompile = DesignSystemCompiler.Compile(context.Folder, context.Manifest.Card?.Title ?? "Design System", force);
            foreach (var w in restoredCompile.WrittenFiles) changedFiles.Add(w);
            return new(new ArtifactOperationResult
            {
                Changed = [.. changedFiles],
                Undo = forwardUndo.Count > 0 ? new("batch-set-tokens", ToElement(new JsonObject { ["restore"] = forwardUndo, ["force"] = true }), $"Restore {restoreList.Count} token(s)") : null,
                Output = ToElement(new JsonObject { ["restored"] = restoreList.Count, ["wcagFailures"] = restoredCompile.Audit.WcagFailureCount }),
            });
        }

        if (context.Input is not { ValueKind: JsonValueKind.Object } obj || !obj.TryGetProperty("tokens", out var arr) || arr.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("`tokens` array is required.");
        var undoSnapshots = new JsonArray();
        var seenCapture = new HashSet<(string File, string Path)>();

        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var path = RequireString(item, "path");
            if (!item.TryGetProperty("value", out var value)) throw new ArgumentException($"Token `{path}` requires `value`.");
            var mode = GetString(item, "mode");
            var targetMode = string.IsNullOrWhiteSpace(mode) ? DesignSystemTokens.LoadResolver(context.Folder, []).DefaultMode : mode.Trim();
            foreach (var snap in DesignSystemTokens.CaptureAuthoredState(context.Folder, path, targetMode))
            {
                if (seenCapture.Add((snap.File, snap.Path)))
                {
                    undoSnapshots.Add(new JsonObject
                    {
                        ["file"] = snap.File,
                        ["path"] = snap.Path,
                        ["node"] = snap.Node is { } n ? JsonNode.Parse(n.ToJsonString()) : null,
                    });
                }
            }

            var (file, _, _) = DesignSystemTokens.SetToken(context.Folder, path, value, GetString(item, "type"), mode, GetString(item, "description"), GetString(item, "provenance"));
            changedFiles.Add(file);
        }

        var compiled = DesignSystemCompiler.Compile(context.Folder, context.Manifest.Card?.Title ?? "Design System", force);
        foreach (var w in compiled.WrittenFiles) changedFiles.Add(w);
        ArtifactUndoOperation? undo = undoSnapshots.Count > 0
            ? new("batch-set-tokens", ToElement(new JsonObject { ["restore"] = undoSnapshots, ["force"] = true }), $"Batch update {undoSnapshots.Count} token(s)")
            : null;
        return new(new ArtifactOperationResult
        {
            Changed = [.. changedFiles],
            Undo = undo,
            Output = ToElement(new JsonObject { ["updated"] = arr.GetArrayLength(), ["wcagFailures"] = compiled.Audit.WcagFailureCount }),
        });
    }

    private static ValueTask<ArtifactOperationResult> RenameTokenAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var oldPath = RequireString(context.Input, "oldPath");
        var newPath = RequireString(context.Input, "newPath");
        var force = GetBool(context.Input, "force");
        var (changed, rewrites) = DesignSystemTokens.RenameToken(context.Folder, oldPath, newPath);
        if (changed.Count == 0)
            throw new ArtifactOperationException("token.notFound", $"Token `{oldPath}` was not found.");

        var compiled = DesignSystemCompiler.Compile(context.Folder, context.Manifest.Card?.Title ?? "Design System", force);
        var mdPath = Path.Combine(context.Folder, DesignSystemMarkdown.FileName);
        var mentionedInProse = File.Exists(mdPath) && File.ReadAllText(mdPath, Utf8).Contains(oldPath, StringComparison.Ordinal);

        return new(new ArtifactOperationResult
        {
            Changed = [.. changed, .. compiled.WrittenFiles],
            Undo = new("rename-token", ToElement(new JsonObject { ["oldPath"] = newPath, ["newPath"] = oldPath, ["force"] = true }), $"Rename {oldPath} → {newPath}"),
            Output = ToElement(new JsonObject { ["oldPath"] = oldPath, ["newPath"] = newPath, ["aliasesRewritten"] = rewrites, ["mentionedInProse"] = mentionedInProse }),
        });
    }

    private static ValueTask<ArtifactOperationResult> DeleteTokenAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var path = RequireString(context.Input, "path");
        var mode = GetString(context.Input, "mode");
        var force = GetBool(context.Input, "force");
        var beforeSnapshots = DesignSystemTokens.CaptureAuthoredState(context.Folder, path, mode);

        var (changed, removed) = DesignSystemTokens.DeleteToken(context.Folder, path, mode);
        if (!removed) throw new ArtifactOperationException("token.notFound", $"Token `{path}` was not found.");

        var compiled = DesignSystemCompiler.Compile(context.Folder, context.Manifest.Card?.Title ?? "Design System", force);
        var restoreEntries = new JsonArray();
        foreach (var snap in beforeSnapshots)
        {
            if (snap.Node is null) continue;
            restoreEntries.Add(new JsonObject
            {
                ["file"] = snap.File,
                ["path"] = snap.Path,
                ["node"] = JsonNode.Parse(snap.Node.ToJsonString()),
            });
        }

        ArtifactUndoOperation? undo = restoreEntries.Count > 0
            ? new("batch-set-tokens", ToElement(new JsonObject { ["restore"] = restoreEntries, ["force"] = true }), $"Delete {path}")
            : null;
        return new(new ArtifactOperationResult { Changed = [.. changed, .. compiled.WrittenFiles], Undo = undo });
    }

    private static ValueTask<ArtifactOperationResult> SetTypographyStyleAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var name = RequireString(context.Input, "name");
        var path = name.StartsWith("typography.", StringComparison.Ordinal) ? name : $"typography.{name}";
        var mode = GetString(context.Input, "mode");
        var force = GetBool(context.Input, "force");

        var model = DesignSystemTokens.LoadAndResolve(context.Folder);
        var modeDict = model.ByMode.TryGetValue(mode ?? model.DefaultMode, out var md) ? md : model.ByMode[model.DefaultMode];
        var currentObj = modeDict.TryGetValue(path, out var existing) && existing.AuthoredValue.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(existing.AuthoredValue.GetRawText()) as JsonObject ?? new JsonObject()
            : new JsonObject();

        if (GetString(context.Input, "fontFamily") is { } ff) currentObj["fontFamily"] = ff;
        if (GetString(context.Input, "fontSize") is { } fs) currentObj["fontSize"] = fs;
        if (GetNumber(context.Input, "fontWeight") is { } fw) currentObj["fontWeight"] = fw;
        if (GetNumber(context.Input, "lineHeight") is { } lh) currentObj["lineHeight"] = lh;
        if (GetString(context.Input, "letterSpacing") is { } ls) currentObj["letterSpacing"] = ls;

        var (file, prevVal, prevType) = DesignSystemTokens.SetToken(context.Folder, path, ToElement(currentObj), "typography", mode, GetString(context.Input, "description"));
        var compiled = DesignSystemCompiler.Compile(context.Folder, context.Manifest.Card?.Title ?? "Design System", force);
        ArtifactUndoOperation? undo = prevVal is { } prev
            ? new("set-token", ToElement(new JsonObject { ["path"] = path, ["value"] = JsonNode.Parse(prev.GetRawText()), ["type"] = prevType ?? "typography", ["mode"] = mode, ["force"] = true }), $"Update {path}")
            : null;
        return new(new ArtifactOperationResult { Changed = [file, .. compiled.WrittenFiles], Undo = undo });
    }

    private static ValueTask<ArtifactOperationResult> SetModeAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var mode = RequireString(context.Input, "mode");
        var force = GetBool(context.Input, "force");
        var rel = DesignSystemTokens.EnsureMode(context.Folder, mode);
        var compiled = DesignSystemCompiler.Compile(context.Folder, context.Manifest.Card?.Title ?? "Design System", force);
        return new(new ArtifactOperationResult { Changed = ["tokens/theme.resolver.json", rel, .. compiled.WrittenFiles] });
    }

    private static ValueTask<ArtifactOperationResult> UpsertComponentAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        if (context.Input is not { ValueKind: JsonValueKind.Object } obj || !obj.TryGetProperty("recipe", out var recipeEl))
            throw new ArgumentException("`recipe` object is required.");
        var recipe = JsonSerializer.Deserialize(recipeEl.GetRawText(), DesignSystemJsonContext.Default.DesignSystemComponentRecipe)
            ?? throw new ArgumentException("Invalid component recipe.");
        if (!ArtifactName.IsValid(recipe.Id))
            throw new ArgumentException($"Component id `{recipe.Id}` must be 1 to 64 lowercase letters, digits, and hyphens.");

        var rel = $"components/{recipe.Id}.json";
        var full = ArtifactPath.Combine(context.Folder, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, JsonSerializer.Serialize(recipe, DesignSystemJsonContext.Default.DesignSystemComponentRecipe) + "\n", Utf8);
        var compiled = DesignSystemCompiler.Compile(context.Folder, context.Manifest.Card?.Title ?? "Design System", GetBool(context.Input, "force"));
        return new(new ArtifactOperationResult { Changed = [rel, .. compiled.WrittenFiles] });
    }

    private static ValueTask<ArtifactOperationResult> UpsertDeckPatternAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        if (context.Input is not { ValueKind: JsonValueKind.Object } obj || !obj.TryGetProperty("deck", out var deckEl))
            throw new ArgumentException("`deck` object is required.");
        var deck = JsonSerializer.Deserialize(deckEl.GetRawText(), DesignSystemJsonContext.Default.DesignSystemDeckPatterns)
            ?? throw new ArgumentException("Invalid deck pattern.");
        var rel = "patterns/deck.json";
        var full = ArtifactPath.Combine(context.Folder, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, JsonSerializer.Serialize(deck, DesignSystemJsonContext.Default.DesignSystemDeckPatterns) + "\n", Utf8);
        var compiled = DesignSystemCompiler.Compile(context.Folder, context.Manifest.Card?.Title ?? "Design System", GetBool(context.Input, "force"));
        return new(new ArtifactOperationResult { Changed = [rel, .. compiled.WrittenFiles] });
    }

    private static ValueTask<ArtifactOperationResult> UpdateGuidelinesAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var markdown = RequireString(context.Input, "markdown");
        var force = GetBool(context.Input, "force");
        var full = Path.Combine(context.Folder, DesignSystemMarkdown.FileName);
        var prev = File.Exists(full) ? DesignSystemMarkdown.StripFrontMatter(File.ReadAllText(full, Utf8)) : string.Empty;
        File.WriteAllText(full, DesignSystemMarkdown.StripFrontMatter(markdown), Utf8);
        var compiled = DesignSystemCompiler.Compile(context.Folder, context.Manifest.Card?.Title ?? "Design System", force);
        return new(new ArtifactOperationResult
        {
            Changed = [DesignSystemMarkdown.FileName, .. compiled.WrittenFiles],
            Undo = new("update-guidelines", ToElement(new JsonObject { ["markdown"] = prev, ["force"] = true }), "Update DESIGN.md"),
        });
    }

    private static ValueTask<ArtifactOperationResult> ApplyImportAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var overwriteLocal = GetBool(context.Input, "overwriteLocal");
        var force = GetBool(context.Input, "force");
        var before = DesignSystemTokens.LoadAndResolve(context.Folder);
        var changed = new HashSet<string>(StringComparer.Ordinal);
        int added = 0, updated = 0, skippedOverridden = 0;

        if (context.Input is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("tokens", out var tokensEl) && tokensEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in tokensEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var path = RequireString(item, "path");
                if (!item.TryGetProperty("value", out var val)) continue;
                var mode = GetString(item, "mode") ?? before.DefaultMode;
                ResolvedDesignToken? existing = null;
                var exists = before.ByMode.TryGetValue(mode, out var dict) && dict.TryGetValue(path, out existing);
                if (exists && !overwriteLocal && existing!.Provenance is not null && !existing.Provenance.StartsWith("import:", StringComparison.Ordinal) && !existing.Provenance.StartsWith("preset:", StringComparison.Ordinal))
                {
                    skippedOverridden++;
                    continue;
                }

                var (file, _, _) = DesignSystemTokens.SetToken(context.Folder, path, val, GetString(item, "type"), mode, GetString(item, "description"), GetString(item, "provenance") ?? "import:scan");
                changed.Add(file);
                if (exists) updated++;
                else added++;
            }
        }

        if (context.Input is { ValueKind: JsonValueKind.Object } rootObj && rootObj.TryGetProperty("decisions", out var decEl) && decEl.ValueKind == JsonValueKind.Array)
        {
            var set = new DesignSystemReviewDecisionSet
            {
                SchemaVersion = 1,
                Decisions = JsonSerializer.Deserialize(decEl.GetRawText(), DesignSystemJsonContext.Default.ListDesignSystemReviewDecision) ?? [],
            };
            var rel = "meta/decisions.json";
            var full = ArtifactPath.Combine(context.Folder, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, JsonSerializer.Serialize(set, DesignSystemJsonContext.Default.DesignSystemReviewDecisionSet) + "\n", Utf8);
            changed.Add(rel);
        }

        var compiled = DesignSystemCompiler.Compile(context.Folder, context.Manifest.Card?.Title ?? "Design System", force);
        foreach (var w in compiled.WrittenFiles) changed.Add(w);
        return new(new ArtifactOperationResult
        {
            Changed = [.. changed],
            Output = ToElement(new JsonObject { ["added"] = added, ["updated"] = updated, ["skippedLocallyOverridden"] = skippedOverridden }),
        });
    }

    private static ValueTask<ArtifactOperationResult> SyncAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var force = GetBool(context.Input, "force");
        var drift = DesignSystemCompiler.CheckDrift(context.Folder);
        if (!force && drift.HasManualEdits)
        {
            throw new ArtifactOperationException("ds.drift.manualEdits",
                $"Generated file(s) were edited externally ({string.Join(", ", drift.ManualEdits)}). Pass `force: true` to regenerate or import those edits first.");
        }

        var compiled = DesignSystemCompiler.Compile(context.Folder, context.Manifest.Card?.Title ?? "Design System", force: true);
        var changed = new List<string>(compiled.WrittenFiles);
        ArtifactManifest? updatedManifest = null;
        if (string.Equals(context.Manifest.Entry, ArtifactContent.IndexDocument, StringComparison.Ordinal))
        {
            updatedManifest = context.Manifest with { Entry = DesignSystemCompiler.GeneratedIndexDocument };
            var legacyIndex = ArtifactPath.Combine(context.Folder, ArtifactContent.IndexDocument);
            if (File.Exists(legacyIndex))
            {
                File.Delete(legacyIndex);
                changed.Add(ArtifactContent.IndexDocument);
            }
        }

        return new(new ArtifactOperationResult
        {
            Manifest = updatedManifest,
            Changed = changed,
            Output = ToElement(new JsonObject
            {
                ["written"] = compiled.WrittenFiles.Count,
                ["wcagFailures"] = compiled.Audit.WcagFailureCount,
                ["hadManualEdits"] = drift.HasManualEdits,
            }),
        });
    }

    private static ValueTask<ArtifactOperationResult> MoveArtboardAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var id = RequireString(context.Input, "id");
        var x = GetNumber(context.Input, "x") ?? throw new ArgumentException("`x` is required.");
        var y = GetNumber(context.Input, "y") ?? throw new ArgumentException("`y` is required.");
        var board = DesignSystemCompiler.TryLoadExistingBoard(context.Folder)
            ?? throw new ArtifactOperationException("board.missing", "generated/board.json does not exist.");
        var prev = board.Artboards.FirstOrDefault(b => string.Equals(b.Id, id, StringComparison.Ordinal))
            ?? throw new ArtifactOperationException("board.notFound", $"Artboard `{id}` was not found.");

        var updatedBoard = DesignSystemCompiler.SyncSectionLabels(board with
        {
            Artboards = [.. board.Artboards.Select(b => string.Equals(b.Id, id, StringComparison.Ordinal) ? b with { X = Math.Round(x, 1), Y = Math.Round(y, 1) } : b)],
        });
        var written = DesignSystemCompiler.UpdateBoardLayoutOnly(context.Folder, updatedBoard);
        return new(new ArtifactOperationResult
        {
            Changed = written,
            Undo = new("move-artboard", ToElement(new JsonObject { ["id"] = id, ["x"] = prev.X, ["y"] = prev.Y }), $"Move artboard {prev.Title}"),
        });
    }

    private static ValueTask<ArtifactOperationResult> MoveArtboardsAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        if (context.Input is not { ValueKind: JsonValueKind.Object } inputObj
            || !inputObj.TryGetProperty("moves", out var movesEl)
            || movesEl.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("`moves` array is required.");

        var board = DesignSystemCompiler.TryLoadExistingBoard(context.Folder)
            ?? throw new ArtifactOperationException("board.missing", "generated/board.json does not exist.");
        var byId = board.Artboards.ToDictionary(static b => b.Id, StringComparer.Ordinal);
        var updates = new Dictionary<string, (double X, double Y)>(StringComparer.Ordinal);
        var undoMoves = new JsonArray();

        foreach (var item in movesEl.EnumerateArray())
        {
            var id = RequireString(item, "id");
            var x = GetNumber(item, "x") ?? throw new ArgumentException("`x` is required for each move.");
            var y = GetNumber(item, "y") ?? throw new ArgumentException("`y` is required for each move.");
            if (!byId.TryGetValue(id, out var prev))
                throw new ArtifactOperationException("board.notFound", $"Artboard `{id}` was not found.");
            if (updates.TryAdd(id, (Math.Round(x, 1), Math.Round(y, 1))))
                undoMoves.Add(new JsonObject { ["id"] = id, ["x"] = prev.X, ["y"] = prev.Y });
        }

        if (updates.Count == 0)
            return new(new ArtifactOperationResult { Changed = [] });

        var updatedBoard = DesignSystemCompiler.SyncSectionLabels(board with
        {
            Artboards = [.. board.Artboards.Select(b => updates.TryGetValue(b.Id, out var pos) ? b with { X = pos.X, Y = pos.Y } : b)],
        });
        var written = DesignSystemCompiler.UpdateBoardLayoutOnly(context.Folder, updatedBoard);
        return new(new ArtifactOperationResult
        {
            Changed = written,
            Undo = new("move-artboards", ToElement(new JsonObject { ["moves"] = undoMoves }), updates.Count == 1 ? "Move artboard" : $"Move {updates.Count} artboards"),
        });
    }

    private static ValueTask<ArtifactOperationResult> ReorderPagesAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        if (context.Input is not { ValueKind: JsonValueKind.Object } inputObj
            || !inputObj.TryGetProperty("pageIds", out var pageIdsEl)
            || pageIdsEl.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("`pageIds` array is required.");

        var nextOrder = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in pageIdsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            var id = item.GetString()?.Trim().ToLowerInvariant();
            if (!string.IsNullOrEmpty(id) && ArtifactName.IsValid(id) && seen.Add(id))
                nextOrder.Add(id);
        }

        var existingBoard = DesignSystemCompiler.TryLoadExistingBoard(context.Folder);
        var prevOrder = existingBoard?.Pages.Select(static p => p.Id).ToList() ?? [];
        var cfg = DesignSystemCompiler.LoadPagesConfig(context.Folder);
        var cfgRel = DesignSystemCompiler.SavePagesConfig(context.Folder, cfg with { PageOrder = nextOrder });
        var compiled = DesignSystemCompiler.Compile(context.Folder, context.Manifest.Card?.Title ?? "Design System", GetBool(context.Input, "force"));

        var undoArray = new JsonArray();
        foreach (var p in prevOrder) undoArray.Add(p);

        return new(new ArtifactOperationResult
        {
            Changed = [cfgRel, .. compiled.WrittenFiles],
            Undo = prevOrder.Count > 0 ? new("reorder-pages", ToElement(new JsonObject { ["pageIds"] = undoArray }), "Reorder pages") : null,
            Output = ToElement(new JsonObject { ["pageIds"] = new JsonArray(nextOrder.Select(static p => JsonValue.Create(p)).ToArray()) }),
        });
    }

    private static ValueTask<ArtifactOperationResult> OrganizeArtboardAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var id = RequireString(context.Input, "id").Trim().ToLowerInvariant();
        var targetPage = RequireString(context.Input, "targetPage").Trim().ToLowerInvariant();
        if (!ArtifactName.IsValid(targetPage))
            throw new ArgumentException($"Target page id `{targetPage}` is invalid.");

        var board = DesignSystemCompiler.TryLoadExistingBoard(context.Folder)
            ?? throw new ArtifactOperationException("board.missing", "generated/board.json does not exist.");
        var moving = board.Artboards.FirstOrDefault(b => string.Equals(b.Id, id, StringComparison.Ordinal))
            ?? throw new ArtifactOperationException("board.notFound", $"Artboard `{id}` was not found.");
        if (!board.Pages.Any(p => string.Equals(p.Id, targetPage, StringComparison.Ordinal)))
            throw new ArtifactOperationException("page.notFound", $"Page `{targetPage}` was not found.");

        var beforeId = GetString(context.Input, "beforeId")?.Trim().ToLowerInvariant();
        int? explicitIndex = null;
        if (context.Input is { ValueKind: JsonValueKind.Object } inputObj
            && inputObj.TryGetProperty("index", out var indexEl)
            && indexEl.ValueKind == JsonValueKind.Number
            && indexEl.TryGetInt32(out var idxVal))
            explicitIndex = idxVal;

        var sourcePage = moving.Page;
        var sourcePeers = board.Artboards.Where(b => string.Equals(b.Page, sourcePage, StringComparison.Ordinal)).Select(static b => b.Id).ToList();
        var prevIndex = sourcePeers.IndexOf(id);

        var cfg = DesignSystemCompiler.LoadPagesConfig(context.Folder);
        var nextArtboardPages = new Dictionary<string, string>(cfg.ArtboardPages ?? new Dictionary<string, string>(StringComparer.Ordinal), StringComparer.Ordinal);
        var nextCustomBoards = new List<DesignSystemCustomArtboard>(cfg.CustomArtboards);

        var customIdx = nextCustomBoards.FindIndex(a => string.Equals(a.Id, id, StringComparison.Ordinal));
        if (customIdx >= 0)
        {
            nextCustomBoards[customIdx] = nextCustomBoards[customIdx] with { Page = targetPage };
            nextArtboardPages.Remove(id);
        }
        else
        {
            nextArtboardPages[id] = targetPage;
        }

        var nextArtboardOrder = new Dictionary<string, IReadOnlyList<string>>(cfg.ArtboardOrder ?? new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal), StringComparer.Ordinal);

        // Remove from source page order
        var sourceList = sourcePeers.Where(b => !string.Equals(b, id, StringComparison.Ordinal)).ToList();
        if (!string.Equals(sourcePage, targetPage, StringComparison.Ordinal))
            nextArtboardOrder[sourcePage] = sourceList;

        // Build target page order with `id` inserted at requested position
        var targetList = string.Equals(sourcePage, targetPage, StringComparison.Ordinal)
            ? sourceList
            : board.Artboards.Where(b => string.Equals(b.Page, targetPage, StringComparison.Ordinal) && !string.Equals(b.Id, id, StringComparison.Ordinal)).Select(static b => b.Id).ToList();

        var insertAt = targetList.Count;
        if (!string.IsNullOrWhiteSpace(beforeId))
        {
            var foundIdx = targetList.FindIndex(b => string.Equals(b, beforeId, StringComparison.Ordinal));
            if (foundIdx >= 0) insertAt = foundIdx;
        }
        else if (explicitIndex.HasValue)
        {
            insertAt = Math.Clamp(explicitIndex.Value, 0, targetList.Count);
        }
        targetList.Insert(insertAt, id);
        nextArtboardOrder[targetPage] = targetList;

        var cfgRel = DesignSystemCompiler.SavePagesConfig(context.Folder, cfg with
        {
            CustomArtboards = nextCustomBoards,
            ArtboardPages = nextArtboardPages,
            ArtboardOrder = nextArtboardOrder,
        });
        var compiled = DesignSystemCompiler.Compile(context.Folder, context.Manifest.Card?.Title ?? "Design System", GetBool(context.Input, "force"));

        var undoInput = new JsonObject { ["id"] = id, ["targetPage"] = sourcePage, ["index"] = Math.Max(0, prevIndex) };
        return new(new ArtifactOperationResult
        {
            Changed = [cfgRel, .. compiled.WrittenFiles],
            Undo = new("organize-artboard", ToElement(undoInput), $"Move {moving.Title} back to {sourcePage}"),
            Output = ToElement(new JsonObject { ["id"] = id, ["page"] = targetPage, ["index"] = insertAt }),
        });
    }

    private static ValueTask<ArtifactOperationResult> ResizeArtboardAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var id = RequireString(context.Input, "id");
        var board = DesignSystemCompiler.TryLoadExistingBoard(context.Folder)
            ?? throw new ArtifactOperationException("board.missing", "generated/board.json does not exist.");
        var prev = board.Artboards.FirstOrDefault(b => string.Equals(b.Id, id, StringComparison.Ordinal))
            ?? throw new ArtifactOperationException("board.notFound", $"Artboard `{id}` was not found.");

        var clampedFields = new JsonArray();
        var warnings = new JsonArray();
        double ClampWithNote(string field, double? requested, double fallback, double min, double max)
        {
            if (requested is not { } raw) return fallback;
            var rounded = Math.Round(raw, 1);
            var clamped = Math.Clamp(rounded, min, max);
            if (clamped != rounded)
            {
                clampedFields.Add(field);
                warnings.Add($"Requested {field} {rounded.ToString(CultureInfo.InvariantCulture)} was clamped to {clamped.ToString(CultureInfo.InvariantCulture)} (allowed range {min.ToString(CultureInfo.InvariantCulture)}..{max.ToString(CultureInfo.InvariantCulture)}).");
            }

            return clamped;
        }

        var next = prev with
        {
            Width = ClampWithNote("width", GetNumber(context.Input, "width"), prev.Width, MinArtboardWidth, MaxArtboardWidth),
            Height = ClampWithNote("height", GetNumber(context.Input, "height"), prev.Height, MinArtboardHeight, MaxArtboardHeight),
            Sizing = GetString(context.Input, "sizing") ?? prev.Sizing,
            Radius = ClampWithNote("radius", GetNumber(context.Input, "radius"), prev.Radius, 0, 64),
            Mode = GetString(context.Input, "mode") ?? prev.Mode,
        };
        var updatedBoard = DesignSystemCompiler.SyncSectionLabels(board with
        {
            Artboards = [.. board.Artboards.Select(b => string.Equals(b.Id, id, StringComparison.Ordinal) ? next : b)],
        });
        var written = DesignSystemCompiler.UpdateBoardLayoutOnly(context.Folder, updatedBoard);
        var output = new JsonObject
        {
            ["id"] = id,
            ["width"] = next.Width,
            ["height"] = next.Height,
            ["sizing"] = next.Sizing,
            ["radius"] = next.Radius,
        };
        if (clampedFields.Count > 0)
        {
            output["clamped"] = clampedFields;
            output["warnings"] = warnings;
        }

        return new(new ArtifactOperationResult
        {
            Changed = written,
            Undo = new("resize-artboard", ToElement(new JsonObject { ["id"] = id, ["width"] = prev.Width, ["height"] = prev.Height, ["sizing"] = prev.Sizing, ["radius"] = prev.Radius }), $"Resize artboard {prev.Title}"),
            Output = ToElement(output),
        });
    }

    private static ValueTask<ArtifactOperationResult> ApplyPresetAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var presetId = RequireString(context.Input, "preset");
        var force = GetBool(context.Input, "force");
        var preset = DesignSystemPresets.Find(presetId);
        var title = context.Manifest.Card?.Title ?? preset.DisplayName;
        DesignSystemPresets.Scaffold(context.Folder, title, preset);
        var compiled = DesignSystemCompiler.Compile(context.Folder, title, force: true);
        return new(new ArtifactOperationResult
        {
            Changed = ["tokens/base.tokens.json", "tokens/modes/dark.tokens.json", "tokens/theme.resolver.json", "patterns/deck.json", DesignSystemMarkdown.FileName, .. compiled.WrittenFiles],
            Output = ToElement(new JsonObject
            {
                ["preset"] = preset.Id,
                ["tokens"] = compiled.Model.ByMode[compiled.Model.DefaultMode].Count,
                ["wcagFailures"] = compiled.Audit.WcagFailureCount,
            }),
        });
    }

    private static ValueTask<ArtifactOperationResult> UpsertDocAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var markdown = RequireString(context.Input, "markdown");
        var rawId = GetString(context.Input, "id");
        var title = GetString(context.Input, "title");
        var force = GetBool(context.Input, "force");
        var id = string.IsNullOrWhiteSpace(rawId)
            ? Slugify(title ?? "guide", "guide")
            : rawId.Trim().ToLowerInvariant();

        if (string.Equals(id, "overview", StringComparison.Ordinal))
        {
            var full = Path.Combine(context.Folder, DesignSystemMarkdown.FileName);
            var prev = File.Exists(full) ? DesignSystemMarkdown.StripFrontMatter(File.ReadAllText(full, Utf8)) : string.Empty;
            File.WriteAllText(full, DesignSystemMarkdown.StripFrontMatter(markdown), Utf8);
            var compiled = DesignSystemCompiler.Compile(context.Folder, context.Manifest.Card?.Title ?? "Design System", force);
            return new(new ArtifactOperationResult
            {
                Changed = [DesignSystemMarkdown.FileName, .. compiled.WrittenFiles],
                Undo = new("upsert-doc", ToElement(new JsonObject { ["id"] = "overview", ["markdown"] = prev, ["force"] = true }), "Update DESIGN.md"),
                Output = ToElement(new JsonObject { ["id"] = "overview", ["path"] = DesignSystemMarkdown.FileName }),
            });
        }

        if (!ArtifactName.IsValid(id))
            throw new ArgumentException($"Document id `{id}` must be 1 to 64 lowercase letters, digits, and hyphens.");

        var rel = $"docs/{id}.md";
        var docFull = ArtifactPath.Combine(context.Folder, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(docFull)!);
        var existed = File.Exists(docFull);
        var previous = existed ? File.ReadAllText(docFull, Utf8) : null;
        var body = markdown.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(title) && !body.TrimStart().StartsWith("# ", StringComparison.Ordinal))
            body = $"# {title.Trim()}\n\n{body}";
        File.WriteAllText(docFull, body.EndsWith('\n') ? body : body + "\n", Utf8);

        var compiledDoc = DesignSystemCompiler.Compile(context.Folder, context.Manifest.Card?.Title ?? "Design System", force);
        ArtifactUndoOperation undo = existed && previous is not null
            ? new("upsert-doc", ToElement(new JsonObject { ["id"] = id, ["markdown"] = previous, ["force"] = true }), $"Update {rel}")
            : new("delete-doc", ToElement(new JsonObject { ["id"] = id, ["force"] = true }), $"Add {rel}");
        return new(new ArtifactOperationResult
        {
            Changed = [rel, .. compiledDoc.WrittenFiles],
            Undo = undo,
            Output = ToElement(new JsonObject { ["id"] = id, ["path"] = rel }),
        });
    }

    private static ValueTask<ArtifactOperationResult> DeleteDocAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var id = RequireString(context.Input, "id").Trim().ToLowerInvariant();
        if (string.Equals(id, "overview", StringComparison.Ordinal))
            throw new ArtifactOperationException("doc.protected", "The root DESIGN.md overview document cannot be deleted.");
        if (!ArtifactName.IsValid(id))
            throw new ArgumentException($"Document id `{id}` must be 1 to 64 lowercase letters, digits, and hyphens.");

        var rel = $"docs/{id}.md";
        var full = ArtifactPath.Combine(context.Folder, rel);
        if (!File.Exists(full))
            throw new ArtifactOperationException("doc.notFound", $"Document `{rel}` was not found.");

        var previous = File.ReadAllText(full, Utf8);
        File.Delete(full);

        var changed = new List<string> { rel };
        var cfg = DesignSystemCompiler.LoadPagesConfig(context.Folder);
        var nextBoards = cfg.CustomArtboards.Where(a => !(string.Equals(a.Kind, "doc", StringComparison.OrdinalIgnoreCase) && string.Equals(a.DocId, id, StringComparison.Ordinal))).ToList();
        var docBoardId = $"doc-{id}";
        var nextHidden = cfg.HiddenBuiltInArtboards.Where(h => !string.Equals(h, docBoardId, StringComparison.Ordinal)).ToList();
        var nextRenames = new Dictionary<string, string>(cfg.ArtboardRenames, StringComparer.Ordinal);
        var removedRename = nextRenames.Remove(docBoardId);
        if (nextBoards.Count != cfg.CustomArtboards.Count || nextHidden.Count != cfg.HiddenBuiltInArtboards.Count || removedRename)
        {
            changed.Add(DesignSystemCompiler.SavePagesConfig(context.Folder, cfg with
            {
                CustomArtboards = nextBoards,
                HiddenBuiltInArtboards = nextHidden,
                ArtboardRenames = nextRenames,
            }));
        }

        var compiled = DesignSystemCompiler.Compile(context.Folder, context.Manifest.Card?.Title ?? "Design System", GetBool(context.Input, "force"));
        return new(new ArtifactOperationResult
        {
            Changed = [.. changed, .. compiled.WrittenFiles],
            Undo = new("upsert-doc", ToElement(new JsonObject { ["id"] = id, ["markdown"] = previous, ["force"] = true }), $"Delete {rel}"),
            Output = ToElement(new JsonObject { ["id"] = id, ["deleted"] = true }),
        });
    }

    private static readonly FrozenSet<string> BuiltInPageIds = FrozenSet.ToFrozenSet(["overview", "foundations", "specimens", "guidelines"], StringComparer.Ordinal);

    private static ValueTask<ArtifactOperationResult> UpsertPageAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var name = RequireString(context.Input, "name").Trim();
        if (name.Length == 0 || name.Length > 80)
            throw new ArgumentException("Page `name` must be 1 to 80 characters.");
        var rawId = GetString(context.Input, "id");
        var id = string.IsNullOrWhiteSpace(rawId) ? Slugify(name, "page") : rawId.Trim().ToLowerInvariant();
        if (!ArtifactName.IsValid(id))
            throw new ArgumentException($"Page id `{id}` must be 1 to 64 lowercase letters, digits, and hyphens.");

        var cfg = DesignSystemCompiler.LoadPagesConfig(context.Folder);
        var nextRenames = new Dictionary<string, string>(cfg.PageRenames, StringComparer.Ordinal);
        var nextPages = new List<DesignSystemBoardPage>(cfg.CustomPages);

        if (BuiltInPageIds.Contains(id))
        {
            nextRenames[id] = name;
        }
        else
        {
            var idx = nextPages.FindIndex(p => string.Equals(p.Id, id, StringComparison.Ordinal));
            if (idx >= 0) nextPages[idx] = new(id, name);
            else nextPages.Add(new(id, name));
            nextRenames.Remove(id);
        }

        var updatedCfg = cfg with { CustomPages = nextPages, PageRenames = nextRenames };
        var cfgRel = DesignSystemCompiler.SavePagesConfig(context.Folder, updatedCfg);
        var compiled = DesignSystemCompiler.Compile(context.Folder, context.Manifest.Card?.Title ?? "Design System", GetBool(context.Input, "force"));
        return new(new ArtifactOperationResult
        {
            Changed = [cfgRel, .. compiled.WrittenFiles],
            Output = ToElement(new JsonObject { ["id"] = id, ["name"] = name }),
        });
    }

    private static ValueTask<ArtifactOperationResult> DeletePageAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var id = RequireString(context.Input, "id").Trim().ToLowerInvariant();
        if (BuiltInPageIds.Contains(id))
            throw new ArtifactOperationException("page.protected", $"Built-in page `{id}` cannot be deleted; you can rename it with `upsert-page`.");

        var cfg = DesignSystemCompiler.LoadPagesConfig(context.Folder);
        var nextPages = cfg.CustomPages.Where(p => !string.Equals(p.Id, id, StringComparison.Ordinal)).ToList();
        if (nextPages.Count == cfg.CustomPages.Count)
            throw new ArtifactOperationException("page.notFound", $"Custom page `{id}` was not found.");

        var nextBoards = cfg.CustomArtboards.Where(a => !string.Equals(a.Page, id, StringComparison.Ordinal)).ToList();
        var nextRenames = new Dictionary<string, string>(cfg.PageRenames, StringComparer.Ordinal);
        nextRenames.Remove(id);
        var nextPageOrder = (cfg.PageOrder ?? []).Where(p => !string.Equals(p, id, StringComparison.Ordinal)).ToList();
        var nextArtboardOrder = new Dictionary<string, IReadOnlyList<string>>(cfg.ArtboardOrder ?? new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal), StringComparer.Ordinal);
        nextArtboardOrder.Remove(id);
        var nextArtboardPages = new Dictionary<string, string>(cfg.ArtboardPages ?? new Dictionary<string, string>(StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (var movedKey in nextArtboardPages.Where(kv => string.Equals(kv.Value, id, StringComparison.Ordinal)).Select(static kv => kv.Key).ToList())
            nextArtboardPages.Remove(movedKey);
        var cfgRel = DesignSystemCompiler.SavePagesConfig(context.Folder, cfg with
        {
            CustomPages = nextPages,
            CustomArtboards = nextBoards,
            PageRenames = nextRenames,
            PageOrder = nextPageOrder,
            ArtboardOrder = nextArtboardOrder,
            ArtboardPages = nextArtboardPages,
        });
        var compiled = DesignSystemCompiler.Compile(context.Folder, context.Manifest.Card?.Title ?? "Design System", GetBool(context.Input, "force"));
        return new(new ArtifactOperationResult
        {
            Changed = [cfgRel, .. compiled.WrittenFiles],
            Output = ToElement(new JsonObject { ["id"] = id, ["deleted"] = true }),
        });
    }

    private static readonly FrozenSet<string> BuiltInArtboardIds = FrozenSet.ToFrozenSet(
        ["welcome", "overview", "colors", "typography", "spacing-elevation", "components-light", "components-dark", "deck-masters", "assets", "guidelines"],
        StringComparer.Ordinal);

    private static ValueTask<ArtifactOperationResult> UpsertArtboardAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var title = RequireString(context.Input, "title").Trim();
        if (title.Length == 0 || title.Length > 120)
            throw new ArgumentException("Artboard `title` must be 1 to 120 characters.");
        var rawId = GetString(context.Input, "id");
        var id = string.IsNullOrWhiteSpace(rawId) ? Slugify(title, "board") : rawId.Trim().ToLowerInvariant();
        if (!ArtifactName.IsValid(id))
            throw new ArgumentException($"Artboard id `{id}` must be 1 to 64 lowercase letters, digits, and hyphens.");

        var cfg = DesignSystemCompiler.LoadPagesConfig(context.Folder);
        var changed = new List<string>();

        var clampedFields = new JsonArray();
        var warnings = new JsonArray();
        double? savedWidth = null;
        double? savedHeight = null;
        if (BuiltInArtboardIds.Contains(id) || id.StartsWith("doc-", StringComparison.Ordinal))
        {
            var nextRenames = new Dictionary<string, string>(cfg.ArtboardRenames, StringComparer.Ordinal) { [id] = title };
            changed.Add(DesignSystemCompiler.SavePagesConfig(context.Folder, cfg with { ArtboardRenames = nextRenames }));
        }
        else
        {
            var nextBoards = new List<DesignSystemCustomArtboard>(cfg.CustomArtboards);
            var existingIdx = nextBoards.FindIndex(a => string.Equals(a.Id, id, StringComparison.Ordinal));
            var existingCustom = existingIdx >= 0 ? nextBoards[existingIdx] : null;

            var page = GetString(context.Input, "page")?.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(page))
                page = existingCustom?.Page ?? DesignSystemCompiler.TryLoadExistingBoard(context.Folder)?.Pages.FirstOrDefault()?.Id ?? "overview";
            if (!ArtifactName.IsValid(page))
                throw new ArgumentException($"Page id `{page}` is invalid.");

            var kind = GetString(context.Input, "kind") ?? existingCustom?.Kind ?? "doc";
            var docId = GetString(context.Input, "docId") ?? existingCustom?.DocId;
            var group = GetString(context.Input, "group") ?? existingCustom?.Group;
            var markdown = GetString(context.Input, "markdown") ?? existingCustom?.Markdown;

            // When creating a "doc" custom artboard without an existing doc file, create docs/<docId>.md cleanly!
            if (string.Equals(kind, "doc", StringComparison.OrdinalIgnoreCase))
            {
                docId = string.IsNullOrWhiteSpace(docId) ? id : docId.Trim().ToLowerInvariant();
                if (!string.Equals(docId, "overview", StringComparison.Ordinal) && ArtifactName.IsValid(docId))
                {
                    var docRel = $"docs/{docId}.md";
                    var docFull = ArtifactPath.Combine(context.Folder, docRel);
                    if (!File.Exists(docFull))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(docFull)!);
                        var initialMd = string.IsNullOrWhiteSpace(markdown)
                            ? $"# {title}\n\nDocument guidance, usage rules, and examples for **{title}** here.\n"
                            : markdown;
                        File.WriteAllText(docFull, initialMd, Utf8);
                        changed.Add(docRel);
                    }
                }
            }

            double ClampCustom(string field, double? requested, double fallback, double min, double max)
            {
                if (requested is not { } raw) return fallback;
                var rounded = Math.Round(raw, 1);
                var clamped = Math.Clamp(rounded, min, max);
                if (clamped != rounded)
                {
                    clampedFields.Add(field);
                    warnings.Add($"Requested {field} {rounded.ToString(CultureInfo.InvariantCulture)} was clamped to {clamped.ToString(CultureInfo.InvariantCulture)} (allowed range {min.ToString(CultureInfo.InvariantCulture)}..{max.ToString(CultureInfo.InvariantCulture)}).");
                }

                return clamped;
            }

            var requestedWidth = GetNumber(context.Input, "width");
            var requestedHeight = GetNumber(context.Input, "height");
            var width = ClampCustom("width", requestedWidth, existingCustom?.Width ?? 960, MinCustomArtboardWidth, MaxArtboardWidth);
            var height = ClampCustom("height", requestedHeight, existingCustom?.Height ?? 680, MinCustomArtboardHeight, MaxArtboardHeight);
            savedWidth = width;
            savedHeight = height;

            var customBoard = new DesignSystemCustomArtboard
            {
                Id = id,
                Page = page,
                Title = title,
                Kind = kind,
                DocId = docId,
                Group = group,
                Markdown = markdown,
                Width = width,
                Height = height,
                Mode = GetString(context.Input, "mode") ?? existingCustom?.Mode,
            };

            if (existingIdx >= 0) nextBoards[existingIdx] = customBoard;
            else nextBoards.Add(customBoard);

            var nextPages = new List<DesignSystemBoardPage>(cfg.CustomPages);
            if (!BuiltInPageIds.Contains(page) && !nextPages.Any(p => string.Equals(p.Id, page, StringComparison.Ordinal)))
                nextPages.Add(new(page, DesignSystemCompiler.PrettifySlug(page)));

            changed.Add(DesignSystemCompiler.SavePagesConfig(context.Folder, cfg with { CustomPages = nextPages, CustomArtboards = nextBoards }));

            // When updating an existing custom artboard with explicit width/height, apply those dimensions to
            // generated/board.json before Compile so Compile preserves them instead of reverting to prior layout sizes.
            if (existingIdx >= 0 && (requestedWidth.HasValue || requestedHeight.HasValue)
                && DesignSystemCompiler.TryLoadExistingBoard(context.Folder) is { } existingBoard
                && existingBoard.Artboards.Any(b => string.Equals(b.Id, id, StringComparison.Ordinal)))
            {
                var updatedExisting = DesignSystemCompiler.SyncSectionLabels(existingBoard with
                {
                    Artboards = [.. existingBoard.Artboards.Select(b => string.Equals(b.Id, id, StringComparison.Ordinal)
                        ? b with
                        {
                            Width = requestedWidth.HasValue ? width : b.Width,
                            Height = requestedHeight.HasValue ? height : b.Height,
                        }
                        : b)],
                });
                DesignSystemCompiler.UpdateBoardLayoutOnly(context.Folder, updatedExisting);
            }
        }

        var compiled = DesignSystemCompiler.Compile(context.Folder, context.Manifest.Card?.Title ?? "Design System", GetBool(context.Input, "force"));
        var compiledArtboard = compiled.Board.Artboards.FirstOrDefault(b => string.Equals(b.Id, id, StringComparison.Ordinal));
        var upsertOutput = new JsonObject { ["id"] = id, ["title"] = title };
        if (compiledArtboard is not null)
        {
            upsertOutput["width"] = compiledArtboard.Width;
            upsertOutput["height"] = compiledArtboard.Height;
        }
        else
        {
            if (savedWidth is { } sw) upsertOutput["width"] = sw;
            if (savedHeight is { } sh) upsertOutput["height"] = sh;
        }
        if (clampedFields.Count > 0)
        {
            upsertOutput["clamped"] = clampedFields;
            upsertOutput["warnings"] = warnings;
        }

        return new(new ArtifactOperationResult
        {
            Changed = [.. changed, .. compiled.WrittenFiles],
            Output = ToElement(upsertOutput),
        });
    }

    private static ValueTask<ArtifactOperationResult> DeleteArtboardAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var id = RequireString(context.Input, "id").Trim().ToLowerInvariant();
        var cfg = DesignSystemCompiler.LoadPagesConfig(context.Folder);
        var nextBoards = cfg.CustomArtboards.Where(a => !string.Equals(a.Id, id, StringComparison.Ordinal)).ToList();
        var nextHidden = new List<string>(cfg.HiddenBuiltInArtboards);
        var removed = nextBoards.Count != cfg.CustomArtboards.Count;

        if (!removed && (BuiltInArtboardIds.Contains(id) || id.StartsWith("doc-", StringComparison.Ordinal)))
        {
            if (!nextHidden.Contains(id, StringComparer.Ordinal)) nextHidden.Add(id);
            removed = true;
        }

        if (!removed)
            throw new ArtifactOperationException("board.notFound", $"Artboard `{id}` was not found.");

        var cfgRel = DesignSystemCompiler.SavePagesConfig(context.Folder, cfg with { CustomArtboards = nextBoards, HiddenBuiltInArtboards = nextHidden });
        var compiled = DesignSystemCompiler.Compile(context.Folder, context.Manifest.Card?.Title ?? "Design System", GetBool(context.Input, "force"));
        return new(new ArtifactOperationResult
        {
            Changed = [cfgRel, .. compiled.WrittenFiles],
            Output = ToElement(new JsonObject { ["id"] = id, ["deleted"] = true }),
        });
    }

    private static string Slugify(string raw, string fallback)
    {
        var sb = new StringBuilder();
        var prevDash = false;
        foreach (var ch in raw.Trim().ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
            {
                sb.Append(ch);
                prevDash = false;
            }
            else if (!prevDash && sb.Length > 0)
            {
                sb.Append('-');
                prevDash = true;
            }
            if (sb.Length >= 48) break;
        }
        var slug = sb.ToString().Trim('-');
        return ArtifactName.IsValid(slug) ? slug : fallback;
    }

    internal static string EmitTailwindV4Theme(DesignSystemResolvedModel model, string mode)
    {
        var tokens = model.ByMode.TryGetValue(mode, out var d) ? d : model.ByMode[model.DefaultMode];
        var sb = new StringBuilder();
        sb.Append("@theme inline {\n");
        foreach (var tok in tokens.Values.OrderBy(static t => t.Path, StringComparer.Ordinal))
        {
            var twName = tok.Type switch
            {
                "color" when tok.Path.StartsWith("color.", StringComparison.Ordinal) => $"--color-{tok.Path["color.".Length..]}",
                "dimension" when tok.Path.StartsWith("space.", StringComparison.Ordinal) => $"--spacing-{tok.Path["space.".Length..]}",
                "dimension" when tok.Path.StartsWith("radius.", StringComparison.Ordinal) => $"--radius-{tok.Path["radius.".Length..]}",
                "fontFamily" when tok.Path.StartsWith("font.", StringComparison.Ordinal) => $"--font-{tok.Path["font.".Length..]}",
                "shadow" when tok.Path.StartsWith("shadow.", StringComparison.Ordinal) => $"--shadow-{tok.Path["shadow.".Length..]}",
                _ => null,
            };
            if (twName is not null)
                sb.Append("  ").Append(twName).Append(": var(").Append(tok.CssVariable).Append(");\n");
        }

        sb.Append("}\n");
        return sb.ToString();
    }

    internal static string EmitShadcnThemeJson(string title, DesignSystemResolvedModel model)
    {
        JsonObject MapMode(string modeName)
        {
            var dict = model.ByMode.TryGetValue(modeName, out var m) ? m : model.ByMode[model.DefaultMode];
            string Val(string path, string fallback) => dict.TryGetValue(path, out var t) ? t.CssValue : fallback;
            return new JsonObject
            {
                ["background"] = Val("color.surface", "#ffffff"),
                ["foreground"] = Val("color.ink", "#111111"),
                ["card"] = Val("color.surface-elevated", "#ffffff"),
                ["card-foreground"] = Val("color.ink", "#111111"),
                ["primary"] = Val("color.accent", "#2563c9"),
                ["primary-foreground"] = Val("color.on-accent", "#ffffff"),
                ["secondary"] = Val("color.surface-subtle", "#f1f5f9"),
                ["secondary-foreground"] = Val("color.ink", "#111111"),
                ["muted"] = Val("color.surface-subtle", "#f1f5f9"),
                ["muted-foreground"] = Val("color.ink-muted", "#64748b"),
                ["destructive"] = Val("color.danger", "#c62828"),
                ["destructive-foreground"] = Val("color.on-danger", "#ffffff"),
                ["border"] = Val("color.border", "#e2e8f0"),
                ["input"] = Val("color.border-strong", "#94a3b8"),
                ["ring"] = Val("color.accent", "#2563c9"),
                ["radius"] = Val("radius.md", "6px"),
            };
        }

        var root = new JsonObject
        {
            ["name"] = title,
            ["cssVars"] = new JsonObject
            {
                ["light"] = MapMode(model.DefaultMode),
                ["dark"] = MapMode(model.ByMode.ContainsKey("dark") ? "dark" : model.DefaultMode),
            },
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    private static string RequireString(JsonElement? element, string name)
        => GetString(element, name) ?? throw new ArgumentException($"`{name}` is required.");

    private static string? GetString(JsonElement? element, string name)
        => element is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static double? GetNumber(JsonElement? element, string name)
        => element is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number ? prop.GetDouble() : null;

    private static bool GetBool(JsonElement? element, string name)
        => element is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.True;

    private static string[] GetStringArray(JsonElement? element, string name)
    {
        if (element is not { ValueKind: JsonValueKind.Object } obj || !obj.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Array)
            return [];
        return [.. prop.EnumerateArray().Where(static e => e.ValueKind == JsonValueKind.String).Select(static e => e.GetString()!).Where(static s => !string.IsNullOrWhiteSpace(s))];
    }

    private static JsonElement ToElement(JsonNode node)
    {
        using var doc = JsonDocument.Parse(node.ToJsonString());
        return doc.RootElement.Clone();
    }

    private static string Capitalize(string text)
        => string.IsNullOrEmpty(text) ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
