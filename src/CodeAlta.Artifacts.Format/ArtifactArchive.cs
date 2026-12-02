using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace CodeAlta.Artifacts;

/// <summary>The most an artifact may hold. The same limits apply to a folder that is packed and to a zip that is unpacked.</summary>
public sealed record ArtifactArchiveLimits
{
    /// <summary>Gets the limits of CodeAlta.</summary>
    public static ArtifactArchiveLimits Default { get; } = new();

    /// <summary>Gets the most files an artifact holds.</summary>
    public int MaximumEntries { get; init; } = 2000;

    /// <summary>Gets the most bytes its files hold together, uncompressed.</summary>
    public long MaximumTotalBytes { get; init; } = 128L * 1024 * 1024;

    /// <summary>Gets the most bytes one file holds, uncompressed.</summary>
    public long MaximumFileBytes { get; init; } = 32L * 1024 * 1024;

    /// <summary>Gets the most bytes the page that opens holds.</summary>
    public long MaximumEntryBytes { get; init; } = 16L * 1024 * 1024;

    /// <summary>Gets the most bytes an image of the card holds.</summary>
    public long MaximumCardImageBytes { get; init; } = 2L * 1024 * 1024;

    /// <summary>Gets the most bytes an SVG icon of the card holds.</summary>
    public long MaximumCardIconBytes { get; init; } = 32L * 1024;
}

/// <summary>What packing or unpacking an artifact gave.</summary>
/// <param name="Problems">Why it was refused; empty when it succeeded. Nothing is left behind when it is refused.</param>
/// <param name="Files">The files written.</param>
/// <param name="Bytes">Their size together, uncompressed.</param>
public sealed record ArtifactArchiveResult(IReadOnlyList<ArtifactProblem> Problems, int Files, long Bytes)
{
    /// <summary>Gets a value indicating whether the artifact was packed or unpacked.</summary>
    public bool Succeeded => Problems.Count == 0;
}

/// <summary>
/// The two forms of an artifact and the way from one to the other: a folder, and a zip of that folder with the manifest
/// at its root. Both ways walk the same content tree and apply the same rules, so that a folder that was packed is
/// unpacked to the same files, also by a CodeAlta that does not have the plugin of its type.
/// </summary>
public static class ArtifactArchive
{
    /// <summary>The end of the name of an artifact in its zip form.</summary>
    public const string FileSuffix = ".alta-artifact.zip";

    // The time of every entry, so that the same folder gives the same zip.
    private static readonly DateTimeOffset EntryTime = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // The files a system adds to a folder by itself: they are no part of an artifact.
    private static readonly string[] SystemFileNames = [".DS_Store", "Thumbs.db", "desktop.ini"];

