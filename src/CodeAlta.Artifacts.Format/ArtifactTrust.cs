using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace CodeAlta.Artifacts;

/// <summary>
/// What of an artifact a person has to trust before it is used: its C# plugin, the origins its page may reach, the
/// saving of files and the sessions it may create. The page itself needs no trust: it is always sandboxed.
/// </summary>
/// <param name="Hash">
/// The hash a trust is given to, in lowercase hexadecimal; null when nothing of the artifact needs trust. It changes
/// with any byte of the plugin and with any of the capabilities it covers, and with nothing else: editing the page,
/// its assets or its review record keeps a trust that was given.
/// </param>
/// <param name="PluginFiles">The files of the plugin, as paths relative to the artifact, sorted.</param>
/// <param name="Packages">The packages the sources of the plugin reference, each with its exact version.</param>
/// <param name="Network">The origins the page asks to reach.</param>
/// <param name="Downloads">Whether the page asks to save files.</param>
/// <param name="Sessions">Whether the artifact asks to create sessions.</param>
/// <param name="Problems">
/// Why the plugin cannot be trusted at all: what would be built is not what the hash covers. An artifact with such a
/// problem is shown without its plugin, and no trust is offered.
/// </param>
public sealed record ArtifactTrustSubject(string? Hash, IReadOnlyList<string> PluginFiles, IReadOnlyList<string> Packages, IReadOnlyList<string> Network, bool Downloads, bool Sessions, IReadOnlyList<ArtifactProblem> Problems)
{
    /// <summary>Gets a value indicating whether something of the artifact needs the trust of a person.</summary>
    public bool NeedsTrust => Hash is not null;

    /// <summary>Gets a value indicating whether a trust can be given: something needs it, and nothing forbids it.</summary>
    public bool CanBeTrusted => NeedsTrust && Problems.Count == 0;
}

/// <summary>Computes what a trust of an artifact covers.</summary>
public static partial class ArtifactTrust
{
    /// <summary>The folder of the C# plugin of an artifact.</summary>
    public const string PluginFolder = "plugin";

    /// <summary>The source of the plugin that is built when the manifest names none.</summary>
    public const string DefaultEntry = PluginFolder + "/plugin.cs";

    /// <summary>Gets the source of the plugin of an artifact that is built: the one its manifest names, or <see cref="DefaultEntry"/>.</summary>
    /// <param name="manifest">The manifest of the artifact.</param>
    /// <returns>The path of the source, relative to the artifact.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="manifest"/> is null.</exception>
    public static string EntryOf(ArtifactManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.Plugin?.Entry ?? DefaultEntry;
    }

    // Every character a compiler or a reader of lines ends a line on.
    private static readonly char[] LineBreaks = ['\n', '\r', '\u0085', '\u2028', '\u2029'];

    // The version of the way the hash is computed. A change of it asks every trust again.
    private const string HashVersion = "codealta.artifact.trust.v1";

    /// <summary>
    /// Reads what of an artifact folder needs trust, and computes the hash a trust is given to. What is hashed is what
    /// is built: every file under <c>plugin/</c>, the plugin member of the manifest, and the capabilities a trust
    /// covers. A source of the plugin that brings in anything from outside that folder is a problem, not a hash.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="manifest">Its manifest, of any version: code needs trust whatever the manifest says.</param>
    /// <returns>What needs trust, its hash, and why it cannot be trusted when it cannot.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is empty.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="manifest"/> is null.</exception>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    /// <exception cref="IOException">A file of the plugin cannot be read.</exception>
    public static ArtifactTrustSubject Describe(string folder, ArtifactManifest manifest)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(manifest);
        var root = Path.GetFullPath(folder);
        var problems = new List<ArtifactProblem>();
        var files = ArtifactArchive.ListContent(root, includeReview: true, problems).Where(static path => ArtifactPath.IsUnder(path, PluginFolder)).ToArray();
        // What the content tree says of the plugin folder, or of a file in it, is a problem of the trust.
        problems.RemoveAll(static problem => problem.Path is null || !(problem.Path.Equals(PluginFolder, StringComparison.OrdinalIgnoreCase) || ArtifactPath.IsUnder(problem.Path, PluginFolder)));
        // The folder of the code has one name, written one way: `Plugin/` is the same folder on one system and
        // another one on the next, where what is hashed would not be what is built.
        if (files.FirstOrDefault(static path => !path.StartsWith(PluginFolder + "/", StringComparison.Ordinal)) is { } misnamed)
            problems.Add(new("trust.folder", $"The code of an artifact is in a folder named `{PluginFolder}`, in lower case.", misnamed));
        Unlisted(root, files, problems);
        var network = (manifest.Capabilities?.Network ?? []).Where(static origin => origin is not null).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var downloads = manifest.Capabilities?.Downloads ?? false;
        var sessions = manifest.Capabilities?.Sessions ?? false;
        if (files.Length == 0 && manifest.Plugin is null && network.Length == 0 && !downloads && !sessions && problems.Count == 0)
            return new(null, [], [], [], false, false, []);

