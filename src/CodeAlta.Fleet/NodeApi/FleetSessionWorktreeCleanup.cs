using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Worktrees;
using CodeAlta.Fleet.Identity;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;
using XenoAtom.Logging;

namespace CodeAlta.Fleet.NodeApi;

/// <summary>
/// Removes the worktrees no session of a node uses any more (<c>doc/fleet/node.md</c>, "Workspaces").
/// </summary>
/// <remarks>
/// <para>
/// A pass, once a while after the node starts and then every <see cref="Interval"/>, removes a clean worktree on an
/// <c>alta/</c> branch when every session that records it is archived, deleted, or idle for <see cref="IdleTime"/>, and none
/// works or waits for a person. Its branch goes with it only when all its commits are in another
/// branch. A session whose worktree was removed gets a new one, from the branch that kept its commits, when
/// it is given a prompt again (<see cref="KeptBranch"/>).
/// </para>
/// <para>
/// The worktrees a pass saw are kept in the fleet folder (<c>fleet/session-worktrees.json</c>): one whose session is no
/// longer listed is the worktree of a deleted session, whose path the deletion no longer gives.
/// </para>
/// </remarks>
public sealed class FleetSessionWorktreeCleanup : IAsyncDisposable
{
    /// <summary>How long a session is idle before its worktree is removed.</summary>
    public static readonly TimeSpan IdleTime = TimeSpan.FromDays(7);

    /// <summary>How long after the start of the node the first pass runs.</summary>
    public static readonly TimeSpan FirstPass = TimeSpan.FromMinutes(2);

    /// <summary>How long between two passes.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    /// <summary>The name of the file of the worktrees a pass saw, in the fleet folder of the profile.</summary>
    public const string FileName = "session-worktrees.json";

    // The most removed worktrees remembered for the sessions that may come back; the oldest go first.
    private const int MaxRemembered = 2000;

    private readonly CodeAltaHost _host;
    private readonly GitWorktreeService _git;
    private readonly TimeProvider _time;
    private readonly string _path;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _pass = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Logger _logger = LogManager.GetLogger("CodeAlta.Fleet.Worktrees");
    private Task? _loop;
    private FleetWorktreeUsage? _usage;
    private int _disposed;

    /// <summary>Creates the cleanup of the worktrees of the sessions of a node; nothing runs before <see cref="Start"/>.</summary>
    /// <param name="host">The host of the node.</param>
    /// <param name="time">The clock; null for the system's.</param>
    /// <exception cref="ArgumentNullException"><paramref name="host"/> is null.</exception>
    public FleetSessionWorktreeCleanup(CodeAltaHost host, TimeProvider? time = null)
        : this(host, time, null)
    {
    }

