using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CodeAlta.Artifacts;

namespace CodeAlta.Plugin.DesignSystem;

/// <summary>
/// W3C DTCG 2025.10 + local Resolver parser, validator, alias dereferencer, and mutator.
/// Preserves unknown <c>$extensions</c> and unedited token entries verbatim while assigning stable internal IDs
/// under <c>$extensions["io.codealta"].id</c>.
/// </summary>
public static partial class DesignSystemTokens
{
    /// <summary>Extension namespace used by CodeAlta for stable token IDs, provenance, and contrast metadata.</summary>
    public const string ExtensionKey = "io.codealta";

    private static readonly FrozenSet<string> KnownTypes = FrozenSet.ToFrozenSet(
    [
        "color", "dimension", "fontFamily", "fontWeight", "duration", "cubicBezier",
        "number", "strokeStyle", "border", "transition", "shadow", "gradient", "typography",
    ], StringComparer.Ordinal);

    private static readonly FrozenSet<string> ValidDimensionUnits = FrozenSet.ToFrozenSet(
    [
        "px", "rem", "em", "%", "vw", "vh", "ch", "pt",
    ], StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions IndentedWriteOptions = new()
    {
        WriteIndented = true,
    };

    /// <summary>
    /// Computes a deterministic stable token ID (<c>tok-&lt;10 hex&gt;</c>) from its initial canonical path when a
    /// token does not yet carry <c>$extensions["io.codealta"].id</c>.
    /// </summary>
    public static string DeterministicIdForPath(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes("codealta.ds.token:" + path), digest);
        return "tok-" + Convert.ToHexStringLower(digest[..5]);
    }

    /// <summary>Converts a canonical DTCG token path (e.g. <c>color.ink-muted</c>) to a CSS custom property name.</summary>
    /// <param name="path">Dot-separated canonical token path.</param>
    /// <param name="slotKey">Consumer slot mount key (<c>theme</c> or null emits <c>--ds-*</c>; secondary slots emit <c>--ds-&lt;slot&gt;-*</c>).</param>
    public static string ToCssVariable(string path, string? slotKey = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var prefix = string.IsNullOrEmpty(slotKey) || string.Equals(slotKey, "theme", StringComparison.Ordinal)
            ? "--ds-"
            : $"--ds-{slotKey}-";
        var sb = new StringBuilder(prefix.Length + path.Length);
        sb.Append(prefix);
        foreach (var ch in path)
        {
            if (char.IsAsciiLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
            else sb.Append('-');
        }

        return sb.ToString();
    }

    /// <summary>Writes <c>tokens/theme.resolver.json</c> in the W3C DTCG 2025.10 local Resolver format.</summary>
    public static void WriteResolver(string artifactFolder, DesignSystemResolverFile resolver)
    {
        ArgumentException.ThrowIfNullOrEmpty(artifactFolder);
        ArgumentNullException.ThrowIfNull(resolver);
        static string ToTokensRelativeRef(string rel)
            => rel.StartsWith("tokens/", StringComparison.Ordinal) ? rel["tokens/".Length..] : rel;

        var baseSources = new JsonArray();
        foreach (var set in resolver.BaseSets)
            baseSources.Add(new JsonObject { ["$ref"] = ToTokensRelativeRef(set) });

        var contexts = new JsonObject();
        foreach (var (modeName, files) in resolver.Modes.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            var arr = new JsonArray();
            foreach (var f in files) arr.Add(new JsonObject { ["$ref"] = ToTokensRelativeRef(f) });
            contexts[modeName] = arr;
        }

        if (!contexts.ContainsKey(resolver.DefaultMode))
            contexts[resolver.DefaultMode] = new JsonArray();

        var doc = new JsonObject
        {
            ["version"] = "2025.10",
            ["sets"] = new JsonObject
            {
                ["base"] = new JsonObject { ["sources"] = baseSources },
            },
            ["modifiers"] = new JsonObject
            {
                ["mode"] = new JsonObject
                {
                    ["default"] = resolver.DefaultMode,
                    ["contexts"] = contexts,
                },
            },
            ["resolutionOrder"] = new JsonArray
            {
                new JsonObject { ["$ref"] = "#/sets/base" },
                new JsonObject { ["$ref"] = "#/modifiers/mode" },
            },
        };

        var resolverPath = ArtifactPath.Combine(artifactFolder, "tokens/theme.resolver.json");
        Directory.CreateDirectory(Path.GetDirectoryName(resolverPath)!);
        WriteCanonicalJson(resolverPath, doc);
    }

    /// <summary>Reads <c>tokens/theme.resolver.json</c> (W3C DTCG 2025.10 local Resolver contract) or synthesizes a default resolver when absent.</summary>
    public static DesignSystemResolverFile LoadResolver(string artifactFolder, List<DesignSystemDiagnostic> diagnostics)
    {
        var resolverPath = ArtifactPath.Combine(artifactFolder, "tokens/theme.resolver.json");
        var info = new FileInfo(resolverPath);
        if (!info.Exists)
        {
            var modes = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { ["light"] = [] };
            var darkPath = ArtifactPath.Combine(artifactFolder, "tokens/modes/dark.tokens.json");
            if (File.Exists(darkPath))
                modes["dark"] = ["tokens/modes/dark.tokens.json"];
            return new DesignSystemResolverFile
            {
                DefaultMode = "light",
                BaseSets = ["tokens/base.tokens.json"],
                Modes = modes,
            };
        }

        if (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            diagnostics.Add(new("ds.resolver.symlink", "error", "tokens/theme.resolver.json must not be a symbolic link.", "tokens/theme.resolver.json"));
            return new DesignSystemResolverFile { BaseSets = [], Modes = new(StringComparer.Ordinal) };
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(resolverPath, Encoding.UTF8), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                diagnostics.Add(new("ds.resolver.invalidRoot", "error", "tokens/theme.resolver.json must be a JSON object.", "tokens/theme.resolver.json"));
                return new DesignSystemResolverFile { BaseSets = [], Modes = new(StringComparer.Ordinal) };
            }

            // Standard W3C DTCG 2025.10 Resolver format (`version`, `sets`, `modifiers`, `resolutionOrder`).
            if (!root.TryGetProperty("version", out var versionProp) || versionProp.ValueKind != JsonValueKind.String)
            {
                diagnostics.Add(new("ds.resolver.unsupported", "error", "tokens/theme.resolver.json must declare a supported W3C DTCG Resolver `version` (expected \"2025.10\").", "tokens/theme.resolver.json"));
                return new DesignSystemResolverFile { BaseSets = [], Modes = new(StringComparer.Ordinal) };
            }

            var version = versionProp.GetString();
            if (!string.Equals(version, "2025.10", StringComparison.Ordinal))
            {
                diagnostics.Add(new("ds.resolver.unsupportedVersion", "error", $"Unsupported DTCG Resolver version `{version}` (expected \"2025.10\").", "tokens/theme.resolver.json"));
                return new DesignSystemResolverFile { BaseSets = [], Modes = new(StringComparer.Ordinal) };
            }

            static string? ResolveLocalRef(string rawRef, List<DesignSystemDiagnostic> diags)
            {
                if (string.IsNullOrWhiteSpace(rawRef)) return null;
                if (rawRef.Contains("://", StringComparison.Ordinal) || rawRef.StartsWith("/", StringComparison.Ordinal) || rawRef.StartsWith("#", StringComparison.Ordinal))
                {
                    diags.Add(new("ds.resolver.remoteRef", "error", $"Resolver source `{rawRef}` must be a local relative file path under `tokens/`.", "tokens/theme.resolver.json"));
                    return null;
                }

                var clean = rawRef.Replace('\\', '/');
                if (clean.StartsWith("./", StringComparison.Ordinal)) clean = clean[2..];
                var rel = clean.StartsWith("tokens/", StringComparison.Ordinal) ? clean : $"tokens/{clean}";
                if (!ArtifactPath.IsSafe(rel) || ArtifactPath.IsReserved(rel))
                {
                    diags.Add(new("ds.resolver.unsafePath", "error", $"Resolver source `{rawRef}` escapes the artifact boundary.", "tokens/theme.resolver.json"));
                    return null;
                }

                return rel;
            }

            static List<string> ReadSources(JsonElement arrayEl, List<DesignSystemDiagnostic> diags)
            {
                var list = new List<string>();
                if (arrayEl.ValueKind != JsonValueKind.Array) return list;
                foreach (var item in arrayEl.EnumerateArray())
                {
                    string? raw = item.ValueKind == JsonValueKind.String
                        ? item.GetString()
                        : item.ValueKind == JsonValueKind.Object && item.TryGetProperty("$ref", out var refEl) && refEl.ValueKind == JsonValueKind.String
                            ? refEl.GetString()
                            : null;
                    if (raw is null)
                    {
                        diags.Add(new("ds.resolver.invalidSource", "error", "Resolver source entries must specify a local `$ref` file path.", "tokens/theme.resolver.json"));
                        continue;
                    }

                    if (ResolveLocalRef(raw, diags) is { } resolved) list.Add(resolved);
                }

                return list;
            }

            var sets = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            if (root.TryGetProperty("sets", out var setsEl) && setsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var setProp in setsEl.EnumerateObject())
                {
                    if (setProp.Value.ValueKind == JsonValueKind.Object && setProp.Value.TryGetProperty("sources", out var srcEl))
                        sets[setProp.Name] = ReadSources(srcEl, diagnostics);
                }
            }

            var defaultMode = "light";
            var modes = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            if (root.TryGetProperty("modifiers", out var modsEl) && modsEl.ValueKind == JsonValueKind.Object
                && modsEl.TryGetProperty("mode", out var modeMod) && modeMod.ValueKind == JsonValueKind.Object)
            {
                if (modeMod.TryGetProperty("default", out var defEl) && defEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(defEl.GetString()))
                    defaultMode = defEl.GetString()!.Trim();
                if (modeMod.TryGetProperty("contexts", out var ctxEl) && ctxEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var ctx in ctxEl.EnumerateObject())
                        modes[ctx.Name] = ReadSources(ctx.Value, diagnostics);
                }
            }

