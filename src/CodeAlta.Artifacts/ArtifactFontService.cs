using System.Collections.Frozen;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CodeAlta.Core.IO;

namespace CodeAlta.Artifacts;

/// <summary>An open-source web font family in the remote/cached font catalog (Fontsource / Google Fonts).</summary>
public sealed record ArtifactFontCatalogEntry(
    string Id,
    string Family,
    string Category,
    IReadOnlyList<int> Weights,
    IReadOnlyList<string> Styles,
    IReadOnlyList<string> Subsets,
    string DefSubset,
    bool Variable,
    string License,
    string Source = "fontsource",
    bool Curated = false);

/// <summary>Result of searching or browsing the artifact font catalog.</summary>
public sealed record ArtifactFontCatalogResult(
    IReadOnlyList<ArtifactFontCatalogEntry> Fonts,
    int TotalCount,
    string Source,
    bool Offline);

/// <summary>A single cached WOFF2 font preview payload returned to the Desktop UI for live typeface rendering.</summary>
public sealed record ArtifactFontPreviewResult(
    string FontId,
    string Family,
    string Format,
    string DataBase64,
    bool FromCache);

/// <summary>Outcome of installing a remote font family into an artifact's <c>assets/fonts/</c> and <c>assets/catalog.json</c>.</summary>
public sealed record ArtifactFontInstallResult(
    string FontId,
    string Family,
    string Category,
    string Stack,
    string License,
    string Rights,
    IReadOnlyList<string> Files,
    string? Revision,
    bool Synced,
    string? SyncWarning = null);

