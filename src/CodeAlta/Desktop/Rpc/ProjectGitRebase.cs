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
    /// <param name="Combined">The commits whose messages are put together, when no new message was written: its own and those of the squashed ones; empty otherwise.</param>
    internal sealed record Group(string Commit, IReadOnlyList<string> Melted, string? Message, IReadOnlyList<string> Combined);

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
                    IReadOnlyList<string> combined = into.Message is not null || step.Action == "fixup" ? into.Combined
                        : [.. into.Combined.Count == 0 ? [into.Commit] : into.Combined, step.Commit!];
                    groups[^1] = into with { Melted = [.. into.Melted, step.Commit!], Combined = combined };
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
            foreach (var commit in group.Melted) text.Append("fixup ").Append(commit).Append('\n');
            if (messages.TryGetValue(group.Commit, out var message)) text.Append("fixup -C ").Append(message).Append('\n');
        }

        return text.ToString();
    }

    /// <summary>Reads the version of <c>git version 2.54.0 (Apple Git-157)</c>; null when it says none.</summary>
    internal static Version? ParseVersion(string output)
    {
        var word = output.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Skip(2).FirstOrDefault();
        var numbers = word?.Split('.').TakeWhile(static part => part.Length > 0 && part.All(char.IsAsciiDigit)).Take(3).ToArray();
        return numbers is { Length: >= 2 } && Version.TryParse(string.Join('.', numbers), out var version) ? version : null;
    }
}