    /// <summary>
    /// Lists the content tree of an artifact folder: every file of it, as a path relative to it with forward slashes,
    /// in the order of a zip. The file in which the host keeps where the artifact came from, and the files a system
    /// adds by itself, are no part of it.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="includeReview">Whether the review record is part of the tree: it is for a save to a store, and
    /// not for a copy given to others unless asked.</param>
    /// <param name="problems">Receives why a file cannot be part of an artifact.</param>
    /// <returns>The paths, sorted.</returns>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    public static IReadOnlyList<string> ListContent(string folder, bool includeReview, List<ArtifactProblem> problems)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(problems);
        var root = Path.GetFullPath(folder);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"The artifact folder '{folder}' does not exist.");
        var reviewFolder = ReviewFolderOf(root);
        var paths = new List<string>();
        Walk(root, string.Empty);
        paths.Sort(StringComparer.Ordinal);
        return paths;

        void Walk(string directory, string prefix)
        {
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                var path = prefix + entry.Name;
                // A symbolic link or a junction. Other reparse points are files: those a sync client keeps in the cloud are such.
                if (entry.LinkTarget is not null)
                {
                    problems.Add(new("archive.link", "A link is not part of an artifact: its files are copied into it.", path));
                    continue;
                }

                if (entry is DirectoryInfo)
                {
                    if (!includeReview && prefix.Length == 0 && entry.Name.Equals(reviewFolder, StringComparison.OrdinalIgnoreCase)) continue;
                    Walk(entry.FullName, path + "/");
                    continue;
                }

                if (SystemFileNames.Contains(entry.Name, StringComparer.OrdinalIgnoreCase) || (prefix.Length == 0 && entry.Name.Equals(ArtifactPath.SourceFileName, StringComparison.OrdinalIgnoreCase))) continue;
                if (Refusal(path) is { } problem) problems.Add(problem);
                else paths.Add(path);
            }
        }
    }

    /// <summary>
    /// Computes a hash of the content of an artifact folder: of the path and of the bytes of every file of its content
    /// tree. Two folders with the same files have the same hash, whatever their dates, and any change of a file, of its
    /// name or of its place changes it. It is what says whether a folder is still the one that was read.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="includeReview">Whether the review record counts: see <see cref="ListContent"/>.</param>
    /// <returns>The hash, in lowercase hexadecimal.</returns>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    public static string ContentHash(string folder, bool includeReview)
    {
        var paths = ListContent(folder, includeReview, []);
        var root = Path.GetFullPath(folder);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> fileHash = stackalloc byte[SHA256.HashSizeInBytes];
        foreach (var path in paths)
        {
            using (var file = new FileStream(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                SHA256.HashData(file, fileHash);
            // The length of the path before it: no two lists of files give the same bytes.
            var name = Encoding.UTF8.GetBytes(path);
            hash.AppendData(Encoding.UTF8.GetBytes(name.Length + ":"));
            hash.AppendData(name);
            hash.AppendData(fileHash);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Packs an artifact folder into a zip. The same folder always gives the same bytes.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="output">The stream the zip is written to. It is left open.</param>
    /// <param name="includeReview">Whether the review record travels: see <see cref="ListContent"/>.</param>
    /// <param name="limits">The limits; those of CodeAlta when null.</param>
    /// <returns>What was packed, or why the folder is refused. What was written to the stream of a refused folder is not a zip to keep.</returns>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    public static ArtifactArchiveResult Pack(string folder, Stream output, bool includeReview, ArtifactArchiveLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        limits ??= ArtifactArchiveLimits.Default;
        var problems = new List<ArtifactProblem>();
        var paths = ListContent(folder, includeReview, problems);
        var root = Path.GetFullPath(folder);
        CheckContent(root, paths, limits, problems);
        // What is packed is an artifact: a manifest that is refused is not sent to anyone.
        if (problems.Count == 0) problems.AddRange(ArtifactManifestFile.Read(File.ReadAllBytes(Path.Combine(root, ArtifactManifest.FileName))).Problems);
        if (problems.Count > 0) return new(problems, 0, 0);

        long total = 0;
        var buffer = new byte[81920];
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        foreach (var path in paths)
        {
            using var source = new FileStream(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
            entry.LastWriteTime = EntryTime;
            using var target = entry.Open();
            long size = 0;
            int read;
            // The bytes are counted as they are copied: a file that grew since it was measured does not pass the limits.
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                size += read;
                total += read;
                if (SizeRefusal(path, size, limits) is { } tooLarge) return new([tooLarge], 0, 0);
                if (total > limits.MaximumTotalBytes) return new([TotalRefusal(limits)], 0, 0);
                target.Write(buffer, 0, read);
            }
        }

        return new([], paths.Count, total);
    }

    /// <summary>
    /// Unpacks the zip of an artifact into a folder that does not exist yet. Everything is checked while it is read,
    /// in a folder beside the target that takes its place only once the whole artifact was accepted.
    /// </summary>
    /// <param name="zipStream">The zip, which can be read and sought.</param>
    /// <param name="targetFolder">The folder to create. Its parent exists.</param>
    /// <param name="limits">The limits; those of CodeAlta when null.</param>
    /// <returns>What was unpacked, or why the zip is refused.</returns>
    /// <exception cref="IOException">The target folder exists.</exception>
    public static ArtifactArchiveResult Unpack(Stream zipStream, string targetFolder, ArtifactArchiveLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(zipStream);
        ArgumentException.ThrowIfNullOrEmpty(targetFolder);
        limits ??= ArtifactArchiveLimits.Default;
        // Without its last separator: the folder beside it is beside it, not inside it.
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetFolder));
        if (Directory.Exists(target) || File.Exists(target)) throw new IOException($"'{targetFolder}' exists: an artifact is unpacked into a new folder.");
        ZipArchive? zip = null;
        ZipArchiveEntry[] files;
        try
        {
            // The directory of a zip is read here, and its entries with it: a damaged one is refused before anything is written.
            zip = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
            // Counted before anything else, the entries of folders included: a zip of a million entries is not walked.
            if (zip.Entries.Count > limits.MaximumEntries)
            {
                var count = zip.Entries.Count;
                zip.Dispose();
                return new([new("archive.entries", $"An artifact holds at most {limits.MaximumEntries} files; this zip has {count} entries.")], 0, 0);
            }

            files = [.. zip.Entries.Where(static entry => !entry.FullName.EndsWith('/'))];
        }
        catch (InvalidDataException exception)
        {
            zip?.Dispose();
            return new([new("archive.zip", $"The file is not a zip: {exception.Message}")], 0, 0);
        }

        using (zip)
        {
            var problems = new List<ArtifactProblem>();
            var names = new List<string>(files.Length);
            foreach (var entry in files)
            {
                if (IsLink(entry)) problems.Add(new("archive.link", "A link is not part of an artifact.", entry.FullName));
                else if (Refusal(entry.FullName) is { } problem) problems.Add(problem);
                else names.Add(entry.FullName);
            }

            if (Collision(names) is { } collision) problems.Add(collision);
            // Written exactly so: a manifest under another spelling is found on one system and not on another.
            if (!names.Contains(ArtifactManifest.FileName, StringComparer.Ordinal)) problems.Add(new("archive.manifest", $"The zip has no `{ArtifactManifest.FileName}` at its root: it is not an artifact.", ArtifactManifest.FileName));
            if (problems.Count > 0) return new(problems, 0, 0);

            var staging = target + ".unpacking-" + Guid.NewGuid().ToString("N")[..8];
            try
            {
                Directory.CreateDirectory(staging);
                long total = 0;
                var buffer = new byte[81920];
                foreach (var entry in files)
                {
                    var path = Path.Combine(staging, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    long size = 0;
                    ArtifactProblem? refusal = null;
                    using (var source = entry.Open())
                    using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        int read;
                        // What a zip says of the size of an entry is not believed: the bytes are counted as they come out.
                        while (refusal is null && (read = source.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            size += read;
                            total += read;
                            refusal = SizeRefusal(entry.FullName, size, limits) ?? (total > limits.MaximumTotalBytes ? TotalRefusal(limits) : null);
                            if (refusal is null) file.Write(buffer, 0, read);
                        }
                    }

                    // Once the file is closed: a system that keeps an open file from being removed removes it now.
                    if (refusal is not null) return Refused(staging, refusal);
                }

                var manifest = ArtifactManifestFile.Read(File.ReadAllBytes(Path.Combine(staging, ArtifactManifest.FileName)));
                if (manifest.State == ArtifactManifestState.Invalid) return Refused(staging, [.. manifest.Problems]);
                if (EntryRefusal(staging, manifest.Manifest, limits) is { } entryTooLarge) return Refused(staging, entryTooLarge);
                Directory.Move(staging, target);
                return new([], files.Length, total);
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // Also an entry packed in a way this reader does not know: nothing of the zip is left.
                return Refused(staging, new ArtifactProblem("archive.read", $"The zip could not be unpacked: {exception.Message}"));
            }
        }
    }

    // What a content tree must be to be the zip of an artifact, beside what each of its paths must be: it has the
    // manifest, and it is within the limits. Returns the size of its files together.
    internal static long CheckContent(string root, IReadOnlyList<string> paths, ArtifactArchiveLimits limits, List<ArtifactProblem> problems)
    {
        if (!paths.Contains(ArtifactManifest.FileName, StringComparer.Ordinal)) problems.Add(new("archive.manifest", $"The folder has no `{ArtifactManifest.FileName}`: it is not an artifact.", ArtifactManifest.FileName));
        if (paths.Count > limits.MaximumEntries) problems.Add(new("archive.entries", $"An artifact holds at most {limits.MaximumEntries} files; this one has {paths.Count}."));
        if (Collision(paths) is { } collision) problems.Add(collision);
        long total = 0;
        foreach (var path in paths)
        {
            var size = new FileInfo(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar))).Length;
            total += size;
            if (SizeRefusal(path, size, limits) is { } tooLarge) problems.Add(tooLarge);
        }

        if (total > limits.MaximumTotalBytes) problems.Add(TotalRefusal(limits));
        return total;
    }

    private static ArtifactArchiveResult Refused(string staging, params ArtifactProblem[] problems)
    {
        try
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // What could not be removed is named by its suffix and holds nothing that was accepted.
        }

        return new(problems, 0, 0);
    }

    private static ArtifactProblem? Refusal(string path)
    {
        if (!ArtifactPath.IsSafe(path)) return new("archive.path", "The path is not one a file of an artifact can have: relative, with forward slashes, inside the artifact, and valid on every system.", path);
        return ArtifactPath.ForbiddenReason(path) is { } reason ? new("archive.forbidden", reason, path) : null;
    }

    // The limit of a file by what it is: the manifest, the comments of the review, the images of the card have their own.
    private static ArtifactProblem? SizeRefusal(string path, long size, ArtifactArchiveLimits limits)
    {
        if (path.Equals(ArtifactManifest.FileName, StringComparison.OrdinalIgnoreCase) && size > ArtifactManifest.MaximumBytes)
            return new("manifest.size", $"The manifest is larger than {ArtifactManifest.MaximumBytes / 1024} KiB.", path);
        if (path.EndsWith("/" + ArtifactReviewComments.FileName, StringComparison.OrdinalIgnoreCase) && !path.AsSpan(0, path.Length - ArtifactReviewComments.FileName.Length - 1).Contains('/') && size > ArtifactReviewComments.MaximumBytes)
            return new("review.size", $"The comments of a review are larger than {ArtifactReviewComments.MaximumBytes / (1024 * 1024)} MiB.", path);
        if (ArtifactPath.IsUnder(path, "card"))
        {
            var icon = path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);
            var most = Math.Min(icon ? limits.MaximumCardIconBytes : limits.MaximumCardImageBytes, limits.MaximumFileBytes);
            if (size > most) return new("archive.cardSize", $"{(icon ? "An SVG icon" : "An image")} of the card holds at most {most / 1024} KiB.", path);
        }

        return size > limits.MaximumFileBytes ? new("archive.fileSize", $"A file of an artifact holds at most {limits.MaximumFileBytes / (1024 * 1024)} MiB.", path) : null;
    }

    // The page that opens has a limit of its own, which only the manifest tells which file it is for.
    internal static ArtifactProblem? EntryRefusal(string root, ArtifactManifest? manifest, ArtifactArchiveLimits limits)
    {
        if (manifest?.Entry is not { } entry || !ArtifactPath.IsSafe(entry)) return null;
        var file = new FileInfo(Path.Combine(root, entry.Replace('/', Path.DirectorySeparatorChar)));
        return file.Exists && file.Length > limits.MaximumEntryBytes
            ? new("archive.entrySize", $"The page that opens holds at most {limits.MaximumEntryBytes / (1024 * 1024)} MiB.", entry)
            : null;
    }

    // Two paths that some system cannot keep apart: the same letters in another case, the same characters composed
    // another way, or a file where the other has a folder. Every folder on the way counts, not the files only.
    internal static ArtifactProblem? Collision(IReadOnlyList<string> paths)
    {
        var seen = new Dictionary<string, (string Spelling, bool Folder)>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            for (var slash = path.IndexOf('/'); ; slash = path.IndexOf('/', slash + 1))
            {
                var folder = slash >= 0;
                var spelling = folder ? path[..slash] : path;
                var key = spelling.Normalize(NormalizationForm.FormC).ToUpperInvariant();
                if (!seen.TryGetValue(key, out var other)) seen[key] = (spelling, folder);
                else if (other.Folder != folder || !string.Equals(other.Spelling, spelling, StringComparison.Ordinal) || !folder)
                    return new("archive.case", $"`{spelling}` and `{other.Spelling}` are the same path, or differ only by the case or the composition of their letters, which some systems cannot keep apart.", path);
                if (!folder) break;
            }
        }

        return null;
    }

    private static ArtifactProblem TotalRefusal(ArtifactArchiveLimits limits)
        => new("archive.size", $"The files of an artifact hold at most {limits.MaximumTotalBytes / (1024 * 1024)} MiB together.");

    // The type of file in the Unix mode a zip keeps in the high half of the external attributes: 0xA000 is a link.
    private static bool IsLink(ZipArchiveEntry entry) => ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000;

    // The review folder the manifest names, when the manifest can be read; the default otherwise.
    internal static string ReviewFolderOf(string root)
    {
        var manifestPath = Path.Combine(root, ArtifactManifest.FileName);
        if (!File.Exists(manifestPath) || new FileInfo(manifestPath).Length > ArtifactManifest.MaximumBytes) return "review";
        return ArtifactManifestFile.Read(File.ReadAllBytes(manifestPath)).Manifest?.Review?.Path is { } path && ArtifactPath.IsSafe(path) && !path.Contains('/') ? path : "review";
    }
}
