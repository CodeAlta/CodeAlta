using System.Globalization;
using CodeAlta.Catalog.Worktrees;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Artifacts;

/// <summary>
/// The history git keeps of the folder of an artifact: the commits that changed it, and the folder as a commit has it.
/// </summary>
/// <remarks>
/// Git is run in the folder, with the configuration of its repository: only for a folder the person made theirs (a
/// folder of a project, a place they connected). A folder that is in no repository, or a computer without git, has no
/// history: nothing is listed, and nothing fails.
/// </remarks>
internal static class ArtifactGitHistory
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    // What separates the fields of a commit in what is asked of git: a character no name or subject holds.
    private const char Field = '\u001f';

    /// <summary>Gets a value indicating whether a revision is named as git names a commit: its whole id.</summary>
    /// <param name="revision">The revision.</param>
    /// <returns><see langword="true"/> for the 40 or 64 lowercase hexadecimal digits of a commit.</returns>
    public static bool IsCommit(string? revision) => revision is { Length: 40 or 64 } && revision.AsSpan().IndexOfAnyExcept("0123456789abcdef") < 0;

    /// <summary>Lists the commits that changed a folder, the latest first.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="limit">The most commits to give.</param>
    /// <param name="cancellationToken">A token to cancel the listing.</param>
    /// <param name="run">What runs git; git itself when null.</param>
    /// <returns>The commits; none when the folder is in no repository, when git is not there or does not answer.</returns>
    public static async ValueTask<IReadOnlyList<ArtifactStoreRevision>> ListAsync(string folder, int limit, CancellationToken cancellationToken, GitRunner? run = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        if (limit <= 0 || !Directory.Exists(folder)) return [];
        // (A signature is not checked: that runs the program the configuration of the repository names.)
        var answer = await (run ?? GitWorktreeService.RunGitAsync)(folder,
            ["log", "-z", "--no-show-signature", "-n", limit.ToString(CultureInfo.InvariantCulture), $"--format=%H{Field}%cI{Field}%an{Field}%s", "--", "."], Limit, cancellationToken).ConfigureAwait(false);
        if (!answer.Succeeded) return [];
        var revisions = new List<ArtifactStoreRevision>();
        foreach (var commit in answer.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = commit.Trim('\n', '\r').Split(Field);
            if (fields.Length != 4 || !IsCommit(fields[0])) continue;
            revisions.Add(new(fields[0], DateTimeOffset.TryParse(fields[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var written) ? written : null)
            {
                Author = fields[2].Length == 0 ? null : fields[2], Summary = fields[3].Length == 0 ? null : fields[3],
            });
        }

        return revisions;
    }

    /// <summary>Writes the artifact a folder was at a commit, as a zip.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="commit">The commit (<see cref="IsCommit"/>).</param>
    /// <param name="output">The stream the zip is written to.</param>
    /// <param name="cancellationToken">A token to cancel the reading.</param>
    /// <param name="run">What runs git; git itself when null.</param>
    /// <exception cref="FileNotFoundException">Git has no such commit of the folder.</exception>
    /// <exception cref="InvalidDataException">What the commit has of the folder is not an artifact that can be read.</exception>
    public static async ValueTask ReadAsync(string folder, string commit, Stream output, CancellationToken cancellationToken, GitRunner? run = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(output);
        if (!IsCommit(commit)) throw new ArgumentException($"'{commit}' is not the id of a commit.", nameof(commit));
        var staging = Path.Combine(Path.GetTempPath(), "codealta-artifact-history-" + Guid.NewGuid().ToString("N"));
        // (A folder of the user alone: what a commit has of a project is read by nobody else of this computer.)
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(staging);
        else Directory.CreateDirectory(staging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            // What the commit has of this folder (git writes out the folder it is run in, with the paths from it). It is
            // then read as every zip from outside is: what an artifact does not hold is refused, not unpacked.
            var tree = Path.Combine(staging, "tree.zip");
            var answer = await (run ?? GitWorktreeService.RunGitAsync)(folder, ["archive", "--format=zip", "-o", tree, commit], Limit, cancellationToken).ConfigureAwait(false);
            if (!answer.Succeeded || !File.Exists(tree)) throw new FileNotFoundException($"Git has no revision '{commit}' of the folder '{folder}'.", folder);
            var copy = Path.Combine(staging, "artifact");
            await using (var zip = new FileStream(tree, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var unpacked = ArtifactArchive.Unpack(zip, copy);
                if (!unpacked.Succeeded) throw new InvalidDataException(ArtifactDiskStore.Reasons($"The revision '{commit}' of the folder '{folder}' is not an artifact that can be read", unpacked.Problems));
            }

            var packed = ArtifactArchive.Pack(copy, output, includeReview: true);
            if (!packed.Succeeded) throw new InvalidDataException(ArtifactDiskStore.Reasons($"The revision '{commit}' of the folder '{folder}' is not an artifact that can be read", packed.Problems));
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* What stays is in the temporary folder of the user. */ }
        }
    }
}
