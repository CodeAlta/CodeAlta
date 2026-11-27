namespace CodeAlta.Artifacts;

/// <summary>
/// The set of libraries CodeAlta gives the pages of artifacts (<see cref="ArtifactContent.LibraryPrefix"/>): a folder
/// that ships beside the application, with one folder per library, <c>&lt;name&gt;@&lt;major&gt;</c>, and a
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
