using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Artifacts;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.DesignSystem;

/// <summary>
/// Built-in typed exporters for <c>design-system</c> artifacts:
/// <c>dtcg</c>, <c>css-tailwind</c>, <c>design-md</c>, <c>figma-variables</c>, <c>tokens-studio</c>, and <c>shadcn-theme</c>.
/// Each exporter emits deterministic bytes, respects <c>assets/catalog.json</c> redistribution rights, and returns explicit
/// <see cref="ArtifactProblem"/> loss reports.
/// </summary>
public static class DesignSystemExporters
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    /// <summary>Gets all 6 built-in <c>design-system</c> exporter contributions.</summary>
    public static IReadOnlyList<ArtifactExporterContribution> All { get; } =
    [
        new()
        {
            Id = "dtcg",
            DisplayName = "W3C DTCG 2025.10 Token Bundle",
            Description = "Exports source-preserving W3C DTCG tokens/*.tokens.json and tokens/theme.resolver.json (plus redistributable assets when requested).",
            FileExtension = ".dtcg.zip",
            MediaType = "application/zip",
            Types = [DesignSystemArtifactType.TypeId],
            OptionsSchema = """{"type":"object","properties":{"flattened":{"type":"boolean"},"mode":{"type":"string"},"includeAssets":{"type":"boolean"}},"additionalProperties":false}""",
            Handler = new DtcgBundleExporter(),
        },
        new()
        {
            Id = "css-tailwind",
            DisplayName = "CSS Variables + Tailwind CSS v4",
            Description = "Exports scoped CSS custom properties (tokens.css) alongside a Tailwind CSS v4 @theme inline block; omits editorial prose and component recipes.",
            FileExtension = ".css",
            MediaType = "text/css",
            Types = [DesignSystemArtifactType.TypeId],
            OptionsSchema = """{"type":"object","properties":{"mode":{"type":"string"}},"additionalProperties":false}""",
            Handler = new CssTailwindExporter(),
        },
        new()
        {
            Id = "design-md",
            DisplayName = "Standalone DESIGN.md Brief",
            Description = "Exports a standalone DESIGN.md specification with YAML front matter for one selected mode and full editorial guidelines; omits secondary modes and component recipes.",
            FileExtension = ".md",
            MediaType = "text/markdown",
            Types = [DesignSystemArtifactType.TypeId],
            OptionsSchema = """{"type":"object","properties":{"mode":{"type":"string"}},"additionalProperties":false}""",
            Handler = new DesignMdExporter(),
        },
        new()
        {
            Id = "figma-variables",
            DisplayName = "Figma Variables JSON",
            Description = "Exports per-collection and per-mode Figma Variables JSON with rem-to-px conversion; flattens font fallback stacks and omits composite styles and prose.",
            FileExtension = ".figma-variables.json",
            MediaType = "application/json",
            Types = [DesignSystemArtifactType.TypeId],
            OptionsSchema = """{"type":"object","properties":{"remBasePx":{"type":"number","minimum":8,"maximum":32}},"additionalProperties":false}""",
            Handler = new FigmaVariablesExporter(),
        },
        new()
        {
            Id = "tokens-studio",
            DisplayName = "Tokens Studio Multi-Set JSON",
            Description = "Exports multi-set Tokens Studio JSON dialect with $themes and $metadata.tokenSetOrder; converts JSON Pointer refs and omits prose and assets.",
            FileExtension = ".tokens-studio.json",
            MediaType = "application/json",
            Types = [DesignSystemArtifactType.TypeId],
            Handler = new TokensStudioExporter(),
        },
        new()
        {
            Id = "shadcn-theme",
            DisplayName = "shadcn Theme JSON (Theme Only)",
            Description = "Exports a theme-only registry:theme JSON with light/dark cssVars; emits no executable component code and lists unmapped custom roles.",
            FileExtension = ".shadcn-theme.json",
            MediaType = "application/json",
            Types = [DesignSystemArtifactType.TypeId],
            Handler = new ShadcnThemeExporter(),
        },
    ];

    private static string? GetOptionString(JsonElement? options, string name)
        => options is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static bool GetOptionBool(JsonElement? options, string name)
        => options is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.True;

    private static double? GetOptionNumber(JsonElement? options, string name)
        => options is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d) ? d : null;

    private static void ReportAssetRightsLosses(DesignSystemAssetCatalog assets, List<ArtifactProblem> losses)
    {
        foreach (var asset in assets.Assets.OrderBy(static a => a.Path, StringComparer.Ordinal))
        {
            if (!string.Equals(asset.Rights, "redistributable", StringComparison.OrdinalIgnoreCase))
            {
                losses.Add(new("ds.export.assetOmitted",
                    $"Asset `{asset.Path}` has rights `{asset.Rights}` and was omitted from the export; fallback stacks apply.",
                    asset.Path));
            }
        }
    }

    private sealed class DtcgBundleExporter : IArtifactExporter
    {
        public bool CanExport(ArtifactTypeContext context) => string.Equals(context.Manifest.Type, DesignSystemArtifactType.TypeId, StringComparison.Ordinal);

        public async ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken)
        {
            var losses = new List<ArtifactProblem>();
            var model = DesignSystemTokens.LoadAndResolve(context.Folder);
            var assets = DesignSystemCompiler.LoadAssetCatalog(context.Folder);
            var flattened = GetOptionBool(context.Options, "flattened");
            var includeAssets = GetOptionBool(context.Options, "includeAssets");
            var fixedTime = new DateTimeOffset(2025, 10, 1, 0, 0, 0, TimeSpan.Zero);

            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                if (flattened)
                {
                    var mode = GetOptionString(context.Options, "mode") ?? model.DefaultMode;
                    if (!model.ByMode.TryGetValue(mode, out var tokens))
                    {
                        mode = model.DefaultMode;
                        tokens = model.ByMode[mode];
                    }

                    var nestedRoot = new JsonObject();
                    foreach (var tok in tokens.Values.OrderBy(static t => t.Path, StringComparer.Ordinal))
                    {
                        InsertNestedDtcgToken(nestedRoot, tok.Path.Split('.'), tok);
                    }

                    var safeMode = ArtifactName.IsValid(mode) ? mode : "flattened";
                    var entry = zip.CreateEntry($"tokens.{safeMode}.tokens.json", CompressionLevel.Optimal);
                    entry.LastWriteTime = fixedTime;
                    await using var s = entry.Open();
                    await s.WriteAsync(Utf8.GetBytes(nestedRoot.ToJsonString(PrettyJson) + "\n"), cancellationToken).ConfigureAwait(false);

                    if (model.Modes.Count > 1)
                    {
                        losses.Add(new("ds.export.modesDropped",
                            $"Flattened DTCG export kept mode `{mode}` only; {model.Modes.Count - 1} other mode axis/axes ({string.Join(", ", model.Modes.Where(m => m != mode))}) were omitted.",
                            "tokens/theme.resolver.json"));
                    }
                }
                else
                {
                    // Source-preserving lossless bundle of all files under tokens/
                    var tokensDir = ArtifactPath.Combine(context.Folder, "tokens");
                    if (Directory.Exists(tokensDir))
                    {
                        foreach (var full in Directory.GetFiles(tokensDir, "*.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                        {
                            var info = new FileInfo(full);
                            if (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            var rel = Path.GetRelativePath(context.Folder, full).Replace('\\', '/');
                            if (!ArtifactPath.IsSafe(rel)) continue;
                            var entry = zip.CreateEntry(rel, CompressionLevel.Optimal);
                            entry.LastWriteTime = fixedTime;
                            await using var s = entry.Open();
                            await s.WriteAsync(await File.ReadAllBytesAsync(full, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                        }
                    }
                }

                if (includeAssets)
                {
                    foreach (var asset in assets.Assets.OrderBy(static a => a.Path, StringComparer.Ordinal))
                    {
                        if (!ArtifactPath.IsSafe(asset.Path) || !ArtifactPath.IsUnder(asset.Path, "assets")) continue;
                        if (!string.Equals(asset.Rights, "redistributable", StringComparison.OrdinalIgnoreCase))
                        {
                            losses.Add(new("ds.export.assetOmitted",
                                $"Asset `{asset.Path}` has rights `{asset.Rights}` and was excluded from the bundle.",
                                asset.Path));
                            continue;
                        }

                        var full = ArtifactPath.Combine(context.Folder, asset.Path);
                        var info = new FileInfo(full);
                        if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        var entry = zip.CreateEntry(asset.Path, CompressionLevel.Optimal);
                        entry.LastWriteTime = fixedTime;
                        await using var s = entry.Open();
                        await s.WriteAsync(await File.ReadAllBytesAsync(full, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    ReportAssetRightsLosses(assets, losses);
                }
            }

            return losses;
        }
    }

    private sealed class CssTailwindExporter : IArtifactExporter
    {
        public bool CanExport(ArtifactTypeContext context) => string.Equals(context.Manifest.Type, DesignSystemArtifactType.TypeId, StringComparison.Ordinal);

        public async ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken)
        {
            var losses = new List<ArtifactProblem>();
            var model = DesignSystemTokens.LoadAndResolve(context.Folder);
            var assets = DesignSystemCompiler.LoadAssetCatalog(context.Folder);
            var mode = GetOptionString(context.Options, "mode") ?? model.DefaultMode;
            if (!model.ByMode.ContainsKey(mode)) mode = model.DefaultMode;

            var css = DesignSystemCompiler.EmitTokensCss(model, assets, slotKey: null, assetUrlPrefix: "", redistributableFontsOnly: true);
            var tailwind = DesignSystemArtifactType.EmitTailwindV4Theme(model, mode);
            var combined = $"{css}\n/* Tailwind CSS v4 @theme inline ({mode} mode) */\n{tailwind}";

            await output.WriteAsync(Utf8.GetBytes(combined), cancellationToken).ConfigureAwait(false);

            ReportAssetRightsLosses(assets, losses);
            var oklchCount = model.ByMode[mode].Values.Count(static t => t.Type == "color" && t.CssValue.Contains("oklch(", StringComparison.OrdinalIgnoreCase));
            if (oklchCount > 0)
            {
                losses.Add(new("ds.export.wideGamut",
                    $"{oklchCount} wide-gamut OKLCH color token(s) were emitted directly; legacy sRGB-only browsers may need fallback conversion.",
                    "tokens/base.tokens.json"));
            }

            losses.Add(new("ds.export.proseOmitted",
                "Editorial guidelines (DESIGN.md), component recipes, and presentation deck patterns are not representable in CSS and were omitted.",
                DesignSystemMarkdown.FileName));
            return losses;
        }
    }

    private sealed class DesignMdExporter : IArtifactExporter
    {
        public bool CanExport(ArtifactTypeContext context) => string.Equals(context.Manifest.Type, DesignSystemArtifactType.TypeId, StringComparison.Ordinal);

        public async ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken)
        {
            var losses = new List<ArtifactProblem>();
            var model = DesignSystemTokens.LoadAndResolve(context.Folder);
            var assets = DesignSystemCompiler.LoadAssetCatalog(context.Folder);
            var mode = GetOptionString(context.Options, "mode") ?? model.DefaultMode;
            if (!model.ByMode.ContainsKey(mode)) mode = model.DefaultMode;

            var mdPath = ArtifactPath.Combine(context.Folder, DesignSystemMarkdown.FileName);
            var existing = File.Exists(mdPath) && new FileInfo(mdPath).LinkTarget is null
                ? await File.ReadAllTextAsync(mdPath, Utf8, cancellationToken).ConfigureAwait(false)
                : $"# {context.Manifest.Card?.Title ?? "Design System"}\n";

            var selectedModel = new DesignSystemResolvedModel
            {
                DefaultMode = mode,
                Modes = [mode],
                ByMode = new Dictionary<string, IReadOnlyDictionary<string, ResolvedDesignToken>>(StringComparer.Ordinal) { [mode] = model.ByMode[mode] },
                Diagnostics = model.Diagnostics,
            };
            var rendered = DesignSystemMarkdown.SyncFrontMatter(context.Manifest.Card?.Title ?? "Design System", selectedModel, existing);
            await output.WriteAsync(Utf8.GetBytes(rendered), cancellationToken).ConfigureAwait(false);

            if (model.Modes.Count > 1)
            {
                losses.Add(new("ds.export.modesDropped",
                    $"DESIGN.md front matter represents mode `{mode}`; secondary mode(s) ({string.Join(", ", model.Modes.Where(m => m != mode))}) were omitted.",
                    "tokens/theme.resolver.json"));
            }

            losses.Add(new("ds.export.compositesOmitted",
                "Component slot recipes (components/*.json) and structured deck patterns (patterns/deck.json) were not embedded in DESIGN.md.",
                "components/"));
            ReportAssetRightsLosses(assets, losses);
            return losses;
        }
    }

    private sealed class FigmaVariablesExporter : IArtifactExporter
    {
        public bool CanExport(ArtifactTypeContext context) => string.Equals(context.Manifest.Type, DesignSystemArtifactType.TypeId, StringComparison.Ordinal);

        public async ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken)
        {
            var losses = new List<ArtifactProblem>();
            var model = DesignSystemTokens.LoadAndResolve(context.Folder);
            var assets = DesignSystemCompiler.LoadAssetCatalog(context.Folder);
            var remBasePx = GetOptionNumber(context.Options, "remBasePx") ?? 16.0;
            var remConversions = 0;
            var unparseableFloats = new List<string>();
            var skippedComposites = new List<string>();
            var fallbackListsLost = 0;

            var collections = new Dictionary<string, JsonArray>(StringComparer.Ordinal)
            {
                ["Color"] = [],
                ["Spacing & Radius"] = [],
                ["Typography & Strings"] = [],
            };

            var defaultTokens = model.ByMode[model.DefaultMode];
            var exportedIdsByPath = defaultTokens.Values
                .Where(static t => t.Type is not ("typography" or "shadow" or "border" or "cubicBezier"))
                .ToDictionary(static t => t.Path, static t => t.Id, StringComparer.Ordinal);

            foreach (var tok in defaultTokens.Values.OrderBy(static t => t.Path, StringComparer.Ordinal))
            {
                if (tok.Type is "typography" or "shadow" or "border" or "cubicBezier")
                {
                    skippedComposites.Add(tok.Path);
                    continue;
                }

                string figmaType;
                string collectionName;
                if (tok.Type == "color") { figmaType = "COLOR"; collectionName = "Color"; }
                else if (tok.Type is "dimension" or "number" or "fontWeight" or "duration") { figmaType = "FLOAT"; collectionName = "Spacing & Radius"; }
                else { figmaType = "STRING"; collectionName = "Typography & Strings"; }

                var valuesByMode = new JsonObject();
                foreach (var mode in model.Modes)
                {
                    if (!model.ByMode[mode].TryGetValue(tok.Path, out var mTok)) continue;
                    // Preserve Figma variable aliases when the target token is exported as a variable.
                    if (mTok.IsAlias && mTok.AliasTarget is { } aliasTarget && exportedIdsByPath.TryGetValue(aliasTarget, out var targetId))
                    {
                        valuesByMode[mode] = new JsonObject
                        {
                            ["type"] = "VARIABLE_ALIAS",
                            ["id"] = targetId,
                        };
                        continue;
                    }

                    if (figmaType == "COLOR")
                    {
                        if (DesignSystemAuditor.TryParseColor(mTok.CssValue, out var rgba))
                        {
                            valuesByMode[mode] = new JsonObject
                            {
                                ["r"] = Math.Round(rgba.R, 4),
                                ["g"] = Math.Round(rgba.G, 4),
                                ["b"] = Math.Round(rgba.B, 4),
                                ["a"] = Math.Round(rgba.A, 4),
                            };
                        }
                        else
                        {
                            valuesByMode[mode] = mTok.CssValue;
                        }
                    }
                    else if (figmaType == "FLOAT")
                    {
                        var num = tok.Type == "duration"
                            ? TryConvertDurationToMs(mTok.CssValue)
                            : TryConvertToPx(mTok.CssValue, remBasePx, ref remConversions);
                        if (num is { } parsedNum)
                        {
                            valuesByMode[mode] = parsedNum;
                        }
                        else
                        {
                            unparseableFloats.Add($"{tok.Path} ({mode}: `{mTok.CssValue}`)");
                        }
                    }
                    else
                    {
                        var val = mTok.CssValue;
                        if (tok.Type == "fontFamily" && val.Contains(',', StringComparison.Ordinal))
                        {
                            val = val.Split(',')[0].Trim().Trim('\'', '"');
                            fallbackListsLost++;
                        }

                        valuesByMode[mode] = val;
                    }
                }

                if (valuesByMode.Count == 0) continue;

                var variable = new JsonObject
                {
                    ["id"] = tok.Id,
                    ["name"] = tok.Path.Replace('.', '/'),
                    ["resolvedType"] = figmaType,
                    ["description"] = tok.Description ?? string.Empty,
                    ["valuesByMode"] = valuesByMode,
                };
                collections[collectionName].Add(variable);
            }

            if (unparseableFloats.Count > 0)
            {
                losses.Add(new("ds.export.floatUnconverted",
                    $"Skipped {unparseableFloats.Count} non-numeric FLOAT value(s) in Figma Variables export: {string.Join(", ", unparseableFloats.Take(6))}.",
                    "tokens/base.tokens.json"));
            }

            var colsArray = new JsonArray();
            foreach (var (colName, vars) in collections)
            {
                if (vars.Count == 0) continue;
                colsArray.Add(new JsonObject
                {
                    ["name"] = colName,
                    ["modes"] = new JsonArray([.. model.Modes.Select(static m => JsonValue.Create(m))]),
                    ["variables"] = vars,
                });
            }

            var root = new JsonObject
            {
                ["schemaVersion"] = 1,
                ["format"] = "figma-variables",
                ["remBasePx"] = remBasePx,
                ["collections"] = colsArray,
            };

            await output.WriteAsync(Utf8.GetBytes(root.ToJsonString(PrettyJson) + "\n"), cancellationToken).ConfigureAwait(false);

            if (remConversions > 0)
            {
                losses.Add(new("ds.export.remConverted",
                    $"{remConversions} relative `rem` value(s) were converted to `px` using `remBasePx = {remBasePx.ToString(CultureInfo.InvariantCulture)}`.",
                    "tokens/base.tokens.json"));
            }

            if (fallbackListsLost > 0)
            {
                losses.Add(new("ds.export.fontFallbacksLost",
                    $"{fallbackListsLost} font family fallback list(s) were reduced to their primary family name for Figma Variables.",
                    "tokens/base.tokens.json"));
            }

            if (skippedComposites.Count > 0)
            {
                losses.Add(new("ds.export.compositesSkipped",
                    $"{skippedComposites.Count} composite token(s) ({string.Join(", ", skippedComposites.Take(6))}) cannot be represented as scalar Figma Variables and were omitted.",
                    "tokens/base.tokens.json"));
            }

            ReportAssetRightsLosses(assets, losses);
            return losses;
        }

        private static double? TryConvertToPx(string css, double remBasePx, ref int remConversions)
        {
            var s = css.Trim();
            if (s.EndsWith("rem", StringComparison.OrdinalIgnoreCase) && double.TryParse(s[..^3], NumberStyles.Float, CultureInfo.InvariantCulture, out var rem))
            {
                remConversions++;
                return Math.Round(rem * remBasePx, 3);
            }

            if (s.EndsWith("px", StringComparison.OrdinalIgnoreCase) && double.TryParse(s[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var px))
                return Math.Round(px, 3);
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
                return Math.Round(num, 3);
            return null;
        }
    }

    private sealed class TokensStudioExporter : IArtifactExporter
    {
        public bool CanExport(ArtifactTypeContext context) => string.Equals(context.Manifest.Type, DesignSystemArtifactType.TypeId, StringComparison.Ordinal);

        public async ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken)
        {
            var losses = new List<ArtifactProblem>();
            var model = DesignSystemTokens.LoadAndResolve(context.Folder);
            var assets = DesignSystemCompiler.LoadAssetCatalog(context.Folder);

            var root = new JsonObject();
            var setOrder = new JsonArray { "global" };
            var themes = new JsonArray();
            var defaultTokens = model.ByMode[model.DefaultMode];

            // 1. Global base set
            var globalSet = new JsonObject();
            foreach (var tok in defaultTokens.Values.OrderBy(static t => t.Path, StringComparer.Ordinal))
            {
                InsertTokensStudioNode(globalSet, tok.Path.Split('.'), tok);
            }

            root["global"] = globalSet;
            themes.Add(new JsonObject
            {
                ["id"] = model.DefaultMode,
                ["name"] = model.DefaultMode,
                ["selectedTokenSets"] = new JsonObject { ["global"] = "enabled" },
            });

            // 2. Mode override sets (only tokens whose values differ from default mode)
            foreach (var mode in model.Modes.Where(m => m != model.DefaultMode))
            {
                var setName = $"modes/{mode}";
                var modeSet = new JsonObject();
                var count = 0;
                foreach (var tok in model.ByMode[mode].Values.OrderBy(static t => t.Path, StringComparer.Ordinal))
                {
                    if (defaultTokens.TryGetValue(tok.Path, out var baseTok) && string.Equals(baseTok.CssValue, tok.CssValue, StringComparison.Ordinal))
                        continue;
                    InsertTokensStudioNode(modeSet, tok.Path.Split('.'), tok);
                    count++;
                }

                if (count > 0)
                {
                    root[setName] = modeSet;
                    setOrder.Add(setName);
                    themes.Add(new JsonObject
                    {
                        ["id"] = mode,
                        ["name"] = mode,
                        ["selectedTokenSets"] = new JsonObject { ["global"] = "source", [setName] = "enabled" },
                    });
                }
            }

            root["$themes"] = themes;
            root["$metadata"] = new JsonObject { ["tokenSetOrder"] = setOrder };

            await output.WriteAsync(Utf8.GetBytes(root.ToJsonString(PrettyJson) + "\n"), cancellationToken).ConfigureAwait(false);

            losses.Add(new("ds.export.proseOmitted",
                "Editorial guidelines (DESIGN.md), component recipes, and deck patterns are outside the Tokens Studio dialect and were omitted.",
                DesignSystemMarkdown.FileName));
            ReportAssetRightsLosses(assets, losses);
            return losses;
        }

        private static void InsertTokensStudioNode(JsonObject root, string[] segments, ResolvedDesignToken tok)
        {
            var cur = root;
            for (var i = 0; i < segments.Length - 1; i++)
            {
                if (cur[segments[i]] is not JsonObject next)
                {
                    next = new JsonObject();
                    cur[segments[i]] = next;
                }

                cur = next;
            }

            JsonNode? valueNode;
            if (tok.IsAlias && tok.AliasTarget is not null)
            {
                valueNode = JsonValue.Create("{" + tok.AliasTarget + "}");
            }
            else if (tok.ResolvedValue.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                // Preserve structured Tokens Studio composite objects (typography, shadow, border, cubicBezier).
                valueNode = JsonNode.Parse(tok.ResolvedValue.GetRawText());
            }
            else
            {
                valueNode = JsonValue.Create(tok.CssValue);
            }

            var leaf = new JsonObject
            {
                ["value"] = valueNode,
                ["type"] = tok.Type,
            };
            if (!string.IsNullOrWhiteSpace(tok.Description)) leaf["description"] = tok.Description;
            cur[segments[^1]] = leaf;
        }
    }

    private sealed class ShadcnThemeExporter : IArtifactExporter
    {
        private static readonly (string CodeAltaPath, string ShadcnKey)[] ColorMap =
        [
            ("color.surface", "background"),
            ("color.ink", "foreground"),
            ("color.surface-alt", "card"),
            ("color.ink", "card-foreground"),
            ("color.surface", "popover"),
            ("color.ink", "popover-foreground"),
            ("color.accent", "primary"),
            ("color.on-accent", "primary-foreground"),
            ("color.secondary", "secondary"),
            ("color.ink", "secondary-foreground"),
            ("color.surface-alt", "muted"),
            ("color.ink-muted", "muted-foreground"),
            ("color.accent-subtle", "accent"),
            ("color.ink", "accent-foreground"),
            ("color.danger", "destructive"),
            ("color.border", "border"),
            ("color.border", "input"),
            ("color.accent", "ring"),
        ];

        public bool CanExport(ArtifactTypeContext context) => string.Equals(context.Manifest.Type, DesignSystemArtifactType.TypeId, StringComparison.Ordinal);

        public async ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken)
        {
            var losses = new List<ArtifactProblem>();
            var model = DesignSystemTokens.LoadAndResolve(context.Folder);
            var assets = DesignSystemCompiler.LoadAssetCatalog(context.Folder);

            var mappedPaths = new HashSet<string>(ColorMap.Select(static p => p.CodeAltaPath), StringComparer.Ordinal) { "radius.md", "font.sans", "font.mono" };
            var themeVars = new JsonObject();
            var defaultTokens = model.ByMode[model.DefaultMode];
            if (defaultTokens.TryGetValue("radius.md", out var rad)) themeVars["radius"] = rad.CssValue;
            if (defaultTokens.TryGetValue("font.sans", out var sans)) themeVars["font-sans"] = sans.CssValue;
            if (defaultTokens.TryGetValue("font.mono", out var mono)) themeVars["font-mono"] = mono.CssValue;

            JsonObject MapMode(string modeName)
            {
                var obj = new JsonObject();
                var dict = model.ByMode.TryGetValue(modeName, out var found) ? found : defaultTokens;
                foreach (var (caPath, shKey) in ColorMap)
                {
                    if (dict.TryGetValue(caPath, out var tok))
                        obj[shKey] = tok.CssValue;
                }

                return obj;
            }

            var slug = new string((context.Manifest.Card?.Title ?? "design-system").ToLowerInvariant()
                .Select(static ch => char.IsAsciiLetterOrDigit(ch) ? ch : '-').ToArray()).Trim('-');
            if (string.IsNullOrEmpty(slug)) slug = "design-system";

            var root = new JsonObject
            {
                ["$schema"] = "https://ui.shadcn.com/schema/registry-item.json",
                ["name"] = slug,
                ["type"] = "registry:theme",
                ["cssVars"] = new JsonObject
                {
                    ["theme"] = themeVars,
                    ["light"] = MapMode(model.ByMode.ContainsKey("light") ? "light" : model.DefaultMode),
                    ["dark"] = MapMode(model.ByMode.ContainsKey("dark") ? "dark" : model.DefaultMode),
                },
            };

            await output.WriteAsync(Utf8.GetBytes(root.ToJsonString(PrettyJson) + "\n"), cancellationToken).ConfigureAwait(false);

            var unmapped = defaultTokens.Keys.Where(k => !mappedPaths.Contains(k)).Order(StringComparer.Ordinal).ToArray();
            if (unmapped.Length > 0)
            {
                losses.Add(new("ds.export.unmappedRoles",
                    $"{unmapped.Length} custom token(s) ({string.Join(", ", unmapped.Take(8))}{(unmapped.Length > 8 ? ", …" : "")}) have no standard shadcn cssVar mapping and were omitted.",
                    "tokens/base.tokens.json"));
            }

            losses.Add(new("ds.export.themeOnly",
                "shadcn export is theme-only (`registry:theme`): executable component files, Shadow-DOM recipes, and editorial prose were omitted by design.",
                "components/"));
            ReportAssetRightsLosses(assets, losses);
            return losses;
        }
    }

    private static void InsertNestedDtcgToken(JsonObject root, string[] segments, ResolvedDesignToken tok)
    {
        var cur = root;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (cur[segments[i]] is not JsonObject next)
            {
                next = new JsonObject();
                cur[segments[i]] = next;
            }

            cur = next;
        }

        cur[segments[^1]] = new JsonObject
        {
            ["$type"] = tok.Type,
            ["$value"] = JsonNode.Parse(tok.ResolvedValue.GetRawText()),
        };
    }

    private static double? TryConvertDurationToMs(string cssValue)
    {
        var trimmed = cssValue.Trim();
        if (trimmed.EndsWith("ms", StringComparison.OrdinalIgnoreCase))
        {
            return double.TryParse(trimmed[..^2].Trim(), CultureInfo.InvariantCulture, out var ms) ? Math.Round(ms, 4) : null;
        }

        if (trimmed.EndsWith('s') || trimmed.EndsWith('S'))
        {
            return double.TryParse(trimmed[..^1].Trim(), CultureInfo.InvariantCulture, out var sec) ? Math.Round(sec * 1000.0, 4) : null;
        }

        return double.TryParse(trimmed, CultureInfo.InvariantCulture, out var raw) ? Math.Round(raw, 4) : null;
    }
}
