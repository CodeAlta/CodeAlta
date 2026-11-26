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

    // The version of the way the hash is computed. A change of it asks every trust again.
    private const string HashVersion = "codealta.artifact.trust.v1";

    /// <summary>
    /// Reads what of an artifact folder needs trust, and computes the hash a trust is given to. What is hashed is what
    /// is built: every file under <c>plugin/</c>, the plugin member of the manifest, and the capabilities a trust
    /// covers. A source of the plugin that brings in code from outside that folder is a problem, not a hash.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="manifest">Its manifest.</param>
    /// <returns>What needs trust, its hash, and why it cannot be trusted when it cannot.</returns>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    public static ArtifactTrustSubject Describe(string folder, ArtifactManifest manifest)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(manifest);
        var problems = new List<ArtifactProblem>();
        var files = ArtifactArchive.ListContent(folder, includeReview: true, problems).Where(static path => ArtifactPath.IsUnder(path, PluginFolder)).ToArray();
        problems.RemoveAll(static problem => problem.Path is null || !ArtifactPath.IsUnder(problem.Path, PluginFolder));
        var network = (manifest.Capabilities?.Network ?? []).Order(StringComparer.Ordinal).ToArray();
        var downloads = manifest.Capabilities?.Downloads ?? false;
        var sessions = manifest.Capabilities?.Sessions ?? false;
        if (files.Length == 0 && manifest.Plugin is null && network.Length == 0 && !downloads && !sessions && problems.Count == 0)
            return new(null, [], [], [], false, false, []);

        var root = Path.GetFullPath(folder);
        var packages = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Field(hash, "version", HashVersion);
        Field(hash, "plugin.entry", manifest.Plugin?.Entry ?? string.Empty);
        Field(hash, "plugin.minHostApiVersion", manifest.Plugin?.MinHostApiVersion ?? string.Empty);
        foreach (var path in files)
        {
            var content = File.ReadAllBytes(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)));
            Field(hash, "file", path);
            Field(hash, "sha256", Convert.ToHexStringLower(SHA256.HashData(content)));
            if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) ReadDirectives(path, content, packages, problems);
        }

        foreach (var origin in network) Field(hash, "network", origin);
        Field(hash, "downloads", downloads ? "1" : "0");
        Field(hash, "sessions", sessions ? "1" : "0");
        if (manifest.Plugin is { Entry: { } entry } && !files.Contains(entry, StringComparer.Ordinal))
            problems.Add(new("trust.entry", "The manifest names a plugin source that is not in the artifact.", entry));
        return new(Convert.ToHexStringLower(hash.GetHashAndReset()), files, [.. packages], network, downloads, sessions, problems);
    }

    // The directives of a C# source that bring something into its build. What they bring must be inside the folder
    // the hash covers, or named with an exact version: a build then compiles what the person saw.
    private static void ReadDirectives(string path, byte[] content, SortedSet<string> packages, List<ArtifactProblem> problems)
    {
        var folder = path[..path.LastIndexOf('/')];
        foreach (var raw in Encoding.UTF8.GetString(content).Split('\n'))
        {
            var line = raw.Trim().TrimStart('\uFEFF');
            if (!line.StartsWith("#:", StringComparison.Ordinal)) continue;
            var space = line.AsSpan().IndexOfAny(' ', '\t');
            var name = (space < 0 ? line : line[..space]).ToLowerInvariant();
            var value = space < 0 ? string.Empty : line[(space + 1)..].Trim().Trim('"');
            switch (name)
            {
                case "#:include":
                    if (Resolve(folder, value) is not { } included || !ArtifactPath.IsUnder(included, PluginFolder))
                        problems.Add(new("trust.include", $"`#:include {value}` brings in a file from outside `{PluginFolder}/`: the plugin of an artifact is built from its own folder only.", path));
                    break;
                case "#:package" or "#:sdk":
                    if (ExactReference().IsMatch(value)) packages.Add(value);
                    else problems.Add(new("trust.package", $"`{name} {value}` names no exact version: write it as `Name@1.2.3`, so that the build takes the package the person saw.", path));
                    break;
                case "#:project":
                    problems.Add(new("trust.project", $"`#:project {value}` builds a project from outside the artifact.", path));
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
