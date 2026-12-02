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
        CreateInputSchema = """{"type":"object","properties":{"preset":{"type":"string","enum":["swiss-editorial","technical-dark","warm-paper","high-contrast-mono","executive-deck","clean-product"],"description":"Built-in neutral starter archetype (default: swiss-editorial)."},"designMd":{"type":"string","description":"Optional DESIGN.md content (YAML front matter and/or prose) to import as initial tokens and guidelines."}},"additionalProperties":false}""",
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
            Description = "Renders a text export preview (css, tailwind, dtcg, design-md, shadcn) with an explicit conversion loss report.",
            ReadOnly = true,
            InputSchema = """{"type":"object","properties":{"format":{"type":"string","enum":["css","tailwind","dtcg","design-md","shadcn"]},"mode":{"type":"string"}},"required":["format"],"additionalProperties":false}""",
            Handler = ExportFormatPreviewAsync,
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
            Description = "Deterministically recompiles generated/tokens.css, generated/slides.css, generated/board.json, artboards, index.html, and generated/build.json. Refuses to clobber manually edited generated files unless force is true.",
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
        var preset = DesignSystemPresets.Find(presetId);
        var imported = !string.IsNullOrWhiteSpace(designMd) ? DesignSystemMarkdown.ParseImport(designMd) : null;
        var title = context.Manifest.Card?.Title ?? imported?.Title ?? preset.DisplayName;

        DesignSystemPresets.Scaffold(context.Folder, title, preset, imported);
        DesignSystemCompiler.Compile(context.Folder, title, force: true);

        var card = (context.Manifest.Card ?? new ArtifactCard()) with
        {
            Title = title,
            Color = context.Manifest.Card?.Color ?? preset.AccentHex,
        };
        return new(context.Manifest with { Entry = "index.html", Card = card });
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ArtifactProblem>> ValidateAsync(ArtifactTypeContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var problems = new List<ArtifactProblem>();
        var model = DesignSystemTokens.LoadAndResolve(context.Folder);
        foreach (var diag in model.Diagnostics.Where(static d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase)))
        {
            problems.Add(new(diag.Code, diag.Message, diag.Path));
        }

        if (!File.Exists(Path.Combine(context.Folder, DesignSystemMarkdown.FileName)))
            problems.Add(new("ds.guidelines.missing", "`DESIGN.md` is missing at the root of the design system artifact.", DesignSystemMarkdown.FileName));

        if (!File.Exists(Path.Combine(context.Folder, "generated", "tokens.css")))
            problems.Add(new("ds.generated.missing", "`generated/tokens.css` is missing. Run `alta artifact op <ref> sync` to compile it.", "generated/tokens.css"));

        return new(problems);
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
            files.Add(new("slides.css", Utf8.GetBytes(DesignSystemCompiler.EmitSlidesCss(model, deck, slotKey: context.Slot))));
            var deckJson = JsonSerializer.Serialize(deck, DesignSystemJsonContext.Default.DesignSystemDeckPatterns) + "\n";
            files.Add(new("deck.json", Utf8.GetBytes(deckJson)));
        }

        // 5. Allowlisted redistributable data/media assets under `assets/` (never internal-only fonts or active HTML/JS!)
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

    private static JsonObject BuildArtboardInspectSection(DesignSystemArtboard artboard)
    {
        var fields = new JsonArray
        {
            new JsonObject
            {
                ["id"] = "width", ["label"] = "Width", ["kind"] = "number", ["unit"] = "px", ["min"] = 320, ["max"] = 3840, ["step"] = 8,
                ["authored"] = new JsonObject { ["kind"] = "literal", ["value"] = artboard.Width },
                ["operation"] = "resize-artboard", ["artboardId"] = artboard.Id,
            },
            new JsonObject
            {
                ["id"] = "height", ["label"] = "Height", ["kind"] = "number", ["unit"] = "px", ["min"] = 240, ["max"] = 3840, ["step"] = 8,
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
        var model = DesignSystemTokens.LoadAndResolve(context.Folder);
        var assets = DesignSystemCompiler.LoadAssetCatalog(context.Folder);
        var deck = DesignSystemCompiler.LoadDeckPatterns(context.Folder);
        var components = DesignSystemCompiler.LoadComponents(context.Folder);
        var decisions = DesignSystemCompiler.LoadDecisions(context.Folder);
        var board = DesignSystemCompiler.TryLoadExistingBoard(context.Folder);
        var audit = DesignSystemAuditor.Audit(model, assets, context.Folder);
        var drift = DesignSystemCompiler.CheckDrift(context.Folder);
        var mdPath = Path.Combine(context.Folder, DesignSystemMarkdown.FileName);
        var prose = File.Exists(mdPath) ? DesignSystemMarkdown.StripFrontMatter(File.ReadAllText(mdPath, Utf8)) : string.Empty;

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

        var root = new JsonObject
        {
            ["title"] = context.Manifest.Card?.Title ?? "Design System",
            ["defaultMode"] = model.DefaultMode,
            ["modes"] = new JsonArray([.. model.Modes.Select(static m => JsonValue.Create(m))]),
            ["tokensByMode"] = byModeObj,
            ["audit"] = JsonNode.Parse(JsonSerializer.Serialize(audit, DesignSystemJsonContext.Default.DesignSystemAuditReport)),
            ["drift"] = JsonNode.Parse(JsonSerializer.Serialize(drift, DesignSystemJsonContext.Default.DesignSystemDriftReport)),
            ["deck"] = JsonNode.Parse(JsonSerializer.Serialize(deck, DesignSystemJsonContext.Default.DesignSystemDeckPatterns)),
            ["assets"] = JsonNode.Parse(JsonSerializer.Serialize(assets, DesignSystemJsonContext.Default.DesignSystemAssetCatalog)),
            ["decisions"] = JsonNode.Parse(JsonSerializer.Serialize(decisions, DesignSystemJsonContext.Default.DesignSystemReviewDecisionSet)),
            ["board"] = board is null ? null : JsonNode.Parse(JsonSerializer.Serialize(board, DesignSystemJsonContext.Default.DesignSystemBoardManifest)),
            ["components"] = new JsonArray([.. components.Select(static c => JsonNode.Parse(JsonSerializer.Serialize(c, DesignSystemJsonContext.Default.DesignSystemComponentRecipe)))]),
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
                content = EmitTailwindV4Theme(model, mode);
                if (model.Modes.Count > 1) losses.Add("Tailwind @theme snippet shows the active mode; pair with tokens.css for multi-mode switching.");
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
        return new(new ArtifactOperationResult
        {
            Changed = compiled.WrittenFiles,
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

        var updatedBoard = board with
        {
            Artboards = [.. board.Artboards.Select(b => string.Equals(b.Id, id, StringComparison.Ordinal) ? b with { X = Math.Round(x, 1), Y = Math.Round(y, 1) } : b)],
        };
        var written = DesignSystemCompiler.UpdateBoardLayoutOnly(context.Folder, updatedBoard);
        return new(new ArtifactOperationResult
        {
            Changed = written,
            Undo = new("move-artboard", ToElement(new JsonObject { ["id"] = id, ["x"] = prev.X, ["y"] = prev.Y }), $"Move artboard {prev.Title}"),
        });
    }

    private static ValueTask<ArtifactOperationResult> ResizeArtboardAsync(ArtifactOperationContext context, CancellationToken cancellationToken)
    {
        var id = RequireString(context.Input, "id");
        var board = DesignSystemCompiler.TryLoadExistingBoard(context.Folder)
            ?? throw new ArtifactOperationException("board.missing", "generated/board.json does not exist.");
        var prev = board.Artboards.FirstOrDefault(b => string.Equals(b.Id, id, StringComparison.Ordinal))
            ?? throw new ArtifactOperationException("board.notFound", $"Artboard `{id}` was not found.");

        var next = prev with
        {
            Width = GetNumber(context.Input, "width") is { } w ? Math.Clamp(Math.Round(w, 1), 240, 4096) : prev.Width,
            Height = GetNumber(context.Input, "height") is { } h ? Math.Clamp(Math.Round(h, 1), 200, 4096) : prev.Height,
            Sizing = GetString(context.Input, "sizing") ?? prev.Sizing,
            Radius = GetNumber(context.Input, "radius") is { } r ? Math.Clamp(Math.Round(r, 1), 0, 64) : prev.Radius,
            Mode = GetString(context.Input, "mode") ?? prev.Mode,
        };
        var updatedBoard = board with
        {
            Artboards = [.. board.Artboards.Select(b => string.Equals(b.Id, id, StringComparison.Ordinal) ? next : b)],
        };
        var written = DesignSystemCompiler.UpdateBoardLayoutOnly(context.Folder, updatedBoard);
        return new(new ArtifactOperationResult
        {
            Changed = written,
            Undo = new("resize-artboard", ToElement(new JsonObject { ["id"] = id, ["width"] = prev.Width, ["height"] = prev.Height, ["sizing"] = prev.Sizing, ["radius"] = prev.Radius }), $"Resize artboard {prev.Title}"),
        });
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
