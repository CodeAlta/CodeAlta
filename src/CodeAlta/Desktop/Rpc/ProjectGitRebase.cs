using System.Text;

namespace CodeAlta.Desktop.Rpc;

/// <summary>
/// The plan of an interactive rebase: what the page chose for each commit, checked against the commits the branch has, and
/// the instructions git reads.
/// </summary>
/// <remarks>
/// A new message is not written by an editor that git would start: a commit without changes that holds the message is made
/// ahead, and <c>fixup -C</c> gives its message to the commit before it. This is what <c>git commit --fixup=reword</c>
/// makes. The instructions hold everything, so a rebase that stops on a conflict ends the same way whoever continues it,
/// from here or from a terminal.
/// </remarks>
internal static class ProjectGitRebase
{
    /// <summary>The commits one rebase changes at most.</summary>
    internal const int MaximumCommits = 500;

    /// <summary>The first git whose rebase can take the message of another commit (<c>fixup -C</c>).</summary>
    internal static readonly Version MinimumGit = new(2, 32);

    /// <summary>One commit that stays, with those that are melted into it.</summary>
    /// <param name="Commit">The commit whose author and place are kept.</param>
    /// <param name="Melted">The commits melted into it, in order.</param>
    /// <param name="Message">Its new message; null to keep its own.</param>
    /// <param name="Squashed">Those of the melted commits whose messages count.</param>
    internal sealed record Group(string Commit, IReadOnlyList<string> Melted, string? Message, IReadOnlyList<string> Squashed)
    {
        /// <summary>Gets the commits whose messages are put together, when no new message was written: its own and those of the squashed ones; empty otherwise.</summary>
        public IReadOnlyList<string> Combined => Message is null && Squashed.Count > 0 ? [Commit, .. Squashed] : [];
    }

    /// <summary>
    /// Checks the steps against the commits of the range and groups them. Every commit is named once, so that one that was
    /// made meanwhile is never dropped in silence.
    /// </summary>
    /// <param name="steps">What the page chose, the oldest commit first.</param>
    /// <param name="commits">The commits git would pick, in any order.</param>
    /// <returns>The groups in order with the dropped commits, or why the steps cannot be done: <c>changed</c>, <c>invalid</c> or <c>nothing</c>.</returns>
    internal static (string Status, IReadOnlyList<Group> Groups, IReadOnlyList<string> Dropped) Check(IReadOnlyList<ProjectGitRebaseStep> steps, IReadOnlyCollection<string> commits)
    {
        var known = commits.ToHashSet(StringComparer.Ordinal);
        if (steps.Count != known.Count || !steps.All(step => step.Commit is { } commit && known.Remove(commit))) return ("changed", [], []);
        var groups = new List<Group>();
        var dropped = new List<string>();
        foreach (var step in steps)
        {
            if (step.Message is not null && (string.IsNullOrWhiteSpace(step.Message) || !ProjectGitActions.IsMessage(step.Message))) return ("invalid", [], []);
            switch (step.Action)
            {
                case "pick":
                    groups.Add(new(step.Commit!, [], step.Message?.Trim(), []));
                    break;
                case "squash" or "fixup" when groups.Count > 0:
                    var into = groups[^1];
                    groups[^1] = into with { Melted = [.. into.Melted, step.Commit!], Squashed = step.Action == "fixup" ? into.Squashed : [.. into.Squashed, step.Commit!] };
                    break;
                case "drop":
                    dropped.Add(step.Commit!);
                    break;
                default:
                    // An unknown action, or a commit to melt with none before it to melt into.
                    return ("invalid", [], []);
            }
        }

        return groups.Count == 0 ? ("nothing", [], []) : ("ok", groups, dropped);
    }

