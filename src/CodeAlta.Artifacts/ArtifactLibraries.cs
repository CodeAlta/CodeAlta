using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodeAlta.Artifacts;

/// <summary>
/// Where the set of libraries CodeAlta gives the pages of artifacts is (<see cref="ArtifactContent.LibraryPrefix"/>): a
/// folder that ships beside the application, with one folder per library, <c>&lt;name&gt;@&lt;major&gt;</c>, and a
/// <c>manifest.json</c> that names each file with its SHA-256.
/// </summary>
public static class ArtifactLibraries
{
    /// <summary>The name of the file of the set that says what it holds.</summary>
    public const string ManifestFileName = "manifest.json";

    /// <summary>Finds the set that ships with this application.</summary>
    /// <returns>Its folder; null when the application ships none.</returns>
    public static string? ShippedFolder()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "content", "artifact-vendor");
        return File.Exists(Path.Combine(folder, ManifestFileName)) ? folder : null;
    }
}

/// <summary>A library of the set of the host.</summary>
/// <param name="Id">Its name and its major version, as <c>echarts@6</c>: the folder it is served from.</param>
/// <param name="Version">Its exact version.</param>
/// <param name="License">The license it is given under; null when its package names none.</param>
/// <param name="Files">Its files by their path in its folder, with the SHA-256 of each.</param>
public sealed record ArtifactLibrary(string Id, string Version, string? License, IReadOnlyDictionary<string, string> Files)
{
    /// <summary>Gets the SHA-256 of the library: the one of its files together (<see cref="ArtifactLibraryFiles.Digest"/>).</summary>
    public string Sha256 { get; } = ArtifactLibraryFiles.Digest(Files);
}

/// <summary>The set of libraries of the host, as its manifest describes it.</summary>
public sealed partial class ArtifactLibrarySet
{
    private const int MaximumManifestBytes = 1024 * 1024;

    private ArtifactLibrarySet(string folder, IReadOnlyDictionary<string, ArtifactLibrary> libraries) => (Folder, Libraries) = (folder, libraries);

    /// <summary>Gets the folder of the set.</summary>
    public string Folder { get; }

    /// <summary>Gets the libraries, by their name and major version.</summary>
    public IReadOnlyDictionary<string, ArtifactLibrary> Libraries { get; }

    /// <summary>Reads the set of a folder.</summary>
    /// <param name="folder">The folder; null for none.</param>
    /// <returns>The set; null when there is no folder, or when its manifest is not one: a set that cannot be read gives nothing.</returns>
    public static ArtifactLibrarySet? Load(string? folder)
    {
        if (folder is null) return null;
        try
        {
            var file = new FileInfo(Path.Combine(folder, ArtifactLibraries.ManifestFileName));
            if (!file.Exists || file.Length > MaximumManifestBytes) return null;
            using var document = JsonDocument.Parse(File.ReadAllBytes(file.FullName));
            var libraries = new Dictionary<string, ArtifactLibrary>(StringComparer.Ordinal);
            foreach (var library in document.RootElement.GetProperty("libraries").EnumerateObject())
            {
                var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
                foreach (var entry in library.Value.GetProperty("files").EnumerateObject())
                {
                    if (!ArtifactPath.IsSafe(entry.Name) || entry.Value.GetString() is not { } sha256 || !Sha256().IsMatch(sha256)) return null;
                    files[entry.Name] = sha256;
                }

                if (!ArtifactLibraryFiles.IsId(library.Name) || files.Count == 0 || library.Value.GetProperty("version").GetString() is not { Length: > 0 } version) return null;
                libraries[library.Name] = new(library.Name, version, library.Value.TryGetProperty("license", out var license) ? license.GetString() : null, files);
            }

            return new(Path.GetFullPath(folder), libraries);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256();
}
