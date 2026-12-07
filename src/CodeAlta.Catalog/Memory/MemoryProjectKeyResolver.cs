using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Catalog.SessionMoves;
using CodeAlta.Catalog.Worktrees;
using CodeAlta.Core.IO;

namespace CodeAlta.Catalog.Memory;

/// <summary>
/// Resolves a stable repository-aware memory key for a project folder, sharing one memory folder across all git
/// worktrees and monorepo sub-projects of the same repository while preventing orphaned memories when a remote URL
/// is added or changed.
/// </summary>
public sealed class MemoryProjectKeyResolver
{
    private const string IdentitiesFileName = "identities.json";
    private readonly string _projectsMemoryRoot;
    private readonly ConcurrentDictionary<string, string> _cache = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly FilePathLocks _locks = new();

    /// <summary>Creates a resolver rooted under <paramref name="memoryRoot"/> (typically <c>~/.alta/memory</c>).</summary>
    public MemoryProjectKeyResolver(string memoryRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(memoryRoot);
        _projectsMemoryRoot = Path.Combine(memoryRoot, "projects");
    }

    /// <summary>Resolves (and caches) the stable project memory key for <paramref name="projectPath"/>.</summary>
    public async Task<string?> ResolveAsync(string? projectPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(projectPath)) return null;
        string canonicalPath;
        try
        {
            canonicalPath = PhysicalPath.Canonical(projectPath);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (_cache.TryGetValue(canonicalPath, out var cached))
        {
            return cached;
        }

        var remoteKey = await TryReadRepositoryKeyAsync(canonicalPath, cancellationToken).ConfigureAwait(false);
        var commonGitDir = TryReadCommonGitDir(canonicalPath);

        // Scan existing project memory folders for any matching stored identity so adding/changing a remote never orphans memory.
        var matchedKey = TryMatchExistingKey(remoteKey, commonGitDir, canonicalPath);
        var resolvedKey = matchedKey ?? ComputeNewKey(remoteKey, commonGitDir, canonicalPath);

        _cache[canonicalPath] = resolvedKey;
        return resolvedKey;
    }

    /// <summary>Returns a previously cached key synchronously without spawning git processes.</summary>
    public string? TryGetCached(string? projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath)) return null;
        try
        {
            return _cache.TryGetValue(PhysicalPath.Canonical(projectPath), out var key) ? key : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Records the current identities (normalized remote URL, common git dir, canonical path) inside the project's
    /// memory folder so future lookups resolve to the same key even if the remote URL changes later.
    /// </summary>
    public async Task RecordIdentitiesAsync(string projectKey, string projectPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        var canonicalPath = PhysicalPath.Canonical(projectPath);
        var remoteKey = await TryReadRepositoryKeyAsync(canonicalPath, cancellationToken).ConfigureAwait(false);
        var commonGitDir = TryReadCommonGitDir(canonicalPath);

        var folder = Path.Combine(_projectsMemoryRoot, projectKey);
        Directory.CreateDirectory(folder);
        var identitiesPath = Path.Combine(folder, IdentitiesFileName);
        var lockPath = Path.Combine(folder, ".identities.lock");

        using var processLock = await _locks.AcquireAsync(lockPath, cancellationToken).ConfigureAwait(false);
        await using var fileLock = await LockFile.AcquireAsync(lockPath, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);

        var doc = ReadIdentities(identitiesPath) ?? new ProjectIdentityDocument();
        var changed = false;
        if (remoteKey is not null && AddUnique(doc.RemoteKeys, remoteKey)) changed = true;
        if (commonGitDir is not null && AddUnique(doc.CommonGitDirs, commonGitDir)) changed = true;
        if (AddUnique(doc.Paths, canonicalPath)) changed = true;

        if (changed || !File.Exists(identitiesPath))
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(doc, MemoryIdentityJsonContext.Default.ProjectIdentityDocument);
            await SafeFile.WritePrivateBytesAsync(identitiesPath, bytes, hideOnWindows: false, cancellationToken).ConfigureAwait(false);
        }

        _cache[canonicalPath] = projectKey;
    }

    /// <summary>Clears the in-memory path cache (useful in tests).</summary>
    public void ClearCache() => _cache.Clear();

    private string? TryMatchExistingKey(string? remoteKey, string? commonGitDir, string canonicalPath)
    {
        if (!Directory.Exists(_projectsMemoryRoot)) return null;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(_projectsMemoryRoot).Order(StringComparer.Ordinal))
            {
                var info = new DirectoryInfo(dir);
                if (info.LinkTarget is not null) continue;
                var identities = ReadIdentities(Path.Combine(dir, IdentitiesFileName));
                if (identities is null) continue;

                if (remoteKey is not null && identities.RemoteKeys.Contains(remoteKey, StringComparer.Ordinal))
                {
                    return info.Name;
                }

                if (commonGitDir is not null && identities.CommonGitDirs.Contains(commonGitDir, PathComparer))
                {
                    return info.Name;
                }

                if (identities.Paths.Contains(canonicalPath, PathComparer))
                {
                    return info.Name;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return null;
    }

    private static string ComputeNewKey(string? remoteKey, string? commonGitDir, string canonicalPath)
    {
        var seed = remoteKey ?? commonGitDir ?? (OperatingSystem.IsWindows() ? canonicalPath.ToLowerInvariant() : canonicalPath);
        var labelSource = remoteKey is not null
            ? remoteKey.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "repo"
            : Path.GetFileName(canonicalPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var slug = SanitizeSlug(labelSource, maxLength: 32);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(seed)))[..12];
        return $"{slug}-{hash}";
    }

    private static async Task<string?> TryReadRepositoryKeyAsync(string folder, CancellationToken cancellationToken)
    {
        try
        {
            return await RepositoryKey.ReadAsync(folder, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? TryReadCommonGitDir(string folder)
    {
        try
        {
            var common = GitWorktreeService.FindCommonDirectory(folder);
            return string.IsNullOrWhiteSpace(common) ? null : PhysicalPath.Canonical(common);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static ProjectIdentityDocument? ReadIdentities(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize(File.ReadAllBytes(path), MemoryIdentityJsonContext.Default.ProjectIdentityDocument);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static bool AddUnique(List<string> list, string value)
    {
        if (list.Contains(value, PathComparer)) return false;
        list.Add(value);
        return true;
    }

    private static string SanitizeSlug(string? raw, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "project";
        var sb = new StringBuilder(Math.Min(raw.Length, maxLength));
        var lastDash = false;
        foreach (var ch in raw.ToLowerInvariant())
        {
            if (sb.Length >= maxLength) break;
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(ch);
                lastDash = false;
            }
            else if (!lastDash && sb.Length > 0)
            {
                sb.Append('-');
                lastDash = true;
            }
        }

        var slug = sb.ToString().Trim('-');
        return slug.Length == 0 ? "project" : slug;
    }

    private static StringComparer PathComparer
        => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
}

internal sealed class ProjectIdentityDocument
{
    [JsonPropertyName("remote_keys")]
    public List<string> RemoteKeys { get; set; } = [];

    [JsonPropertyName("common_git_dirs")]
    public List<string> CommonGitDirs { get; set; } = [];

    [JsonPropertyName("paths")]
    public List<string> Paths { get; set; } = [];
}

[JsonSerializable(typeof(ProjectIdentityDocument))]
internal sealed partial class MemoryIdentityJsonContext : JsonSerializerContext
{
}
