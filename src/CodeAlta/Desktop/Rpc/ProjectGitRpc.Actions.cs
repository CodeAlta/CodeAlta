using System.Collections.Concurrent;
using System.Security;
using System.Text;
using CodeAlta.Catalog.Worktrees;
using NeoAstra.Rpc;

namespace CodeAlta.Desktop.Rpc;

// What the Git view does to a repository. One action runs at a time in a repository; one that changes the files or the
// branch of a checkout waits while a session is at work there. What git refuses comes back with what git said.
internal sealed partial class ProjectGitService
{
    /// <summary>The files one commit names at most.</summary>
    internal const int MaximumCommitFiles = ProjectGitChanges.MaximumFiles * 2;

    // The repositories (their shared git folder) an action runs in now.
    private readonly ConcurrentDictionary<string, bool> _acting = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>Runs git for an action: its folder, arguments, time limit and environment.</summary>
    internal Func<string, IReadOnlyList<string>, TimeSpan, IReadOnlyDictionary<string, string>, CancellationToken, Task<GitRun>> RunAction { get; init; }
        = static (folder, arguments, timeout, environment, token) => GitWorktreeService.RunGitAsync(folder, arguments, timeout, environment, token);

    /// <summary>
    /// Does one action: it fetches, pulls, pushes, and changes branches, tags, remotes, stashes and the checkout. A fetch
    /// or a push stops when the page asks for it; what changes the repository runs to its end.
    /// </summary>
    [NeoRpcMethod("act", TimeoutMilliseconds = 600_000)]
    public Task<ProjectGitActionResponse> ActAsync(ProjectGitActionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Action switch
        {
            "stashApply" or "stashPop" or "stashDrop" => InRepositoryAsync(request.ExpectedEpoch, request.ProjectId, request.Worktree, request.Action != "stashDrop",
                repository => StashAsync(repository, request), cancellationToken),
            "resolve" => InRepositoryAsync(request.ExpectedEpoch, request.ProjectId, request.Worktree, true, repository => ResolveConflictAsync(repository, request), cancellationToken),
            "continue" or "skip" or "abort" => InRepositoryAsync(request.ExpectedEpoch, request.ProjectId, request.Worktree, true,
                repository => ProjectGitRefs.ReadOperation(repository.GitDirectory) is { } operation && ProjectGitActions.OperationArguments(operation.Kind, request.Action) is { } arguments
                    ? RunPlanAsync(repository, new([arguments], MovesCheckout: true), CancellationToken.None) : Task.FromResult(new ProjectGitActionResponse("no_operation")), cancellationToken),
            _ => ProjectGitActions.Plan(request) is { } plan
                ? InRepositoryAsync(request.ExpectedEpoch, request.ProjectId, request.Worktree, plan.MovesCheckout,
                    // A pull is not stopped half way: only what leaves the checkout alone is.
                    repository => RunPlanAsync(repository, plan, plan is { Network: true, MovesCheckout: false } ? cancellationToken : CancellationToken.None), cancellationToken)
                : Task.FromResult(new ProjectGitActionResponse("invalid")),
        };
    }

