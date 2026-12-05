using CodeAlta.Core.IO;

namespace CodeAlta.Artifacts;

/// <summary>What checking an artifact folder gave.</summary>
/// <param name="Manifest">What reading its manifest gave.</param>
/// <param name="Trust">What of it needs trust; null when its manifest could not be read.</param>
/// <param name="Problems">Every static diagnostic found in the artifact (errors, warnings, and info), the manifest and trust included.</param>
/// <param name="Files">The files of its content tree.</param>
/// <param name="Bytes">Their size together.</param>
public sealed record ArtifactCheckResult(ArtifactManifestReadResult Manifest, ArtifactTrustSubject? Trust, IReadOnlyList<ArtifactProblem> Problems, int Files, long Bytes)
{
    /// <summary>Gets a value indicating whether the artifact has no blocking errors (warnings and info do not invalidate it).</summary>
    public bool IsValid => Problems.All(static problem => !problem.IsError);

    /// <summary>Gets the blocking error diagnostics.</summary>
    public IReadOnlyList<ArtifactProblem> Errors => [.. Problems.Where(static problem => problem.IsError)];

    /// <summary>Gets the non-blocking warning and informational diagnostics.</summary>
    public IReadOnlyList<ArtifactProblem> Warnings => [.. Problems.Where(static problem => !problem.IsError)];
}

/// <summary>
/// Checks an artifact folder as a whole, without changing it: its manifest, the files its manifest names, its content
/// tree as a pack would take it, its review record and what a trust would cover. It is what tells a person, or an
/// agent, why an artifact would not open, pack or be trusted, before any of these is tried.
/// </summary>
public static class ArtifactCheck
{
    /// <summary>Checks an artifact folder.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="limits">The limits; those of CodeAlta when null.</param>
    /// <returns>What was read and everything that is wrong.</returns>
    /// <exception cref="ArgumentException"><paramref name="folder"/> is empty.</exception>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    /// <exception cref="IOException">A file of the artifact cannot be read.</exception>
    public static ArtifactCheckResult Run(string folder, ArtifactArchiveLimits? limits = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        limits ??= ArtifactArchiveLimits.Default;
        var root = Path.GetFullPath(folder);
        var problems = new List<ArtifactProblem>();
        var paths = ArtifactArchive.ListContent(root, includeReview: true, problems);
        var bytes = ArtifactArchive.CheckContent(root, paths, limits, problems);

        // Only a manifest that is a file of the content tree is read: one that is a link is a problem already told, not a file to follow.
        var manifestFile = new FileInfo(Path.Combine(root, ArtifactManifest.FileName));
        if (!paths.Contains(ArtifactManifest.FileName, StringComparer.Ordinal)) return new(new(null, ArtifactManifestState.Invalid, []), null, problems, paths.Count, bytes);
        var read = manifestFile.Length > ArtifactManifest.MaximumBytes
            ? new ArtifactManifestReadResult(null, ArtifactManifestState.Invalid, [])
            : ArtifactManifestFile.Read(SafeFile.ReadAllBytes(manifestFile.FullName) ?? []);
        problems.AddRange(read.Problems);
        if (read.Manifest is not { } manifest || read.State is ArtifactManifestState.Invalid) return new(read, null, problems, paths.Count, bytes);
        // Code needs trust whatever the version of the manifest: a newer one says nothing else this version can check.
        if (read.State is ArtifactManifestState.Newer)
        {
            var newerTrust = ArtifactTrust.Describe(root, manifest);
            problems.AddRange(newerTrust.Problems.Where(problem => !problems.Contains(problem)));
            return new(read, newerTrust, problems, paths.Count, bytes);
        }

        if (ArtifactArchive.EntryRefusal(root, manifest, limits) is { } entryTooLarge) problems.Add(entryTooLarge);

        void Named(string member, string? path)
        {
            if (path is not null && ArtifactPath.IsSafe(path) && !paths.Contains(path, StringComparer.Ordinal))
                problems.Add(new("check.missing", $"`{member}` names a file that is not in the artifact.", path));
        }

        Named("entry", manifest.Entry);
        Named("card.banner", manifest.Card?.Banner);
        if (manifest.Card?.Icon is { } icon && icon.Contains('/')) Named("card.icon", icon);

        var reviewFolder = manifest.Review?.Path ?? "review";
        var commentsPath = reviewFolder + "/" + ArtifactReviewComments.FileName;
        if (paths.Contains(commentsPath, StringComparer.Ordinal)) problems.AddRange(ArtifactReview.Load(Path.Combine(root, reviewFolder.Replace('/', Path.DirectorySeparatorChar))).Problems);

        var trust = ArtifactTrust.Describe(root, manifest);
        // What the content tree already said of a file of the plugin is not said twice.
        problems.AddRange(trust.Problems.Where(problem => !problems.Contains(problem)));

        // Non-blocking shared static analyzers (spatial board layout & offline HTML/CSS portability).
        var pathSet = new HashSet<string>(paths, StringComparer.Ordinal);
        ArtifactBoardCheck.Run(root, pathSet, problems);
        ArtifactWebCheck.Run(root, manifest, pathSet, problems);
        return new(read, trust, problems, paths.Count, bytes);
    }
}