            var baseSets = new List<string>();
            if (root.TryGetProperty("resolutionOrder", out var orderEl) && orderEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var step in orderEl.EnumerateArray())
                {
                    if (step.ValueKind == JsonValueKind.Object && step.TryGetProperty("$ref", out var refProp) && refProp.ValueKind == JsonValueKind.String)
                    {
                        var r = refProp.GetString()!;
                        if (r.StartsWith("#/sets/", StringComparison.Ordinal))
                        {
                            var setName = r["#/sets/".Length..];
                            if (sets.TryGetValue(setName, out var files)) baseSets.AddRange(files);
                            else diagnostics.Add(new("ds.resolver.missingSet", "error", $"Resolver resolutionOrder references unknown set `{setName}`.", "tokens/theme.resolver.json"));
                        }
                        else if (!r.StartsWith("#/modifiers/", StringComparison.Ordinal))
                        {
                            diagnostics.Add(new("ds.resolver.unsupportedOrder", "error", $"Unsupported resolutionOrder reference `{r}`.", "tokens/theme.resolver.json"));
                        }
                    }
                }
            }
            else if (sets.TryGetValue("base", out var defaultBase))
            {
                baseSets.AddRange(defaultBase);
            }

            if (baseSets.Count == 0 && modes.Count == 0)
            {
                diagnostics.Add(new("ds.resolver.empty", "error", "tokens/theme.resolver.json declares no token sets or mode contexts.", "tokens/theme.resolver.json"));
            }

            if (!modes.ContainsKey(defaultMode))
                modes[defaultMode] = [];

            return new DesignSystemResolverFile
            {
                SchemaVersion = 1,
                DefaultMode = defaultMode,
                BaseSets = baseSets,
                Modes = modes,
            };
        }
        catch (JsonException ex)
        {
            diagnostics.Add(new("ds.resolver.invalidJson", "error", $"tokens/theme.resolver.json is not valid JSON: {ex.Message}", "tokens/theme.resolver.json"));
            return new DesignSystemResolverFile { BaseSets = [], Modes = new(StringComparer.Ordinal) };
        }
    }

    /// <summary>Loads, validates, and resolves all DTCG token sets and modes in <paramref name="artifactFolder"/>.</summary>
    public static DesignSystemResolvedModel LoadAndResolve(string artifactFolder)
    {
        ArgumentException.ThrowIfNullOrEmpty(artifactFolder);
        var diagnostics = new List<DesignSystemDiagnostic>();
        var resolver = LoadResolver(artifactFolder, diagnostics);

        var defaultMode = string.IsNullOrWhiteSpace(resolver.DefaultMode) ? "light" : resolver.DefaultMode.Trim();
        var modeNames = new List<string> { defaultMode };
        foreach (var mode in resolver.Modes.Keys.Order(StringComparer.Ordinal))
        {
            if (!modeNames.Contains(mode, StringComparer.Ordinal)) modeNames.Add(mode);
        }

        // Load base sets once.
        var baseRaw = new Dictionary<string, RawToken>(StringComparer.Ordinal);
        foreach (var setRel in resolver.BaseSets)
        {
            LoadTokenFileInto(artifactFolder, setRel, baseRaw, diagnostics, required: true);
        }

        var byMode = new Dictionary<string, IReadOnlyDictionary<string, ResolvedDesignToken>>(StringComparer.Ordinal);
        foreach (var mode in modeNames)
        {
            var merged = new Dictionary<string, RawToken>(baseRaw, StringComparer.Ordinal);
            if (resolver.Modes.TryGetValue(mode, out var modeFiles))
            {
                foreach (var modeRel in modeFiles)
                {
                    LoadTokenFileInto(artifactFolder, modeRel, merged, diagnostics, required: true);
                }
            }

            byMode[mode] = ResolveMode(mode, merged, diagnostics);
        }

        return new DesignSystemResolvedModel
        {
            Modes = modeNames,
            DefaultMode = defaultMode,
            ByMode = byMode,
            Diagnostics = diagnostics,
        };
    }

    /// <summary>
    /// Upserts a single token inside the appropriate DTCG file (<c>tokens/base.tokens.json</c> for the default mode,
    /// or <c>tokens/modes/&lt;mode&gt;.tokens.json</c> for a secondary mode) while preserving all untouched tokens and
    /// foreign <c>$extensions</c>.
    /// </summary>
    /// <returns>The relative path of the modified token file and the previous token value (for undo), if any.</returns>
    public static (string RelativeFile, JsonElement? PreviousValue, string? PreviousType) SetToken(
        string artifactFolder,
        string tokenPath,
        JsonElement value,
        string? explicitType = null,
        string? mode = null,
        string? description = null,
        string? provenance = null,
        string? contrastAgainst = null,
        string? contrastRole = null)
    {
        ValidateTokenPath(tokenPath);
        var resolver = LoadResolver(artifactFolder, []);
        var targetMode = string.IsNullOrWhiteSpace(mode) ? resolver.DefaultMode : mode.Trim();
        var relFile = ResolveTargetFileForMode(artifactFolder, resolver, targetMode);
        var fullPath = ArtifactPath.Combine(artifactFolder, relFile);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        var root = File.Exists(fullPath)
            ? JsonNode.Parse(File.ReadAllText(fullPath, Encoding.UTF8)) as JsonObject ?? new JsonObject()
            : new JsonObject();

        var segments = tokenPath.Split('.');
        var current = root;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (current[segments[i]] is not JsonObject next)
            {
                next = new JsonObject();
                current[segments[i]] = next;
            }

            current = next;
        }

        var leafName = segments[^1];
        var existingObj = current[leafName] as JsonObject;
        JsonElement? previousValue = null;
        string? previousType = null;
        if (existingObj is not null)
        {
            if (existingObj["$value"] is { } prevNode)
            {
                using var doc = JsonDocument.Parse(prevNode.ToJsonString());
                previousValue = doc.RootElement.Clone();
            }

            previousType = existingObj["$type"]?.GetValue<string>();
        }

        var tokenObj = existingObj ?? new JsonObject();
        tokenObj["$value"] = JsonNode.Parse(value.GetRawText());
        if (!string.IsNullOrWhiteSpace(explicitType))
            tokenObj["$type"] = explicitType;
        else if (tokenObj["$type"] is null && existingObj is null && InferType(tokenPath, value) is { } inferred)
            tokenObj["$type"] = inferred;

        if (description is not null)
        {
            if (string.IsNullOrWhiteSpace(description)) tokenObj.Remove("$description");
            else tokenObj["$description"] = description;
        }

        // Preserve foreign $extensions while maintaining io.codealta metadata.
        var extensions = tokenObj["$extensions"] as JsonObject ?? new JsonObject();
        var caExt = extensions[ExtensionKey] as JsonObject ?? new JsonObject();
        if (caExt["id"] is null) caExt["id"] = DeterministicIdForPath(tokenPath);
        if (provenance is not null) caExt["provenance"] = provenance;
        if (contrastAgainst is not null)
        {
            if (string.IsNullOrWhiteSpace(contrastAgainst)) caExt.Remove("contrastAgainst");
            else caExt["contrastAgainst"] = contrastAgainst;
        }

        if (contrastRole is not null)
        {
            if (string.IsNullOrWhiteSpace(contrastRole)) caExt.Remove("contrastRole");
            else caExt["contrastRole"] = contrastRole;
        }

        extensions[ExtensionKey] = caExt;
        tokenObj["$extensions"] = extensions;
        current[leafName] = tokenObj;

        WriteCanonicalJson(fullPath, root);
        return (relFile, previousValue, previousType);
    }

    /// <summary>Deletes a token from the target mode file (or all token files when <paramref name="mode"/> is null).</summary>
    public static (IReadOnlyList<string> ChangedFiles, bool Removed) DeleteToken(string artifactFolder, string tokenPath, string? mode = null)
    {
        ValidateTokenPath(tokenPath);
        var resolver = LoadResolver(artifactFolder, []);
        var files = mode is null
            ? resolver.BaseSets.Concat(resolver.Modes.Values.SelectMany(static list => list)).Distinct(StringComparer.Ordinal).ToArray()
            : [ResolveTargetFileForMode(artifactFolder, resolver, mode)];

        var changed = new List<string>();
        var segments = tokenPath.Split('.');
        foreach (var rel in files)
        {
            var full = ArtifactPath.Combine(artifactFolder, rel);
            if (!File.Exists(full)) continue;
            if (JsonNode.Parse(File.ReadAllText(full, Encoding.UTF8)) is not JsonObject root) continue;
            if (!RemoveNested(root, segments, 0)) continue;
            WriteCanonicalJson(full, root);
            changed.Add(rel);
        }

        return (changed, changed.Count > 0);
    }

    /// <summary>
    /// Renames a token across all DTCG token files, preserving its stable <c>io.codealta.id</c> and deterministically
    /// rewriting all <c>{oldPath}</c> alias references to <c>{newPath}</c>.
    /// </summary>
    public static (IReadOnlyList<string> ChangedFiles, int AliasesRewritten) RenameToken(string artifactFolder, string oldPath, string newPath)
    {
        ValidateTokenPath(oldPath);
        ValidateTokenPath(newPath);
        if (string.Equals(oldPath, newPath, StringComparison.Ordinal))
            throw new ArgumentException("The new token path must differ from the old token path.", nameof(newPath));

        var resolver = LoadResolver(artifactFolder, []);
        var files = resolver.BaseSets.Concat(resolver.Modes.Values.SelectMany(static list => list)).Distinct(StringComparer.Ordinal).ToArray();
        var oldAlias = "{" + oldPath + "}";
        var newAlias = "{" + newPath + "}";
        var changed = new List<string>();
        var aliasesRewritten = 0;

        foreach (var rel in files)
        {
            var full = ArtifactPath.Combine(artifactFolder, rel);
            if (!File.Exists(full)) continue;
            if (JsonNode.Parse(File.ReadAllText(full, Encoding.UTF8)) is not JsonObject root) continue;
            var fileDirty = false;

            if (ExtractNested(root, oldPath.Split('.')) is { } moved)
            {
                if (FindNested(root, newPath.Split('.')) is not null)
                    throw new InvalidOperationException($"Token `{newPath}` already exists in `{rel}`.");
                InsertNested(root, newPath.Split('.'), moved);
                fileDirty = true;
            }

            var rewrites = RewriteAliases(root, oldAlias, newAlias);
            if (rewrites > 0)
            {
                aliasesRewritten += rewrites;
                fileDirty = true;
            }

            if (fileDirty)
            {
                WriteCanonicalJson(full, root);
                changed.Add(rel);
            }
        }

        return (changed, aliasesRewritten);
    }

    /// <summary>Ensures a secondary mode exists in <c>tokens/theme.resolver.json</c> and creates its override file if missing.</summary>
    public static string EnsureMode(string artifactFolder, string modeName)
    {
        if (!ArtifactName.IsValid(modeName))
            throw new ArgumentException($"Mode name `{modeName}` must be 1 to 64 lowercase letters, digits, and hyphens.", nameof(modeName));

        var resolver = LoadResolver(artifactFolder, []);
        var rel = $"tokens/modes/{modeName}.tokens.json";
        if (!resolver.Modes.ContainsKey(modeName))
        {
            resolver.Modes[modeName] = [rel];
            WriteResolver(artifactFolder, resolver);
        }

        var full = ArtifactPath.Combine(artifactFolder, rel);
        if (!File.Exists(full))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, "{}\n", new UTF8Encoding(false));
        }

        return rel;
    }

    /// <summary>Captures the raw authored JSON object for <paramref name="tokenPath"/> across all target files (or one mode file) for exact Undo restoration.</summary>
    public static IReadOnlyList<(string File, string Path, JsonObject? Node)> CaptureAuthoredState(string artifactFolder, string tokenPath, string? mode = null)
    {
        ValidateTokenPath(tokenPath);
        var resolver = LoadResolver(artifactFolder, []);
        var files = mode is null
            ? resolver.BaseSets.Concat(resolver.Modes.Values.SelectMany(static list => list)).Distinct(StringComparer.Ordinal).ToArray()
            : [ResolveTargetFileForMode(artifactFolder, resolver, mode)];
        var segments = tokenPath.Split('.');
        var snapshots = new List<(string File, string Path, JsonObject? Node)>(files.Length);
        foreach (var rel in files)
        {
            var full = ArtifactPath.Combine(artifactFolder, rel);
            JsonObject? cloned = null;
            if (File.Exists(full) && JsonNode.Parse(File.ReadAllText(full, Encoding.UTF8)) is JsonObject root)
            {
                if (FindNested(root, segments) is JsonObject existing)
                    cloned = JsonNode.Parse(existing.ToJsonString()) as JsonObject;
            }

            snapshots.Add((rel, tokenPath, cloned));
        }

        return snapshots;
    }

    /// <summary>Restores exact per-file authored token objects (or removes newly added tokens when <c>Node</c> is null).</summary>
    public static IReadOnlyList<string> RestoreAuthoredState(string artifactFolder, IReadOnlyList<(string File, string Path, JsonObject? Node)> snapshots)
    {
        var changed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in snapshots.GroupBy(static s => s.File, StringComparer.Ordinal))
        {
            var rel = group.Key;
            if (!ArtifactPath.IsSafe(rel) || ArtifactPath.IsReserved(rel) || !ArtifactPath.IsUnder(rel, "tokens"))
                throw new ArgumentException($"Unsafe token file path `{rel}`.");
            var full = ArtifactPath.Combine(artifactFolder, rel);
            var root = File.Exists(full) && JsonNode.Parse(File.ReadAllText(full, Encoding.UTF8)) is JsonObject existingRoot
                ? existingRoot
                : new JsonObject();
            var dirty = false;
            foreach (var (_, path, node) in group)
            {
                ValidateTokenPath(path);
                var segments = path.Split('.');
                if (node is null)
                {
                    if (RemoveNested(root, segments, 0)) dirty = true;
                }
                else
                {
                    InsertNested(root, segments, JsonNode.Parse(node.ToJsonString())!);
                    dirty = true;
                }
            }

            if (dirty)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                WriteCanonicalJson(full, root);
                changed.Add(rel);
            }
        }

        return [.. changed];
    }

    /// <summary>Validates that a canonical dot-separated token path is safe and well-formed.</summary>
    public static void ValidateTokenPath(string tokenPath)
    {
        if (string.IsNullOrWhiteSpace(tokenPath) || !TokenPathRegex().IsMatch(tokenPath))
            throw new ArgumentException($"Token path `{tokenPath}` must be dot-separated lowercase segments (e.g. `color.accent`, `space.md`).", nameof(tokenPath));
    }

    private sealed record RawToken(
        string Path,
        string Id,
        string? Type,
        JsonElement Value,
        string? Description,
        string? Provenance,
        string? ContrastAgainst,
        string? ContrastRole,
        bool Deprecated,
        string SourceFile);

    private static void LoadTokenFileInto(
        string artifactFolder, string relativePath, Dictionary<string, RawToken> target, List<DesignSystemDiagnostic> diagnostics, bool required)
    {
        if (!ArtifactPath.IsSafe(relativePath) || ArtifactPath.IsReserved(relativePath))
        {
            diagnostics.Add(new("ds.resolver.unsafePath", "error", $"Resolver references unsafe token file `{relativePath}`.", relativePath));
            return;
        }

        var full = ArtifactPath.Combine(artifactFolder, relativePath);
        if (!File.Exists(full))
        {
            if (required) diagnostics.Add(new("ds.tokens.missingFile", "error", $"Token file `{relativePath}` was not found.", relativePath));
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(full, Encoding.UTF8), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                diagnostics.Add(new("ds.tokens.invalidRoot", "error", $"Token file `{relativePath}` root must be a JSON object.", relativePath));
                return;
            }

            WalkGroup(doc.RootElement, string.Empty, inheritedType: null, relativePath, target, diagnostics);
        }
        catch (JsonException ex)
        {
            diagnostics.Add(new("ds.tokens.invalidJson", "error", $"Token file `{relativePath}` is not valid JSON: {ex.Message}", relativePath));
        }
    }

    private static void WalkGroup(
        JsonElement obj, string prefix, string? inheritedType, string sourceFile,
        Dictionary<string, RawToken> target, List<DesignSystemDiagnostic> diagnostics)
    {
        var groupType = obj.TryGetProperty("$type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String
            ? typeProp.GetString()
            : inheritedType;

        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.StartsWith('$')) continue;
            var path = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}.{prop.Name}";
            if (prop.Value.ValueKind != JsonValueKind.Object)
            {
                diagnostics.Add(new("ds.token.invalidNode", "warning", $"Ignoring non-object node at `{path}`.", sourceFile));
                continue;
            }

            if (prop.Value.TryGetProperty("$value", out var valueProp))
            {
                var tokenType = prop.Value.TryGetProperty("$type", out var ownType) && ownType.ValueKind == JsonValueKind.String
                    ? ownType.GetString()
                    : groupType ?? InferType(path, valueProp);

                if (tokenType is not null && !KnownTypes.Contains(tokenType))
                    diagnostics.Add(new("ds.token.unknownType", "warning", $"Token `{path}` uses unrecognized DTCG type `{tokenType}`.", path));

                string? description = prop.Value.TryGetProperty("$description", out var descProp) && descProp.ValueKind == JsonValueKind.String ? descProp.GetString() : null;
                bool deprecated = prop.Value.TryGetProperty("$deprecated", out var depProp) && (depProp.ValueKind == JsonValueKind.True || (depProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(depProp.GetString())));
                string? id = null, provenance = null, contrastAgainst = null, contrastRole = null;
                if (prop.Value.TryGetProperty("$extensions", out var extProp) && extProp.ValueKind == JsonValueKind.Object
                    && extProp.TryGetProperty(ExtensionKey, out var caExt) && caExt.ValueKind == JsonValueKind.Object)
                {
                    id = caExt.TryGetProperty("id", out var idP) && idP.ValueKind == JsonValueKind.String ? idP.GetString() : null;
                    provenance = caExt.TryGetProperty("provenance", out var provP) && provP.ValueKind == JsonValueKind.String ? provP.GetString() : null;
                    contrastAgainst = caExt.TryGetProperty("contrastAgainst", out var cP) && cP.ValueKind == JsonValueKind.String ? cP.GetString() : null;
                    contrastRole = caExt.TryGetProperty("contrastRole", out var crP) && crP.ValueKind == JsonValueKind.String ? crP.GetString() : null;
                }

                // Preserve existing metadata (type, id, contrast metadata) when a mode override only overrides $value.
                target.TryGetValue(path, out var baseEntry);
                target[path] = new RawToken(
                    Path: path,
                    Id: id ?? baseEntry?.Id ?? DeterministicIdForPath(path),
                    Type: tokenType ?? baseEntry?.Type,
                    Value: valueProp.Clone(),
                    Description: description ?? baseEntry?.Description,
                    Provenance: provenance ?? baseEntry?.Provenance,
                    ContrastAgainst: contrastAgainst ?? baseEntry?.ContrastAgainst,
                    ContrastRole: contrastRole ?? baseEntry?.ContrastRole,
                    Deprecated: deprecated || (baseEntry?.Deprecated ?? false),
                    SourceFile: sourceFile);
            }
            else
            {
                WalkGroup(prop.Value, path, groupType, sourceFile, target, diagnostics);
            }
        }
    }

    private static IReadOnlyDictionary<string, ResolvedDesignToken> ResolveMode(
        string mode, Dictionary<string, RawToken> rawTokens, List<DesignSystemDiagnostic> diagnostics)
    {
        var resolved = new SortedDictionary<string, ResolvedDesignToken>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);

        foreach (var path in rawTokens.Keys.Order(StringComparer.Ordinal))
        {
            ResolveOne(path);
        }

        return resolved;

        ResolvedDesignToken? ResolveOne(string path)
        {
            if (resolved.TryGetValue(path, out var done)) return done;
            if (!rawTokens.TryGetValue(path, out var raw)) return null;

            if (!visiting.Add(path))
            {
                diagnostics.Add(new("ds.token.cycle", "error", $"Cyclic alias detected involving `{path}` in mode `{mode}`.", path));
                return null;
            }

            try
            {
                var aliasTarget = TryExtractAliasTarget(raw.Value);
                JsonElement resolvedValue = raw.Value;
                var effectiveType = raw.Type ?? "string";
                var chain = new List<string> { path };
                var isAlias = aliasTarget is not null;

                if (aliasTarget is not null)
                {
                    if (!rawTokens.ContainsKey(aliasTarget))
                    {
                        diagnostics.Add(new("ds.token.missingAlias", "error", $"Token `{path}` references missing token `{{{aliasTarget}}}` in mode `{mode}`.", path));
                    }
                    else if (ResolveOne(aliasTarget) is { } targetResolved)
                    {
                        resolvedValue = targetResolved.ResolvedValue;
                        if (raw.Type is null) effectiveType = targetResolved.Type;
                        chain.AddRange(targetResolved.AliasChain);
                    }
                }
                else if (raw.Value.ValueKind == JsonValueKind.Object)
                {
                    // Dereference nested alias properties in composite tokens (typography, shadow, border).
                    resolvedValue = ResolveCompositeAliases(raw.Value, path, mode, rawTokens, ResolveOne, diagnostics);
                }

                var cssValue = FormatCssValue(effectiveType, resolvedValue, path, diagnostics);
                var dot = path.IndexOf('.');
                var group = dot > 0 ? path[..dot] : path;

                var entry = new ResolvedDesignToken
                {
                    Path = path,
                    Id = raw.Id,
                    Type = effectiveType,
                    Group = group,
                    CssVariable = ToCssVariable(path),
                    AuthoredValue = raw.Value,
                    ResolvedValue = resolvedValue,
                    CssValue = cssValue,
                    IsAlias = isAlias,
                    AliasTarget = aliasTarget,
                    AliasChain = chain,
                    Description = raw.Description,
                    Provenance = raw.Provenance,
                    ContrastAgainst = raw.ContrastAgainst,
                    ContrastRole = raw.ContrastRole,
                    Deprecated = raw.Deprecated,
                    SourceFile = raw.SourceFile,
                };

                resolved[path] = entry;
                return entry;
            }
            finally
            {
                visiting.Remove(path);
            }
        }
    }

    private static JsonElement ResolveCompositeAliases(
        JsonElement obj, string ownerPath, string mode, Dictionary<string, RawToken> rawTokens,
        Func<string, ResolvedDesignToken?> resolveOne, List<DesignSystemDiagnostic> diagnostics)
    {
        var copy = new JsonObject();
        foreach (var prop in obj.EnumerateObject())
        {
            if (TryExtractAliasTarget(prop.Value) is { } nestedTarget)
            {
                if (!rawTokens.ContainsKey(nestedTarget))
                {
                    diagnostics.Add(new("ds.token.missingAlias", "error", $"Composite token `{ownerPath}.{prop.Name}` references missing token `{{{nestedTarget}}}` in mode `{mode}`.", ownerPath));
                    copy[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
                }
                else if (resolveOne(nestedTarget) is { } resolvedTarget)
                {
                    copy[prop.Name] = JsonNode.Parse(resolvedTarget.ResolvedValue.GetRawText());
                }
            }
            else
            {
                copy[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
            }
        }

        using var doc = JsonDocument.Parse(copy.ToJsonString());
        return doc.RootElement.Clone();
    }

    /// <summary>Extracts a DTCG alias target path from <c>"{group.token}"</c> or JSON Pointer <c>{ "$ref": "#/group/token/$value" }</c>.</summary>
    public static string? TryExtractAliasTarget(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            var s = value.GetString()?.Trim();
            if (s is { Length: > 2 } && s[0] == '{' && s[^1] == '}' && !s[1..^1].Contains('{'))
                return s[1..^1].Trim();
        }
        else if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("$ref", out var refProp) && refProp.ValueKind == JsonValueKind.String)
        {
            var pointer = refProp.GetString()?.Trim();
            if (pointer is not null && pointer.StartsWith("#/", StringComparison.Ordinal))
            {
                var segments = pointer[2..].Split('/', StringSplitOptions.RemoveEmptyEntries)
                    .Where(static seg => !string.Equals(seg, "$value", StringComparison.Ordinal))
                    .Select(static seg => seg.Replace("~1", "/").Replace("~0", "~"));
                return string.Join('.', segments);
            }
        }

        return null;
    }

    /// <summary>Formats a resolved DTCG value as a valid CSS custom property value.</summary>
    public static string FormatCssValue(string type, JsonElement value, string tokenPath, List<DesignSystemDiagnostic>? diagnostics = null)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            var str = value.GetString() ?? string.Empty;
            if (string.Equals(type, "dimension", StringComparison.Ordinal) && !IsValidCssDimensionString(str))
                diagnostics?.Add(new("ds.token.invalidUnit", "error", $"Dimension token `{tokenPath}` has invalid CSS length `{str}`.", tokenPath));
            return str;
        }

        if (value.ValueKind == JsonValueKind.Number)
            return value.GetDouble().ToString("0.####", CultureInfo.InvariantCulture);

        if (value.ValueKind == JsonValueKind.Array)
        {
            if (string.Equals(type, "fontFamily", StringComparison.Ordinal))
                return string.Join(", ", value.EnumerateArray().Select(static el => QuoteFontName(el.GetString() ?? string.Empty)));
            if (string.Equals(type, "cubicBezier", StringComparison.Ordinal))
            {
                var nums = value.EnumerateArray().Where(static e => e.ValueKind == JsonValueKind.Number).Select(static e => e.GetDouble().ToString("0.####", CultureInfo.InvariantCulture)).ToArray();
                return nums.Length == 4 ? $"cubic-bezier({string.Join(", ", nums)})" : value.GetRawText();
            }

            if (string.Equals(type, "shadow", StringComparison.Ordinal))
                return string.Join(", ", value.EnumerateArray().Select(el => FormatShadowObject(el, tokenPath, diagnostics)));
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            switch (type)
            {
                case "color":
                    return FormatColorObject(value, tokenPath, diagnostics);
                case "dimension":
                    return FormatDimensionObject(value, tokenPath, diagnostics);
                case "duration":
                    return FormatDurationObject(value);
                case "shadow":
                    return FormatShadowObject(value, tokenPath, diagnostics);
                case "border":
                    return FormatBorderObject(value, tokenPath, diagnostics);
                case "typography":
                    return FormatTypographySummary(value);
            }
        }

        return value.GetRawText();
    }

    private static string FormatColorObject(JsonElement obj, string tokenPath, List<DesignSystemDiagnostic>? diagnostics)
    {
        // DTCG 2025.10 structured color: { colorSpace: "srgb"|"oklch", components: [...], alpha?: 1, hex?: "#..." }
        if (obj.TryGetProperty("hex", out var hexProp) && hexProp.ValueKind == JsonValueKind.String)
        {
            var hex = hexProp.GetString()!;
            if (obj.TryGetProperty("alpha", out var alphaProp) && alphaProp.ValueKind == JsonValueKind.Number && alphaProp.GetDouble() < 0.9999)
            {
                if (DesignSystemAuditor.TryParseColor(hex, out var rgba))
                    return $"rgba({(int)Math.Round(rgba.R * 255)}, {(int)Math.Round(rgba.G * 255)}, {(int)Math.Round(rgba.B * 255)}, {alphaProp.GetDouble().ToString("0.###", CultureInfo.InvariantCulture)})";
            }

            return hex;
        }

        var space = obj.TryGetProperty("colorSpace", out var cs) && cs.ValueKind == JsonValueKind.String ? cs.GetString() : "srgb";
        if (obj.TryGetProperty("components", out var comps) && comps.ValueKind == JsonValueKind.Array)
        {
            var nums = comps.EnumerateArray().Where(static e => e.ValueKind == JsonValueKind.Number).Select(static e => e.GetDouble()).ToArray();
            var alpha = obj.TryGetProperty("alpha", out var a) && a.ValueKind == JsonValueKind.Number ? a.GetDouble() : 1.0;
            if (nums.Length >= 3)
            {
                if (string.Equals(space, "oklch", StringComparison.OrdinalIgnoreCase))
                {
                    var aPart = alpha < 0.9999 ? $" / {alpha.ToString("0.###", CultureInfo.InvariantCulture)}" : string.Empty;
                    return $"oklch({nums[0].ToString("0.####", CultureInfo.InvariantCulture)} {nums[1].ToString("0.####", CultureInfo.InvariantCulture)} {nums[2].ToString("0.##", CultureInfo.InvariantCulture)}{aPart})";
                }

                var r = (int)Math.Clamp(Math.Round(nums[0] * 255), 0, 255);
                var g = (int)Math.Clamp(Math.Round(nums[1] * 255), 0, 255);
                var b = (int)Math.Clamp(Math.Round(nums[2] * 255), 0, 255);
                return alpha < 0.9999
                    ? $"rgba({r}, {g}, {b}, {alpha.ToString("0.###", CultureInfo.InvariantCulture)})"
                    : $"#{r:X2}{g:X2}{b:X2}";
            }
        }

        diagnostics?.Add(new("ds.token.invalidColor", "error", $"Color token `{tokenPath}` has an invalid structured color object.", tokenPath));
        return "#000000";
    }

    private static string FormatDimensionObject(JsonElement obj, string tokenPath, List<DesignSystemDiagnostic>? diagnostics)
    {
        if (obj.TryGetProperty("value", out var val) && val.ValueKind == JsonValueKind.Number
            && obj.TryGetProperty("unit", out var unitProp) && unitProp.ValueKind == JsonValueKind.String)
        {
            var unit = unitProp.GetString()!;
            if (!ValidDimensionUnits.Contains(unit))
                diagnostics?.Add(new("ds.token.invalidUnit", "error", $"Dimension token `{tokenPath}` has invalid unit `{unit}`.", tokenPath));
            return $"{val.GetDouble().ToString("0.####", CultureInfo.InvariantCulture)}{unit}";
        }

        diagnostics?.Add(new("ds.token.invalidDimension", "error", $"Dimension token `{tokenPath}` must have numeric `value` and string `unit`.", tokenPath));
        return "0px";
    }

    private static string FormatDurationObject(JsonElement obj)
    {
        var v = obj.TryGetProperty("value", out var val) && val.ValueKind == JsonValueKind.Number ? val.GetDouble() : 0;
        var u = obj.TryGetProperty("unit", out var unit) && unit.ValueKind == JsonValueKind.String ? unit.GetString() : "ms";
        return $"{v.ToString("0.####", CultureInfo.InvariantCulture)}{u}";
    }

    private static string FormatShadowObject(JsonElement obj, string tokenPath, List<DesignSystemDiagnostic>? diagnostics)
    {
        var inset = obj.TryGetProperty("inset", out var ins) && ins.ValueKind == JsonValueKind.True ? "inset " : string.Empty;
        var ox = obj.TryGetProperty("offsetX", out var x) ? FormatCssValue("dimension", x, tokenPath, diagnostics) : "0px";
        var oy = obj.TryGetProperty("offsetY", out var y) ? FormatCssValue("dimension", y, tokenPath, diagnostics) : "0px";
        var blur = obj.TryGetProperty("blur", out var b) ? FormatCssValue("dimension", b, tokenPath, diagnostics) : "0px";
        var spread = obj.TryGetProperty("spread", out var s) ? FormatCssValue("dimension", s, tokenPath, diagnostics) : "0px";
        var color = obj.TryGetProperty("color", out var c) ? FormatCssValue("color", c, tokenPath, diagnostics) : "rgba(0,0,0,0.12)";
        return $"{inset}{ox} {oy} {blur} {spread} {color}";
    }

    private static string FormatBorderObject(JsonElement obj, string tokenPath, List<DesignSystemDiagnostic>? diagnostics)
    {
        var w = obj.TryGetProperty("width", out var width) ? FormatCssValue("dimension", width, tokenPath, diagnostics) : "1px";
        var st = obj.TryGetProperty("style", out var style) && style.ValueKind == JsonValueKind.String ? style.GetString() : "solid";
        var c = obj.TryGetProperty("color", out var color) ? FormatCssValue("color", color, tokenPath, diagnostics) : "currentColor";
        return $"{w} {st} {c}";
    }

    private static string FormatTypographySummary(JsonElement obj)
    {
        var weight = obj.TryGetProperty("fontWeight", out var w) ? FormatCssValue("fontWeight", w, string.Empty) : "400";
        var size = obj.TryGetProperty("fontSize", out var s) ? FormatCssValue("dimension", s, string.Empty) : "16px";
        var lh = obj.TryGetProperty("lineHeight", out var l) ? FormatCssValue("number", l, string.Empty) : "1.5";
        var fam = obj.TryGetProperty("fontFamily", out var f) ? FormatCssValue("fontFamily", f, string.Empty) : "system-ui, sans-serif";
        return $"{weight} {size}/{lh} {fam}";
    }

    private static string QuoteFontName(string name)
    {
        var trimmed = name.Trim();
        if (trimmed is "serif" or "sans-serif" or "monospace" or "system-ui" or "ui-sans-serif" or "ui-serif" or "ui-monospace" or "cursive" or "fantasy")
            return trimmed;
        if (trimmed.StartsWith('"') || trimmed.StartsWith('\'')) return trimmed;
        return trimmed.Contains(' ') ? $"\"{trimmed}\"" : trimmed;
    }

    private static bool IsValidCssDimensionString(string value)
        => string.Equals(value, "0", StringComparison.Ordinal) || CssDimensionRegex().IsMatch(value.Trim());

    private static string? InferType(string path, JsonElement value)
    {
        if (path.StartsWith("color.", StringComparison.Ordinal)) return "color";
        if (path.StartsWith("space.", StringComparison.Ordinal) || path.StartsWith("radius.", StringComparison.Ordinal) || path.StartsWith("size.", StringComparison.Ordinal)) return "dimension";
        if (path.StartsWith("shadow.", StringComparison.Ordinal) || path.StartsWith("elevation.", StringComparison.Ordinal)) return "shadow";
        if (path.StartsWith("typography.", StringComparison.Ordinal) || path.StartsWith("type.", StringComparison.Ordinal))
            return value.ValueKind == JsonValueKind.Object ? "typography" : "fontFamily";
        if (path.StartsWith("font.", StringComparison.Ordinal)) return "fontFamily";
        if (value.ValueKind == JsonValueKind.String && value.GetString() is { } s && s.StartsWith('#')) return "color";
        if (value.ValueKind == JsonValueKind.Number) return "number";
        return null;
    }

    private static string ResolveTargetFileForMode(string artifactFolder, DesignSystemResolverFile resolver, string mode)
    {
        if (string.Equals(mode, resolver.DefaultMode, StringComparison.Ordinal))
            return resolver.BaseSets.Count > 0 ? resolver.BaseSets[0] : "tokens/base.tokens.json";
        if (resolver.Modes.TryGetValue(mode, out var modeFiles) && modeFiles.Count > 0)
            return modeFiles[0];
        return EnsureMode(artifactFolder, mode);
    }

    private static bool RemoveNested(JsonObject obj, string[] segments, int index)
    {
        var key = segments[index];
        if (!obj.ContainsKey(key)) return false;
        if (index == segments.Length - 1)
        {
            obj.Remove(key);
            return true;
        }

        if (obj[key] is not JsonObject child) return false;
        var removed = RemoveNested(child, segments, index + 1);
        if (removed && child.Count == 0) obj.Remove(key);
        return removed;
    }

    private static JsonNode? FindNested(JsonObject obj, string[] segments)
    {
        JsonNode? current = obj;
        foreach (var seg in segments)
        {
            if (current is not JsonObject o || !o.TryGetPropertyValue(seg, out current)) return null;
        }

        return current;
    }

    private static JsonNode? ExtractNested(JsonObject obj, string[] segments)
    {
        var found = FindNested(obj, segments);
        if (found is null) return null;
        var clone = JsonNode.Parse(found.ToJsonString());
        RemoveNested(obj, segments, 0);
        return clone;
    }

    private static void InsertNested(JsonObject root, string[] segments, JsonNode value)
    {
        var current = root;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (current[segments[i]] is not JsonObject next)
            {
                next = new JsonObject();
                current[segments[i]] = next;
            }

            current = next;
        }

        current[segments[^1]] = value;
    }

    private static int RewriteAliases(JsonNode node, string oldAlias, string newAlias)
    {
        var count = 0;
        if (node is JsonObject obj)
        {
            foreach (var key in obj.Select(static kv => kv.Key).ToArray())
            {
                var child = obj[key];
                if (child is JsonValue val && val.TryGetValue<string>(out var str) && string.Equals(str.Trim(), oldAlias, StringComparison.Ordinal))
                {
                    obj[key] = newAlias;
                    count++;
                }
                else if (child is not null)
                {
                    count += RewriteAliases(child, oldAlias, newAlias);
                }
            }
        }
        else if (node is JsonArray arr)
        {
            for (var i = 0; i < arr.Count; i++)
            {
                if (arr[i] is JsonValue val && val.TryGetValue<string>(out var str) && string.Equals(str.Trim(), oldAlias, StringComparison.Ordinal))
                {
                    arr[i] = newAlias;
                    count++;
                }
                else if (arr[i] is { } item)
                {
                    count += RewriteAliases(item, oldAlias, newAlias);
                }
            }
        }

        return count;
    }

    private static void WriteCanonicalJson(string fullPath, JsonObject root)
    {
        var text = root.ToJsonString(IndentedWriteOptions) + "\n";
        File.WriteAllText(fullPath, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_-]{0,63}(\.[a-z0-9][a-z0-9_-]{0,63}){0,7}$")]
    private static partial Regex TokenPathRegex();

    [GeneratedRegex(@"^-?[0-9]+(\.[0-9]+)?(px|rem|em|%|vw|vh|ch|pt)$", RegexOptions.IgnoreCase)]
    private static partial Regex CssDimensionRegex();
}