/// <summary>
/// Shared host-mediated font catalog, local disk cache, live preview fetcher, and artifact font installer
/// backed by Fontsource (<c>https://api.fontsource.org/v1/fonts</c> + jsDelivr CDN) with zero API key required.
/// Reused by Desktop RPC, the <c>alta artifact font</c> CLI, and any artifact type plugin.
/// </summary>
public sealed partial class ArtifactFontService : IDisposable
{
    private const string FontsourceCatalogUrl = "https://api.fontsource.org/v1/fonts";
    private const string FontsourceDetailPrefix = "https://api.fontsource.org/v1/fonts/";
    private const string FontsourceCdnPrefix = "https://cdn.jsdelivr.net/fontsource/fonts/";
    private const int MaximumFontFileBytes = 4 * 1024 * 1024;
    private const int MaximumPreviewFileBytes = 2 * 1024 * 1024;
    private const int MaximumCatalogResponseBytes = 12 * 1024 * 1024;
    private const int MaximumInstallVariants = 8;
    private static readonly TimeSpan CatalogTtl = TimeSpan.FromHours(24);
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly FrozenSet<string> RedistributableLicenses = new[]
    {
        "OFL-1.1", "OFL-1.0", "OFL", "Apache-2.0", "MIT", "UFL-1.0", "CC0-1.0", "BSD-2-Clause", "BSD-3-Clause",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Curated high-craft open-source font families prioritized at the top of browse lists and available as an offline seed.</summary>
    public static IReadOnlyList<ArtifactFontCatalogEntry> CuratedSeedCatalog { get; } =
    [
        // Sans-serif
        Seed("inter", "Inter", "sans-serif", [300, 400, 500, 600, 700, 800], ["normal", "italic"], true),
        Seed("plus-jakarta-sans", "Plus Jakarta Sans", "sans-serif", [400, 500, 600, 700, 800], ["normal", "italic"], true),
        Seed("dm-sans", "DM Sans", "sans-serif", [400, 500, 600, 700], ["normal", "italic"], true),
        Seed("geist", "Geist", "sans-serif", [400, 500, 600, 700], ["normal"], true),
        Seed("space-grotesk", "Space Grotesk", "sans-serif", [400, 500, 600, 700], ["normal"], true),
        Seed("outfit", "Outfit", "sans-serif", [400, 500, 600, 700], ["normal"], true),
        Seed("manrope", "Manrope", "sans-serif", [400, 500, 600, 700, 800], ["normal"], true),
        Seed("ibm-plex-sans", "IBM Plex Sans", "sans-serif", [400, 500, 600, 700], ["normal", "italic"], false),
        Seed("source-sans-3", "Source Sans 3", "sans-serif", [400, 500, 600, 700], ["normal", "italic"], true),
        Seed("bricolage-grotesque", "Bricolage Grotesque", "sans-serif", [400, 500, 600, 700, 800], ["normal"], true),
        Seed("sora", "Sora", "sans-serif", [400, 500, 600, 700], ["normal"], true),
        Seed("figtree", "Figtree", "sans-serif", [400, 500, 600, 700], ["normal", "italic"], true),
        Seed("instrument-sans", "Instrument Sans", "sans-serif", [400, 500, 600, 700], ["normal", "italic"], true),
        Seed("work-sans", "Work Sans", "sans-serif", [400, 500, 600, 700], ["normal", "italic"], true),
        Seed("rubik", "Rubik", "sans-serif", [400, 500, 600, 700], ["normal", "italic"], true),
        Seed("nunito-sans", "Nunito Sans", "sans-serif", [400, 600, 700], ["normal", "italic"], true),
        // Serif
        Seed("newsreader", "Newsreader", "serif", [400, 500, 600, 700], ["normal", "italic"], true),
        Seed("fraunces", "Fraunces", "serif", [400, 500, 600, 700], ["normal", "italic"], true),
        Seed("playfair-display", "Playfair Display", "serif", [400, 500, 600, 700], ["normal", "italic"], true),
        Seed("instrument-serif", "Instrument Serif", "serif", [400], ["normal", "italic"], false),
        Seed("lora", "Lora", "serif", [400, 500, 600, 700], ["normal", "italic"], true),
        Seed("merriweather", "Merriweather", "serif", [400, 700], ["normal", "italic"], true),
        Seed("source-serif-4", "Source Serif 4", "serif", [400, 600, 700], ["normal", "italic"], true),
        Seed("libre-baskerville", "Libre Baskerville", "serif", [400, 700], ["normal", "italic"], false),
        Seed("cormorant-garamond", "Cormorant Garamond", "serif", [400, 500, 600, 700], ["normal", "italic"], true),
        Seed("bitter", "Bitter", "serif", [400, 500, 600, 700], ["normal", "italic"], true),
        // Display & Handwriting
        Seed("syne", "Syne", "display", [500, 600, 700, 800], ["normal"], true),
        Seed("unbounded", "Unbounded", "display", [400, 600, 700], ["normal"], true),
        Seed("bebas-neue", "Bebas Neue", "display", [400], ["normal"], false),
        Seed("archivo-black", "Archivo Black", "display", [400], ["normal"], false),
        Seed("caveat", "Caveat", "handwriting", [400, 600, 700], ["normal"], true),
        // Monospace
        Seed("jetbrains-mono", "JetBrains Mono", "monospace", [400, 500, 600, 700], ["normal", "italic"], true),
        Seed("fira-code", "Fira Code", "monospace", [400, 500, 600, 700], ["normal"], true),
        Seed("ibm-plex-mono", "IBM Plex Mono", "monospace", [400, 500, 600, 700], ["normal", "italic"], false),
        Seed("geist-mono", "Geist Mono", "monospace", [400, 500, 600, 700], ["normal"], true),
        Seed("space-mono", "Space Mono", "monospace", [400, 700], ["normal", "italic"], false),
    ];

    private static readonly FrozenDictionary<string, int> CuratedRank = CuratedSeedCatalog
        .Select((entry, index) => (entry.Id, index))
        .ToFrozenDictionary(static x => x.Id, static x => x.index, StringComparer.OrdinalIgnoreCase);

    private readonly string _cacheRoot;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _catalogLock = new(1, 1);
    private IReadOnlyList<ArtifactFontCatalogEntry>? _memoryCatalog;
    private DateTimeOffset _memoryCatalogLoadedAt;
    private string _memoryCatalogSource = "builtin";
    private bool _memoryCatalogOffline;

    /// <summary>Creates a font service storing its catalog and WOFF2 cache under <paramref name="cacheRoot"/>.</summary>
    public ArtifactFontService(string cacheRoot, HttpMessageHandler? handler = null, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheRoot);
        _cacheRoot = Path.GetFullPath(cacheRoot);
        _time = time ?? TimeProvider.System;
        _ownsHttp = handler is null;
        _http = handler is null
            ? new HttpClient(new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                AllowAutoRedirect = false,
            })
            : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = Timeout.InfiniteTimeSpan; // Enforced per-request (headers + full body) via linked CancellationTokenSource.
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("CodeAlta/1.0 (+https://codealta.io)");
    }

    /// <summary>Returns the default cache folder inside a user's global CodeAlta root (<c>~/.alta/cache/fonts</c>).</summary>
    public static string CacheRootOf(string globalRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(globalRoot);
        return Path.Combine(globalRoot, "cache", "fonts");
    }

    /// <summary>Validates that <paramref name="fontId"/> is a safe Fontsource slug (lowercase letters, digits, hyphens).</summary>
    public static bool IsValidFontId(string? fontId)
        => !string.IsNullOrWhiteSpace(fontId) && fontId.Length <= 80 && FontIdRegex().IsMatch(fontId);

    /// <summary>Searches or browses the Fontsource font catalog (curated-first when <paramref name="query"/> is empty).</summary>
    public async Task<ArtifactFontCatalogResult> SearchCatalogAsync(
        string? query = null,
        string? category = null,
        int limit = 60,
        bool curatedOnly = false,
        CancellationToken cancellationToken = default)
    {
        var (all, source, offline) = await LoadCatalogAsync(cancellationToken).ConfigureAwait(false);
        var cleanQuery = (query ?? string.Empty).Trim();
        var cleanCategory = NormalizeCategoryFilter(category);
        var boundedLimit = Math.Clamp(limit, 1, 200);

        IEnumerable<ArtifactFontCatalogEntry> filtered = all;
        if (curatedOnly)
            filtered = filtered.Where(static f => f.Curated);
        if (cleanCategory is not null)
            filtered = filtered.Where(f => string.Equals(f.Category, cleanCategory, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrEmpty(cleanQuery))
        {
            var terms = cleanQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            filtered = filtered.Where(f => MatchesAllTerms(f, terms));
            var matched = filtered
                .OrderBy(f => RankMatch(f, cleanQuery))
                .ThenBy(f => f.Curated ? CuratedRank.GetValueOrDefault(f.Id, int.MaxValue) : int.MaxValue)
                .ThenBy(static f => f.Family, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return new ArtifactFontCatalogResult(matched.Take(boundedLimit).ToArray(), matched.Length, source, offline);
        }

        var ordered = filtered
            .OrderBy(f => f.Curated ? 0 : 1)
            .ThenBy(f => f.Curated ? CuratedRank.GetValueOrDefault(f.Id, int.MaxValue) : int.MaxValue)
            .ThenBy(static f => f.Family, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new ArtifactFontCatalogResult(ordered.Take(boundedLimit).ToArray(), ordered.Length, source, offline);
    }

    /// <summary>Fetches (and caches on disk) a single WOFF2 preview variant of <paramref name="fontId"/> as base64 for live UI rendering.</summary>
    public async Task<ArtifactFontPreviewResult?> GetPreviewAsync(string fontId, CancellationToken cancellationToken = default)
    {
        if (!IsValidFontId(fontId)) return null;
        var cleanId = fontId.Trim().ToLowerInvariant();
        var (all, _, _) = await LoadCatalogAsync(cancellationToken).ConfigureAwait(false);
        var entry = all.FirstOrDefault(f => string.Equals(f.Id, cleanId, StringComparison.OrdinalIgnoreCase));
        var family = entry?.Family ?? cleanId;
        var subset = PickPrimarySubset(entry);
        var weight = PickPreviewWeight(entry);
        var style = entry is not null && entry.Styles.Contains("normal", StringComparer.OrdinalIgnoreCase)
            ? "normal"
            : entry?.Styles.FirstOrDefault() ?? "normal";

        var cachedPath = CachedFontFilePath(cleanId, subset, weight, style);
        if (TryReadValidCachedWoff2(cachedPath, MaximumPreviewFileBytes, out var cachedBytes))
        {
            return new ArtifactFontPreviewResult(cleanId, family, "woff2", Convert.ToBase64String(cachedBytes), FromCache: true);
        }

        var downloaded = await DownloadVariantWoff2Async(cleanId, subset, weight, style, MaximumPreviewFileBytes, cancellationToken).ConfigureAwait(false);
        if (downloaded is null) return null;
        return new ArtifactFontPreviewResult(cleanId, family, "woff2", Convert.ToBase64String(downloaded), FromCache: false);
    }

    /// <summary>
    /// Downloads and bundles a remote Fontsource font family into an artifact's <c>assets/fonts/</c> and <c>assets/catalog.json</c>,
    /// then runs the artifact type's <c>sync</c> operation when available so compiled CSS/HTML immediately includes <c>@font-face</c>.
    /// </summary>
    public async Task<ArtifactFontInstallResult> InstallIntoArtifactAsync(
        ArtifactService artifacts,
        string artifactFolder,
        string fontId,
        IReadOnlyList<int>? requestedWeights = null,
        IReadOnlyList<string>? requestedStyles = null,
        IReadOnlyList<string>? requestedSubsets = null,
        string? projectPath = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(artifacts);
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactFolder);
        if (!IsValidFontId(fontId))
            throw new ArgumentException($"Invalid font id `{fontId}`. Use a lowercase Fontsource slug such as `inter` or `fraunces`.", nameof(fontId));

        var cleanId = fontId.Trim().ToLowerInvariant();
        var (all, _, _) = await LoadCatalogAsync(cancellationToken).ConfigureAwait(false);
        var entry = all.FirstOrDefault(f => string.Equals(f.Id, cleanId, StringComparison.OrdinalIgnoreCase))
            ?? await FetchSingleEntryAsync(cleanId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Font `{cleanId}` was not found in the Fontsource catalog.");

        // If the catalog entry came from the offline seed or lacked license metadata, refresh its detail record
        // so redistribution rights reflect verified upstream metadata rather than an unverified default.
        if (string.IsNullOrWhiteSpace(entry.License) || string.Equals(entry.License, "unknown", StringComparison.OrdinalIgnoreCase))
        {
            if (await FetchSingleEntryAsync(cleanId, cancellationToken).ConfigureAwait(false) is { } detail
                && !string.IsNullOrWhiteSpace(detail.License)
                && !string.Equals(detail.License, "unknown", StringComparison.OrdinalIgnoreCase))
            {
                entry = detail;
            }
        }

        var hasExplicitRequest = requestedWeights is { Count: > 0 }
            || requestedStyles is { Count: > 0 }
            || requestedSubsets is { Count: > 0 };
        var subsets = PickInstallSubsets(entry, requestedSubsets);
        var variants = PickInstallVariants(entry, requestedWeights, requestedStyles);
        if (variants.Count == 0)
            throw new InvalidDataException($"Font `{entry.Family}` has no installable weight variants.");

        // Download needed variants (reusing disk cache when already present) with bounded concurrency.
        var totalRequested = subsets.Count * variants.Count;
        if (hasExplicitRequest && totalRequested > MaximumInstallVariants)
        {
            throw new ArgumentException(
                $"Requested {totalRequested} font variants for `{entry.Family}`, exceeding the maximum of {MaximumInstallVariants} per install. Narrow `--weights`, `--styles`, or `--subsets`.");
        }

        var toFetch = new List<(string Subset, int Weight, string Style)>();
        foreach (var subset in subsets)
        {
            foreach (var (weight, style) in variants)
            {
                if (toFetch.Count >= MaximumInstallVariants) break;
                toFetch.Add((subset, weight, style));
            }
            if (toFetch.Count >= MaximumInstallVariants) break;
        }

        var downloaded = new List<(string Subset, int Weight, string Style, byte[] Bytes)>(toFetch.Count);
        var missingExplicit = new List<string>();
        using var gate = new SemaphoreSlim(4, 4);
        var tasks = toFetch.Select(async item =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var bytes = await DownloadVariantWoff2Async(cleanId, item.Subset, item.Weight, item.Style, MaximumFontFileBytes, cancellationToken).ConfigureAwait(false);
                return (item.Subset, item.Weight, item.Style, Bytes: bytes);
            }
            finally
            {
                gate.Release();
            }
        }).ToArray();

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        foreach (var r in results)
        {
            if (r.Bytes is { Length: > 0 })
                downloaded.Add((r.Subset, r.Weight, r.Style, r.Bytes));
            else if (hasExplicitRequest)
                missingExplicit.Add($"{r.Subset}/{r.Weight}/{r.Style}");
        }

        if (missingExplicit.Count > 0)
        {
            throw new IOException(
                $"Could not download requested variant(s) for `{entry.Family}` (`{cleanId}`): {string.Join(", ", missingExplicit)}.");
        }

        if (downloaded.Count == 0)
            throw new IOException($"Could not download any font files for `{entry.Family}` (`{cleanId}`). Check internet connectivity and try again.");

        var rights = ResolveRights(entry.License);
        var installedPaths = new List<string>(downloaded.Count);
        var stack = ArtifactFontCss.BuildFontStack(entry.Family, entry.Category);
        var sourceTag = $"fontsource:{cleanId}";

        var snap = await artifacts.WriteFilesAtomicallyAsync(artifactFolder, async (lockedFolder, ct) =>
        {
            var catalogPath = ArtifactPath.Combine(lockedFolder, "assets/catalog.json");
            JsonObject catalogRoot;
            if (File.Exists(catalogPath))
            {
                var existingInfo = new FileInfo(catalogPath);
                if (existingInfo.LinkTarget is not null || (existingInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("assets/catalog.json must not be a symbolic link.");
                var parsed = JsonNode.Parse(await File.ReadAllTextAsync(catalogPath, Utf8, ct).ConfigureAwait(false));
                if (parsed is not JsonObject obj)
                    throw new InvalidDataException("assets/catalog.json root must be a JSON object.");
                catalogRoot = obj;
            }
            else
            {
                catalogRoot = new JsonObject { ["schemaVersion"] = 1, ["assets"] = new JsonArray() };
            }

            JsonArray assetsArr;
            if (catalogRoot.TryGetPropertyValue("assets", out var existingAssetsNode) && existingAssetsNode is not null)
            {
                if (existingAssetsNode is not JsonArray existingArr)
                    throw new InvalidDataException("Existing assets/catalog.json uses an unsupported `assets` schema (expected a JSON array).");
                assetsArr = existingArr;
            }
            else
            {
                assetsArr = new JsonArray();
                catalogRoot["assets"] = assetsArr;
            }

            var writes = new List<(string Path, byte[] Content)>();
            var catalogChanged = false;

            foreach (var (subset, weight, style, bytes) in downloaded)
            {
                var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
                var weightText = weight.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var relPath = $"assets/fonts/{cleanId}-{subset}-{weight}-{style}.woff2";
                if (!ArtifactPath.IsSafe(relPath) || ArtifactPath.ForbiddenReason(relPath) is not null)
                    throw new InvalidDataException($"Font asset path `{relPath}` is not allowed.");

                // Match existing catalog entry by face identity (same path, or same family+weight+style) and verify
                // the on-disk file bytes actually match the expected SHA-256 so damaged files are always repaired.
                JsonObject? matchingFace = null;
                foreach (var node in assetsArr)
                {
                    if (node is not JsonObject existing
                        || !string.Equals(existing["kind"]?.GetValue<string>(), "font", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var existingRel = existing["path"]?.GetValue<string>();
                    var samePath = string.Equals(existingRel, relPath, StringComparison.OrdinalIgnoreCase);
                    var sameFace = string.Equals(existing["family"]?.GetValue<string>(), entry.Family, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(existing["weight"]?.GetValue<string>(), weightText, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(existing["style"]?.GetValue<string>(), style, StringComparison.OrdinalIgnoreCase);
                    if (samePath || sameFace)
                    {
                        matchingFace = existing;
                        break;
                    }
                }

                if (matchingFace is not null
                    && matchingFace["path"]?.GetValue<string>() is { Length: > 0 } existingPath
                    && ArtifactPath.IsSafe(existingPath)
                    && string.Equals(matchingFace["family"]?.GetValue<string>(), entry.Family, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(matchingFace["weight"]?.GetValue<string>(), weightText, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(matchingFace["style"]?.GetValue<string>(), style, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(matchingFace["rights"]?.GetValue<string>(), rights, StringComparison.OrdinalIgnoreCase)
                    && FileMatchesSha256(lockedFolder, existingPath, sha256))
                {
                    installedPaths.Add(existingPath);
                    continue;
                }

                writes.Add((relPath, bytes));
                installedPaths.Add(relPath);

                // Replace any stale catalog entry pointing to the same relative path.
                for (var i = assetsArr.Count - 1; i >= 0; i--)
                {
                    if (assetsArr[i] is JsonObject existing
                        && string.Equals(existing["path"]?.GetValue<string>(), relPath, StringComparison.OrdinalIgnoreCase))
                    {
                        assetsArr.RemoveAt(i);
                    }
                }

                var entryNode = new JsonObject
                {
                    ["path"] = relPath,
                    ["kind"] = "font",
                    ["family"] = entry.Family,
                    ["weight"] = weightText,
                    ["style"] = style,
                    ["rights"] = rights,
                    ["sha256"] = sha256,
                    ["source"] = sourceTag,
                };
                if (!string.IsNullOrWhiteSpace(entry.License))
                    entryNode["license"] = entry.License;
                assetsArr.Add(entryNode);
                catalogChanged = true;
            }

            if (catalogChanged)
            {
                var catalogBytes = Utf8.GetBytes(catalogRoot.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
                writes.Add(("assets/catalog.json", catalogBytes));
            }

            return writes;
        }, projectPath, cancellationToken).ConfigureAwait(false);

        var revision = snap.Revision;
        var synced = false;
        string? syncWarning = null;
        if (snap.Type?.Contribution.Handler is { } handler && handler.Operations.Any(static op => string.Equals(op.Name, "sync", StringComparison.Ordinal)))
        {
            try
            {
                var outcome = await artifacts.RunOperationAsync(
                    artifactFolder,
                    "sync",
                    input: null,
                    expectedRevision: revision,
                    projectPath: projectPath,
                    ofProject: projectPath is not null,
                    allowCode: false,
                    includeDiagnostics: false,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                revision = outcome.Revision;
                synced = true;
            }
            catch (ArtifactConflictException)
            {
                // One retry against the latest revision when a concurrent edit raced with font install.
                try
                {
                    var retry = await artifacts.RunOperationAsync(
                        artifactFolder,
                        "sync",
                        input: null,
                        expectedRevision: null,
                        projectPath: projectPath,
                        ofProject: projectPath is not null,
                        allowCode: false,
                        includeDiagnostics: false,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    revision = retry.Revision;
                    synced = true;
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArtifactConflictException or InvalidDataException)
                {
                    syncWarning = $"Font files were bundled, but artifact sync failed: {ex.Message}";
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException)
            {
                syncWarning = $"Font files were bundled, but artifact sync failed: {ex.Message}";
            }
        }

        return new ArtifactFontInstallResult(
            cleanId,
            entry.Family,
            entry.Category,
            stack,
            entry.License,
            rights,
            installedPaths,
            revision,
            synced,
            syncWarning);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _catalogLock.Dispose();
        if (_ownsHttp) _http.Dispose();
    }

    private async Task<(IReadOnlyList<ArtifactFontCatalogEntry> Fonts, string Source, bool Offline)> LoadCatalogAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (_memoryCatalog is not null && now - _memoryCatalogLoadedAt < CatalogTtl)
            return (_memoryCatalog, _memoryCatalogSource, _memoryCatalogOffline);

        await _catalogLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = _time.GetUtcNow();
            if (_memoryCatalog is not null && now - _memoryCatalogLoadedAt < CatalogTtl)
                return (_memoryCatalog, _memoryCatalogSource, _memoryCatalogOffline);

            var cachePath = Path.Combine(_cacheRoot, "fontsource-catalog.json");
            IReadOnlyList<ArtifactFontCatalogEntry>? diskEntries = null;
            var diskFresh = false;
            if (TryReadDiskCatalog(cachePath, now, out var cached, out var isFresh))
            {
                diskEntries = cached;
                diskFresh = isFresh;
            }

            if (diskEntries is not null && diskFresh)
            {
                _memoryCatalog = diskEntries;
                _memoryCatalogLoadedAt = now;
                _memoryCatalogSource = "cache";
                _memoryCatalogOffline = false;
                return (_memoryCatalog, _memoryCatalogSource, false);
            }

            var remote = await TryFetchRemoteCatalogAsync(ct).ConfigureAwait(false);
            if (remote is { Count: > 0 })
            {
                TryWriteDiskCatalog(cachePath, remote);
                _memoryCatalog = remote;
                _memoryCatalogLoadedAt = now;
                _memoryCatalogSource = "remote";
                _memoryCatalogOffline = false;
                return (_memoryCatalog, _memoryCatalogSource, false);
            }

            if (diskEntries is { Count: > 0 })
            {
                _memoryCatalog = diskEntries;
                _memoryCatalogLoadedAt = now;
                _memoryCatalogSource = "cache";
                _memoryCatalogOffline = true;
                return (_memoryCatalog, _memoryCatalogSource, true);
            }

            _memoryCatalog = CuratedSeedCatalog;
            _memoryCatalogLoadedAt = now;
            _memoryCatalogSource = "builtin";
            _memoryCatalogOffline = true;
            return (_memoryCatalog, _memoryCatalogSource, true);
        }
        finally
        {
            _catalogLock.Release();
        }
    }

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private const int MaximumRedirects = 3;

    private async Task<byte[]?> FetchBoundedRemoteBytesAsync(string url, int maxBytes, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(RequestTimeout);
        var currentUrl = url;
        for (var hop = 0; hop <= MaximumRedirects; hop++)
        {
            if (!IsAllowedRemoteUrl(currentUrl)) return null;
            using var response = await _http.GetAsync(currentUrl, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            var code = (int)response.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } loc)
            {
                if (hop == MaximumRedirects) return null;
                var resolved = loc.IsAbsoluteUri ? loc : new Uri(new Uri(currentUrl), loc);
                currentUrl = resolved.AbsoluteUri;
                continue;
            }

            if (!response.IsSuccessStatusCode) return null;
            return await ReadBoundedBytesAsync(response.Content, maxBytes, timeoutCts.Token).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<IReadOnlyList<ArtifactFontCatalogEntry>?> TryFetchRemoteCatalogAsync(CancellationToken ct)
    {
        try
        {
            var bytes = await FetchBoundedRemoteBytesAsync(FontsourceCatalogUrl, MaximumCatalogResponseBytes, ct).ConfigureAwait(false);
            if (bytes is null) return null;
            return ParseFontsourceCatalog(bytes);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException or IOException)
        {
            if (ct.IsCancellationRequested) throw;
            return null;
        }
    }

    private async Task<ArtifactFontCatalogEntry?> FetchSingleEntryAsync(string fontId, CancellationToken ct)
    {
        try
        {
            var bytes = await FetchBoundedRemoteBytesAsync(FontsourceDetailPrefix + fontId, 2 * 1024 * 1024, ct).ConfigureAwait(false);
            if (bytes is null) return null;
            using var doc = JsonDocument.Parse(bytes);
            return ParseSingleEntry(doc.RootElement);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException or IOException)
        {
            if (ct.IsCancellationRequested) throw;
            return null;
        }
    }

    private async Task<byte[]?> DownloadVariantWoff2Async(string fontId, string subset, int weight, string style, int maxBytes, CancellationToken ct)
    {
        var cachedPath = CachedFontFilePath(fontId, subset, weight, style);
        if (TryReadValidCachedWoff2(cachedPath, maxBytes, out var existing))
            return existing;

        var directUrl = $"{FontsourceCdnPrefix}{fontId}@latest/{subset}-{weight}-{style}.woff2";
        var bytes = await TryDownloadWoff2FromUrlAsync(directUrl, maxBytes, ct).ConfigureAwait(false);
        if (bytes is null)
        {
            // Fallback: resolve exact pinned variant URL from Fontsource detail JSON.
            var resolvedUrl = await TryResolveVariantUrlFromDetailAsync(fontId, subset, weight, style, ct).ConfigureAwait(false);
            if (resolvedUrl is not null)
                bytes = await TryDownloadWoff2FromUrlAsync(resolvedUrl, maxBytes, ct).ConfigureAwait(false);
        }

        if (bytes is null) return null;

        try
        {
            var dir = Path.GetDirectoryName(cachedPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            SafeFile.WriteAllBytes(cachedPath, bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cache write is best-effort; still return the valid downloaded bytes.
        }

        return bytes;
    }

    private async Task<byte[]?> TryDownloadWoff2FromUrlAsync(string url, int maxBytes, CancellationToken ct)
    {
        if (!IsAllowedRemoteUrl(url)) return null;
        try
        {
            var bytes = await FetchBoundedRemoteBytesAsync(url, maxBytes, ct).ConfigureAwait(false);
            if (bytes is null || !ArtifactFontCss.IsValidFontFileBytes(".woff2", bytes)) return null;
            return bytes;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException)
        {
            if (ct.IsCancellationRequested) throw;
            return null;
        }
    }

    private async Task<string?> TryResolveVariantUrlFromDetailAsync(string fontId, string subset, int weight, string style, CancellationToken ct)
    {
        try
        {
            var bytes = await FetchBoundedRemoteBytesAsync(FontsourceDetailPrefix + fontId, 2 * 1024 * 1024, ct).ConfigureAwait(false);
            if (bytes is null) return null;
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("variants", out var variants)
                || !variants.TryGetProperty(weight.ToString(System.Globalization.CultureInfo.InvariantCulture), out var weightObj)
                || !weightObj.TryGetProperty(style, out var styleObj)
                || !styleObj.TryGetProperty(subset, out var subsetObj)
                || !subsetObj.TryGetProperty("url", out var urlObj)
                || !urlObj.TryGetProperty("woff2", out var woff2El)
                || woff2El.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var url = woff2El.GetString();
            return IsAllowedRemoteUrl(url) ? url : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException or IOException)
        {
            if (ct.IsCancellationRequested) throw;
            return null;
        }
    }

    private static bool FileMatchesSha256(string lockedFolder, string relPath, string expectedSha256)
    {
        try
        {
            var full = ArtifactPath.Combine(lockedFolder, relPath);
            var fi = new FileInfo(full);
            if (!fi.Exists || fi.LinkTarget is not null || (fi.Attributes & FileAttributes.ReparsePoint) != 0 || fi.Length is 0 or > MaximumFontFileBytes)
                return false;
            var actual = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(full)));
            return string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsAllowedRemoteUrl(string? url)
        => !string.IsNullOrWhiteSpace(url)
           && (url.StartsWith(FontsourceCdnPrefix, StringComparison.OrdinalIgnoreCase)
               || url.StartsWith("https://api.fontsource.org/", StringComparison.OrdinalIgnoreCase));

    private static async Task<byte[]?> ReadBoundedBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is { } len && len > maxBytes)
            return null;

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;
            if (ms.Length + read > maxBytes) return null;
            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    private string CachedFontFilePath(string fontId, string subset, int weight, string style)
        => Path.Combine(_cacheRoot, "files", fontId, $"{SanitizeSlug(subset)}-{weight}-{SanitizeSlug(style)}.woff2");

    private static bool TryReadValidCachedWoff2(string path, int maxBytes, out byte[] bytes)
    {
        bytes = [];
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null || info.Length is 0 or > MaximumFontFileBytes || info.Length > maxBytes)
                return false;
            var raw = File.ReadAllBytes(path);
            if (!ArtifactFontCss.IsValidFontFileBytes(".woff2", raw))
                return false;
            bytes = raw;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryReadDiskCatalog(string path, DateTimeOffset now, out IReadOnlyList<ArtifactFontCatalogEntry>? entries, out bool isFresh)
    {
        entries = null;
        isFresh = false;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null || info.Length is 0 or > MaximumCatalogResponseBytes)
                return false;
            var raw = File.ReadAllBytes(path);
            entries = JsonSerializer.Deserialize(raw, ArtifactFontJsonContext.Default.ListArtifactFontCatalogEntry);
            if (entries is not { Count: > 0 })
                return false;
            isFresh = now - new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero) < CatalogTtl;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private void TryWriteDiskCatalog(string path, IReadOnlyList<ArtifactFontCatalogEntry> entries)
    {
        try
        {
            Directory.CreateDirectory(_cacheRoot);
            var json = JsonSerializer.SerializeToUtf8Bytes(entries.ToList(), ArtifactFontJsonContext.Default.ListArtifactFontCatalogEntry);
            SafeFile.WriteAllBytes(path, json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cache write.
        }
    }

    private static IReadOnlyList<ArtifactFontCatalogEntry> ParseFontsourceCatalog(byte[] jsonBytes)
    {
        using var doc = JsonDocument.Parse(jsonBytes);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<ArtifactFontCatalogEntry>(2048);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            if (ParseSingleEntry(el) is { } entry && seen.Add(entry.Id))
                list.Add(entry);
        }

        // Ensure all curated seed fonts remain discoverable even if renamed/omitted upstream.
        foreach (var seed in CuratedSeedCatalog)
        {
            if (seen.Add(seed.Id))
                list.Add(seed);
        }

        return list;
    }

    private static ArtifactFontCatalogEntry? ParseSingleEntry(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        var id = TryGetString(el, "id");
        var family = TryGetString(el, "family");
        if (!IsValidFontId(id) || string.IsNullOrWhiteSpace(family)) return null;

        var cleanId = id!.Trim().ToLowerInvariant();
        var category = NormalizeCategory(TryGetString(el, "category"));
        var weights = ReadIntArray(el, "weights");
        if (weights.Count == 0) weights = [400];
        var styles = ReadStringArray(el, "styles");
        if (styles.Count == 0) styles = ["normal"];
        var subsets = ReadStringArray(el, "subsets");
        var defSubset = SanitizeSlug(TryGetString(el, "defSubset") ?? subsets.FirstOrDefault() ?? "latin");
        if (subsets.Count == 0) subsets = [defSubset];
        var variable = el.TryGetProperty("variable", out var v) && v.ValueKind == JsonValueKind.True;
        var license = TryGetString(el, "license") is { Length: > 0 } lic ? lic.Trim() : "unknown";

        return new ArtifactFontCatalogEntry(
            Id: cleanId,
            Family: family.Trim(),
            Category: category,
            Weights: weights,
            Styles: styles,
            Subsets: subsets,
            DefSubset: defSubset,
            Variable: variable,
            License: license,
            Source: "fontsource",
            Curated: CuratedRank.ContainsKey(cleanId));
    }

    private static string PickPrimarySubset(ArtifactFontCatalogEntry? entry)
    {
        if (entry is null) return "latin";
        if (entry.Subsets.Contains("latin", StringComparer.OrdinalIgnoreCase)) return "latin";
        return string.IsNullOrWhiteSpace(entry.DefSubset) ? entry.Subsets.FirstOrDefault() ?? "latin" : entry.DefSubset;
    }

    private static int PickPreviewWeight(ArtifactFontCatalogEntry? entry)
    {
        if (entry is null || entry.Weights.Count == 0) return 400;
        if (entry.Weights.Contains(400)) return 400;
        return entry.Weights.OrderBy(w => Math.Abs(w - 400)).First();
    }

    private static IReadOnlyList<string> PickInstallSubsets(ArtifactFontCatalogEntry entry, IReadOnlyList<string>? requested)
    {
        if (requested is { Count: > 0 })
        {
            var normalized = requested.Select(SanitizeSlug).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var unsupported = normalized.Where(s => !entry.Subsets.Contains(s, StringComparer.OrdinalIgnoreCase)).ToArray();
            if (unsupported.Length > 0)
            {
                throw new ArgumentException(
                    $"Font `{entry.Family}` does not support subset(s): {string.Join(", ", unsupported)}. Available: {string.Join(", ", entry.Subsets)}.");
            }
            return normalized;
        }

        return [PickPrimarySubset(entry)];
    }

    private static IReadOnlyList<(int Weight, string Style)> PickInstallVariants(
        ArtifactFontCatalogEntry entry,
        IReadOnlyList<int>? requestedWeights,
        IReadOnlyList<string>? requestedStyles)
    {
        var availableWeights = entry.Weights.Count > 0 ? entry.Weights : [400];
        var availableStyles = entry.Styles.Count > 0 ? entry.Styles : ["normal"];
        var hasNormal = availableStyles.Contains("normal", StringComparer.OrdinalIgnoreCase);
        var hasItalic = availableStyles.Contains("italic", StringComparer.OrdinalIgnoreCase);

        int[] weights;
        if (requestedWeights is { Count: > 0 })
        {
            var distinct = requestedWeights.Distinct().OrderBy(static w => w).ToArray();
            var unsupported = distinct.Where(w => !availableWeights.Contains(w)).ToArray();
            if (unsupported.Length > 0)
            {
                throw new ArgumentException(
                    $"Font `{entry.Family}` does not support weight(s): {string.Join(", ", unsupported)}. Available: {string.Join(", ", availableWeights)}.");
            }
            weights = distinct;
        }
        else
        {
            int[] preferred = [400, 500, 600, 700];
            weights = preferred.Where(w => availableWeights.Contains(w)).ToArray();
            if (weights.Length == 0)
            {
                var regular = PickPreviewWeight(entry);
                var bold = availableWeights.OrderBy(w => Math.Abs(w - 700)).First();
                weights = regular == bold ? [regular] : [regular, bold];
            }
        }

        string[]? styles = null;
        if (requestedStyles is { Count: > 0 })
        {
            var distinctStyles = requestedStyles.Select(static s => s.Trim().ToLowerInvariant()).Where(static s => s.Length > 0).Distinct().ToArray();
            var unsupported = distinctStyles.Where(s => !availableStyles.Contains(s, StringComparer.OrdinalIgnoreCase)).ToArray();
            if (unsupported.Length > 0)
            {
                throw new ArgumentException(
                    $"Font `{entry.Family}` does not support style(s): {string.Join(", ", unsupported)}. Available: {string.Join(", ", availableStyles)}.");
            }
            styles = distinctStyles;
        }

        var list = new List<(int Weight, string Style)>();
        if (styles is { Length: > 0 })
        {
            foreach (var style in styles)
            {
                foreach (var weight in weights)
                    list.Add((weight, style));
            }
        }
        else
        {
            var primaryStyle = hasNormal ? "normal" : availableStyles[0].ToLowerInvariant();
            foreach (var weight in weights)
                list.Add((weight, primaryStyle));

            // Add regular & bold italic when supported so emphasis & headings render with true italics.
            if (hasItalic && primaryStyle == "normal" && requestedWeights is not { Count: > 0 })
            {
                if (weights.Contains(400)) list.Add((400, "italic"));
                if (weights.Contains(700)) list.Add((700, "italic"));
            }
        }

        return list;
    }

    private static string ResolveRights(string? license)
        => !string.IsNullOrWhiteSpace(license) && RedistributableLicenses.Contains(license.Trim())
            ? "redistributable"
            : "unknown";

    private static bool MatchesAllTerms(ArtifactFontCatalogEntry entry, string[] terms)
    {
        foreach (var term in terms)
        {
            if (!entry.Family.Contains(term, StringComparison.OrdinalIgnoreCase)
                && !entry.Id.Contains(term, StringComparison.OrdinalIgnoreCase)
                && !entry.Category.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static int RankMatch(ArtifactFontCatalogEntry entry, string query)
    {
        if (string.Equals(entry.Family, query, StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.Id, query, StringComparison.OrdinalIgnoreCase))
            return 0;
        if (entry.Family.StartsWith(query, StringComparison.OrdinalIgnoreCase)
            || entry.Id.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            return entry.Curated ? 1 : 2;
        return entry.Curated ? 3 : 4;
    }

    private static string? NormalizeCategoryFilter(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            "all" => null,
            "sans" or "sans-serif" => "sans-serif",
            "serif" => "serif",
            "mono" or "monospace" => "monospace",
            "display" => "display",
            "handwriting" => "handwriting",
            _ => raw.Trim().ToLowerInvariant(),
        };
    }

    private static string NormalizeCategory(string? raw) => (raw ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "serif" => "serif",
        "monospace" or "mono" => "monospace",
        "display" => "display",
        "handwriting" => "handwriting",
        _ => "sans-serif",
    };

    private static string SanitizeSlug(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch == '-') sb.Append(ch);
        }

        return sb.Length > 0 ? sb.ToString() : "latin";
    }

    private static string? TryGetString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;

    private static IReadOnlyList<int> ReadIntArray(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Array) return [];
        var list = new List<int>();
        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var v) && v is >= 100 and <= 1000)
                list.Add(v);
        }

        return list;
    }

    private static IReadOnlyList<string> ReadStringArray(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Array) return [];
        var list = new List<string>();
        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                list.Add(s.Trim().ToLowerInvariant());
        }

        return list;
    }

    private static ArtifactFontCatalogEntry Seed(string id, string family, string category, int[] weights, string[] styles, bool variable)
        => new(id, family, category, weights, styles, ["latin", "latin-ext"], "latin", variable, "unknown", "fontsource", Curated: true);

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,79}$", RegexOptions.CultureInvariant)]
    private static partial Regex FontIdRegex();
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(List<ArtifactFontCatalogEntry>))]
internal sealed partial class ArtifactFontJsonContext : JsonSerializerContext;
