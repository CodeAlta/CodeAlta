using System.Globalization;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;

namespace CodeAlta.Desktop.Rpc;

/// <summary>
/// Reads what git prints of a repository beside its commits: branches, tags, remotes, stashes, and the operation
/// (rebase, merge…) that waits to be continued or aborted.
/// </summary>
internal static partial class ProjectGitRefs
{
    /// <summary>Most branches and tags one answer holds, all kinds together; more are left out and the answer says so.</summary>
    internal const int MaximumRefs = 6000;

    /// <summary>Most stashes one answer holds.</summary>
    internal const int MaximumStashes = 200;

    /// <summary>Most conflicted files one answer names.</summary>
    internal const int MaximumConflicts = 500;

    private const string Heads = "refs/heads/", Remotes = "refs/remotes/", TagsPrefix = "refs/tags/";
    private const char Field = '\u001f';

    /// <summary>The arguments that list branches, branches of remotes and tags, one line each.</summary>
    internal static readonly string[] ListArguments =
    [
        "for-each-ref",
        "--format=%(refname)%1f%(objectname)%1f%(objecttype)%1f%(*objectname)%1f%(*objecttype)%1f%(upstream)%1f%(creatordate:unix)%1f%(symref)%1f%(worktreepath)",
        "refs/heads", "refs/remotes", "refs/tags",
    ];

    /// <summary>
    /// The arguments that count what each branch has ahead of and behind its upstream. Apart from the list: git walks
    /// the history of every branch for it, which a very large repository may not answer in time.
    /// </summary>
    internal static readonly string[] TrackArguments = ["for-each-ref", "--format=%(refname)%1f%(upstream:track,nobracket)", "refs/heads"];

    /// <summary>The arguments that print the addresses of the remotes.</summary>
    internal static readonly string[] RemoteArguments = ["config", "-z", "--get-regexp", @"^remote\..*\.(url|pushurl)$"];

    /// <summary>The arguments that list the stashes, newest first.</summary>
    internal static readonly string[] StashArguments = ["stash", "list", "-z", "--format=%H%x1f%cI%x1f%gs"];

    /// <summary>The arguments that list the files with conflicts, one record per side.</summary>
    internal static readonly string[] UnmergedArguments = ["ls-files", "--unmerged", "-z", "--"];

    /// <summary>What <see cref="ListArguments"/> printed.</summary>
    /// <param name="Branches">The local branches.</param>
    /// <param name="RemoteBranches">The branches of the remotes.</param>
    /// <param name="Tags">The tags.</param>
    /// <param name="DefaultBranch">The branch the head of a remote names (<c>origin/main</c>), of the first remote that has one.</param>
    /// <param name="Tips">Every commit a branch or a tag names, each once.</param>
    /// <param name="Truncated">There are more than <see cref="MaximumRefs"/>.</param>
    internal sealed record RefList(ProjectGitBranch[] Branches, ProjectGitRemoteBranch[] RemoteBranches, ProjectGitTag[] Tags, string? DefaultBranch, string[] Tips, bool Truncated);