        var packages = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Field(hash, "version", HashVersion);
        // "No plugin member" and "a plugin member with nothing in it" are two manifests, and two hashes.
        Field(hash, "plugin", manifest.Plugin is null ? "0" : "1");
        Field(hash, "plugin.entry", manifest.Plugin?.Entry ?? string.Empty);
        Field(hash, "plugin.minHostApiVersion", manifest.Plugin?.MinHostApiVersion ?? string.Empty);
        foreach (var path in files)
        {
            var content = File.ReadAllBytes(ArtifactPath.Combine(root, path));
            Field(hash, "file", path);
            Field(hash, "sha256", Convert.ToHexStringLower(SHA256.HashData(content)));
            if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) ReadDirectives(path, content, files, packages, problems);
        }

        foreach (var origin in network) Field(hash, "network", origin);
        Field(hash, "downloads", downloads ? "1" : "0");
        Field(hash, "sessions", sessions ? "1" : "0");
        if (manifest.Plugin is { Entry: { } entry } && !files.Contains(entry, StringComparer.Ordinal))
            problems.Add(new("trust.entry", "The manifest names a plugin source that is not in the artifact.", entry));
        // What is built is a C# source: its directives are the ones that were read.
        else if (manifest.Plugin is { Entry: { } named } && !named.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            problems.Add(new("trust.entry", "The manifest names a plugin source that is not a C# source.", named));
        return new(Convert.ToHexStringLower(hash.GetHashAndReset()), files, [.. packages], network, downloads, sessions, problems);
    }

    // Everything that is on the disk under `plugin/` is in the hash, or is a problem: a file the content tree leaves
    // out (one a system adds by itself, such as `.DS_Store`) could be named by a source and built without being seen.
    private static void Unlisted(string root, string[] files, List<ArtifactProblem> problems)
    {
        var plugin = new DirectoryInfo(Path.Combine(root, PluginFolder));
        if (!plugin.Exists || plugin.LinkTarget is not null) return; // A link is a problem the content tree already told.
        var listed = files.ToHashSet(StringComparer.Ordinal);
        var reported = problems.Select(static problem => problem.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in plugin.EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.None }))
        {
            if (entry is DirectoryInfo) continue;
            var path = PluginFolder + "/" + Path.GetRelativePath(plugin.FullName, entry.FullName).Replace('\\', '/');
            if (!listed.Contains(path) && reported.Add(path))
                problems.Add(new("trust.unlisted", "A file under `plugin/` is not a file an artifact carries: remove it, so that everything a build could read is what the trust covers.", path));
        }
    }

    // The directives of a C# source: the lines that start with `#:`. Two are read, and what they bring is inside the
    // folder the hash covers or named with an exact version. Every other directive is refused: a property, an SDK or
    // a project changes what a build does in ways the files of the plugin do not show.
    private static void ReadDirectives(string path, byte[] content, string[] files, SortedSet<string> packages, List<ArtifactProblem> problems)
    {
        // A source is UTF-8: read as another encoding, its directives would not be the ones a build reads.
        if (content.AsSpan().StartsWith<byte>([0xFF, 0xFE]) || content.AsSpan().StartsWith<byte>([0xFE, 0xFF]) || content.AsSpan().Contains((byte)0))
        {
            problems.Add(new("trust.encoding", "A source of the plugin is not UTF-8 text.", path));
            return;
        }

        var folder = path[..path.LastIndexOf('/')];
        foreach (var raw in Encoding.UTF8.GetString(content).Split(LineBreaks))
        {
            var line = raw.TrimStart('\uFEFF').Trim().TrimStart('\uFEFF').TrimStart();
            if (!line.StartsWith("#:", StringComparison.Ordinal)) continue;
            var directive = line.AsSpan(2).TrimStart();
            var space = directive.IndexOfAny(' ', '\t');
            var name = (space < 0 ? directive : directive[..space]).ToString().ToLowerInvariant();
            var value = space < 0 ? string.Empty : directive[(space + 1)..].Trim().Trim('"').ToString();
            switch (name)
            {
                case "include":
                    if (Resolve(folder, value) is not { } included || !ArtifactPath.IsUnder(included, PluginFolder))
                        problems.Add(new("trust.include", $"`#:include {value}` brings in a file from outside `{PluginFolder}/`: the plugin of an artifact is built from its own folder only.", path));
                    else if (!included.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || !files.Contains(included, StringComparer.Ordinal))
                        problems.Add(new("trust.include", $"`#:include {value}` names a file that is not a C# source of the plugin.", path));
                    break;
                case "package":
                    if (ExactReference().IsMatch(value)) packages.Add(value);
                    else problems.Add(new("trust.package", $"`#:package {value}` names no exact version: write it as `Name@1.2.3`, so that the build takes the package the person saw.", path));
                    break;
                default:
                    problems.Add(new("trust.directive", $"`#:{name}` is not a directive the plugin of an artifact may use: only `#:include` and `#:package` are.", path));
                    break;
            }
        }
    }

    // The path an include names, relative to the artifact; null when it is rooted or leaves the artifact.
    private static string? Resolve(string folder, string include)
    {
        var normalized = include.Replace('\\', '/');
        if (normalized.Length == 0 || normalized[0] == '/' || normalized.Contains(':')) return null;
        var segments = new List<string>(folder.Split('/'));
        foreach (var segment in normalized.Split('/'))
        {
            if (segment is "" or ".") continue;
            if (segment != "..")
            {
                segments.Add(segment);
                continue;
            }

            if (segments.Count == 0) return null;
            segments.RemoveAt(segments.Count - 1);
        }

        var path = string.Join('/', segments);
        return ArtifactPath.IsSafe(path) ? path : null;
    }

    // One field of the hash: its name, the length of its value and its value, so that no two lists of fields give the same bytes.
    private static void Field(IncrementalHash hash, string name, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        hash.AppendData(Encoding.UTF8.GetBytes($"{name}:{bytes.Length}:"));
        hash.AppendData(bytes);
        hash.AppendData("\n"u8);
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}@[0-9]+(\.[0-9]+){1,3}(-[0-9A-Za-z.-]+)?$")]
    private static partial Regex ExactReference();
}