    /// <summary>
    /// Commits files of the work tree as they are now: the named ones alone, whatever the index holds of the others, or all
    /// of them. It can replace the last commit instead of adding one.
    /// </summary>
    [NeoRpcMethod("commitChanges", TimeoutMilliseconds = 600_000)]
    public Task<ProjectGitActionResponse> CommitChangesAsync(ProjectGitCommitRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Message) || !ProjectGitActions.IsMessage(request.Message) || request.Paths is not { Length: <= MaximumCommitFiles } paths
            || paths.Length == 0 && !request.Amend || !paths.All(ValidFile)) return Task.FromResult(new ProjectGitActionResponse("invalid"));
        return InRepositoryAsync(request.ExpectedEpoch, request.ProjectId, request.Worktree, true, async repository =>
        {
            // A merge, a pick or a rebase that stopped is ended by its own command, with every file.
            if (ProjectGitRefs.ReadOperation(repository.GitDirectory) is { Kind: not "bisect" }) return new("operation");
            // Changes put back from a stash can conflict without an operation: adding their files would commit the marks.
            if (await ConflictedAsync(repository.WorkTree).ConfigureAwait(false)) return new("conflicts");
            var commit = new List<string> { "commit", "-m", request.Message.Trim() };
            if (request.Amend) commit.Add("--amend");
            // Only the message of the last commit changes: what is in the index stays there.
            if (paths.Length == 0) return await RunPlanAsync(repository, new([[.. commit, "--only"]]), CancellationToken.None).ConfigureAwait(false);
            // The files are named in a file: a command line has not room for all of them on every system.
            var list = Path.Combine(Path.GetTempPath(), "codealta-commit-" + Guid.NewGuid().ToString("N"));
            try
            {
                await File.WriteAllTextAsync(list, string.Join('\0', paths) + "\0", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), CancellationToken.None).ConfigureAwait(false);
                string[] named = ["--pathspec-from-file=" + list, "--pathspec-file-nul"];
                return await RunPlanAsync(repository, new(
                [
                    ["--literal-pathspecs", "add", "--all", .. named],
                    ["--literal-pathspecs", .. commit, "--only", .. named],
                ]), CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                Delete(list);
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Lists the commits an interactive rebase of the current branch would change: those since a commit, that commit
    /// included, or those another branch does not have.
    /// </summary>
    [NeoRpcMethod("rebaseCommits", TimeoutMilliseconds = 60_000)]
    public async Task<ProjectGitRebaseCommitsResponse> RebaseCommitsAsync(ProjectGitRebaseCommitsRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (repository, refusal) = await OpenAsync(request.ExpectedEpoch, request.ProjectId, request.Worktree, cancellationToken).ConfigureAwait(false);
        if (repository is null) return new(refusal);
        if (request.From is null == request.Onto is null || request.From is not null && !ProjectGitChanges.IsObjectId(request.From) || request.Onto is not null && !IsRevision(request.Onto)) return new("invalid");
        var folder = repository.WorkTree;
        if (await HeadAsync(folder, cancellationToken).ConfigureAwait(false) is not { } head) return new("no_commit");
        string? onto;
        if (request.From is { } from)
        {
            if (await RunAsync(folder, ["merge-base", "--is-ancestor", from, head], MaximumHeadBytes, cancellationToken).ConfigureAwait(false) is null) return new("not_ancestor");
            // The commit before it; none for the first commit of the repository.
            onto = await ResolveAsync(folder, from + "^", cancellationToken, expression: true).ConfigureAwait(false);
        }
        else
        {
            onto = await ResolveAsync(folder, request.Onto!, cancellationToken).ConfigureAwait(false);
            if (onto is null) return new("not_found");
        }

        var range = onto is null ? new[] { head } : [head, "^" + onto];
        var output = Text(await RunAsync(folder, ["log", "--no-show-signature", "--no-color", "--topo-order", $"--max-count={ProjectGitRebase.MaximumCommits + 1}",
            "--format=%H%x1f%h%x1f%P%x1f%an%x1f%cI%x1f%B%x1e", .. range, "--"], MaximumListBytes, cancellationToken).ConfigureAwait(false));
        if (output is null) return new("git_failed");
        var records = output.Split('\u001e').Select(static record => record.TrimStart('\r', '\n').Split('\u001f', 6)).Where(static fields => fields.Length == 6 && ProjectGitChanges.IsObjectId(fields[0])).ToArray();
        if (records.Length > ProjectGitRebase.MaximumCommits) return new("too_many");
        // The commits its upstream has already: others may have them too.
        var upstream = await RunAsync(folder, ["rev-list", .. range, "--not", "--remotes", "--"], MaximumListBytes, cancellationToken).ConfigureAwait(false);
        var local = Text(upstream)?.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var merges = records.Count(static fields => fields[2].Contains(' ', StringComparison.Ordinal));
        return new("ok")
        {
            Head = head, Onto = onto, Merges = merges,
            Commits = [.. records.Where(static fields => !fields[2].Contains(' ', StringComparison.Ordinal)).Select(fields => new ProjectGitRebaseCommit(fields[0], fields[1],
                ProjectGitHistory.Line(fields[3], 100), ProjectGitHistory.Time(fields[4]), fields[5].Trim(), local is not null && !local.Contains(fields[0])))],
        };
    }

    /// <summary>
    /// Rebases the current branch as the page planned it: its commits reordered, melted, dropped, or with new messages.
    /// Nothing is done when the branch is no longer where the plan was made.
    /// </summary>
    [NeoRpcMethod("rebaseInteractive", TimeoutMilliseconds = 600_000)]
    public Task<ProjectGitActionResponse> RebaseInteractiveAsync(ProjectGitRebaseRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Head is not { } head || !ProjectGitChanges.IsObjectId(head) || request.Onto is not null && !ProjectGitChanges.IsObjectId(request.Onto)
            || request.Steps is not { Length: > 0 and <= ProjectGitRebase.MaximumCommits } steps) return Task.FromResult(new ProjectGitActionResponse("invalid"));
        return InRepositoryAsync(request.ExpectedEpoch, request.ProjectId, request.Worktree, true, async repository =>
        {
            var folder = repository.WorkTree;
            if (ProjectGitRefs.ReadOperation(repository.GitDirectory) is not null) return new("operation");
            if (await HeadAsync(folder, CancellationToken.None).ConfigureAwait(false) != head) return new("changed");
            var range = request.Onto is null ? new[] { head } : [head, "^" + request.Onto];
            if (Text(await RunAsync(folder, ["rev-list", "--no-merges", .. range, "--"], MaximumListBytes, CancellationToken.None).ConfigureAwait(false)) is not { } listed) return new("git_failed");
            var (status, groups, dropped) = ProjectGitRebase.Check(steps, listed.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
            if (status != "ok") return new(status);

            var messages = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var group in groups)
            {
                var message = group.Message;
                if (message is null && group.Combined.Count > 0)
                {
                    var parts = new List<string>();
                    foreach (var commit in group.Combined)
                    {
                        if (Text(await RunAsync(folder, ["log", "-1", "--no-show-signature", "--format=%B", commit, "--"], MaximumListBytes, CancellationToken.None).ConfigureAwait(false)) is not { } part) return new("git_failed");
                        parts.Add(part.Trim());
                    }

                    message = string.Join("\n\n", parts.Where(static part => part.Length > 0));
                    if (!ProjectGitActions.IsMessage(message)) message = message[..ProjectGitActions.MaximumMessageLength];
                }

                if (message is null) continue;
                var version = messages.Count > 0 ? null : ProjectGitRebase.ParseVersion((await RunOneAsync(folder, ["version"], CancellationToken.None).ConfigureAwait(false)).Output);
                if (version is not null && version < ProjectGitRebase.MinimumGit) return new("git_too_old", $"git {version}");
                var made = await RunOneAsync(folder, ["commit-tree", group.Commit + "^{tree}", "-p", group.Commit, "-m", message], CancellationToken.None).ConfigureAwait(false);
                if (!made.Succeeded || made.Output.Trim() is not { } id || !ProjectGitChanges.IsObjectId(id)) return new(made.Succeeded ? "failed" : ProjectGitActions.StatusOf(made), ProjectGitActions.Message(made));
                messages[group.Commit] = id;
            }

            var instructions = Path.Combine(Path.GetTempPath(), "codealta-rebase-" + Guid.NewGuid().ToString("N"));
            try
            {
                await File.WriteAllTextAsync(instructions, ProjectGitRebase.Instructions(groups, dropped, messages), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), CancellationToken.None).ConfigureAwait(false);
                // The one command git runs is always this text: the file it copies over git's own instructions is named by a variable.
                var environment = new Dictionary<string, string>(ProjectGitActions.Environment, StringComparer.Ordinal)
                {
                    ["GIT_SEQUENCE_EDITOR"] = "cp \"$CODEALTA_REBASE_INSTRUCTIONS\"",
                    ["CODEALTA_REBASE_INSTRUCTIONS"] = instructions.Replace('\\', '/'),
                };
                return await RunPlanAsync(repository, new([["-c", "rebase.updateRefs=false", "-c", "rebase.autoSquash=false", "-c", "rebase.missingCommitsCheck=ignore",
                    "rebase", "--interactive", "--empty=drop", .. request.Autostash ? (string[])["--autostash"] : [], request.Onto ?? "--root"]], MovesCheckout: true), CancellationToken.None, environment).ConfigureAwait(false);
            }
            finally
            {
                Delete(instructions);
            }
        }, cancellationToken);
    }

    // Opens the repository of a request and does one action in it, alone.
    private async Task<ProjectGitActionResponse> InRepositoryAsync(string? epoch, string? projectId, string? worktree, bool movesCheckout, Func<Repository, Task<ProjectGitActionResponse>> act,
        CancellationToken cancellationToken)
    {
        var (repository, refusal) = await OpenAsync(epoch, projectId, worktree, cancellationToken, forChange: true).ConfigureAwait(false);
        if (repository is null) return new(refusal);
        if (movesCheckout && Busy(repository.WorkTree)) return new("in_use");
        var key = GitWorktreeService.FindCommonDirectory(repository.WorkTree) ?? repository.GitDirectory;
        if (!_acting.TryAdd(key, true)) return new("action_running");
        try
        {
            return await act(repository).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException or SecurityException)
        {
            return new("failed", ProjectGitHistory.Line(exception.Message, 400));
        }
        finally
        {
            _acting.TryRemove(key, out _);
            await ForgetAsync(repository.WorkTree).ConfigureAwait(false);
        }
    }

    private async Task<ProjectGitActionResponse> RunPlanAsync(Repository repository, GitActionPlan plan, CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? environment = null)
    {
        GitRun? run = null;
        foreach (var arguments in plan.Runs)
        {
            run = await RunOneAsync(repository.WorkTree, arguments, cancellationToken, environment).ConfigureAwait(false);
            if (run.Succeeded) continue;
            // A checkout with conflicts says so whatever the command was: they are what the user looks at next.
            var status = await ConflictedAsync(repository.WorkTree).ConfigureAwait(false) ? "conflicts" : ProjectGitActions.StatusOf(run);
            if (status == "failed" && ProjectGitRefs.ReadOperation(repository.GitDirectory) is not null) status = "stopped";
            return new(status, ProjectGitActions.Message(run));
        }

        var said = run is null ? null : ProjectGitActions.Message(run);
        // Git ends well when the changes it set aside for a rebase cannot be put back: they are in the stash.
        return new(said?.Contains("autostash resulted in conflicts", StringComparison.Ordinal) == true ? "autostash_conflicts" : "ok", said);
    }

    private Task<GitRun> RunOneAsync(string folder, IReadOnlyList<string> arguments, CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? environment = null)
        => RunAction(folder, arguments, GitWorktreeService.WriteTimeout, environment ?? ProjectGitActions.Environment, cancellationToken);

    // The stash of a repository is shared by its checkouts, and its places move: the one that is meant is looked up by its commit.
    private async Task<ProjectGitActionResponse> StashAsync(Repository repository, ProjectGitActionRequest request)
    {
        if (request.Target is not { } commit || !ProjectGitChanges.IsObjectId(commit)) return new("invalid");
        var stashes = ProjectGitRefs.ParseStashes(Text(await RunAsync(repository.WorkTree, ProjectGitRefs.StashArguments, MaximumListBytes, CancellationToken.None).ConfigureAwait(false)) ?? "");
        if (Array.Find(stashes, stash => stash.Commit == commit) is not { } stash) return new("changed");
        var step = request.Action switch { "stashApply" => "apply", "stashPop" => "pop", _ => "drop" };
        return await RunPlanAsync(repository, new([["stash", step, $"stash@{{{stash.Index}}}"]]), CancellationToken.None).ConfigureAwait(false);
    }

    // Says a file with conflicts is resolved: as it is now, or as one of the two sides has it.
    private async Task<ProjectGitActionResponse> ResolveConflictAsync(Repository repository, ProjectGitActionRequest request)
    {
        var conflicts = ProjectGitRefs.ParseUnmerged(Text(await RunAsync(repository.WorkTree, ProjectGitRefs.UnmergedArguments, MaximumListBytes, CancellationToken.None).ConfigureAwait(false)) ?? "");
        if (Array.Find(conflicts, conflict => conflict.Path == request.Name) is not { } file) return new("changed");
        string[] add = ["--literal-pathspecs", "add", "--all", "--", file.Path], remove = ["--literal-pathspecs", "rm", "--quiet", "--force", "--ignore-unmatch", "--", file.Path];
        switch (request.Mode)
        {
            case "ours" or "theirs":
                // A side that deleted the file has none to take: taking that side deletes it.
                return await RunPlanAsync(repository, new((request.Mode == "ours" ? file.Ours : file.Theirs) ? [["--literal-pathspecs", "checkout", "--" + request.Mode, "--", file.Path], add] : [remove]),
                    CancellationToken.None).ConfigureAwait(false);
            case null:
                if (!request.Force && HasMarkers(repository.WorkTree, file.Path)) return new("markers");
                return await RunPlanAsync(repository, new([add]), CancellationToken.None).ConfigureAwait(false);
            default:
                return new("invalid");
        }
    }

    // Whether a file still has the marks git leaves around both sides of a conflict.
    private static bool HasMarkers(string workTree, string path)
        => ProjectGitChanges.ReadWorkTreeFile(workTree, path, MaximumFileBytes).Bytes is { } bytes && ProjectGitChanges.DecodeText(bytes) is { } text
            && text.Split('\n') is var lines && Array.Exists(lines, static line => line.StartsWith("<<<<<<< ", StringComparison.Ordinal)) && Array.Exists(lines, static line => line.StartsWith(">>>>>>> ", StringComparison.Ordinal));

    private async Task<bool> ConflictedAsync(string workTree)
        => await RunAsync(workTree, ProjectGitRefs.UnmergedArguments, MaximumListBytes, CancellationToken.None).ConfigureAwait(false) is { Bytes.Length: > 0 };

    // The lists of a checkout that was changed are read again, not taken from the ones kept.
    private async Task ForgetAsync(string workTree)
    {
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            foreach (var key in _cache.Keys.Where(key => key.StartsWith(workTree + "\n", StringComparison.Ordinal) && !key.StartsWith(workTree + "\ncommit\n", StringComparison.Ordinal)).ToArray()) _cache.Remove(key);
            _bases.Clear();
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool ValidFile(string? path) => path is { Length: > 0 and <= 1024 } && !Path.IsPathRooted(path) && !path.Contains('\0', StringComparison.Ordinal)
        && !path.Split('/').Any(static segment => segment is "" or "." or "..");

    private static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* The system clears its temporary folder. */ }
    }
}