    /// <summary>Reads the lines of <see cref="ListArguments"/>. A tag of something that is no commit is left out.</summary>
    /// <param name="output">What git printed.</param>
    /// <param name="track">What <see cref="TrackArguments"/> printed; null when git could not say.</param>
    /// <param name="current">The branch the checkout is on; null when it is on none.</param>
    internal static RefList Parse(string output, string? track, string? current)
    {
        var counts = ParseTrack(track);
        var branches = new List<ProjectGitBranch>();
        var remotes = new List<ProjectGitRemoteBranch>();
        var tags = new List<ProjectGitTag>();
        var tips = new HashSet<string>(StringComparer.Ordinal);
        string? defaultBranch = null;
        var truncated = false;
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.TrimEnd('\r').Split(Field);
            if (fields.Length != 9) continue;
            var (name, target) = (fields[0], fields[2] == "commit" ? fields[1] : fields[4] == "commit" ? fields[3] : null);
            // The head of a remote is another name for one of its branches.
            if (fields[7].Length > 0)
            {
                if (name.StartsWith(Remotes, StringComparison.Ordinal) && fields[7].StartsWith(Remotes, StringComparison.Ordinal)) defaultBranch ??= fields[7][Remotes.Length..];
                continue;
            }

            if (target is null || !ProjectGitChanges.IsObjectId(target)) continue;
            if (branches.Count + remotes.Count + tags.Count >= MaximumRefs) { truncated = true; break; }
            tips.Add(target);
            var time = Time(fields[6]);
            if (name.StartsWith(Heads, StringComparison.Ordinal))
            {
                var shortName = name[Heads.Length..];
                var upstream = fields[5].StartsWith(Remotes, StringComparison.Ordinal) ? fields[5][Remotes.Length..]
                    : fields[5].StartsWith(Heads, StringComparison.Ordinal) ? fields[5][Heads.Length..] : null;
                var count = upstream is null ? null : counts.GetValueOrDefault(name);
                branches.Add(new(shortName, target, string.Equals(shortName, current, StringComparison.Ordinal), upstream, count?.Ahead, count?.Behind, count?.Gone ?? false,
                    fields[8].Length > 0 ? fields[8] : null, time));
            }
            else if (name.StartsWith(Remotes, StringComparison.Ordinal))
            {
                remotes.Add(new(name[Remotes.Length..], target, time));
            }
            else if (name.StartsWith(TagsPrefix, StringComparison.Ordinal))
            {
                tags.Add(new(name[TagsPrefix.Length..], target, fields[2] != "commit", time));
            }
        }