    /// <summary>The instructions of the rebase, the oldest commit first.</summary>
    /// <param name="groups">The commits that stay.</param>
    /// <param name="dropped">The commits that go.</param>
    /// <param name="messages">For each group whose message changes, the commit made to hold the new one.</param>
    internal static string Instructions(IReadOnlyList<Group> groups, IReadOnlyList<string> dropped, IReadOnlyDictionary<string, string> messages)
    {
        var text = new StringBuilder();
        foreach (var commit in dropped) text.Append("drop ").Append(commit).Append('\n');
        foreach (var group in groups)
        {
            text.Append("pick ").Append(group.Commit).Append('\n');
            foreach (var commit in group.Melted) text.Append("fixup ").Append(commit).Append(group.Squashed.Contains(commit) ? SquashMark : "").Append('\n');
            if (messages.TryGetValue(group.Commit, out var message)) text.Append("fixup -C ").Append(message).Append(MessageMark).Append('\n');
        }

        return text.ToString();
    }

    // Comments git keeps with its instructions. They say which commit was squashed, whose message counts, and which one only
    // holds a message: what is needed to change the instructions when the commit they are melted into is left out.
    private const string SquashMark = " # squash", MessageMark = " # message";

    /// <summary>What is left to do when a rebase goes on without the commit it stopped at.</summary>
    /// <param name="Instructions">The instructions that are left.</param>
    /// <param name="Combined">The commits whose messages are put together for the one that takes its place; empty when that one keeps its own.</param>
    /// <param name="GroupLength">How much of the instructions is about that commit.</param>
    internal sealed record Remaining(string Instructions, IReadOnlyList<string> Combined, int GroupLength)
    {
        /// <summary>The instructions with the commit that holds the message put together.</summary>
        public string WithMessage(string commit) => Instructions.Insert(GroupLength, $"fixup -C {commit}{MessageMark}\n");
    }

    /// <summary>
    /// Changes the instructions of a rebase that goes on without the commit it stopped at. The first commit that was to be
    /// melted into it takes its place, with the others melted into that one, instead of all of them into the commit before;
    /// a message that was meant for the commit goes with it.
    /// </summary>
    /// <param name="done">The instructions git did, the one it stopped at last.</param>
    /// <param name="todo">Those that are left.</param>
    /// <returns>The new instructions, or null when nothing depends on the commit.</returns>
    internal static Remaining? WithoutLast(string done, string todo)
    {
        // A commit that is melted itself leaves the group it is part of in place.
        if (Lines(done).LastOrDefault(IsInstruction) is not { } last || Word(last) is not ("pick" or "p" or "reword" or "r" or "edit" or "e")) return null;
        var lines = Lines(todo).Where(IsInstruction).ToArray();
        var melted = lines.TakeWhile(static line => Word(line) is "fixup" or "f" or "squash" or "s").ToArray();
        if (melted.Length == 0) return null;
        var commits = melted.Where(static line => !line.EndsWith(MessageMark, StringComparison.Ordinal)).ToArray();
        var text = new StringBuilder();
        IReadOnlyList<string> combined = [];
        if (commits.Length > 0)
        {
            text.Append("pick ").Append(Commit(commits[0])).Append('\n');
            foreach (var line in commits[1..]) text.Append(line).Append('\n');
            var squashed = commits[1..].Where(static line => line.EndsWith(SquashMark, StringComparison.Ordinal)).Select(Commit).ToArray();
            if (squashed.Length > 0) combined = [Commit(commits[0]), .. squashed];
        }

        var length = text.Length;
        foreach (var line in lines[melted.Length..]) text.Append(line).Append('\n');
        // Git takes instructions without any for a rebase to give up.
        if (text.Length == 0) text.Append("noop\n");
        return new(text.ToString(), combined, length);

        static string[] Lines(string text) => text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        static bool IsInstruction(string line) => line[0] != '#';
        static string Word(string line) => line.Split(' ', 2)[0];
        // The word after the command and its options (-C, -c).
        static string Commit(string line) => line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).FirstOrDefault(static word => word[0] != '-') ?? "";
    }

    /// <summary>Reads the version of <c>git version 2.54.0 (Apple Git-157)</c>; null when it says none.</summary>
    internal static Version? ParseVersion(string output)
    {
        var word = output.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Skip(2).FirstOrDefault();
        var numbers = word?.Split('.').TakeWhile(static part => part.Length > 0 && part.All(char.IsAsciiDigit)).Take(3).ToArray();
        return numbers is { Length: >= 2 } && Version.TryParse(string.Join('.', numbers), out var version) ? version : null;
    }
}