/// <summary>Asks for one action in a project's repository. What an action does not use is left unset.</summary>
/// <param name="ExpectedEpoch">The host epoch the page believes it is talking to.</param>
/// <param name="ProjectId">The project; required.</param>
/// <param name="Worktree">A worktree or nested repository; null for the project folder.</param>
/// <param name="Action">
/// <c>fetch</c>, <c>pull</c>, <c>push</c>, <c>merge</c>, <c>rebase</c>, <c>cherryPick</c>, <c>revert</c>, <c>reset</c>, <c>checkoutCommit</c>,
/// <c>continue</c>, <c>skip</c>, <c>abort</c>, <c>resolve</c>, <c>branchCreate</c>, <c>branchRename</c>, <c>branchDelete</c>, <c>branchUpstream</c>,
/// <c>remoteBranchDelete</c>, <c>tagCreate</c>, <c>tagDelete</c>, <c>tagPush</c>, <c>remoteTagDelete</c>, <c>remoteAdd</c>, <c>remoteUrl</c>,
/// <c>remoteRemove</c>, <c>remotePrune</c>, <c>stashPush</c>, <c>stashApply</c>, <c>stashPop</c> or <c>stashDrop</c>.
/// </param>
internal sealed record ProjectGitActionRequest(string? ExpectedEpoch, string? ProjectId, string? Worktree, string? Action)
{
    /// <summary>Gets the branch, tag or remote that is made or changed; the file of <c>resolve</c>.</summary>
    public string? Name { get; init; }

