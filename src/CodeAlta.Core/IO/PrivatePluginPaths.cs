using System.Collections.Concurrent;

namespace CodeAlta.Core.IO;

/// <summary>
/// The host's private plugin installations and caches. A grant must neither be inside them nor
/// contain them. Check both spellings: a link can redirect the grant or the store itself.
/// </summary>
public sealed class PrivatePluginPaths
{
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly StringComparer Comparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly List<string> _roots = [];
    // Physical directories resolved during this discovery pass so sibling files only inspect their own segment.
    private readonly ConcurrentDictionary<string, string> _resolvedDirectories = new(Comparer);
    private readonly bool _unresolved;

    /// <summary>Captures the logical and physical roots for one policy or resource discovery.</summary>
    public PrivatePluginPaths(IEnumerable<string?> profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        foreach (var profile in profiles.OfType<string>().Where(static path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.Ordinal))
        {
            var fullProfile = Full(profile);
            var store = Full(Path.Combine(fullProfile, "external-plugins"));
            var cache = Full(Path.Combine(fullProfile, "cache", "plugins"));
            _roots.Add(store);
            _roots.Add(cache);

            if (Resolve(fullProfile, out var profileIsDir) is not { } realProfile)
            {
                _unresolved = true;
                continue;
            }

            if (profileIsDir) _resolvedDirectories.TryAdd(fullProfile, realProfile);

            // A child (for example the build cache) can itself be a junction to a different volume.
            if (ResolveChild(realProfile, "external-plugins", out var storeIsDir) is not { } realStore)
            {
                _unresolved = true;
            }
            else
            {
                AddRoot(realStore);
                if (storeIsDir)
                {
                    _resolvedDirectories.TryAdd(store, realStore);
                    foreach (var child in (string[])["packages", "staging", "state.json"])
                    {
                        if (ResolveChild(realStore, child, out _) is not { } realChild) _unresolved = true;
                        else AddRoot(realChild);
                    }
                }
            }

            if (ResolveChild(realProfile, "cache", out var cacheParentIsDir) is not { } realCacheParent)
            {
                _unresolved = true;
            }
            else if (cacheParentIsDir)
            {
                if (ResolveChild(realCacheParent, "plugins", out var cacheIsDir) is not { } realCache)
                {
                    _unresolved = true;
                }
                else
                {
                    AddRoot(realCache);
                    if (cacheIsDir)
                    {
                        _resolvedDirectories.TryAdd(cache, realCache);
                        foreach (var child in (string[])["git", "build", "build-locks"])
                        {
                            if (ResolveChild(realCache, child, out _) is not { } realChild) _unresolved = true;
                            else AddRoot(realChild);
                        }
                    }
                }
            }
            else
            {
                AddRoot(Full(Path.Combine(realCacheParent, "plugins")));
            }
        }
    }

    /// <summary>True only for a path disjoint from the private trees, including through ancestor links.</summary>
    public bool Allows(string path)
    {
        if (_unresolved) return false;
        if (_roots.Count == 0) return true;
        var full = Full(path);
        return Disjoint(full) && ResolveCached(full) is { } real && Disjoint(real);
    }

    /// <summary>A broad home read must still deny every private tree it contains, including redirected ones.</summary>
    public bool CoveredByDenies(string home, IReadOnlyList<string> denied)
        => !_unresolved && ResolveCached(Full(home)) is { } real && _roots.All(root =>
            !Inside(root, home) && !Inside(root, real) && (!Inside(home, root) && !Inside(real, root)
                || denied.Any(folder => Inside(folder, root))));

    private void AddRoot(string real)
    {
        if (!_roots.Any(root => Inside(root, real))) _roots.Add(real);
    }

    private string? ResolveCached(string full)
    {
        if (_resolvedDirectories.TryGetValue(full, out var cached)) return cached;
        string? resolved;
        bool isDirectory;
        var parent = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(parent) && Path.GetFileName(full) is { Length: > 0 } name)
        {
            var fullParent = Full(parent);
            if (!_resolvedDirectories.TryGetValue(fullParent, out var realParent))
            {
                realParent = Resolve(fullParent, out var parentIsDir);
                if (realParent is null) return Resolve(full, out _);
                if (parentIsDir) _resolvedDirectories.TryAdd(fullParent, realParent);
            }

            resolved = ResolveChild(realParent, name, out isDirectory);
        }
        else
        {
            resolved = Resolve(full, out isDirectory);
        }

        if (resolved is not null && isDirectory)
        {
            _resolvedDirectories.TryAdd(full, resolved);
        }

        return resolved;
    }

    private bool Disjoint(string path) => !_roots.Any(root => Inside(root, path) || Inside(path, root));

    private static bool Inside(string root, string path)
        => path.Equals(root, Comparison) || path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, Comparison);

    private static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static string? Resolve(string full, out bool isDirectory)
    {
        try { return Full(PhysicalPath.Resolve(full, out isDirectory)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            isDirectory = false;
            return null;
        }
    }

    private static string? ResolveChild(string resolvedParent, string segment, out bool isDirectory)
    {
        try { return Full(PhysicalPath.ResolveChild(resolvedParent, segment, out isDirectory)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            isDirectory = false;
            return null;
        }
    }
}
