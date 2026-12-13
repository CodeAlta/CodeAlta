namespace CodeAlta.Core.IO;

/// <summary>
/// The host's private plugin installations and caches. A grant must neither be inside them nor
/// contain them. Check both spellings: a link can redirect the grant or the store itself.
/// </summary>
public sealed class PrivatePluginPaths
{
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly List<string> _roots = [];
    private readonly bool _unresolved;

    /// <summary>Captures the logical and physical roots for one policy or resource discovery.</summary>
    public PrivatePluginPaths(IEnumerable<string?> profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        foreach (var profile in profiles.OfType<string>().Where(static path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.Ordinal))
        {
            var store = Full(Path.Combine(profile, "external-plugins"));
            var cache = Full(Path.Combine(profile, "cache", "plugins"));
            _roots.Add(store);
            _roots.Add(cache);
            // A child (for example the build cache) can itself be a junction to a different volume.
            foreach (var path in new[] { store, Path.Combine(store, "packages"), Path.Combine(store, "staging"), Path.Combine(store, "state.json"),
                         cache, Path.Combine(cache, "git"), Path.Combine(cache, "build"), Path.Combine(cache, "build-locks") })
            {
                if (Resolve(path) is not { } real) _unresolved = true;
                else if (!_roots.Any(root => Inside(root, real))) _roots.Add(real);
            }
        }
    }

    /// <summary>True only for a path disjoint from the private trees, including through ancestor links.</summary>
    public bool Allows(string path)
    {
        if (_unresolved) return false;
        if (_roots.Count == 0) return true;
        var full = Full(path);
        return Disjoint(full) && Resolve(full) is { } real && Disjoint(real);
    }

    /// <summary>A broad home read must still deny every private tree it contains, including redirected ones.</summary>
    public bool CoveredByDenies(string home, IReadOnlyList<string> denied)
        => !_unresolved && Resolve(home) is { } real && _roots.All(root =>
            !Inside(root, home) && !Inside(root, real) && (!Inside(home, root) && !Inside(real, root)
                || denied.Any(folder => Inside(folder, root))));

    private bool Disjoint(string path) => !_roots.Any(root => Inside(root, path) || Inside(path, root));

    private static bool Inside(string root, string path)
        => path.Equals(root, Comparison) || path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, Comparison);

    private static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static string? Resolve(string full)
    {
        try { return Full(PhysicalPath.Resolve(full)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