    /// <summary>Gets the new name of a branch.</summary>
    public string? NewName { get; init; }

    /// <summary>Gets the branch, tag or commit the action starts from or takes; the commit of a stash.</summary>
    public string? Target { get; init; }

    /// <summary>Gets the remote; every one for a fetch that names none.</summary>
    public string? Remote { get; init; }

    /// <summary>Gets the address of a remote.</summary>
    public string? Url { get; init; }

    /// <summary>Gets the message of a tag or a stash.</summary>
    public string? Message { get; init; }

    /// <summary>
    /// Gets how: <c>ff</c>, <c>merge</c> or <c>rebase</c> for a pull; <c>ff</c>, <c>noff</c> or <c>squash</c> for a merge; <c>soft</c>, <c>mixed</c> or
    /// <c>hard</c> for a reset; <c>ours</c> or <c>theirs</c> for a conflict, whose file is taken as it is when unset.
    /// </summary>
    public string? Mode { get; init; }

    /// <summary>Gets whether to do it though git would refuse: a branch that is not merged, a push over a branch that moved back (with a lease), a file that still has conflict marks.</summary>
    public bool Force { get; init; }

    /// <summary>Gets whether a fetch forgets the branches its remote no longer has.</summary>
    public bool Prune { get; init; }

    /// <summary>Gets whether the branch follows the one it starts from, or is pushed to.</summary>
    public bool SetUpstream { get; init; }