        return new([.. branches], [.. remotes], [.. tags], defaultBranch, [.. tips], truncated);
    }

    /// <summary>What a branch has ahead of and behind its upstream, by its full name.</summary>
    internal sealed record Track(int Ahead, int Behind, bool Gone);

    /// <summary>Reads the lines of <see cref="TrackArguments"/>.</summary>
    internal static Dictionary<string, Track?> ParseTrack(string? output)
    {
        var counts = new Dictionary<string, Track?>(StringComparer.Ordinal);
        foreach (var line in (output ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.TrimEnd('\r').Split(Field);
            if (fields.Length != 2) continue;
            int ahead = 0, behind = 0;
            foreach (var part in fields[1].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.StartsWith("ahead ", StringComparison.Ordinal)) _ = int.TryParse(part.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out ahead);
                else if (part.StartsWith("behind ", StringComparison.Ordinal)) _ = int.TryParse(part.AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out behind);
            }

            counts[fields[0]] = new(ahead, behind, fields[1] == "gone");
        }

        return counts;
    }

    /// <summary>Reads the records of <see cref="RemoteArguments"/>, in the order of the configuration. A password in an address is left out.</summary>
    internal static ProjectGitRemote[] ParseRemotes(string output)
    {
        var remotes = new List<ProjectGitRemote>();
        foreach (var record in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var end = record.IndexOf('\n');
            var key = end < 0 ? record : record[..end];
            const string prefix = "remote.";
            var push = key.EndsWith(".pushurl", StringComparison.OrdinalIgnoreCase);
            var suffix = push ? ".pushurl" : ".url";
            if (end < 0 || !key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || key.Length <= prefix.Length + suffix.Length) continue;
            var name = key[prefix.Length..^suffix.Length];
            var url = WithoutCredentials(record[(end + 1)..]);
            var index = remotes.FindIndex(remote => remote.Name == name);
            if (index < 0) remotes.Add(new(name, push ? "" : url, push ? url : null));
            // The first address of a remote is the one git fetches from.
            else if (push) remotes[index] = remotes[index] with { PushUrl = remotes[index].PushUrl ?? url };
            else if (remotes[index].Url.Length == 0) remotes[index] = remotes[index] with { Url = url };
        }

        return [.. remotes];
    }

    /// <summary>Takes the user and the password out of the addresses a text holds: neither is ever shown or logged.</summary>
    internal static string WithoutCredentials(string text) => Credentials().Replace(text, "$1");

    /// <summary>Reads the records of <see cref="StashArguments"/>, the newest first.</summary>
    internal static ProjectGitStash[] ParseStashes(string output)
    {
        var stashes = new List<ProjectGitStash>();
        foreach (var record in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = record.Trim('\r', '\n').Split(Field);
            if (fields.Length != 3 || !ProjectGitChanges.IsObjectId(fields[0]) || stashes.Count >= MaximumStashes) continue;
            stashes.Add(new(stashes.Count, fields[0], ProjectGitHistory.Line(fields[2], 200), ProjectGitHistory.Time(fields[1])));
        }

        return [.. stashes];
    }

    /// <summary>Reads the records of <see cref="UnmergedArguments"/>: each file once, with the sides that still have it.</summary>
    internal static ProjectGitConflict[] ParseUnmerged(string output)
    {
        var files = new List<ProjectGitConflict>();
        foreach (var record in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            // <mode> <object> <stage>\t<path>: stage 2 is the side of HEAD, stage 3 the one that comes in.
            var tab = record.IndexOf('\t');
            if (tab < 1) continue;
            var (stage, path) = (record[tab - 1], record[(tab + 1)..]);
            if (files.Count == 0 || files[^1].Path != path)
            {
                if (files.Count >= MaximumConflicts) break;
                files.Add(new(path, false, false));
            }

            if (stage == '2') files[^1] = files[^1] with { Ours = true };
            else if (stage == '3') files[^1] = files[^1] with { Theirs = true };
        }

        return [.. files];
    }

    /// <summary>Reads which operation a checkout stopped in, from the files git keeps for it; null when there is none.</summary>
    /// <param name="gitDirectory">The git directory of the checkout (of the worktree, for a linked one).</param>
    internal static ProjectGitOperation? ReadOperation(string gitDirectory)
    {
        try
        {
            string At(params ReadOnlySpan<string> names) => Path.Combine([gitDirectory, .. names]);
            string? Read(params ReadOnlySpan<string> names) => File.Exists(At(names)) ? File.ReadLines(At(names)).FirstOrDefault()?.Trim() is { Length: > 0 and <= 512 } text ? text : null : null;
            static int? Number(string? text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
            static string? Branch(string? name) => name is null || name == "detached HEAD" ? null : name.StartsWith(Heads, StringComparison.Ordinal) ? name[Heads.Length..] : name;

            // A rebase picks commits one by one: its own files are looked at before those of the pick it stopped in.
            if (Directory.Exists(At("rebase-merge")))
                return new("rebase", Number(Read("rebase-merge", "msgnum")), Number(Read("rebase-merge", "end")), Branch(Read("rebase-merge", "head-name")), Read("rebase-merge", "onto"), Read("rebase-merge", "stopped-sha"));
            if (Directory.Exists(At("rebase-apply")))
                return new(File.Exists(At("rebase-apply", "applying")) ? "am" : "rebase", Number(Read("rebase-apply", "next")), Number(Read("rebase-apply", "last")), Branch(Read("rebase-apply", "head-name")), Read("rebase-apply", "onto"), Read("rebase-apply", "original-commit"));
            if (Read("MERGE_HEAD") is { } merged) return new("merge", null, null, null, null, merged);
            if (Read("CHERRY_PICK_HEAD") is { } picked) return new("cherryPick", null, null, null, null, picked);
            if (Read("REVERT_HEAD") is { } reverted) return new("revert", null, null, null, null, reverted);
            return File.Exists(At("BISECT_LOG")) ? new("bisect", null, null, Branch(Read("BISECT_START")), null, null) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            // Git is writing or removing them: the next read says how it ended.
            return null;
        }
    }

    private static string? Time(string seconds) => long.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value <= 253402300799
        ? DateTimeOffset.FromUnixTimeSeconds(value).UtcDateTime.ToString("o", CultureInfo.InvariantCulture) : null;

    // https://user:token@host/…; the user of an ssh address (git@host:…) names no secret and has no "://user:" form with a password.
    [GeneratedRegex(@"([A-Za-z][A-Za-z0-9+.-]*://)(?:[^/@\s:]+:[^/@\s]*@|(?<=https?://)[^/@\s]+@)")]
    private static partial Regex Credentials();
}
