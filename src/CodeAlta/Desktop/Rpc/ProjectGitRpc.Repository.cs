using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security;
using System.Text;
using CodeAlta.Catalog.Worktrees;
using CodeAlta.Orchestration.Runtime;
using NeoAstra.Rpc;

namespace CodeAlta.Desktop.Rpc;

// What the Git view shows of a repository beside its changes: its branches, remotes, tags and stashes, the operation it
// stopped in, and its history.
internal sealed partial class ProjectGitService
{
    /// <summary>Most characters of a commit message that are shown.</summary>
    internal const int MaximumMessageLength = 64 * 1024;

    /// <summary>Longest text a search of the history takes, in UTF-16 units.</summary>
    internal const int MaximumSearchLength = 200;

    private const int MaximumSearchWords = 12;
    private const int MaximumSnapshots = 32;
    private const int MaximumEventCommits = 500;

    // The commits a walk started from, by the name its first page gave them: the next pages go on from the same ones,
    // whatever was committed or fetched meanwhile.
    private readonly Dictionary<string, string[]> _snapshots = new(StringComparer.Ordinal);
    private readonly Queue<string> _snapshotOrder = new();

    /// <summary>The sessions that are at work, each with the folder it works in; null where no session runs.</summary>
    internal Func<IReadOnlyList<SessionWorkFolder>>? BusySessions { get; init; }

    /// <summary>
    /// Returns the branches, remotes, tags and stashes of a repository, the operation it stopped in and its conflicts.
    /// A page that names the answer it already has gets <c>unchanged</c> and nothing else.
    /// </summary>
    [NeoRpcMethod("overview", TimeoutMilliseconds = 60_000)]
    public async Task<ProjectGitOverviewResponse> OverviewAsync(ProjectGitOverviewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (repository, refusal) = await OpenAsync(request.ExpectedEpoch, request.ProjectId, request.Worktree, cancellationToken, includeSiblings: true).ConfigureAwait(false);
        if (repository is null) return new(refusal);
        var folder = repository.WorkTree;
        var refs = RunAsync(folder, ProjectGitRefs.ListArguments, MaximumListBytes, cancellationToken);
        var track = RunAsync(folder, ProjectGitRefs.TrackArguments, MaximumListBytes, cancellationToken);
        var remotes = RunAsync(folder, ProjectGitRefs.RemoteArguments, MaximumListBytes, cancellationToken);
        var stashes = RunAsync(folder, ProjectGitRefs.StashArguments, MaximumListBytes, cancellationToken);
        var unmerged = RunAsync(folder, ProjectGitRefs.UnmergedArguments, MaximumListBytes, cancellationToken);
        var head = await HeadAsync(folder, cancellationToken).ConfigureAwait(false);
        if (Text(await refs.ConfigureAwait(false)) is not { } listed) return new("git_failed") { ProjectId = repository.ProjectId, Repositories = repository.Repositories };

        // Conflicts that could not be read are not "none": the page would offer to commit.
        if (Text(await unmerged.ConfigureAwait(false)) is not { } conflicted) return new("git_failed") { ProjectId = repository.ProjectId, Repositories = repository.Repositories };

        var list = ProjectGitRefs.Parse(listed, Text(await track.ConfigureAwait(false)), repository.Detached ? null : repository.Branch);
        // Git answers with an error where there is no remote: that is no remote, not a failure.
        var remoteList = ProjectGitRefs.ParseRemotes(Text(await remotes.ConfigureAwait(false)) ?? "");
        var stashList = ProjectGitRefs.ParseStashes(Text(await stashes.ConfigureAwait(false)) ?? "");
        var conflicts = ProjectGitRefs.ParseUnmerged(conflicted);
        var operation = ProjectGitRefs.ReadOperation(repository.GitDirectory);
        var busy = Busy(folder);
        var fetched = LastFetch(repository);
        var tips = ProjectGitChanges.Hash(string.Join('\n', (string?[])[head, .. list.Tips.Order(StringComparer.Ordinal)]));
        var revision = ProjectGitChanges.Hash(string.Join('\n', (string?[])[folder, repository.Branch, head, busy.ToString(), fetched, operation?.ToString(), list.DefaultBranch, list.Truncated.ToString(),
            .. list.Branches.Select(static item => item.ToString()), .. list.RemoteBranches.Select(static item => item.ToString()), .. list.Tags.Select(static item => item.ToString()),
            .. remoteList.Select(static item => item.ToString()), .. stashList.Select(static item => item.ToString()), .. conflicts.Select(static item => item.ToString())]));
        if (string.Equals(request.KnownRevision, revision, StringComparison.Ordinal))
            return new("unchanged") { ProjectId = repository.ProjectId, Revision = revision, Repositories = repository.Repositories };
        return new("ok")
        {
            ProjectId = repository.ProjectId, Revision = revision, TipsRevision = tips, Root = folder, Branch = repository.Branch, Head = head, Detached = repository.Detached,
            Busy = busy, DefaultBranch = list.DefaultBranch, Branches = list.Branches, RemoteBranches = list.RemoteBranches, Tags = list.Tags, Remotes = remoteList, Stashes = stashList,
            Operation = operation, Conflicts = conflicts, LastFetchedAt = fetched, Truncated = list.Truncated, Repositories = repository.Repositories,
        };
    }