    /// <summary>Gets whether the checkout moves to the new branch.</summary>
    public bool Checkout { get; init; }

    /// <summary>Gets whether the changes that are not committed are set aside and put back after.</summary>
    public bool Autostash { get; init; }

    /// <summary>Gets whether a stash takes the files git does not track.</summary>
    public bool Untracked { get; init; }

    /// <summary>Gets whether a merge is picked or reverted against its first parent.</summary>
    public bool Mainline { get; init; }
}

/// <summary>
/// <c>ok</c>, or why it was not done: <c>in_use</c> (a session is at work in the checkout), <c>action_running</c>, <c>conflicts</c> or <c>stopped</c> (the
/// operation waits to be continued or aborted), <c>autostash_conflicts</c>, <c>operation</c> (one already waits), <c>no_operation</c>, <c>changed</c> (what was
/// meant is no longer there), <c>markers</c>, <c>diverged</c>, <c>rejected</c>, <c>no_upstream</c>, <c>not_merged</c>, <c>dirty</c>, <c>nothing</c>,
/// <c>no_identity</c>, <c>exists</c>, <c>authentication</c>, <c>unreachable</c>, <c>timeout</c>, <c>git_unavailable</c>, <c>git_too_old</c>, <c>failed</c>, or a refusal of the request.
/// </summary>
/// <param name="Status">The outcome code.</param>
/// <param name="Message">What git said, without any password.</param>
internal sealed record ProjectGitActionResponse(string Status, string? Message = null);

