using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using CodeAlta.Core.Processes;

namespace CodeAlta.Desktop.Rpc;

/// <summary>What a page of history is asked for, once its request was checked.</summary>
/// <param name="FirstParent">Follows only the first parent of a merge: what happened on the branch itself.</param>
/// <param name="Words">Texts the message holds, all of them, ignoring case.</param>
/// <param name="Author">A text the name or the address of the author holds, ignoring case.</param>
/// <param name="PathSpecs">What the commits changed, as git names paths.</param>
/// <param name="Skip">How many commits of the walk were given before.</param>
/// <param name="Limit">The commits this page holds at most.</param>
internal sealed record GitHistoryQuery(bool FirstParent, IReadOnlyList<string> Words, string? Author, IReadOnlyList<string> PathSpecs, int Skip, int Limit)
{
    /// <summary>
    /// Gets whether the commits are joined by lines, and are put in order for it. What a search found is not, and is shown as
    /// soon as it is found.
    /// </summary>
    public bool Joined => Words.Count == 0 && Author is null && PathSpecs.Count == 0;
}

/// <summary>
/// Walks the history of a repository with <c>git log</c>, giving the commits as git finds them: a search in a large
/// repository shows what it found long before it ends, and it ends when nobody reads it any more.
/// </summary>
internal static class ProjectGitHistory
{
    /// <summary>The commits of one page at most.</summary>
    internal const int MaximumPage = 1000;

    /// <summary>
    /// The commits a page takes beyond its limit at most, so that it does not end between commits of one date: only together
    /// can they be put in order. An import can give one date to a whole history, which is then cut nevertheless.
    /// </summary>
    internal const int MaximumOverrun = 5000;

    private const char Field = '\u001f', Record = '\u001e';

    /// <summary>
    /// The arguments of the walk; the commits it starts from are read from the input. The order is git's own, by date:
    /// it is the one that starts printing at once, where <c>--topo-order</c> would first walk the whole history. It leaves
    /// open which of two commits of one second comes first: <see cref="ChildrenFirst"/> puts those in order.
    /// </summary>
    internal static string[] Arguments(GitHistoryQuery query)
    {
        List<string> arguments =
        [
            "log", "--no-show-signature", "--no-color", "--format=%H%x1f%h%x1f%P%x1f%an%x1f%cI%x1f%s%x1e",
            // One more than the page can hold says whether there are older ones.
            "--max-count=" + (query.Limit + (query.Joined ? MaximumOverrun : 0) + 1).ToString(CultureInfo.InvariantCulture),
        ];
        if (query.Skip > 0) arguments.Add("--skip=" + query.Skip.ToString(CultureInfo.InvariantCulture));
        if (query.FirstParent) arguments.Add("--first-parent");
        if (query.Words.Count > 0 || query.Author is not null) arguments.AddRange(["--fixed-strings", "--regexp-ignore-case", "--all-match"]);
        // Each value is part of its option: a text that starts with a hyphen is never an option of its own.
        foreach (var word in query.Words) arguments.Add("--grep=" + word);
        if (query.Author is { } author) arguments.Add("--author=" + author);
        arguments.AddRange(["--stdin", "--", .. query.PathSpecs]);
        return [.. arguments];
    }

    /// <summary>
    /// The pathspecs of a searched path: the file or folder of that name when the work tree has it, otherwise every
    /// file and folder whose path holds the text, where <c>*</c> stands for anything.
    /// </summary>
    internal static string[] PathSpecs(string workTree, string path)
    {
        var name = path.Replace('\\', '/').Trim('/');
        if (name.Length == 0) return [];
        if (!name.Split('/').Any(static segment => segment is "" or "." or "..") && Path.Exists(Path.Combine(workTree, name))) return [":(top,literal)" + name];
        return [":(top,icase,glob)**/*" + name + "*", ":(top,icase,glob)**/*" + name + "*/**"];
    }

    /// <summary>Reads one record of <see cref="Arguments"/>; null for one that is not whole.</summary>
    internal static ProjectGitHistoryCommit? Parse(string record)
    {
        var fields = record.Trim('\r', '\n').Split(Field);
        if (fields.Length != 6 || !ProjectGitChanges.IsObjectId(fields[0]) || fields[1].Length is 0 or > 64 || Time(fields[4]) is not { } time) return null;
        var parents = fields[2].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parents.All(static parent => ProjectGitChanges.IsObjectId(parent)) ? new(fields[0], fields[1], parents, Line(fields[3], 100), time, Line(fields[5], 300)) : null;
    }