    /// <summary>
    /// Walks the history: the commits of every branch, of the current one, or of a named one, that match what is
    /// searched. They come in groups as git finds them, then one <c>end</c> that says whether there are more.
    /// </summary>
    [NeoRpcMethod("history")]
    public NeoRpcChannel<ProjectGitHistoryEvent> History(ProjectGitHistoryRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new(HistoryAsync(request, cancellationToken), DesktopJsonContext.Default.ProjectGitHistoryEvent);
    }

    internal async IAsyncEnumerable<ProjectGitHistoryEvent> HistoryAsync(ProjectGitHistoryRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var (repository, refusal) = await OpenAsync(request.ExpectedEpoch, request.ProjectId, request.Worktree, cancellationToken).ConfigureAwait(false);
        if (repository is null) { yield return ProjectGitHistoryEvent.End(refusal); yield break; }
        if (Query(request, repository.WorkTree) is not { } query) { yield return ProjectGitHistoryEvent.End("invalid"); yield break; }
        var (snapshot, starts, status) = await StartsAsync(repository, request, cancellationToken).ConfigureAwait(false);
        if (starts is null) { yield return ProjectGitHistoryEvent.End(status); yield break; }
        // A repository without a commit has no history, which is no failure.
        if (starts.Length == 0) { yield return ProjectGitHistoryEvent.End("ok", snapshot); yield break; }

        // A searched text that is the id of a commit finds that commit first, when it is part of what is searched.
        if (query.Skip == 0 && request.Words is [{ } word] && IsAbbreviatedId(word) && await NamedAsync(repository.WorkTree, word, query, starts, cancellationToken).ConfigureAwait(false) is { } named)
            yield return new("commits") { Commits = [named] };

        var given = 0;
        var more = false;
        string? failure = null;
        await using var groups = ProjectGitHistory.WalkAsync(repository.WorkTree, query, starts, cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            try
            {
                if (!await groups.MoveNextAsync().ConfigureAwait(false)) break;
            }
            catch (IOException)
            {
                failure = "git_failed";
                break;
            }

            if (groups.Current.Length == 0) { more = true; break; }
            given += groups.Current.Length;
            foreach (var part in groups.Current.Chunk(MaximumEventCommits)) yield return new("commits") { Commits = part };
        }

        yield return ProjectGitHistoryEvent.End(failure ?? "ok", snapshot, more, query.Skip + given);
    }