/// <summary>Asks to commit files of the work tree.</summary>
/// <param name="ExpectedEpoch">The host epoch the page believes it is talking to.</param>
/// <param name="ProjectId">The project; required.</param>
/// <param name="Worktree">A worktree or nested repository; null for the project folder.</param>
/// <param name="Message">The message.</param>
/// <param name="Paths">The files, from the work tree; for a renamed one, both its paths. None only to change the message of the last commit.</param>
/// <param name="Amend">Replaces the last commit.</param>
internal sealed record ProjectGitCommitRequest(string? ExpectedEpoch, string? ProjectId, string? Worktree, string? Message, string[]? Paths, bool Amend = false);

/// <summary>Asks for the commits an interactive rebase would change.</summary>
/// <param name="ExpectedEpoch">The host epoch the page believes it is talking to.</param>
/// <param name="ProjectId">The project; required.</param>
/// <param name="Worktree">A worktree or nested repository; null for the project folder.</param>
/// <param name="From">The full id of the oldest commit to change.</param>
/// <param name="Onto">Instead of it, the branch the commits are put onto.</param>
internal sealed record ProjectGitRebaseCommitsRequest(string? ExpectedEpoch, string? ProjectId, string? Worktree, string? From, string? Onto);

/// <summary>
/// <c>ok</c> with the commits, <c>not_ancestor</c> (the current branch does not have the commit), <c>too_many</c>, <c>not_found</c>, <c>no_commit</c>,
/// <c>git_failed</c>, or a refusal of the request.
/// </summary>
/// <param name="Status">The outcome code.</param>
internal sealed record ProjectGitRebaseCommitsResponse(string Status)
{
    /// <summary>Gets the commit the branch is at: the rebase is refused once it moved.</summary>
    public string? Head { get; init; }