    internal FleetSessionWorktreeCleanup(CodeAltaHost host, TimeProvider? time, GitRunner? run)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
        _git = new GitWorktreeService(host.CatalogOptions, new CodeAltaConfigStore(host.CatalogOptions), run);
        _time = time ?? TimeProvider.System;
        _path = Path.Combine(host.CatalogOptions.FleetRoot, FileName);
    }

    /// <summary>Gets what the last pass measured; null before the first one.</summary>
    public FleetWorktreeUsage? Usage => Volatile.Read(ref _usage);

    /// <summary>Starts the passes: the first after <see cref="FirstPass"/>, then every <see cref="Interval"/>, until disposed.</summary>
    public void Start()
    {
        lock (_gate) _loop ??= Task.Run(LoopAsync);
    }

    /// <summary>Gets the branch that kept the commits of a session whose worktree a pass removed.</summary>
    /// <param name="sessionId">The session.</param>
    /// <returns>The branch; null when none was kept, or no pass removed its worktree.</returns>
    public string? KeptBranch(string sessionId)
        => LastRemoval(sessionId)?.Branch;

    // A failed git removal can leave the working folder in place without the checkout that made it usable.
    internal bool IsDamagedFolder(string sessionId, string folder)
        => LastRemoval(sessionId)?.DamagedRoot is { } root && GitWorktreeService.IsWithin(folder, root) && !File.Exists(Path.Combine(root, ".git"));

    private FleetRemovedSessionWorktree? LastRemoval(string sessionId)
    {
        lock (_gate) return Read().Removed.LastOrDefault(removed => string.Equals(removed.SessionId, sessionId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Forgets the removed worktree of a session that works in a new one.</summary>
    /// <param name="sessionId">The session.</param>
    public void Forget(string sessionId)
    {
        lock (_gate)
        {
            var state = Read();
            if (state.Removed.Any(removed => string.Equals(removed.SessionId, sessionId, StringComparison.OrdinalIgnoreCase)))
                Write(state with { Removed = [.. state.Removed.Where(removed => !string.Equals(removed.SessionId, sessionId, StringComparison.OrdinalIgnoreCase))] });
        }
    }

    /// <summary>Runs one pass: removes the worktrees no longer used, and measures the others.</summary>
    /// <param name="cancellationToken">Stops the pass.</param>
    /// <returns>What the worktrees that stay take; the last measure when the sessions cannot be read now.</returns>
    /// <exception cref="OperationCanceledException">The token was canceled.</exception>
    public async Task<FleetWorktreeUsage?> RunOnceAsync(CancellationToken cancellationToken)
    {
        await _pass.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RunPassAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pass.Release();
        }
    }

    private async Task<FleetWorktreeUsage?> RunPassAsync(CancellationToken cancellationToken)
    {
        OwnedWorkspaceSnapshot snapshot;
        try
        {
            snapshot = await _host.WorkspaceReads.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OwnedWorkspaceBusyException)
        {
            return Usage;
        }

        var now = _time.GetUtcNow();
        var known = ReadLocked();
        var movedAway = _host.RuntimeService.Relinquishments.ListRelinquished();
        var paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        // As in the desktop guard, a session records a folder, which may be below the checkout root.
        var owners = snapshot.Sessions.Where(session => !movedAway.Contains(session.SessionId))
            .ToLookup(static session => GitWorktreeService.FindCheckoutRoot(session.WorktreePath ?? session.WorkspacePath), paths);
        var listed = snapshot.Sessions.Select(static session => session.SessionId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var entries = new List<FleetSessionWorktreeEntry>();
        foreach (var checkout in owners)
        {
            if (checkout.Key is not { } root) continue;
            foreach (var session in checkout)
            {
                if (session.WorktreePath is not { Length: > 0 } folder || session.WorkspacePath is not { Length: > 0 } project) continue;
                // If a worktree disappears inside another checkout, never nominate that enclosing checkout instead.
                folder = Path.TrimEndingDirectorySeparator(folder);
                if (!paths.Equals(folder, root) && !paths.Equals(folder, GitWorktreeService.ResolveSessionCheckout(project, folder).Folder)) continue;
                entries.Add(new FleetSessionWorktreeEntry(session.SessionId, project, root));
            }
        }
        entries.AddRange(known.Worktrees.Where(entry => !listed.Contains(entry.SessionId)));
        var groups = entries.ToLookup(static entry => entry.Root, paths);
        var ownerIds = groups.SelectMany(group => owners[group.Key]).Select(static session => session.SessionId);
        // Destructive cleanup uses the batched id overload so persisted queued prompts are re-read fresh before removal.
        var atWork = await _host.Commands.ReadSessionsAtWorkAsync([.. ownerIds]).ConfigureAwait(false);
        var waiting = (await _host.ListSessionsWaitingForPersonAsync().ConfigureAwait(false)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var checkouts = new Dictionary<string, IReadOnlyList<GitWorktree>?>(paths);
        var kept = new List<FleetSessionWorktreeEntry>();
        var removed = new List<FleetRemovedSessionWorktree>();
        var goneCount = 0;
        foreach (var group in groups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var project = group.First().ProjectPath;
            if (!checkouts.TryGetValue(project, out var worktrees))
                checkouts[project] = worktrees = await _git.ListAsync(project, cancellationToken).ConfigureAwait(false);
            if (worktrees is null)
            {
                // Retry remembered paths: a deleted session cannot nominate its worktree again.
                kept.AddRange(group.Where(entry => !listed.Contains(entry.SessionId) && Directory.Exists(entry.Root)));
                continue;
            }
            // Only a worktree made for a session (an alta/ branch), never the checkout of the project or a branch of a person.
            if (worktrees.FirstOrDefault(tree => paths.Equals(tree.Path, group.Key)) is not { Main: false, Missing: false, Branch: { } branch } worktree
                || !branch.StartsWith(GitWorktreeService.BranchPrefix, StringComparison.Ordinal)
                || paths.Equals(worktree.Path, GitWorktreeService.FindCheckoutRoot(project))) continue;

            var sessions = owners[group.Key];
            if (sessions.All(session => (session.ViewState?.Archived == true || now - session.UpdatedAt >= IdleTime)
                    && !atWork.Contains(session.SessionId) && !waiting.Contains(session.SessionId))
                && await RemoveAsync(project, worktree, cancellationToken).ConfigureAwait(false) is { } gone)
            {
                goneCount++;
                foreach (var session in sessions)
                    removed.Add(new FleetRemovedSessionWorktree(session.SessionId, gone.BranchKept, now, gone.DamagedRoot));
                continue;
            }

            kept.AddRange(group);
        }

        var roots = kept.Select(static entry => entry.Root).Distinct(paths).ToArray();
        var usage = new FleetWorktreeUsage(roots.Length, roots.Sum(Measure), goneCount, (int)IdleTime.TotalDays, now);
        lock (_gate)
        {
            var state = Read();
            var remembered = state.Removed.Concat(removed).TakeLast(MaxRemembered).ToArray();
            Write(new FleetSessionWorktreeState(kept, remembered));
        }

        Volatile.Write(ref _usage, usage);
        return usage;
    }

    // Null when the checkout remains. A failed removal can still take the checkout away without deleting its branch.
    private async Task<(string? BranchKept, string? DamagedRoot)?> RemoveAsync(string project, GitWorktree worktree, CancellationToken cancellationToken)
    {
        var root = worktree.Path;
        GitWorktreeOutcome outcome;
        try
        {
            outcome = await _git.RemoveAsync(project, root, force: false, deleteBranch: true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            outcome = new("failed", exception.Message);
        }

        if (!outcome.Succeeded)
        {
            if (outcome.Status == "dirty") return null;
            var folderRemains = Directory.Exists(root);
            var message = outcome.Message ?? "git said nothing";
            if (!folderRemains || !File.Exists(Path.Combine(root, ".git")))
            {
                var status = folderRemains ? "damaged (folder remains without .git)" : "removed (folder is gone)";
                if (LogManager.IsInitialized) _logger.Warn($"The worktree {root} was {status} despite git's failure ({outcome.Status}): {message}");
                return (worktree.Branch, folderRemains ? root : null);
            }

            if (LogManager.IsInitialized) _logger.Warn($"Git could not remove the worktree {root} ({outcome.Status}); its .git file remains: {message}");
            return null;
        }

        if (LogManager.IsInitialized)
            _logger.Info($"The worktree {root} was removed" + (outcome.BranchKept is { } branch ? $"; the branch {branch} keeps its commits." : "."));
        return (outcome.BranchKept, null);
    }

    private async Task LoopAsync()
    {
        try
        {
            await Task.Delay(FirstPass, _time, _stop.Token).ConfigureAwait(false);
            while (true)
            {
                try
                {
                    await RunOnceAsync(_stop.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    if (LogManager.IsInitialized) _logger.Warn(exception, "A pass over the worktrees of the sessions failed");
                }

                await Task.Delay(Interval, _time, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The node stops.
        }
    }

    // What the files of a worktree take on the disk, those that can be read; links are not followed.
    private static long Measure(string root)
    {
        try
        {
            return new DirectoryInfo(root).EnumerateFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint,
            }).Sum(static file => file.Length);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private FleetSessionWorktreeState ReadLocked()
    {
        lock (_gate) return Read();
    }

    // Under _gate. A file that cannot be read remembers nothing: a worktree it named is found again by its session.
    private FleetSessionWorktreeState Read()
    {
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllBytes(_path), FleetSessionWorktreeJson.Default.FleetSessionWorktreeState) is { } state
                ? state with { Worktrees = state.Worktrees ?? [], Removed = state.Removed ?? [] }
                : FleetSessionWorktreeState.Empty;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or JsonException or IOException or UnauthorizedAccessException)
        {
            return FleetSessionWorktreeState.Empty;
        }
    }

    // Under _gate.
    private void Write(FleetSessionWorktreeState state)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            FleetFiles.WriteAtomically(_path, JsonSerializer.SerializeToUtf8Bytes(state, FleetSessionWorktreeJson.Default.FleetSessionWorktreeState));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (LogManager.IsInitialized) _logger.Warn($"The worktrees of the sessions could not be recorded: {exception.Message}");
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Task? loop;
        lock (_gate) loop = _loop;
        await _stop.CancelAsync().ConfigureAwait(false);
        if (loop is not null) await loop.ConfigureAwait(false);
        _stop.Dispose();
    }
}

/// <summary>What the worktrees of the sessions of a node take, as the last pass of their cleanup measured it.</summary>
/// <param name="Count">How many worktrees of sessions there are.</param>
/// <param name="Bytes">What their files take on the disk.</param>
/// <param name="Removed">How many the last pass removed.</param>
/// <param name="IdleDays">How many days a session is idle before its worktree is removed.</param>
/// <param name="MeasuredAt">When it was measured.</param>
public sealed record FleetWorktreeUsage(int Count, long Bytes, int Removed, int IdleDays, DateTimeOffset MeasuredAt);

/// <summary>A worktree of a session a pass saw.</summary>
/// <param name="SessionId">The session.</param>
/// <param name="ProjectPath">The folder of its project.</param>
/// <param name="Root">The root of the worktree.</param>
internal sealed record FleetSessionWorktreeEntry(string SessionId, string ProjectPath, string Root);

/// <summary>A worktree a pass removed, for a session that may come back.</summary>
/// <param name="SessionId">The session.</param>
/// <param name="Branch">The branch that kept its commits; null when it was deleted with it.</param>
/// <param name="RemovedAt">When it was removed.</param>
/// <param name="DamagedRoot">The folder left without its checkout by a partial removal; null for a complete removal.</param>
internal sealed record FleetRemovedSessionWorktree(string SessionId, string? Branch, DateTimeOffset RemovedAt, string? DamagedRoot = null);

/// <summary>What the cleanup keeps between passes.</summary>
/// <param name="Worktrees">The worktrees of sessions the last pass saw.</param>
/// <param name="Removed">The worktrees removed, the oldest first.</param>
internal sealed record FleetSessionWorktreeState(IReadOnlyList<FleetSessionWorktreeEntry> Worktrees, IReadOnlyList<FleetRemovedSessionWorktree> Removed)
{
    public static FleetSessionWorktreeState Empty { get; } = new([], []);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(FleetSessionWorktreeState))]
internal sealed partial class FleetSessionWorktreeJson : JsonSerializerContext;