    /// <summary>Returns the whole message of a commit, who wrote and who committed it, and its parents.</summary>
    [NeoRpcMethod("commit")]
    public async Task<ProjectGitCommitDetailResponse> CommitAsync(ProjectGitCommitDetailRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (repository, refusal) = await OpenAsync(request.ExpectedEpoch, request.ProjectId, request.Worktree, cancellationToken).ConfigureAwait(false);
        if (repository is null) return new(refusal);
        if (request.Commit is not { } commit || !ProjectGitChanges.IsObjectId(commit)) return new("invalid");
        var output = Text(await RunAsync(repository.WorkTree, ["log", "-1", "--no-show-signature", "--no-color",
            "--format=%H%x1f%h%x1f%P%x1f%an%x1f%ae%x1f%aI%x1f%cn%x1f%ce%x1f%cI%x1f%B", commit, "--"], MaximumListBytes, cancellationToken).ConfigureAwait(false));
        if (output?.Split('\u001f', 10) is not { Length: 10 } fields || !ProjectGitChanges.IsObjectId(fields[0])) return new("not_found");
        var message = fields[9].Trim();
        return new("ok")
        {
            Id = fields[0], ShortId = fields[1], Parents = fields[2].Split(' ', StringSplitOptions.RemoveEmptyEntries),
            Author = ProjectGitHistory.Line(fields[3], 200), AuthorEmail = ProjectGitHistory.Line(fields[4], 200), AuthoredAt = ProjectGitHistory.Time(fields[5]),
            Committer = ProjectGitHistory.Line(fields[6], 200), CommitterEmail = ProjectGitHistory.Line(fields[7], 200), CommittedAt = ProjectGitHistory.Time(fields[8]),
            Message = message.Length <= MaximumMessageLength ? message : message[..MaximumMessageLength],
        };
    }

    // What a page is asked for, or null for a request no page makes.
    private static GitHistoryQuery? Query(ProjectGitHistoryRequest request, string workTree)
    {
        var words = request.Words ?? [];
        if (words.Length > MaximumSearchWords || !words.All(static word => ValidSearch(word)) || request.Author is not null && !ValidSearch(request.Author) || request.Path is not null && !ValidSearch(request.Path, MaximumWorktreeLength)
            || request.Skip < 0 || request.Limit is <= 0 or > ProjectGitHistory.MaximumPage) return null;
        return new(request.FirstParent, words, request.Author, request.Path is null ? [] : ProjectGitHistory.PathSpecs(workTree, request.Path), request.Skip, request.Limit);

        static bool ValidSearch(string text, int limit = MaximumSearchLength) => text.Length > 0 && text.Length <= limit && !string.IsNullOrWhiteSpace(text) && !text.AsSpan().ContainsAnyInRange('\0', '\u001f');
    }

    // The commits a walk starts from: those its first page kept, or the ones the branches name now.
    private async Task<(string? Snapshot, string[]? Starts, string Status)> StartsAsync(Repository repository, ProjectGitHistoryRequest request, CancellationToken cancellationToken)
    {
        if (request.Snapshot is { } known)
        {
            lock (_snapshots) return _snapshots.TryGetValue(known, out var kept) ? (known, kept, "ok") : (null, null, "stale_snapshot");
        }

        string[] starts;
        switch (request.Scope)
        {
            case "all":
                if (Text(await RunAsync(repository.WorkTree, ProjectGitRefs.ListArguments, MaximumListBytes, cancellationToken).ConfigureAwait(false)) is not { } listed) return (null, null, "git_failed");
                var tips = new HashSet<string>(ProjectGitRefs.Parse(listed, null, null).Tips, StringComparer.Ordinal);
                if (await HeadAsync(repository.WorkTree, cancellationToken).ConfigureAwait(false) is { } head) tips.Add(head);
                starts = [.. tips];
                break;
            case "head":
                starts = await HeadAsync(repository.WorkTree, cancellationToken).ConfigureAwait(false) is { } current ? [current] : [];
                break;
            case "ref":
                if (!IsRevision(request.Reference)) return (null, null, "invalid");
                if (await ResolveAsync(repository.WorkTree, request.Reference!, cancellationToken).ConfigureAwait(false) is not { } named) return (null, null, "not_found");
                starts = [named];
                break;
            default:
                return (null, null, "invalid");
        }

        if (request.Exclude is { } exclude)
        {
            if (!IsRevision(exclude)) return (null, null, "invalid");
            if (await ResolveAsync(repository.WorkTree, exclude, cancellationToken).ConfigureAwait(false) is not { } left) return (null, null, "not_found");
            starts = [.. starts, "^" + left];
        }

        var name = Guid.NewGuid().ToString("N");
        lock (_snapshots)
        {
            _snapshots[name] = starts;
            _snapshotOrder.Enqueue(name);
            while (_snapshotOrder.Count > MaximumSnapshots) _snapshots.Remove(_snapshotOrder.Dequeue());
        }

        return (name, starts, "ok");
    }