    /// <summary>
    /// Runs the walk and gives its commits in groups, as git prints them. The process ends when the reader stops.
    /// </summary>
    /// <param name="workTree">The work tree git runs in.</param>
    /// <param name="query">What is asked for.</param>
    /// <param name="starts">The commits the walk starts from, and those (with a leading <c>^</c>) whose history is left out.</param>
    /// <param name="cancellationToken">Ends git.</param>
    /// <returns>Groups of commits; an empty one at the end when there are older ones.</returns>
    /// <exception cref="IOException">Git could not be started, or failed.</exception>
    internal static async IAsyncEnumerable<ProjectGitHistoryCommit[]> WalkAsync(string workTree, GitHistoryQuery query, IReadOnlyList<string> starts,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // What the page does not read yet waits here, a few groups at most: git then waits on its pipe.
        var groups = Channel.CreateBounded<ProjectGitHistoryCommit[]>(new BoundedChannelOptions(4) { SingleReader = true, SingleWriter = true });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var start = ProjectGitService.StartOf(workTree, Arguments(query));
        start.StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var input = string.Join('\n', starts) + "\n";
        var run = Task.Run(async () =>
        {
            try
            {
                var result = await ProcessRunner.RunAsync(start, Timeout.InfiniteTimeSpan,
                    async (writer, token) => { try { await writer.WriteAsync(input.AsMemory(), token).ConfigureAwait(false); } catch (IOException) { /* Git ended before it read all: its exit code says why. */ } },
                    (process, token) => ReadAsync(process, groups.Writer, query, token), stop.Token).ConfigureAwait(false);
                groups.Writer.TryComplete(result.Succeeded ? null : new IOException("git log failed."));
            }
            catch (Exception exception)
            {
                groups.Writer.TryComplete(exception);
            }
        }, CancellationToken.None);
        try
        {
            await foreach (var group in groups.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                // The groups that wait are given without a look at the token: a page that went away gets none of them.
                cancellationToken.ThrowIfCancellationRequested();
                yield return group;
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await run.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Commits of one date with each one above its parents, otherwise in the order they came: a rebase makes a whole branch
    /// in one second, and a branch that starts in the middle of it can bring a parent before its children.
    /// </summary>
    internal static IReadOnlyList<ProjectGitHistoryCommit> ChildrenFirst(IReadOnlyList<ProjectGitHistoryCommit> commits)
    {
        if (commits.Count < 2) return commits;
        var places = new Dictionary<string, int>(commits.Count, StringComparer.Ordinal);
        for (var index = 0; index < commits.Count; index++) places[commits[index].Id] = index;
        var children = new int[commits.Count];
        foreach (var commit in commits) foreach (var parent in commit.Parents) if (places.TryGetValue(parent, out var place)) children[place]++;
        var ready = new PriorityQueue<int, int>();
        for (var index = 0; index < commits.Count; index++) if (children[index] == 0) ready.Enqueue(index, index);
        var ordered = new List<ProjectGitHistoryCommit>(commits.Count);
        while (ready.TryDequeue(out var index, out _))
        {
            ordered.Add(commits[index]);
            foreach (var parent in commits[index].Parents) if (places.TryGetValue(parent, out var place) && --children[place] == 0) ready.Enqueue(place, place);
        }

        // A commit is no ancestor of itself: only an answer that is not git's leaves some out, and it is given as it came.
        return ordered.Count == commits.Count ? ordered : commits;
    }

    // Each read of the pipe gives the records it completed as one group, but for the last ones of one date: more of them can follow.
    private static async Task<bool> ReadAsync(ChildProcess process, ChannelWriter<ProjectGitHistoryCommit[]> groups, GitHistoryQuery query, CancellationToken cancellationToken)
    {
        var held = new List<ProjectGitHistoryCommit>();
        var (count, more) = (0, false);
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, 4096, cancellationToken);
        try
        {
            using var reader = new StreamReader(process.StandardOutput.BaseStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), detectEncodingFromByteOrderMarks: false, 32 * 1024, leaveOpen: true);
            var buffer = new char[32 * 1024];
            var record = new StringBuilder();
            int read;
            while (!more && (read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
            {
                var group = new List<ProjectGitHistoryCommit>();
                foreach (var character in buffer.AsSpan(0, read))
                {
                    if (character != Record) { if (record.Length < 64 * 1024) record.Append(character); continue; }
                    if (Parse(record.ToString()) is { } commit)
                    {
                        if (held.Count > 0 && held[0].Time != commit.Time) { group.AddRange(ChildrenFirst(held)); held.Clear(); }
                        // The commit after the page only says that there are more: the next page starts with it.
                        if (count >= query.Limit && held.Count == 0 || count >= query.Limit + MaximumOverrun) { more = true; break; }
                        count++;
                        (query.Joined ? held : group).Add(commit);
                    }

                    record.Clear();
                }

                if (group.Count > 0) await groups.WriteAsync([.. group], cancellationToken).ConfigureAwait(false);
            }

            if (held.Count > 0) await groups.WriteAsync([.. ChildrenFirst(held)], cancellationToken).ConfigureAwait(false);
            if (more) await groups.WriteAsync([], cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            try { await errors.ConfigureAwait(false); }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException) { }
        }
    }

    /// <summary>One bounded line without control characters.</summary>
    internal static string Line(string text, int limit)
    {
        var line = new string([.. text.Where(static character => !char.IsControl(character))]).Trim();
        return line.Length <= limit ? line : string.Concat(line.AsSpan(0, char.IsHighSurrogate(line[limit - 1]) ? limit - 1 : limit), "…");
    }

    /// <summary>A date git printed, as a round-trip UTC date and time; null for one that cannot be read.</summary>
    internal static string? Time(string text)
        => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time.UtcDateTime.ToString("o", CultureInfo.InvariantCulture) : null;
}
