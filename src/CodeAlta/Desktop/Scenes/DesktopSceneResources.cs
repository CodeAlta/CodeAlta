using System.Security.Cryptography;
using CodeAlta.Catalog.Scenes;
using CodeAlta.Core.IO;
using NeoAstra;

namespace CodeAlta.Desktop.Scenes;

/// <summary>
/// Serves validated session scene assets on <c>app://codealta/_scenes/&lt;asset-token&gt;</c> without widening the
/// application CSP. Every URL token maps to one exact validated file and content SHA-256; arbitrary path traversal
/// is impossible, stale tokens are revoked on edit/delete, and SVGs are served exclusively from sanitized bytes.
/// </summary>
internal sealed class DesktopSceneResources : INeoResourceProvider
{
    /// <summary>URL path prefix routed to this provider inside <c>DesktopStartupResources</c>.</summary>
    internal const string Prefix = "/_scenes/";

    private const int MaximumPublishedTokens = 4096;

    private static readonly IReadOnlyDictionary<string, string> ResponseHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["X-Content-Type-Options"] = "nosniff",
        ["Content-Security-Policy"] = "default-src 'none'; sandbox",
        ["Cache-Control"] = "private, max-age=3600",
    };

    private sealed record PublishedAsset(
        string Token,
        string SceneRef,
        SceneAssetRole Role,
        string FullPath,
        string TrustedScopeRoot,
        string ContentType,
        string Sha256,
        bool IsSvg);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, PublishedAsset> _byToken = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _byCompositeKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _sanitizedSvgCache = new(StringComparer.Ordinal);

    /// <summary>
    /// Publishes an asset of <paramref name="entry"/> and returns its opaque <c>/_scenes/&lt;token&gt;</c> path,
    /// or <see langword="null"/> when the scene has no asset for <paramref name="role"/>.
    /// </summary>
    internal string? Publish(SceneCatalogEntry entry, SceneAssetRole role)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!entry.Assets.TryGetValue(role, out var asset)) return null;

        var compositeKey = $"{entry.Ref.Canonical}|{(int)role}|{asset.FullPath}|{asset.Sha256}";
        lock (_gate)
        {
            if (_byCompositeKey.TryGetValue(compositeKey, out var existingToken) && _byToken.ContainsKey(existingToken))
                return Prefix + existingToken;

            // Revoke any older token for the same (sceneRef, role) so edited assets never linger.
            RevokeRoleLocked(entry.Ref.Canonical, role);

            if (_byToken.Count >= MaximumPublishedTokens)
            {
                _byToken.Clear();
                _byCompositeKey.Clear();
                _sanitizedSvgCache.Clear();
            }

            var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var isSvg = asset.ContentType.StartsWith("image/svg+xml", StringComparison.OrdinalIgnoreCase);
            var published = new PublishedAsset(
                token,
                entry.Ref.Canonical,
                role,
                asset.FullPath,
                entry.TrustedScopeRoot,
                asset.ContentType,
                asset.Sha256,
                isSvg);

            _byToken[token] = published;
            _byCompositeKey[compositeKey] = token;
            return Prefix + token;
        }
    }

    /// <summary>Revokes all tokens belonging to <paramref name="canonicalSceneRef"/>.</summary>
    internal void RevokeScene(string canonicalSceneRef)
    {
        if (string.IsNullOrWhiteSpace(canonicalSceneRef)) return;
        lock (_gate)
        {
            var tokens = _byToken.Values
                .Where(a => string.Equals(a.SceneRef, canonicalSceneRef, StringComparison.Ordinal))
                .Select(static a => a.Token)
                .ToArray();
            foreach (var t in tokens) RemoveTokenLocked(t);
        }
    }

    /// <summary>Revokes every published token (for example, on safe-mode reset or shutdown).</summary>
    internal void Clear()
    {
        lock (_gate)
        {
            _byToken.Clear();
            _byCompositeKey.Clear();
            _sanitizedSvgCache.Clear();
        }
    }

    /// <inheritdoc />
    public NeoResourceResponse? GetResponse(NeoResourceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var head = request.Method.Equals("HEAD", StringComparison.OrdinalIgnoreCase);
        if (!head && !request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase))
            return NeoResourceResponse.Empty(405, "Method Not Allowed");

        var path = request.Uri.AbsolutePath;
        if (!path.StartsWith(Prefix, StringComparison.Ordinal)) return NeoResourceResponse.Empty(404, "Not Found");
        var token = path[Prefix.Length..];
        if (token.Length is 0 or > 64 || token.IndexOf('/') >= 0) return NeoResourceResponse.Empty(404, "Not Found");

        PublishedAsset? asset;
        lock (_gate)
        {
            _byToken.TryGetValue(token, out asset);
        }

        if (asset is null) return NeoResourceResponse.Empty(404, "Not Found");

        try
        {
            LinkFreePath.Check(asset.TrustedScopeRoot, asset.FullPath);
            if (!File.Exists(asset.FullPath)) return NeoResourceResponse.Empty(404, "Not Found");

            var maxBytes = SceneRasterInspector.MaxBytesFor(asset.Role);
            var info = new FileInfo(asset.FullPath);
            if (info.Length > maxBytes) return NeoResourceResponse.Empty(404, "Not Found");

            if (head) return NeoResourceResponse.FromBytes(default, asset.ContentType, ResponseHeaders);

            if (asset.IsSvg)
            {
                lock (_gate)
                {
                    if (_sanitizedSvgCache.TryGetValue(asset.Sha256, out var cached))
                        return NeoResourceResponse.FromBytes(cached, asset.ContentType, ResponseHeaders);
                }

                var raw = File.ReadAllBytes(asset.FullPath);
                if (!SceneSvgSanitizer.TrySanitize(raw, out var clean, out _) || clean is null)
                    return NeoResourceResponse.Empty(404, "Not Found");

                var actualSha = Convert.ToHexStringLower(SHA256.HashData(clean));
                if (!string.Equals(actualSha, asset.Sha256, StringComparison.Ordinal))
                    return NeoResourceResponse.Empty(404, "Not Found");

                lock (_gate)
                {
                    if (_sanitizedSvgCache.Count < 256) _sanitizedSvgCache[asset.Sha256] = clean;
                }

                return NeoResourceResponse.FromBytes(clean, asset.ContentType, ResponseHeaders);
            }

            var bytes = File.ReadAllBytes(asset.FullPath);
            var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!string.Equals(sha, asset.Sha256, StringComparison.Ordinal))
                return NeoResourceResponse.Empty(404, "Not Found");

            return NeoResourceResponse.FromBytes(bytes, asset.ContentType, ResponseHeaders);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return NeoResourceResponse.Empty(404, "Not Found");
        }
    }

    private void RevokeRoleLocked(string sceneRef, SceneAssetRole role)
    {
        var stale = _byToken.Values
            .Where(a => a.Role == role && string.Equals(a.SceneRef, sceneRef, StringComparison.Ordinal))
            .Select(static a => a.Token)
            .ToArray();
        foreach (var t in stale) RemoveTokenLocked(t);
    }

    private void RemoveTokenLocked(string token)
    {
        if (!_byToken.Remove(token, out var removed)) return;
        var key = $"{removed.SceneRef}|{(int)removed.Role}|{removed.FullPath}|{removed.Sha256}";
        _byCompositeKey.Remove(key);
    }
}