    private Task<string?> HeadAsync(string workTree, CancellationToken cancellationToken) => ResolveAsync(workTree, "HEAD", cancellationToken);

    // The commit a branch, a tag or an id names; null when there is none. An `expression` is one made here from an id.
    private async Task<string?> ResolveAsync(string workTree, string revision, CancellationToken cancellationToken, bool expression = false)
        => (expression || IsRevision(revision)) && Line(await RunAsync(workTree, ["rev-parse", "--verify", "--quiet", "--end-of-options", revision + "^{commit}"], MaximumHeadBytes, cancellationToken).ConfigureAwait(false)) is { } id
            && ProjectGitChanges.IsObjectId(id) ? id : null;

    // The commit an id names, when the history that is searched has it and it matches the author and the path.
    private async Task<ProjectGitHistoryCommit?> NamedAsync(string workTree, string id, GitHistoryQuery query, IReadOnlyList<string> starts, CancellationToken cancellationToken)
    {
        // Such a text can also be the name of a branch, which is not what is searched.
        if (await ResolveAsync(workTree, id, cancellationToken).ConfigureAwait(false) is not { } commit || !commit.StartsWith(id, StringComparison.OrdinalIgnoreCase)
            || await FirstAsync([commit], query with { Words = [], Author = null, PathSpecs = [] }).ConfigureAwait(false) is not { } found) return null;
        // With its parents left out, the walk is this commit alone.
        if ((query.Author is not null || query.PathSpecs.Count > 0) && await FirstAsync([commit, .. found.Parents.Select(static parent => "^" + parent)], query with { Words = [] }).ConfigureAwait(false) is null) return null;
        var from = starts.Where(static start => start[0] != '^').ToArray();
        // Nothing is left of the commit without the history of the starts: they have it.
        if (await FirstAsync([commit, .. from.Select(static start => "^" + start)]).ConfigureAwait(false) is not null) return null;
        foreach (var left in starts.Where(static start => start[0] == '^')) if (await FirstAsync([commit, left]).ConfigureAwait(false) is null) return null;
        if (!query.FirstParent) return found;
        await foreach (var group in ProjectGitHistory.WalkAsync(workTree, new(true, [], null, [], 0, int.MaxValue / 2), found.Parents is [var parent, ..] ? [.. from, "^" + parent] : from, cancellationToken).ConfigureAwait(false))
            if (Array.Exists(group, other => other.Id == commit)) return found;
        return null;

        async Task<ProjectGitHistoryCommit?> FirstAsync(IReadOnlyList<string> walk, GitHistoryQuery? of = null)
        {
            await foreach (var group in ProjectGitHistory.WalkAsync(workTree, (of ?? new(false, [], null, [], 0, 1)) with { Skip = 0, Limit = 1, FirstParent = false }, walk, cancellationToken).ConfigureAwait(false))
                return group.Length > 0 ? group[0] : null;
            return null;
        }
    }

    /// <summary>Whether a text names a commit by its first digits: four at least, as git asks.</summary>
    internal static bool IsAbbreviatedId(string text) => text.Length is >= 4 and <= 64 && !text.AsSpan().ContainsAnyExcept("0123456789abcdefABCDEF");

    /// <summary>Whether a text can be given to git as a branch, a tag or a commit: a name git allows, never an option or an expression.</summary>
    internal static bool IsRevision(string? text) => GitWorktreeService.IsReferenceName(text);

    // A session is at work in the checkout: what changes its files or its branch waits for it.
    private bool Busy(string workTree) => BusySessions is { } sessions && CheckoutSessions.IsBusy(sessions(), workTree);

