using System.Text;
using CodeAlta.Catalog.Worktrees;

namespace CodeAlta.Desktop.Rpc;

/// <summary>An action of the Git view as git is run for it.</summary>
/// <param name="Runs">The arguments of each run of git, in order; the next one runs only when the one before succeeded.</param>
/// <param name="MovesCheckout">It changes the files or the branch of the checkout: it waits while a session is at work there.</param>
/// <param name="Network">It talks to a remote.</param>
internal sealed record GitActionPlan(IReadOnlyList<string[]> Runs, bool MovesCheckout = false, bool Network = false)
{
    /// <summary>Gets whether it is only about a remote: it leaves the checkout alone, and can be stopped.</summary>
    public bool RemoteOnly => Network && !MovesCheckout;
}

/// <summary>
/// Turns what a page asks for into the arguments of git. Every name is checked first: nothing a page sends can become an
/// option, an expression or a command of its own.
/// </summary>
internal static class ProjectGitActions
{
    /// <summary>Longest message of a commit, a tag or a stash, in UTF-16 units.</summary>
    internal const int MaximumMessageLength = 16 * 1024;

    private const int MaximumUrlLength = 2048;
    private const int MaximumOutputLength = 2000;

    /// <summary>
    /// The environment of every action: git asks nothing and opens no editor (<c>:</c> is the editor git does not start),
    /// so that a message is kept as it is prepared.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string> Environment = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["GIT_EDITOR"] = ":", ["GIT_SEQUENCE_EDITOR"] = ":", ["GIT_MERGE_AUTOEDIT"] = "no",
    }.AsReadOnly();

    /// <summary>The runs of an action, or null when what it names is missing or cannot be given to git.</summary>
    internal static GitActionPlan? Plan(ProjectGitActionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (name, target, remote) = (request.Name, request.Target, request.Remote);
        switch (request.Action)
        {
            case "fetch":
                if (remote is not null && !IsRemote(remote)) return null;
                return new([["fetch", .. request.Prune ? (string[])["--prune"] : [], .. remote is null ? (string[])["--all"] : ["--", remote]]], Network: true);
            case "pull":
                string[]? how = request.Mode switch { null or "ff" => ["--ff-only", "--no-rebase"], "merge" => ["--no-rebase", "--ff", "--no-edit"], "rebase" => ["--rebase"], _ => null };
                return how is null ? null : new([["pull", .. how, .. Autostash(request)]], MovesCheckout: true, Network: true);
            case "push":
                // Published on a remote under its own name. One that follows a branch already is pushed there, with `Push`.
                return IsBranch(name) && IsRemote(remote) && !request.Force
                    ? new([["push", .. request.SetUpstream ? (string[])["--set-upstream"] : [], "--", remote!, $"refs/heads/{name}:refs/heads/{name}"]], Network: true) : null;
            case "remoteBranchDelete":
                return IsBranch(name) && IsRemote(remote) ? new([["push", "--delete", "--", remote!, "refs/heads/" + name]], Network: true) : null;
            case "branchCreate":
                if (!IsBranch(name) || target is not null && !IsRevision(target)) return null;
                string[] track = [request.SetUpstream ? "--track" : "--no-track"];
                return request.Checkout ? new([["switch", .. track, "-c", name!, target ?? "HEAD"]], MovesCheckout: true) : new([["branch", .. track, "--", name!, target ?? "HEAD"]]);
            case "branchRename":
                return IsBranch(name) && IsBranch(request.NewName) ? new([["branch", "-m", "--", name!, request.NewName!]]) : null;
            case "branchDelete":
                return IsBranch(name) ? new([["branch", request.Force ? "-D" : "-d", "--", name!]]) : null;
            case "branchUpstream":
                if (!IsBranch(name)) return null;
                return target is null ? new([["branch", "--unset-upstream", name!]]) : IsRevision(target) ? new([["branch", "--set-upstream-to=" + target, name!]]) : null;
            case "checkoutCommit":
                return IsCommit(target) ? new([["switch", "--detach", target!]], MovesCheckout: true) : null;
            case "merge":
                string[]? merge = request.Mode switch { null => [], "ff" => ["--ff-only"], "noff" => ["--no-ff"], "squash" => ["--squash"], _ => null };
                return merge is not null && IsRevision(target) ? new([["merge", .. request.Mode == "squash" ? (string[])[] : ["--no-edit"], .. merge, .. Autostash(request), target!]], MovesCheckout: true) : null;
            case "rebase":
                return IsRevision(target) ? new([["rebase", .. Autostash(request), target!]], MovesCheckout: true) : null;
            case "cherryPick":
                return IsCommit(target) ? new([["cherry-pick", .. request.Mainline ? (string[])["-m", "1"] : [], target!]], MovesCheckout: true) : null;
            case "revert":
                return IsCommit(target) ? new([["revert", "--no-edit", .. request.Mainline ? (string[])["-m", "1"] : [], target!]], MovesCheckout: true) : null;
            case "reset":
                return IsCommit(target) && request.Mode is "soft" or "mixed" or "hard" ? new([["reset", "--" + request.Mode, target!, "--"]], MovesCheckout: true) : null;
            case "stashPush":
                return request.Message is null || IsMessage(request.Message)
                    ? new([["stash", "push", .. request.Untracked ? (string[])["--include-untracked"] : [], .. string.IsNullOrWhiteSpace(request.Message) ? (string[])[] : ["-m", request.Message]]], MovesCheckout: true) : null;
            case "tagCreate":
                if (!IsBranch(name) || !IsRevision(target ?? "HEAD") || request.Message is not null && !IsMessage(request.Message)) return null;
                return new([["tag", .. string.IsNullOrWhiteSpace(request.Message) ? (string[])[] : ["-a", "-m", request.Message], "--", name!, target ?? "HEAD"]]);
            case "tagDelete":
                return IsBranch(name) ? new([["tag", "-d", "--", name!]]) : null;
            case "tagPush":
                return IsBranch(name) && IsRemote(remote) ? new([["push", "--", remote!, "refs/tags/" + name]], Network: true) : null;
            case "remoteTagDelete":
                return IsBranch(name) && IsRemote(remote) ? new([["push", "--delete", "--", remote!, "refs/tags/" + name]], Network: true) : null;
            case "remoteAdd":
                return IsRemote(name) && IsUrl(request.Url) ? new([["remote", "add", "--", name!, request.Url!]]) : null;
            case "remoteUrl":
                return IsRemote(name) && IsUrl(request.Url) ? new([["remote", "set-url", "--", name!, request.Url!]]) : null;
            case "remoteRemove":
                return IsRemote(name) ? new([["remote", "remove", "--", name!]]) : null;
            case "remotePrune":
                return IsRemote(name) ? new([["remote", "prune", "--", name!]], Network: true) : null;
            default:
                return null;
        }

        static string[] Autostash(ProjectGitActionRequest request) => request.Autostash ? ["--autostash"] : [];
    }

    /// <summary>
    /// The push of one branch to the one it follows. Both are named whole: without them, <c>push.default</c> or the refspecs
    /// of the remote could send other branches along, and a force would overwrite those too.
    /// </summary>
    /// <param name="branch">The local branch.</param>
    /// <param name="remote">The remote of the branch it follows.</param>
    /// <param name="destination">The full name of that branch on the remote, which can be another name than its own.</param>
    /// <param name="expected">To replace what the remote has: the only commit that may be replaced. Null for a push that only adds.</param>
    internal static GitActionPlan Push(string branch, string remote, string destination, string? expected)
        => new([["push", .. expected is null ? (string[])[] : [$"--force-with-lease={destination}:{expected}"], "--", remote, $"refs/heads/{branch}:{destination}"]], Network: true);

    /// <summary>The run that continues, skips a commit of, or aborts the operation a checkout stopped in; null when git has none.</summary>
    internal static string[]? OperationArguments(string kind, string step) => (kind, step) switch
    {
        ("merge", "continue") => ["commit", "--no-edit"],
        ("merge", "abort") => ["merge", "--abort"],
        ("rebase", "continue" or "skip" or "abort") => ["rebase", "--" + step],
        ("am", "continue" or "skip" or "abort") => ["am", "--" + step],
        ("cherryPick", "continue" or "skip" or "abort") => ["cherry-pick", "--" + step],
        ("revert", "continue" or "skip" or "abort") => ["revert", "--" + step],
        ("bisect", "abort") => ["bisect", "reset"],
        _ => null,
    };

    /// <summary>
    /// What a run that failed means for the user, from what git said (in English: <c>LC_ALL</c> is <c>C</c>): a code the page
    /// has words for, or <c>failed</c>, whose message is git's own.
    /// </summary>
    internal static string StatusOf(GitRun run)
    {
        if (run.Succeeded) return "ok";
        if (run.ExitCode == GitRun.NotStarted) return "git_unavailable";
        if (run.ExitCode == GitRun.TimedOut) return "timeout";
        var text = run.Error + "\n" + run.Output;
        bool Says(string part) => text.Contains(part, StringComparison.OrdinalIgnoreCase);
        return Says("could not read Username") || Says("could not read Password") || Says("Authentication failed") || Says("Permission denied (publickey") || Says("Host key verification failed") ? "authentication"
            : Says("Could not resolve host") || Says("Could not read from remote repository") || Says("unable to access") ? "unreachable"
            : Says("Not possible to fast-forward") || Says("Need to specify how to reconcile") ? "diverged"
            : Says("[rejected]") || Says("[remote rejected]") || Says("non-fast-forward") ? "rejected"
            : Says("no tracking information") || Says("has no upstream branch") || Says("No remote repository specified") || Says("does not match\nthe name of your current branch") ? "no_upstream"
            : Says("is not fully merged") ? "not_merged"
            : Says("would be overwritten by") || Says("have unstaged changes") || Says("commit or stash") || Says("contains uncommitted changes") ? "dirty"
            : Says("nothing to commit") || Says("no changes added to commit") || Says("nothing added to commit") ? "nothing"
            : Says("Please tell me who you are") || Says("empty ident name") || Says("unable to auto-detect email") ? "no_identity"
            : Says("already exists") ? "exists"
            : Says("did not match any file(s) known to git") ? "changed"
            : "failed";
    }

    /// <summary>What git said, as a page shows it: the lines that say something, without the hints, the progress and any password.</summary>
    internal static string? Message(GitRun run)
    {
        var builder = new StringBuilder();
        foreach (var part in (run.Error + "\n" + run.Output).Split('\n'))
        {
            // Of a line git rewrites as it goes, the last one.
            var line = part.TrimEnd('\r', ' ');
            line = line[(line.LastIndexOf('\r') + 1)..];
            if (line.Length == 0 || line.StartsWith("hint:", StringComparison.Ordinal) || line.StartsWith("remote: Counting", StringComparison.Ordinal) || line.StartsWith("Rebasing (", StringComparison.Ordinal)) continue;
            var text = ProjectGitHistory.Line(ProjectGitRefs.WithoutCredentials(line), 400);
            if (text.Length == 0) continue;
            if (builder.Length + text.Length > MaximumOutputLength) { builder.Append('…'); break; }
            if (builder.Length > 0) builder.Append('\n');
            builder.Append(text);
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    /// <summary>Whether a text can name a branch or a tag that is made, changed or deleted.</summary>
    internal static bool IsBranch(string? name) => GitWorktreeService.IsReferenceName(name) && name != "HEAD" && !name!.StartsWith("refs/", StringComparison.Ordinal);

    /// <summary>Whether a text can name a remote.</summary>
    internal static bool IsRemote(string? name) => GitWorktreeService.IsReferenceName(name) && name!.Length <= 100;

    /// <summary>Whether a text names a branch, a tag or a commit that exists for git to say.</summary>
    internal static bool IsRevision(string? name) => ProjectGitService.IsRevision(name);

    private static bool IsCommit(string? id) => id is not null && ProjectGitChanges.IsObjectId(id);

    /// <summary>
    /// Whether a text can be the address of a remote. One that names a program to run (<c>ext::sh -c …</c>) is no address
    /// a person types here, and is refused whatever the configuration of git allows.
    /// </summary>
    internal static bool IsUrl(string? url) => url is { Length: > 0 and <= MaximumUrlLength } && url[0] != '-' && !string.IsNullOrWhiteSpace(url) && !url.AsSpan().ContainsAnyInRange('\0', '\u001f')
        && !(url.IndexOf("::", StringComparison.Ordinal) is > 0 and var end && !url.AsSpan(0, end).ContainsAnyExcept(TransportName));

    private static readonly System.Buffers.SearchValues<char> TransportName = System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+.-_");

    /// <summary>Whether a text can be a message.</summary>
    internal static bool IsMessage(string? message) => message is { Length: <= MaximumMessageLength } && !message.Contains('\0', StringComparison.Ordinal);
}