    /// <summary>Gets the commit the others are put onto; null to start the history over.</summary>
    public string? Onto { get; init; }

    /// <summary>Gets the commits, the newest first, without the merges.</summary>
    public ProjectGitRebaseCommit[] Commits { get; init; } = [];

    /// <summary>Gets how many merges the range has: the rebase leaves them out and puts their commits in one line.</summary>
    public int Merges { get; init; }
}

/// <summary>A commit of an interactive rebase.</summary>
/// <param name="Id">The full object id.</param>
/// <param name="ShortId">The abbreviated id.</param>
/// <param name="Author">The name of the author.</param>
/// <param name="Time">When it was committed.</param>
/// <param name="Message">The whole message.</param>
/// <param name="Published">A branch of a remote has it already.</param>
internal sealed record ProjectGitRebaseCommit(string Id, string ShortId, string Author, string? Time, string Message, bool Published);

/// <summary>Asks for an interactive rebase of the current branch.</summary>
/// <param name="ExpectedEpoch">The host epoch the page believes it is talking to.</param>
/// <param name="ProjectId">The project; required.</param>
/// <param name="Worktree">A worktree or nested repository; null for the project folder.</param>
/// <param name="Head">The commit the branch was at when the plan was made.</param>
/// <param name="Onto">The commit the others are put onto; null to start the history over.</param>
/// <param name="Steps">What becomes of each commit, the oldest first.</param>
/// <param name="Autostash">Sets the changes that are not committed aside, and puts them back after.</param>
internal sealed record ProjectGitRebaseRequest(string? ExpectedEpoch, string? ProjectId, string? Worktree, string? Head, string? Onto, ProjectGitRebaseStep[]? Steps, bool Autostash = false);

/// <summary>What becomes of one commit in an interactive rebase.</summary>
/// <param name="Commit">The full id of the commit.</param>
/// <param name="Action"><c>pick</c>, <c>squash</c> or <c>fixup</c> (melted into the commit before it, its message kept or not), or <c>drop</c>.</param>
/// <param name="Message">With <c>pick</c>, the new message of the commit and of those melted into it.</param>
internal sealed record ProjectGitRebaseStep(string? Commit, string? Action, string? Message = null);