    // When the repository was last fetched, from this checkout or from the main one.
    private static string? LastFetch(Repository repository)
    {
        DateTime? last = null;
        foreach (var directory in (string?[])[repository.GitDirectory, GitWorktreeService.FindCommonDirectory(repository.WorkTree)])
        {
            try
            {
                if (directory is not null && new FileInfo(Path.Combine(directory, "FETCH_HEAD")) is { Exists: true } file && (last is null || file.LastWriteTimeUtc > last)) last = file.LastWriteTimeUtc;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                // Not known: nothing is said.
            }
        }

        return last?.ToString("o", CultureInfo.InvariantCulture);
    }

    private static string? Text(GitOutput? output) => output is { } value ? Encoding.UTF8.GetString(value.Bytes) : null;
}

/// <summary>Asks for the branches, remotes, tags and stashes of a project's repository.</summary>
/// <param name="ExpectedEpoch">The host epoch the page believes it is talking to.</param>
/// <param name="ProjectId">The project; required.</param>
/// <param name="Worktree">A worktree or nested repository; null for the project folder.</param>
/// <param name="KnownRevision">The revision of the answer the page has; the same one is answered with <c>unchanged</c>.</param>
internal sealed record ProjectGitOverviewRequest(string? ExpectedEpoch, string? ProjectId, string? Worktree = null, string? KnownRevision = null);

/// <summary>
/// <c>ok</c> with the repository, <c>unchanged</c> with its revision, <c>git_failed</c>, or one of the refusals of
/// <see cref="ProjectGitStatusResponse"/>.
/// </summary>
/// <param name="Status">The outcome code.</param>
internal sealed record ProjectGitOverviewResponse(string Status)
{
    /// <summary>Gets the project the values belong to.</summary>
    public string? ProjectId { get; init; }

    /// <summary>Gets what identifies this answer: it changes when anything in it does.</summary>
    public string? Revision { get; init; }

    /// <summary>Gets what identifies the commits the branches, tags and HEAD name: the history is walked again when it changes.</summary>
    public string? TipsRevision { get; init; }

    /// <summary>Gets the work tree of the repository.</summary>
    public string? Root { get; init; }

    /// <summary>Gets the checked-out branch, or the first seven digits of the commit when detached.</summary>
    public string? Branch { get; init; }

    /// <summary>Gets the commit that is checked out; null in a repository without a commit.</summary>
    public string? Head { get; init; }

    /// <summary>Gets whether <c>HEAD</c> names a commit instead of a branch.</summary>
    public bool Detached { get; init; }

    /// <summary>Gets whether a session is at work in the checkout: its files and its branch are left to it.</summary>
    public bool Busy { get; init; }

    /// <summary>Gets the main branch of the remote (<c>origin/main</c>), when the repository knows it.</summary>
    public string? DefaultBranch { get; init; }

    /// <summary>Gets the local branches.</summary>
    public ProjectGitBranch[] Branches { get; init; } = [];

    /// <summary>Gets the branches of the remotes, as last fetched.</summary>
    public ProjectGitRemoteBranch[] RemoteBranches { get; init; } = [];

    /// <summary>Gets the tags.</summary>
    public ProjectGitTag[] Tags { get; init; } = [];

    /// <summary>Gets the remotes.</summary>
    public ProjectGitRemote[] Remotes { get; init; } = [];

    /// <summary>Gets the stashes, the newest first.</summary>
    public ProjectGitStash[] Stashes { get; init; } = [];

    /// <summary>Gets the operation the checkout stopped in; null when there is none.</summary>
    public ProjectGitOperation? Operation { get; init; }

    /// <summary>Gets the files with conflicts.</summary>
    public ProjectGitConflict[] Conflicts { get; init; } = [];

    /// <summary>Gets when the repository was last fetched; null when it never was.</summary>
    public string? LastFetchedAt { get; init; }

    /// <summary>Gets whether there are more branches and tags than the answer holds.</summary>
    public bool Truncated { get; init; }

    /// <summary>Gets the repository choices of a folder that is no repository itself.</summary>
    public ProjectGitRepository[]? Repositories { get; init; }
}

/// <summary>A local branch.</summary>
/// <param name="Name">The name, without <c>refs/heads/</c>.</param>
/// <param name="Commit">The commit it names.</param>
/// <param name="Current">Whether the checkout is on it.</param>
/// <param name="Upstream">The branch it follows, such as <c>origin/main</c>.</param>
/// <param name="Ahead">Its commits the upstream does not have; null when not known.</param>
/// <param name="Behind">The commits of the upstream it does not have; null when not known.</param>
/// <param name="Gone">The upstream was deleted.</param>
/// <param name="Worktree">The checkout that is on it, when one is.</param>
/// <param name="Time">When its commit was made.</param>
internal sealed record ProjectGitBranch(string Name, string Commit, bool Current, string? Upstream, int? Ahead, int? Behind, bool Gone, string? Worktree, string? Time);

/// <summary>A branch of a remote, as last fetched.</summary>
/// <param name="Name">The name with its remote: <c>origin/main</c>.</param>
/// <param name="Commit">The commit it names.</param>
/// <param name="Time">When its commit was made.</param>
internal sealed record ProjectGitRemoteBranch(string Name, string Commit, string? Time);

/// <summary>A tag of a commit.</summary>
/// <param name="Name">The name, without <c>refs/tags/</c>.</param>
/// <param name="Commit">The commit it names.</param>
/// <param name="Annotated">Whether it has a message and an author of its own.</param>
/// <param name="Time">When it was made, or its commit for a tag that is only a name.</param>
internal sealed record ProjectGitTag(string Name, string Commit, bool Annotated, string? Time);

/// <summary>A remote.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Url">The address it is fetched from, without a password.</param>
/// <param name="PushUrl">The address it is pushed to, when it is another one.</param>
internal sealed record ProjectGitRemote(string Name, string Url, string? PushUrl);

/// <summary>Changes that were set aside.</summary>
/// <param name="Index">Its place: 0 is the newest. It changes when another one is added or dropped.</param>
/// <param name="Commit">The commit that holds it, which is what names it for good.</param>
/// <param name="Message">What it says.</param>
/// <param name="Time">When it was made.</param>
internal sealed record ProjectGitStash(int Index, string Commit, string Message, string? Time);

/// <summary>An operation that stopped and waits to be continued or aborted.</summary>
/// <param name="Kind"><c>rebase</c>, <c>merge</c>, <c>cherryPick</c>, <c>revert</c>, <c>am</c> or <c>bisect</c>.</param>
/// <param name="Step">The commit of a rebase it is at, from 1.</param>
/// <param name="Total">The commits of the rebase.</param>
/// <param name="Branch">The branch that is rebased.</param>
/// <param name="Onto">The commit it is rebased onto.</param>
/// <param name="Commit">The commit it stopped at.</param>
internal sealed record ProjectGitOperation(string Kind, int? Step, int? Total, string? Branch, string? Onto, string? Commit);

/// <summary>A file with conflicts.</summary>
/// <param name="Path">Its path from the work tree.</param>
/// <param name="Ours">Whether the side of <c>HEAD</c> has the file.</param>
/// <param name="Theirs">Whether the side that comes in has the file.</param>
internal sealed record ProjectGitConflict(string Path, bool Ours, bool Theirs);

/// <summary>Asks for a page of the history.</summary>
/// <param name="ExpectedEpoch">The host epoch the page believes it is talking to.</param>
/// <param name="ProjectId">The project; required.</param>
/// <param name="Worktree">A worktree or nested repository; null for the project folder.</param>
/// <param name="Scope"><c>all</c> (every branch, tag and HEAD), <c>head</c> (the current branch) or <c>ref</c> (<paramref name="Reference"/>).</param>
/// <param name="Reference">The branch, tag or commit whose history is asked for.</param>
/// <param name="Exclude">A branch, tag or commit whose history is left out.</param>
/// <param name="FirstParent">Follows only the first parent of merges.</param>
/// <param name="Words">Texts the message holds, all of them; one that is the id of a commit also finds that commit.</param>
/// <param name="Author">A text the name or the address of the author holds.</param>
/// <param name="Path">A path the commits changed, or a part of one.</param>
/// <param name="Snapshot">What the first page answered: the next pages go on from the same commits.</param>
/// <param name="Skip">What the page before answered as <see cref="ProjectGitHistoryEvent.Next"/>.</param>
/// <param name="Limit">The commits of this page; those of the same second as the last one come with it.</param>
internal sealed record ProjectGitHistoryRequest(string? ExpectedEpoch, string? ProjectId, string? Worktree, string? Scope, string? Reference = null, string? Exclude = null, bool FirstParent = false,
    string[]? Words = null, string? Author = null, string? Path = null, string? Snapshot = null, int Skip = 0, int Limit = 200);

/// <summary>Some commits of a page (<c>commits</c>), or its <c>end</c>.</summary>
/// <param name="Kind"><c>commits</c> or <c>end</c>.</param>
internal sealed record ProjectGitHistoryEvent(string Kind)
{
    /// <summary>Gets the commits, the newest first.</summary>
    public ProjectGitHistoryCommit[]? Commits { get; init; }

    /// <summary>
    /// Gets how the page ended: <c>ok</c>, <c>git_failed</c>, <c>not_found</c> (no such branch), <c>stale_snapshot</c> (the
    /// history is asked again from its start), or a refusal of the request.
    /// </summary>
    public string? Status { get; init; }

    /// <summary>Gets what the next page names.</summary>
    public string? Snapshot { get; init; }

    /// <summary>Gets whether there are older commits.</summary>
    public bool More { get; init; }

    /// <summary>Gets how many commits the next page skips. A page can hold more than it was asked for: commits of one second are not taken apart.</summary>
    public int Next { get; init; }

    internal static ProjectGitHistoryEvent End(string status, string? snapshot = null, bool more = false, int next = 0) => new("end") { Status = status, Snapshot = snapshot, More = more, Next = next };
}

/// <summary>A commit of the history.</summary>
/// <param name="Id">The full object id.</param>
/// <param name="ShortId">The abbreviated id git prints.</param>
/// <param name="Parents">The full ids of its parents.</param>
/// <param name="Author">The name of the author.</param>
/// <param name="Time">When it was committed.</param>
/// <param name="Subject">The first line of its message.</param>
internal sealed record ProjectGitHistoryCommit(string Id, string ShortId, string[] Parents, string Author, string Time, string Subject);

/// <summary>Asks for everything a commit says.</summary>
/// <param name="ExpectedEpoch">The host epoch the page believes it is talking to.</param>
/// <param name="ProjectId">The project; required.</param>
/// <param name="Worktree">A worktree or nested repository; null for the project folder.</param>
/// <param name="Commit">The full id of the commit.</param>
internal sealed record ProjectGitCommitDetailRequest(string? ExpectedEpoch, string? ProjectId, string? Worktree, string? Commit);

/// <summary><c>ok</c> with the commit, <c>not_found</c>, or a refusal of the request.</summary>
/// <param name="Status">The outcome code.</param>
internal sealed record ProjectGitCommitDetailResponse(string Status)
{
    /// <summary>Gets the full object id.</summary>
    public string? Id { get; init; }

    /// <summary>Gets the abbreviated id.</summary>
    public string? ShortId { get; init; }

    /// <summary>Gets the full ids of the parents.</summary>
    public string[] Parents { get; init; } = [];

    /// <summary>Gets the name of the author.</summary>
    public string? Author { get; init; }

    /// <summary>Gets the address of the author.</summary>
    public string? AuthorEmail { get; init; }

    /// <summary>Gets when it was written.</summary>
    public string? AuthoredAt { get; init; }

    /// <summary>Gets the name of the committer.</summary>
    public string? Committer { get; init; }

    /// <summary>Gets the address of the committer.</summary>
    public string? CommitterEmail { get; init; }

    /// <summary>Gets when it was committed.</summary>
    public string? CommittedAt { get; init; }

    /// <summary>Gets the whole message.</summary>
    public string? Message { get; init; }
}
