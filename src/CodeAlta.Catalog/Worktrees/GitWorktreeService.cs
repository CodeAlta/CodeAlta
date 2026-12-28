using System.Diagnostics;
using System.Globalization;
using System.Text;
using CodeAlta.Catalog.Storage;
using CodeAlta.Core.Processes;

namespace CodeAlta.Catalog.Worktrees;

/// <summary>What git answered to one command.</summary>
/// <param name="ExitCode">The exit code of git, <see cref="NotStarted"/> or <see cref="TimedOut"/>.</param>
/// <param name="Output">What git printed.</param>
/// <param name="Error">What git printed as errors.</param>
public sealed record GitRun(int ExitCode, string Output, string Error)
{
    /// <summary>The exit code of a run that did not start: git is not installed.</summary>
    public const int NotStarted = -1;

    /// <summary>The exit code of a run that was stopped because it took too long.</summary>
    public const int TimedOut = -2;

    /// <summary>Gets whether git ran and reported no error.</summary>
    public bool Succeeded => ExitCode == 0;
}

/// <summary>Runs git in a folder and returns what it answered; it never throws for a failure of git.</summary>
/// <param name="folder">The folder git runs in.</param>
/// <param name="arguments">The arguments, each one as it is.</param>
/// <param name="timeout">How long git may run.</param>
/// <param name="cancellationToken">Stops the run.</param>
/// <returns>The answer of git.</returns>
public delegate Task<GitRun> GitRunner(string folder, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken);

/// <summary>A checkout of a repository: its main one, or a linked worktree.</summary>
/// <param name="Path">The folder of the checkout.</param>
/// <param name="Name">The name of that folder.</param>
/// <param name="Branch">The branch it is on; null when it is on a commit without a branch.</param>
/// <param name="Head">The commit it is on, when git names one.</param>
/// <param name="Main">Whether it is the checkout the repository lives in, which cannot be removed.</param>
/// <param name="Locked">Whether git keeps it from being removed.</param>
/// <param name="Missing">Whether its folder is gone while the repository still lists it.</param>
public sealed record GitWorktree(string Path, string Name, string? Branch, string? Head, bool Main, bool Locked, bool Missing);

/// <summary>A branch of a repository.</summary>
/// <param name="Name">The name: <c>main</c>, or <c>origin/main</c> for a branch of a remote.</param>
/// <param name="Current">Whether the checkout that was asked about is on it.</param>
/// <param name="Remote">Whether it is a branch of a remote that has no local branch yet.</param>
/// <param name="Worktree">The checkout that is on it, when one is; a branch is used by one checkout at a time.</param>
public sealed record GitBranch(string Name, bool Current, bool Remote, string? Worktree);

/// <summary>The outcome of a change to a checkout.</summary>
/// <param name="Status">
/// <see cref="GitWorktreeService.Ok"/>, or why nothing was done: <c>git_unavailable</c>, <c>not_repository</c>,
/// <c>not_worktree</c>, <c>main</c>, <c>dirty</c>, <c>invalid</c>, <c>not_found</c>, <c>timeout</c> or <c>failed</c>.
/// </param>
/// <param name="Message">What git said, when it refused.</param>
/// <param name="BranchKept">After a removal: the branch of the worktree that was kept because it holds commits no other branch has.</param>
public sealed record GitWorktreeOutcome(string Status, string? Message = null, string? BranchKept = null)
{
    /// <summary>Gets whether the change was made.</summary>
    public bool Succeeded => Status == GitWorktreeService.Ok;

    /// <summary>Gets the branch of a removed worktree that was deleted with it; null when none was.</summary>
    public string? BranchDeleted { get; init; }
}

/// <summary>A worktree that was created, or why none was.</summary>
/// <param name="Status">
/// <see cref="GitWorktreeService.Ok"/>, or <c>git_unavailable</c>, <c>not_repository</c>, <c>no_commit</c>,
/// <c>invalid</c>, <c>timeout</c> or <c>failed</c>.
/// </param>
/// <param name="Message">What git said, when it refused.</param>
/// <param name="Root">The folder of the new checkout.</param>
/// <param name="Folder">The folder of the project inside the new checkout: where a session of the project works.</param>
/// <param name="Name">The name of the worktree.</param>
/// <param name="Branch">The branch that was created for it.</param>
public sealed record GitWorktreeCreation(string Status, string? Message = null, string? Root = null, string? Folder = null, string? Name = null, string? Branch = null)
{
    /// <summary>Gets whether the worktree was created.</summary>
    public bool Succeeded => Status == GitWorktreeService.Ok;

    /// <summary>
    /// Gets what git said when it could not check the submodules of a created worktree out: the worktree is there,
    /// without them or with some of them. Null when there was nothing to say.
    /// </summary>
    public string? Warning { get; init; }
}

/// <summary>Where the creation of a worktree is: what is shown while git works.</summary>
/// <param name="Step">
/// <see cref="GitWorktreeProgress.Add"/>: git adds the worktree, on its branch; <see cref="GitWorktreeProgress.Checkout"/>:
/// git checks its files out; <see cref="GitWorktreeProgress.Submodules"/>: git checks its submodules out. With the
/// last two, <paramref name="Detail"/> is the last progress line git wrote, when it wrote one.
/// </param>
/// <param name="Branch">The branch of the new worktree.</param>
/// <param name="Detail">What git last said of its progress.</param>
public sealed record GitWorktreeProgress(string Step, string Branch, string? Detail = null)
{
    /// <summary>The step where git adds the worktree, without its files.</summary>
    public const string Add = "add";

    /// <summary>The step where git checks the files of the worktree out.</summary>
    public const string Checkout = "checkout";

    /// <summary>The step where git checks the submodules of the worktree out, when it has some.</summary>
    public const string Submodules = "submodules";
}

/// <summary>
/// Creates, lists and removes the git worktrees of a project, and moves a checkout to another branch.
/// </summary>
/// <remarks>
/// <para>
/// A worktree is a second checkout of a repository, in a folder of its own and on a branch of its own: a session
/// that works there leaves the folder of the project as it is. A new worktree gets a name from
/// <see cref="WorktreeNames"/> and the branch <c>alta/&lt;name&gt;</c>, and starts from a commit: what is not
/// committed in the folder of the project is not in it.
/// </para>
/// <para>
/// Nothing here decides whether a checkout is in use: the caller asks its sessions before it removes a worktree
/// or changes a branch.
/// </para>
/// </remarks>
public sealed class GitWorktreeService
{
    /// <summary>The status of a change that was made.</summary>
    public const string Ok = "ok";

    /// <summary>
    /// What the branches of the worktrees created here start with, unless the branch was named when it was created. The name
    /// alone does not say that a branch was created here: <see cref="CreatedBranchKey"/> does.
    /// </summary>
    public const string BranchPrefix = "alta/";

    /// <summary>
    /// The key of the git configuration, <c>branch.&lt;name&gt;.alta-created</c>, that marks a branch as one created here
    /// with its worktree: only such a branch goes with the worktree. A branch that existed before stays, whatever its name.
    /// </summary>
    public const string CreatedBranchKey = "alta-created";

    /// <summary>How long a command that reads may run.</summary>
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How long a command that checks files out or removes them may run.</summary>
    public static readonly TimeSpan WriteTimeout = TimeSpan.FromMinutes(9);

    // What RunGitAsync keeps of an output; the rest is read and dropped. An output of this length may have been cut.
    internal const int MaximumOutputCharacters = 1024 * 1024;
    private const int MaximumMessageLength = 600;
    private const int MaximumBranches = 400;
    private const string IgnoreFileName = ".gitignore";
    private const string Heads = "refs/heads/";

    private readonly CatalogOptions _options;
    private readonly CodeAltaConfigStore _config;
    private readonly GitRunner _run;
    // The git of the path, which says its progress as it goes; null when another runner was given.
    private readonly Func<string, IReadOnlyList<string>, TimeSpan, Action<string>?, CancellationToken, Task<GitRun>>? _runWithProgress;
    private readonly Random _random;

    /// <summary>Creates the service.</summary>
    /// <param name="options">The catalog roots; the global location is under its global root.</param>
    /// <param name="config">The configuration the location is read from.</param>
    /// <param name="run">Runs git; the <c>git</c> found on the path when null.</param>
    /// <param name="random">Picks the names; a shared source when null.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> or <paramref name="config"/> is null.</exception>
    public GitWorktreeService(CatalogOptions options, CodeAltaConfigStore config, GitRunner? run = null, Random? random = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(config);
        _options = options;
        _config = config;
        _run = run ?? RunGitAsync;
        _runWithProgress = run is null ? RunGitAsync : null;
        _random = random ?? Random.Shared;
    }

    private static StringComparison PathComparison
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Gets the folder of the global location: the worktrees of every project are in a folder of it.</summary>
    public string GlobalFolder => _options.WorktreesRoot;

    /// <summary>Reads where new worktrees go. A configuration file that cannot be read gives the global location.</summary>
    /// <returns>The user's choice.</returns>
    public WorktreeSettings ReadSettings()
    {
        try
        {
            return WorktreeSettings.Read(_config.LoadGlobal().Worktrees);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return new(WorktreeLocation.Global, null);
        }
    }

    /// <summary>Gets the folder the worktrees of a project are created in, for a choice of location.</summary>
    /// <param name="settings">The choice of location.</param>
    /// <param name="project">The project.</param>
    /// <param name="repositoryRoot">The root of the checkout the project is in.</param>
    /// <returns>The folder; each worktree is a folder inside it.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public string ParentFolder(WorktreeSettings settings, ProjectDescriptor project, string repositoryRoot)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        return settings.Location switch
        {
            WorktreeLocation.Project => Path.Combine(repositoryRoot, ".alta", "worktrees"),
            WorktreeLocation.Custom when settings.Folder is { Length: > 0 } folder => Path.Combine(folder, FolderNameOf(project, repositoryRoot)),
            _ => Path.Combine(_options.WorktreesRoot, FolderNameOf(project, repositoryRoot)),
        };
    }

    /// <summary>
    /// Creates a worktree for a project, on a new branch that starts from a commit, and returns the folder a
    /// session of the project works in there.
    /// </summary>
    /// <param name="project">The project; its folder is in a git repository.</param>
    /// <param name="baseReference">The branch or commit the worktree starts from; the commit the folder of the project is on when null.</param>
    /// <param name="cancellationToken">Stops waiting; a checkout that started is stopped with it.</param>
    /// <returns>The worktree, or why none was created.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The token was canceled.</exception>
    public Task<GitWorktreeCreation> CreateAsync(ProjectDescriptor project, string? baseReference = null, CancellationToken cancellationToken = default)
        => CreateAsync(project, baseReference, null, cancellationToken);

    /// <summary>
    /// Creates a worktree for a project, on a new branch that starts from a commit, saying where git is as it goes,
    /// and returns the folder a session of the project works in there.
    /// </summary>
    /// <remarks>
    /// Git adds the worktree without its files, then checks them out: a large checkout says its progress. A
    /// checkout that fails takes the worktree and its branch away again. A worktree whose files have a
    /// <c>.gitmodules</c> then gets its submodules, recursively; when git cannot check them out, the worktree
    /// stays and <see cref="GitWorktreeCreation.Warning"/> says what git said.
    /// </remarks>
    /// <param name="project">The project; its folder is in a git repository.</param>
    /// <param name="baseReference">The branch or commit the worktree starts from; the commit the folder of the project is on when null.</param>
    /// <param name="progress">Told each step, and each progress line of the checkout; called on the thread git is read on.</param>
    /// <param name="cancellationToken">Stops waiting; a checkout that started is stopped with it.</param>
    /// <returns>The worktree, or why none was created.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The token was canceled.</exception>
    public Task<GitWorktreeCreation> CreateAsync(ProjectDescriptor project, string? baseReference, Action<GitWorktreeProgress>? progress,
        CancellationToken cancellationToken = default)
        => CreateAsync(project, baseReference, progress, withoutHooks: false, cancellationToken);

    /// <summary>
    /// Creates a worktree for a project as <see cref="CreateAsync(ProjectDescriptor, string?, Action{GitWorktreeProgress}?, CancellationToken)"/>
    /// does, with the hooks of git turned off or not. A worktree for a session that does without <c>shell_command</c>
    /// runs none: a hook its files could hold (a folder of <c>core.hooksPath</c> in the repository) would run what it wrote.
    /// </summary>
    /// <param name="project">The project; its folder is in a git repository.</param>
    /// <param name="baseReference">The branch or commit the worktree starts from; the commit the folder of the project is on when null.</param>
    /// <param name="progress">Told each step, and each progress line of the checkout; called on the thread git is read on.</param>
    /// <param name="withoutHooks">Whether the commands that add the worktree and check out its files run no hook.</param>
    /// <param name="cancellationToken">Stops waiting; a checkout that started is stopped with it.</param>
    /// <returns>The worktree, or why none was created.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The token was canceled.</exception>
    public Task<GitWorktreeCreation> CreateAsync(ProjectDescriptor project, string? baseReference, Action<GitWorktreeProgress>? progress,
        bool withoutHooks, CancellationToken cancellationToken = default)
        => CreateAsync(project, baseReference, branchName: null, progress, withoutHooks, cancellationToken);

    /// <summary>
    /// Creates a worktree for a project as <see cref="CreateAsync(ProjectDescriptor, string?, Action{GitWorktreeProgress}?, bool, CancellationToken)"/>
    /// does, on a branch of a name the user chose, such as <c>feature/123-export</c>. The folder of the worktree is named
    /// after the last part of that name. A branch that already exists is not taken: the status is
    /// <c>branch_exists</c>; a name git refuses gives <c>invalid_branch</c>.
    /// </summary>
    /// <param name="project">The project; its folder is in a git repository.</param>
    /// <param name="baseReference">The branch or commit the worktree starts from; the commit the folder of the project is on when null.</param>
    /// <param name="branchName">The name of the new branch; null for <c>alta/</c> and a name picked here.</param>
    /// <param name="progress">Told each step, and each progress line of the checkout; called on the thread git is read on.</param>
    /// <param name="withoutHooks">Whether the commands that add the worktree and check out its files run no hook.</param>
    /// <param name="cancellationToken">Stops waiting; a checkout that started is stopped with it.</param>
    /// <returns>The worktree, or why none was created.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The token was canceled.</exception>
    public Task<GitWorktreeCreation> CreateAsync(ProjectDescriptor project, string? baseReference, string? branchName, Action<GitWorktreeProgress>? progress,
        bool withoutHooks, CancellationToken cancellationToken = default)
        => CreateAsync(project, baseReference, branchName, progress, withoutHooks, existingBranch: false, cancellationToken);

    /// <summary>
    /// Creates a worktree for a project on a branch that exists, instead of a new one. The branch is not one made here: it
    /// stays when the worktree goes. A branch another checkout is on is refused by git, whose message is given.
    /// </summary>
    /// <param name="project">The project; its folder is in a git repository.</param>
    /// <param name="branchName">The local branch.</param>
    /// <param name="cancellationToken">Stops waiting; a checkout that started is stopped with it.</param>
    /// <returns>The worktree, or why none was created; <c>not_found</c> when there is no such branch.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> or <paramref name="branchName"/> is null.</exception>
    /// <exception cref="OperationCanceledException">The token was canceled.</exception>
    public Task<GitWorktreeCreation> CreateOnBranchAsync(ProjectDescriptor project, string branchName, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(branchName);
        return CreateAsync(project, null, branchName, progress: null, withoutHooks: false, existingBranch: true, cancellationToken);
    }

    private async Task<GitWorktreeCreation> CreateAsync(ProjectDescriptor project, string? baseReference, string? branchName, Action<GitWorktreeProgress>? progress,
        bool withoutHooks, bool existingBranch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        // A folder of hooks that cannot exist: git finds none there.
        string[] hooks = withoutHooks ? ["-c", "core.hooksPath=" + (OperatingSystem.IsWindows() ? "NUL" : "/dev/null")] : [];
        if (baseReference is not null && !IsReferenceName(baseReference))
        {
            return new("invalid");
        }

        if (branchName is not null && (!IsReferenceName(branchName) || branchName.StartsWith("refs/", StringComparison.Ordinal) || branchName == "HEAD"))
        {
            return new("invalid_branch");
        }

        string projectFolder;
        try
        {
            projectFolder = Normalize(project.ProjectPath);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new("not_repository");
        }

        if (!Directory.Exists(projectFolder))
        {
            return new("not_repository");
        }

        // An installed artifact is none of the files of git (its store is ignored): a worktree would hold an empty
        // folder in its place, with nothing of what the artifact keeps from a session.
        if (ProjectResourceRoots.IsInstalledArtifactFolder(projectFolder))
        {
            return new("not_repository", "An installed artifact is not among the files git follows: a session works in its folder, not in a worktree.");
        }

        // Only the name and the worktree are made one at a time: the checkout of the files and the submodules, which take
        // long in a large repository, run beside those of the other creations.
        string root, path, branch, name, below;
        string? unmarked = null;
        var turn = await _options.RepositoryMutations.EnterAsync(projectFolder, cancellationToken).ConfigureAwait(false);
        try
        {
            var top = await _run(projectFolder, ["rev-parse", "--show-toplevel"], ReadTimeout, cancellationToken).ConfigureAwait(false);
            if (!top.Succeeded || FirstLine(top.Output) is not { } rootLine)
            {
                return new(top.ExitCode == GitRun.NotStarted ? "git_unavailable" : "not_repository", Message(top));
            }

            root = Normalize(rootLine);
            // The folder of the project inside its checkout: the session works in the same folder of the new one.
            below = Path.GetRelativePath(root, projectFolder);
            if (below.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(below))
            {
                below = ".";
            }

            var commit = await _run(root, ["rev-parse", "--verify", "--quiet", (baseReference ?? "HEAD") + "^{commit}"], ReadTimeout, cancellationToken).ConfigureAwait(false);
            if (!commit.Succeeded || FirstLine(commit.Output) is not { } start)
            {
                return new(baseReference is null ? "no_commit" : "invalid", Message(commit));
            }

            var settings = ReadSettings();
            var parent = ParentFolder(settings, project, root);
            Directory.CreateDirectory(parent);
            if (settings.Location == WorktreeLocation.Project)
            {
                EnsureIgnored(parent);
            }

            if (existingBranch)
            {
                var found = await _run(root, ["show-ref", "--verify", "--quiet", Heads + branchName], ReadTimeout, cancellationToken).ConfigureAwait(false);
                if (!found.Succeeded)
                {
                    return new("not_found");
                }

                name = FreeFolderName(FolderNameOfBranch(branchName!), parent);
                branch = branchName!;
            }
            else if (branchName is not null)
            {
                // Git's own rules for a branch name, which are more than what IsReferenceName checks.
                var format = await _run(root, ["check-ref-format", "--branch", branchName], ReadTimeout, cancellationToken).ConfigureAwait(false);
                if (!format.Succeeded)
                {
                    return new("invalid_branch", Message(format));
                }

                // Compared without case: on a file system that ignores it (macOS, Windows), git does not see a packed
                // feature/Foo when it creates feature/foo, and the new loose ref then hides the other one.
                var heads = await _run(root, ["for-each-ref", "--format=%(refname)", "refs/heads"], ReadTimeout, cancellationToken).ConfigureAwait(false);
                if (!heads.Succeeded)
                {
                    return new(StatusOf(heads), Message(heads));
                }

                if (Taken(heads.Output, branchName) is { } taken)
                {
                    return new("branch_exists", string.Equals(taken, branchName, StringComparison.Ordinal)
                        ? $"The branch {branchName} already exists."
                        : $"The branch {taken} already exists, and differs from {branchName} only in case.");
                }

                name = FreeFolderName(FolderNameOfBranch(branchName), parent);
                branch = branchName;
            }
            else
            {
                var branches = await _run(root, ["for-each-ref", "--format=%(refname:short)", "refs/heads/" + BranchPrefix], ReadTimeout, cancellationToken).ConfigureAwait(false);
                var taken = new HashSet<string>(Lines(branches.Output), StringComparer.OrdinalIgnoreCase);
                name = WorktreeNames.PickFree(_random, candidate => taken.Contains(BranchPrefix + candidate) || Path.Exists(Path.Combine(parent, candidate)));
                branch = BranchPrefix + name;
            }

            path = Path.Combine(parent, name);
            // Not tracking: a worktree that starts from a branch of a remote must not push to that branch. Its files
            // are checked out next, where git can say its progress.
            progress?.Invoke(new(GitWorktreeProgress.Add, branch));
            string[] checkedOut = existingBranch ? [path, branch] : ["--no-track", "-b", branch, path, start];
            var add = await _run(root, [.. hooks, "worktree", "add", "--no-checkout", .. checkedOut], WriteTimeout, cancellationToken).ConfigureAwait(false);
            if (!add.Succeeded)
            {
                return new(StatusOf(add), Message(add));
            }

            if (!existingBranch)
            {
                // Marks the branch as one made here: it goes with its worktree, and git deletes the mark with the branch.
                // The configuration every worktree shares is written one creation at a time, as the submodules do, and
                // to the end once the worktree is there. Without the mark the branch is only kept when the worktree goes,
                // so a failure does not stop the creation: it is said.
                var mark = await _run(root, ["config", "--local", $"branch.{branch}.{CreatedBranchKey}", "true"], ReadTimeout, CancellationToken.None).ConfigureAwait(false);
                if (!mark.Succeeded)
                {
                    unmarked = $"The branch {branch} could not be marked as made here, so it stays when the worktree is removed: {Message(mark)}";
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            return new("failed", Clean(exception.Message));
        }
        finally
        {
            turn.Dispose();
        }

        try
        {
            progress?.Invoke(new(GitWorktreeProgress.Checkout, branch));
            var files = await RunStepAsync(path, [.. hooks, "checkout", "--progress", "--force", branch], GitWorktreeProgress.Checkout, branch, progress, cancellationToken).ConfigureAwait(false);
            if (!files.Succeeded)
            {
                // A worktree without its files is of no use: it goes, with its branch.
                await TakeAwayAsync().ConfigureAwait(false);
                return new(StatusOf(files), Message(files with { Error = WithoutProgress(files.Error) }));
            }

            // A worktree without its submodules can still be worked in: it stays, and git's answer is a warning.
            string? warning = null;
            if (File.Exists(Path.Combine(path, ".gitmodules")))
            {
                // Registering the submodules writes the configuration every worktree of the repository shares: that is
                // done one creation at a time, and their update (the clones, the long part) then runs beside the others.
                progress?.Invoke(new(GitWorktreeProgress.Submodules, branch));
                using (await _options.RepositoryMutations.EnterAsync(root, cancellationToken).ConfigureAwait(false))
                {
                    await _run(path, [.. hooks, "submodule", "init"], ReadTimeout, cancellationToken).ConfigureAwait(false);
                }

                var modules = await RunStepAsync(path, [.. hooks, "submodule", "update", "--init", "--recursive", "--progress"], GitWorktreeProgress.Submodules, branch, progress, cancellationToken).ConfigureAwait(false);
                if (!modules.Succeeded)
                {
                    warning = Message(modules with { Error = WithoutProgress(modules.Error) })
                        ?? (modules.ExitCode == GitRun.NotStarted ? "git could not be started." : "git could not update the submodules.");
                }
            }

            var folder = below == "." ? path : Path.Combine(path, below);
            Directory.CreateDirectory(folder);
            return new(Ok, null, path, folder, name, branch) { Warning = unmarked is null ? warning : warning is null ? unmarked : unmarked + " " + warning };
        }
        catch (OperationCanceledException)
        {
            // Stopped once git had added it (the window closes): nobody will have it, so it goes with its branch.
            await TakeAwayAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            await TakeAwayAsync().ConfigureAwait(false);
            return new("failed", Clean(exception.Message));
        }

        // Removes the worktree that was added and the branch made for it, whatever stopped its creation.
        async Task TakeAwayAsync()
        {
            using var turn = await _options.RepositoryMutations.EnterAsync(root, CancellationToken.None).ConfigureAwait(false);
            try
            {
                await _run(root, ["worktree", "remove", "--force", path], WriteTimeout, CancellationToken.None).ConfigureAwait(false);
                if (!existingBranch)
                {
                    await _run(root, ["branch", "-D", branch], ReadTimeout, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // What git could not remove is listed among the worktrees, where the user removes it.
            }
        }
    }

    // A step of a creation that writes files, said by the caller when it starts: each progress line git writes is said.
    private async Task<GitRun> RunStepAsync(string path, string[] arguments, string step, string branch, Action<GitWorktreeProgress>? progress,
        CancellationToken cancellationToken)
    {
        return _runWithProgress is not null
            ? await _runWithProgress(path, arguments, WriteTimeout,
                progress is null ? null : line => progress(new(step, branch, line)), cancellationToken).ConfigureAwait(false)
            : await _run(path, arguments, WriteTimeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists the checkouts of the repository a folder is in, the main one first.</summary>
    /// <param name="folder">A folder of the repository.</param>
    /// <param name="cancellationToken">Stops the reading.</param>
    /// <returns>The checkouts, or null when the folder is in no repository or git cannot answer.</returns>
    /// <exception cref="OperationCanceledException">The token was canceled.</exception>
    public async Task<IReadOnlyList<GitWorktree>?> ListAsync(string folder, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        if (!Directory.Exists(folder))
        {
            return null;
        }

        var run = await AgainWhileWorktreeMetadataIsInUseAsync(
            () => _run(folder, ["worktree", "list", "--porcelain"], ReadTimeout, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        if (!run.Succeeded)
        {
            return null;
        }

        var worktrees = ParseWorktrees(run.Output);
        for (var index = 0; index < worktrees.Count; index++)
        {
            if (!worktrees[index].Missing && !Directory.Exists(worktrees[index].Path))
            {
                worktrees[index] = worktrees[index] with { Missing = true };
            }
        }

        return worktrees;
    }

    /// <summary>
    /// Removes a worktree of the repository a folder is in. Without <paramref name="force"/> a worktree that
    /// holds changes that are not committed is left as it is, with the status <c>dirty</c>. The branch of a
    /// worktree created here is deleted with it, unless it holds commits that no other branch has.
    /// </summary>
    /// <param name="folder">A folder of the repository, usually the folder of the project.</param>
    /// <param name="worktree">The folder of the worktree, or a folder inside it.</param>
    /// <param name="force">Removes the worktree with the changes that are not committed, which are lost.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The outcome.</returns>
    /// <exception cref="OperationCanceledException">The token was canceled.</exception>
    public Task<GitWorktreeOutcome> RemoveAsync(string folder, string worktree, bool force, CancellationToken cancellationToken = default)
        => RemoveAsync(folder, worktree, force, deleteBranch: true, cancellationToken);

    /// <summary>
    /// Removes a worktree of the repository a folder is in, and says what becomes of its branch. Without
    /// <paramref name="force"/> a worktree that holds changes that are not committed, in its submodules included, is
    /// left as it is, with the status <c>dirty</c>. A worktree whose folder is gone is forgotten by its name: the other worktrees whose
    /// folder is gone stay listed, also when git refuses to forget the one that was asked, which then fails.
    /// </summary>
    /// <param name="folder">A folder of the repository, usually the folder of the project.</param>
    /// <param name="worktree">The folder of the worktree, or a folder inside it.</param>
    /// <param name="force">Removes the worktree with the changes that are not committed, which are lost.</param>
    /// <param name="deleteBranch">
    /// Deletes the branch of a worktree created here with it, unless it holds commits that no other branch has;
    /// the branch is left as it is when false.
    /// </param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The outcome, with the branch that was deleted or the one that was kept for its commits.</returns>
    /// <exception cref="OperationCanceledException">The token was canceled.</exception>
    public Task<GitWorktreeOutcome> RemoveAsync(string folder, string worktree, bool force, bool deleteBranch, CancellationToken cancellationToken = default)
        => RemoveAsync(folder, worktree, force, deleteBranch, refuse: null, cancellationToken);

    /// <summary>
    /// Removes a worktree as <see cref="RemoveAsync(string, string, bool, bool, CancellationToken)"/> does, unless the caller
    /// refuses it at the moment it would go: the removal can have waited for another change of the repository, and a session
    /// can have come to the worktree meanwhile.
    /// </summary>
    /// <param name="folder">A folder of the repository, usually the folder of the project.</param>
    /// <param name="worktree">The folder of the worktree, or a folder inside it.</param>
    /// <param name="force">Removes the worktree with the changes that are not committed, which are lost.</param>
    /// <param name="deleteBranch">Deletes the branch of a worktree created here with it, unless it holds commits that no other branch has.</param>
    /// <param name="refuse">Given the worktree and the checkouts git lists, answers the status the removal is refused with; null to go on.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The outcome, with the branch that was deleted or the one that was kept for its commits.</returns>
    /// <exception cref="OperationCanceledException">The token was canceled.</exception>
    public async Task<GitWorktreeOutcome> RemoveAsync(string folder, string worktree, bool force, bool deleteBranch,
        Func<GitWorktree, IReadOnlyList<GitWorktree>, string?>? refuse, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        ArgumentException.ThrowIfNullOrWhiteSpace(worktree);
        using var turn = await _options.RepositoryMutations.EnterAsync(folder, cancellationToken).ConfigureAwait(false);
        if (await ListAsync(folder, cancellationToken).ConfigureAwait(false) is not { Count: > 0 } worktrees)
        {
            return new("not_repository");
        }

        if (Find(worktrees, worktree) is not { } target)
        {
            return new("not_worktree");
        }

        if (target.Main)
        {
            return new("main");
        }

        if (refuse?.Invoke(target, worktrees) is { } refused)
        {
            return new(refused);
        }

        // Never from inside the folder that goes away.
        var home = worktrees[0].Path;
        if (target.Missing)
        {
            // By its name, and never with a prune, which forgets every worktree whose folder is gone and not
            // only this one. What git refuses to forget this way, such as a folder that lost its `.git`,
            // stays listed, and what git said is the answer.
            // When the parent is gone too, Git for Windows only matches the path with the slashes it lists.
            var path = target.Path.Replace(Path.DirectorySeparatorChar, '/');
            var forget = await _run(home, ["worktree", "remove", path], ReadTimeout, cancellationToken).ConfigureAwait(false);
            if (!forget.Succeeded)
            {
                return new(StatusOf(forget), Message(forget));
            }
        }
        else
        {
            // Git refuses to remove a worktree whose submodules are checked out, even a clean one: once the
            // changes of the submodules are checked here as well, it is removed with force.
            var forced = force;
            if (!force)
            {
                var status = await _run(target.Path, ["status", "--porcelain", "--untracked-files=normal", "--ignore-submodules=none"], ReadTimeout, cancellationToken).ConfigureAwait(false);
                if (!status.Succeeded)
                {
                    return new(StatusOf(status), Message(status));
                }

                if (FirstLine(status.Output) is not null)
                {
                    return new("dirty");
                }

                forced = File.Exists(Path.Combine(target.Path, ".gitmodules"));
            }

            IReadOnlyList<string> arguments = forced ? ["worktree", "remove", "--force", target.Path] : ["worktree", "remove", target.Path];
            var remove = await _run(home, arguments, WriteTimeout, cancellationToken).ConfigureAwait(false);
            if (!remove.Succeeded)
            {
                return new(StatusOf(remove), Message(remove));
            }
        }

        string? kept = null, deleted = null;
        if (deleteBranch && target.Branch is { } branch && await CreatedHereAsync(home, branch, cancellationToken).ConfigureAwait(false))
        {
            // Only a branch whose commits are all in another one goes: no commit is lost with a worktree.
            var delete = await _run(home, ["branch", "-d", branch], ReadTimeout, cancellationToken).ConfigureAwait(false);
            if (delete.Succeeded)
            {
                deleted = branch;
            }
            else
            {
                kept = branch;
            }
        }

        // The folders that only held it go with the last worktree: the one of the project, then the one of
        // the catalog. A folder the user chose is theirs, and stays.
        var parent = Path.GetDirectoryName(target.Path);
        RemoveWhenEmpty(parent);
        if (parent is not null && Path.GetDirectoryName(parent) is { } above && Normalize(above).Equals(Normalize(_options.WorktreesRoot), PathComparison))
        {
            RemoveWhenEmpty(above);
        }

        return new(Ok, null, kept) { BranchDeleted = deleted };
    }

    /// <summary>
    /// Lists the branches a checkout can move to, the ones with the newest commits first: the local branches,
    /// then the branches of the remotes that have no local branch yet.
    /// </summary>
    /// <param name="checkout">The folder of the checkout.</param>
    /// <param name="cancellationToken">Stops the reading.</param>
    /// <returns>The branches, or null when the folder is in no repository or git cannot answer.</returns>
    /// <exception cref="OperationCanceledException">The token was canceled.</exception>
    public async Task<IReadOnlyList<GitBranch>?> ListBranchesAsync(string checkout, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(checkout);
        if (!Directory.Exists(checkout))
        {
            return null;
        }

        var run = await _run(checkout,
            ["for-each-ref", "--sort=-committerdate", "--count=" + MaximumBranches.ToString(CultureInfo.InvariantCulture),
                "--format=%(refname)%09%(HEAD)%09%(worktreepath)", "refs/heads", "refs/remotes"],
            ReadTimeout, cancellationToken).ConfigureAwait(false);
        return run.Succeeded ? ParseBranches(run.Output) : null;
    }

    /// <summary>
    /// Moves a checkout to a branch: a local branch, a branch of a remote (a local branch that follows it is
    /// created), or a new branch that starts where the checkout is. Git refuses when changes that are not
    /// committed would be overwritten, or when another checkout is on the branch.
    /// </summary>
    /// <param name="checkout">The folder of the checkout.</param>
    /// <param name="branch">The branch, as <see cref="ListBranchesAsync"/> names it, or the name of the new one.</param>
    /// <param name="create">Creates the branch.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The outcome.</returns>
    /// <exception cref="OperationCanceledException">The token was canceled.</exception>
    public Task<GitWorktreeOutcome> SwitchAsync(string checkout, string branch, bool create, CancellationToken cancellationToken = default)
        => SwitchAsync(checkout, branch, create, refuse: null, cancellationToken);

    /// <summary>
    /// Moves a checkout as <see cref="SwitchAsync(string, string, bool, CancellationToken)"/> does, unless the caller refuses
    /// it at the moment it would move, after any other change of the repository it had to wait for.
    /// </summary>
    /// <param name="checkout">The folder of the checkout.</param>
    /// <param name="branch">The branch, as <see cref="ListBranchesAsync"/> names it, or the name of the new one.</param>
    /// <param name="create">Creates the branch.</param>
    /// <param name="refuse">Answers the status the move is refused with; null to go on.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The outcome.</returns>
    /// <exception cref="OperationCanceledException">The token was canceled.</exception>
    public async Task<GitWorktreeOutcome> SwitchAsync(string checkout, string branch, bool create, Func<string?>? refuse, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(checkout);
        if (!IsReferenceName(branch))
        {
            return new("invalid");
        }

        if (!Directory.Exists(checkout))
        {
            return new("not_repository");
        }

        using var turn = await _options.RepositoryMutations.EnterAsync(checkout, cancellationToken).ConfigureAwait(false);
        if (refuse?.Invoke() is { } refused)
        {
            return new(refused);
        }

        IReadOnlyList<string> arguments = ["switch", "-c", branch];
        if (!create)
        {
            var local = await _run(checkout, ["show-ref", "--verify", "--quiet", "refs/heads/" + branch], ReadTimeout, cancellationToken).ConfigureAwait(false);
            if (local.ExitCode is GitRun.NotStarted or GitRun.TimedOut)
            {
                return new(StatusOf(local), Message(local));
            }

            if (local.Succeeded)
            {
                arguments = ["switch", branch];
            }
            else if ((await _run(checkout, ["show-ref", "--verify", "--quiet", "refs/remotes/" + branch], ReadTimeout, cancellationToken).ConfigureAwait(false)).Succeeded)
            {
                // A local branch of the same name that follows the branch of the remote.
                arguments = ["switch", "--track", "refs/remotes/" + branch];
            }
            else
            {
                return new("not_found");
            }
        }

        var run = await _run(checkout, arguments, WriteTimeout, cancellationToken).ConfigureAwait(false);
        return run.Succeeded ? new(Ok) : new(StatusOf(run), Message(run));
    }

    /// <summary>Finds the checkout a folder is in among a list: the one whose folder holds it.</summary>
    /// <param name="worktrees">The checkouts of a repository.</param>
    /// <param name="folder">A folder.</param>
    /// <returns>The checkout with the longest folder that holds <paramref name="folder"/>, or null.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="worktrees"/> is null.</exception>
    public static GitWorktree? Find(IReadOnlyList<GitWorktree> worktrees, string folder)
    {
        ArgumentNullException.ThrowIfNull(worktrees);
        GitWorktree? found = null;
        foreach (var worktree in worktrees)
        {
            if (IsWithin(folder, worktree.Path) && (found is null || worktree.Path.Length > found.Path.Length))
            {
                found = worktree;
            }
        }

        return found;
    }

    /// <summary>Answers whether a folder is another folder or inside it.</summary>
    /// <param name="folder">The folder.</param>
    /// <param name="root">The folder it may be in.</param>
    /// <returns>True when <paramref name="folder"/> is <paramref name="root"/> or below it.</returns>
    public static bool IsWithin(string? folder, string? root)
    {
        if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        try
        {
            var (inner, outer) = (Normalize(folder), Normalize(root));
            return inner.Equals(outer, PathComparison)
                || (inner.Length > outer.Length && inner.StartsWith(outer, PathComparison)
                    && (Path.EndsInDirectorySeparator(outer) || inner[outer.Length] == Path.DirectorySeparatorChar));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// Finds the root of the checkout a folder is in: the nearest folder at or above it that holds <c>.git</c>,
    /// a folder in a repository and a file in a linked worktree. No process is started.
    /// </summary>
    /// <param name="folder">A folder.</param>
    /// <returns>The root of its checkout, or null when it is in none.</returns>
    public static string? FindCheckoutRoot(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return null;
        }

        try
        {
            for (var current = Normalize(folder); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                var git = Path.Combine(current, ".git");
                if (File.Exists(git) || Directory.Exists(git))
                {
                    return current;
                }
            }
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            // A folder that cannot be read is in no checkout that can be shown.
        }

        return null;
    }

    /// <summary>
    /// Finds the folder git keeps the repository of a checkout in, which every checkout of one repository
    /// shares: two folders are checkouts of the same repository when they have the same one. No process is
    /// started.
    /// </summary>
    /// <param name="folder">A folder of a checkout.</param>
    /// <returns>The shared git folder, or null when the folder is in no checkout.</returns>
    public static string? FindCommonDirectory(string? folder)
    {
        if (FindCheckoutRoot(folder) is not { } root)
        {
            return null;
        }

        try
        {
            var git = Path.Combine(root, ".git");
            if (!Directory.Exists(git))
            {
                // A linked worktree: `.git` is a file that names its own folder inside the repository.
                const string prefix = "gitdir:";
                var pointer = ReadStart(git);
                if (pointer is null || !pointer.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return null;
                }

                git = Path.GetFullPath(pointer[prefix.Length..].Trim(), root);
                if (!Directory.Exists(git))
                {
                    return null;
                }
            }

            var common = ReadStart(Path.Combine(git, "commondir"));
            return Normalize(common is null ? git : Path.GetFullPath(common, git));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Answers whether two folders are in checkouts of the same repository.</summary>
    /// <param name="first">A folder.</param>
    /// <param name="second">Another folder.</param>
    /// <returns>True when both are in a checkout and the two checkouts share their repository.</returns>
    public static bool SameRepository(string? first, string? second)
        => FindCommonDirectory(first) is { } one && FindCommonDirectory(second) is { } other && CheckoutPaths.SameFolder(one, other);

    /// <summary>
    /// Finds where a session of a project works when it is sent to a checkout of the project's repository: the folder
    /// of the project inside that checkout, as a worktree created for the project places it. No process is started.
    /// </summary>
    /// <remarks>
    /// The checkout may be anywhere, inside the folder of worktrees or not, and may be named by any folder inside it.
    /// It must share its repository with the folder of the project: a separate clone is another repository. The
    /// checkout the project itself lives in is the folder of the project.
    /// </remarks>
    /// <param name="projectPath">The folder of the project.</param>
    /// <param name="folder">A folder of the checkout, an absolute path.</param>
    /// <returns>
    /// The status, <see cref="Ok"/> or why the folder cannot be used: <c>invalid</c> (not an absolute path),
    /// <c>not_found</c> (no such folder), <c>not_repository</c> (no checkout holds it, or the project is in none),
    /// <c>other_repository</c> (a checkout of another repository, a separate clone included) or <c>project_missing</c>
    /// (the checkout has no folder where the project is); with <see cref="Ok"/>, the folder the session works in, null
    /// for the folder of the project.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="projectPath"/> is blank.</exception>
    public static (string Status, string? Folder) ResolveSessionCheckout(string projectPath, string? folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        string target;
        try
        {
            if (string.IsNullOrWhiteSpace(folder) || folder.AsSpan().ContainsAnyInRange('\0', '\u001f') || !Path.IsPathFullyQualified(folder))
            {
                return ("invalid", null);
            }

            target = Normalize(folder);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return ("invalid", null);
        }

        if (!Directory.Exists(target))
        {
            return ("not_found", null);
        }

        if (FindCheckoutRoot(projectPath) is not { } projectCheckout || FindCheckoutRoot(target) is not { } targetCheckout)
        {
            return ("not_repository", null);
        }

        if (!SameRepository(projectCheckout, targetCheckout))
        {
            return ("other_repository", null);
        }

        if (CheckoutPaths.SameFolder(targetCheckout, projectCheckout))
        {
            return (Ok, null);
        }

        // The folder of the project inside its checkout: the same one in the other checkout.
        var below = Path.GetRelativePath(projectCheckout, Normalize(projectPath));
        var place = below == "." ? targetCheckout : Path.Combine(targetCheckout, below);
        return Directory.Exists(place) ? (Ok, place) : ("project_missing", null);
    }

    /// <summary>
    /// Finds a local branch of the repository a folder is in whose name is the one given, compared without case: on a
    /// file system that ignores case, git does not see a packed <c>feature/Foo</c> when it creates <c>feature/foo</c>,
    /// and the new loose ref then hides the other one.
    /// </summary>
    /// <param name="checkout">A folder of the repository.</param>
    /// <param name="name">The name of a branch, such as <c>feature/123-export</c>.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>The name of the branch as the repository writes it; null when there is none, or git cannot say.</returns>
    /// <exception cref="ArgumentException"><paramref name="checkout"/> or <paramref name="name"/> is empty.</exception>
    /// <exception cref="OperationCanceledException">The token was canceled.</exception>
    public async Task<string?> FindBranchAsync(string checkout, string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(checkout);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!Directory.Exists(checkout)) return null;
        var heads = await _run(checkout, ["for-each-ref", "--format=%(refname)", "refs/heads"], ReadTimeout, cancellationToken).ConfigureAwait(false);
        return heads.Succeeded ? Taken(heads.Output, name) : null;
    }

    // The branch of a for-each-ref listing (full names) whose name is the one given, compared without case.
    private static string? Taken(string listing, string name)
        => Lines(listing).Select(static reference => reference.StartsWith("refs/heads/", StringComparison.Ordinal) ? reference["refs/heads/".Length..] : reference)
            .FirstOrDefault(existing => string.Equals(existing, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Answers whether a branch was created here with a worktree (<see cref="CreatedBranchKey"/>).</summary>
    private async Task<bool> CreatedHereAsync(string checkout, string branch, CancellationToken cancellationToken)
    {
        var mark = await _run(checkout, ["config", "--bool", "--get", $"branch.{branch}.{CreatedBranchKey}"], ReadTimeout, cancellationToken).ConfigureAwait(false);
        return mark.Succeeded && FirstLine(mark.Output) == "true";
    }

    /// <summary>
    /// Gives the folder name of a worktree on a branch the user named: the last part of the name, such as
    /// <c>123-export</c> for <c>feature/123-export</c>, with only letters, digits, <c>.</c>, <c>_</c> and <c>-</c>.
    /// </summary>
    /// <param name="branch">The name of the branch.</param>
    /// <returns>The name of the folder; <c>worktree</c> when nothing of the name is left.</returns>
    private static string FolderNameOfBranch(string branch)
    {
        var last = branch[(branch.LastIndexOf('/') + 1)..];
        var name = new StringBuilder(last.Length);
        foreach (var character in last)
        {
            name.Append(char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-' ? character : '-');
        }

        var text = name.ToString().Trim('-', '.');
        return text.Length == 0 ? "worktree" : text;
    }

    /// <summary>Gives a name no file or folder of a parent folder has: the name, else the name and <c>-2</c>, <c>-3</c>…</summary>
    private static string FreeFolderName(string name, string parent)
    {
        var candidate = name;
        for (var number = 2; Path.Exists(Path.Combine(parent, candidate)); number++)
        {
            candidate = name + "-" + number.ToString(CultureInfo.InvariantCulture);
        }

        return candidate;
    }

    /// <summary>
    /// Answers whether a text can name a branch or a commit in a command: it holds no space and no character
    /// git forbids in a name, and it does not start with a hyphen, which would make it an option.
    /// </summary>
    /// <param name="name">The text.</param>
    /// <returns>True when the text is safe to hand to git as a name.</returns>
    public static bool IsReferenceName(string? name)
    {
        if (name is not { Length: > 0 and <= 200 } || name[0] is '-' or '/' or '.' || name[^1] is '/' or '.')
        {
            return false;
        }

        foreach (var character in name)
        {
            if (character <= ' ' || character == '\u007f' || character is '~' or '^' or ':' or '?' or '*' or '[' or '\\')
            {
                return false;
            }
        }

        return !name.Contains("..", StringComparison.Ordinal) && !name.Contains("@{", StringComparison.Ordinal)
            && !name.Contains("//", StringComparison.Ordinal) && !name.Contains("/.", StringComparison.Ordinal)
            && !name.EndsWith(".lock", StringComparison.Ordinal) && name != "@";
    }

    /// <summary>Reads what <c>git worktree list --porcelain</c> printed.</summary>
    /// <param name="porcelain">The output of git.</param>
    /// <returns>The checkouts in the order of git: the main one first.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="porcelain"/> is null.</exception>
    public static List<GitWorktree> ParseWorktrees(string porcelain)
    {
        ArgumentNullException.ThrowIfNull(porcelain);
        var worktrees = new List<GitWorktree>();
        string? path = null, branch = null, head = null;
        var (locked, missing, bare) = (false, false, false);

        void Close()
        {
            if (path is not null && !bare)
            {
                var folder = Normalize(path);
                worktrees.Add(new(folder, Path.GetFileName(folder) is { Length: > 0 } name ? name : folder, branch, head, worktrees.Count == 0, locked, missing));
            }

            (path, branch, head, locked, missing, bare) = (null, null, null, false, false, false);
        }

        foreach (var raw in porcelain.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                Close();
                continue;
            }

            var space = line.IndexOf(' ');
            var (key, value) = space < 0 ? (line, string.Empty) : (line[..space], line[(space + 1)..]);
            switch (key)
            {
                case "worktree":
                    Close();
                    path = value;
                    break;
                case "HEAD":
                    head = value;
                    break;
                case "branch":
                    branch = value.StartsWith(Heads, StringComparison.Ordinal) ? value[Heads.Length..] : value;
                    break;
                case "bare":
                    bare = true;
                    break;
                case "locked":
                    locked = true;
                    break;
                case "prunable":
                    missing = true;
                    break;
            }
        }

        Close();
        // The first checkout git lists is the main one, also when a bare repository was skipped before it.
        return worktrees;
    }

    /// <summary>Reads the branches <see cref="ListBranchesAsync"/> asked git for.</summary>
    /// <param name="output">Lines of a reference, the mark of the current branch and the checkout that is on it, separated by tabs.</param>
    /// <returns>The local branches, then the branches of remotes that have no local branch.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="output"/> is null.</exception>
    public static List<GitBranch> ParseBranches(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        const string remotes = "refs/remotes/";
        var local = new List<GitBranch>();
        var remote = new List<GitBranch>();
        foreach (var line in Lines(output))
        {
            var fields = line.Split('\t', 3);
            var reference = fields[0];
            var current = fields.Length > 1 && fields[1] == "*";
            var worktree = fields.Length > 2 && fields[2].Length > 0 ? Normalize(fields[2]) : null;
            if (reference.StartsWith(Heads, StringComparison.Ordinal))
            {
                local.Add(new(reference[Heads.Length..], current, false, worktree));
            }
            else if (reference.StartsWith(remotes, StringComparison.Ordinal) && !reference.EndsWith("/HEAD", StringComparison.Ordinal))
            {
                remote.Add(new(reference[remotes.Length..], false, true, null));
            }
        }

        var names = new HashSet<string>(local.Select(static branch => branch.Name), StringComparer.Ordinal);
        // `origin/main` is offered only while there is no `main`.
        local.AddRange(remote.Where(branch => branch.Name.IndexOf('/') is var slash && slash > 0 && !names.Contains(branch.Name[(slash + 1)..])));
        return local;
    }

    /// <summary>
    /// Runs the <c>git</c> found on the path in a folder, without a shell or a prompt, and returns what it
    /// printed. It is stopped when it runs longer than <paramref name="timeout"/>.
    /// </summary>
    /// <param name="folder">The folder git runs in.</param>
    /// <param name="arguments">The arguments.</param>
    /// <param name="timeout">How long git may run.</param>
    /// <param name="cancellationToken">Stops the run.</param>
    /// <returns>The answer; <see cref="GitRun.NotStarted"/> when git is not installed.</returns>
    /// <exception cref="OperationCanceledException">The token was canceled; git and what it started were stopped.</exception>
    public static Task<GitRun> RunGitAsync(string folder, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        => RunGitAsync(folder, arguments, timeout, progress: null, environment: null, cancellationToken);

    /// <summary>
    /// Runs the <c>git</c> found on the path in a folder, as <see cref="RunGitAsync(string, IReadOnlyList{string}, TimeSpan, CancellationToken)"/>
    /// does, and tells each line git writes on its standard error as it writes it: the progress of a command
    /// asked with <c>--progress</c>.
    /// </summary>
    /// <param name="folder">The folder git runs in.</param>
    /// <param name="arguments">The arguments.</param>
    /// <param name="timeout">How long git may run.</param>
    /// <param name="progress">Told each line of the standard error, a line that git rewrites (ended by a carriage return) included; null tells nothing.</param>
    /// <param name="cancellationToken">Stops the run.</param>
    /// <returns>The answer; <see cref="GitRun.NotStarted"/> when git is not installed.</returns>
    /// <exception cref="OperationCanceledException">The token was canceled; git and what it started were stopped.</exception>
    public static Task<GitRun> RunGitAsync(string folder, IReadOnlyList<string> arguments, TimeSpan timeout, Action<string>? progress,
        CancellationToken cancellationToken)
        => RunGitAsync(folder, arguments, timeout, progress, environment: null, cancellationToken);

    /// <summary>
    /// Runs the <c>git</c> found on the path in a folder, as <see cref="RunGitAsync(string, IReadOnlyList{string}, TimeSpan, CancellationToken)"/>
    /// does, with environment variables of its own: for example <c>GIT_INDEX_FILE</c>, to write a tree from an
    /// index that is not the one of the checkout.
    /// </summary>
    /// <param name="folder">The folder git runs in.</param>
    /// <param name="arguments">The arguments.</param>
    /// <param name="timeout">How long git may run.</param>
    /// <param name="environment">Variables set for this run, after the ones inherited from the host are removed; null sets none.</param>
    /// <param name="cancellationToken">Stops the run.</param>
    /// <returns>The answer; <see cref="GitRun.NotStarted"/> when git is not installed.</returns>
    /// <exception cref="OperationCanceledException">The token was canceled; git and what it started were stopped.</exception>
    public static Task<GitRun> RunGitAsync(string folder, IReadOnlyList<string> arguments, TimeSpan timeout, IReadOnlyDictionary<string, string>? environment,
        CancellationToken cancellationToken)
        => RunGitAsync(folder, arguments, timeout, progress: null, environment, cancellationToken);

    internal static Task<GitRun> RunGitAsync(string folder, IReadOnlyList<string> arguments, TimeSpan timeout, IReadOnlyDictionary<string, string> environment,
        string input, CancellationToken cancellationToken)
        => RunGitAsync(folder, arguments, timeout, progress: null, environment, cancellationToken, input);

    private static Task<GitRun> RunGitAsync(string folder, IReadOnlyList<string> arguments, TimeSpan timeout, Action<string>? progress,
        IReadOnlyDictionary<string, string>? environment, CancellationToken cancellationToken, string? input = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        ArgumentNullException.ThrowIfNull(arguments);
        return AgainWhileConfigurationIsReplacedAsync(() => RunGitOnceAsync(folder, arguments, timeout, progress, environment, input, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Runs git again when it stopped before doing anything because a configuration file could not be read.
    /// On Windows a git that writes the configuration (<c>git branch -D</c>, <c>git worktree add</c>,
    /// <c>git config</c>) replaces the file, and a git that starts at that moment is refused the file
    /// ("unable to access '.git/config': Permission denied") and ends with code 128. Nothing was run, so any
    /// command is safe to run again, and the file is there a moment later.
    /// </summary>
    /// <param name="run">Runs git once.</param>
    /// <param name="cancellationToken">Stops the wait between two runs.</param>
    /// <returns>The first answer that is not that failure, or that failure after the last run.</returns>
    internal static Task<GitRun> AgainWhileConfigurationIsReplacedAsync(Func<Task<GitRun>> run, CancellationToken cancellationToken)
        => AgainWhileTransientReadFailureAsync(run, CouldNotReadConfiguration, cancellationToken);

    internal static Task<GitRun> AgainWhileWorktreeMetadataIsInUseAsync(Func<Task<GitRun>> run, CancellationToken cancellationToken)
        => AgainWhileTransientReadFailureAsync(run, CouldNotReadWorktreeMetadata, cancellationToken);

    private static async Task<GitRun> AgainWhileTransientReadFailureAsync(Func<Task<GitRun>> run, Func<GitRun, bool> shouldRetry, CancellationToken cancellationToken)
    {
        for (var wait = 20; ; wait *= 2)
        {
            var answer = await run().ConfigureAwait(false);
            // 20, 40, 80 and 160 ms: five runs in all.
            if (wait > 160 || !shouldRetry(answer))
            {
                return answer;
            }

            await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
        }
    }

    // The message of git (in English: LC_ALL is C) when a configuration file exists and cannot be opened.
    private static bool CouldNotReadConfiguration(GitRun run)
        => run.ExitCode == 128 && run.Error.Contains("unknown error occurred while reading the configuration files", StringComparison.Ordinal);

    // On Windows, `git worktree list --porcelain` reads each worktree's metadata (`commondir`, `gitdir`, ...);
    // while another git creates or removes a worktree, opening a metadata or configuration file can fail with
    // exit 128 ("Permission denied"). Listing changes nothing, so running it again recovers once the write finishes.
    private static bool CouldNotReadWorktreeMetadata(GitRun run)
        => CouldNotReadConfiguration(run)
            || (run.ExitCode == 128 && run.Error.Contains("Permission denied", StringComparison.Ordinal));

    private static async Task<GitRun> RunGitOnceAsync(string folder, IReadOnlyList<string> arguments, TimeSpan timeout, Action<string>? progress,
        IReadOnlyDictionary<string, string>? environment, string? input, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("git", ["-C", folder, "-c", "core.quotepath=off", "--no-pager", .. arguments])
        {
            WorkingDirectory = folder,
            StandardInputEncoding = input is null ? null : new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["LC_ALL"] = "C";
        // The folder decides the repository, not variables inherited from the process that started the host; nor do they
        // decide how a pathspec reads (with GIT_LITERAL_PATHSPECS, `:(top,literal)bin` names a file of that name).
        foreach (var inherited in (ReadOnlySpan<string>)["GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR", "GIT_LITERAL_PATHSPECS",
                     "GIT_GLOB_PATHSPECS", "GIT_NOGLOB_PATHSPECS", "GIT_ICASE_PATHSPECS"])
        {
            start.Environment.Remove(inherited);
        }

        if (environment is not null)
        {
            foreach (var (name, value) in environment)
            {
                start.Environment[name] = value;
            }
        }

        // Git can close its input before reading it to report a failure, which is then its answer. One that ends well
        // without reading it did not do what it was asked.
        var refused = false;
        Func<StreamWriter, CancellationToken, Task>? write = input is null ? null : async (standardInput, token) =>
        {
            try { await standardInput.WriteAsync(input.AsMemory(), token).ConfigureAwait(false); }
            catch (IOException) { refused = true; }
        };
        var run = await ProcessRunner.RunAsync(start, timeout, write, (process, token) => ReadAsync(process, progress, token), cancellationToken).ConfigureAwait(false);
        return run.Status switch
        {
            ProcessRunStatus.NotStarted => new(GitRun.NotStarted, string.Empty, string.Empty),
            ProcessRunStatus.TimedOut => new(GitRun.TimedOut, string.Empty, "git did not answer in time."),
            _ when run.ExitCode == 0 && refused => throw new IOException("Git did not read its input."),
            _ => new(run.ExitCode, run.Output.Output, run.Output.Error),
        };
    }

    private static async Task<(string Output, string Error)> ReadAsync(ChildProcess process, Action<string>? progress, CancellationToken cancellationToken)
    {
        var output = ReadAsync(process.StandardOutput, null, cancellationToken);
        var error = ReadAsync(process.StandardError, progress, cancellationToken);
        return (await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }

    // What is read of an output is bounded; the rest is drained so that git never waits on a full pipe. Each line
    // is told as it ends, with a carriage return (a progress line git rewrites) or a line feed.
    private static async Task<string> ReadAsync(StreamReader reader, Action<string>? lines, CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        var line = new StringBuilder();
        var buffer = new char[8192];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (text.Length < MaximumOutputCharacters)
                {
                    text.Append(buffer, 0, Math.Min(read, MaximumOutputCharacters - text.Length));
                }

                if (lines is null) continue;
                foreach (var character in buffer.AsSpan(0, read))
                {
                    if (character is not ('\r' or '\n'))
                    {
                        if (line.Length < MaximumMessageLength) line.Append(character);
                        continue;
                    }

                    if (line.Length > 0) lines(line.ToString().Trim());
                    line.Clear();
                }
            }

            if (lines is not null && line.Length > 0) lines(line.ToString().Trim());
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            // The process was stopped: what was read is what there is.
        }

        return text.ToString();
    }

    // Git ignores everything in a folder that holds this file, the file included: the worktrees inside a
    // repository never show up as its changes, and no tracked file is touched.
    private static void EnsureIgnored(string folder)
    {
        var path = Path.Combine(folder, IgnoreFileName);
        if (!File.Exists(path))
        {
            File.WriteAllText(path, "# Worktrees created by CodeAlta. Git ignores this folder.\n*\n");
        }
    }

    // The folder that held the worktree goes with the last one; a folder that holds only the ignore file is empty.
    private static void RemoveWhenEmpty(string? folder)
    {
        try
        {
            if (folder is null || !Directory.Exists(folder))
            {
                return;
            }

            var entries = Directory.GetFileSystemEntries(folder);
            if (entries.Length == 1 && string.Equals(Path.GetFileName(entries[0]), IgnoreFileName, StringComparison.Ordinal))
            {
                File.Delete(entries[0]);
                entries = [];
            }

            if (entries.Length == 0)
            {
                Directory.Delete(folder);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // An empty folder left behind harms nothing.
        }
    }

    // A project is named by its slug; one that has none, by the folder of its checkout.
    private static string FolderNameOf(ProjectDescriptor project, string repositoryRoot)
    {
        var name = string.IsNullOrWhiteSpace(project.Slug) ? Path.GetFileName(Path.TrimEndingDirectorySeparator(repositoryRoot)) : project.Slug.Trim();
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string([.. name.Select(character => Array.IndexOf(invalid, character) >= 0 || character is ' ' ? '-' : character)]).Trim('-', '.');
        return cleaned.Length == 0 ? "project" : cleaned;
    }

    private static string StatusOf(GitRun run)
        => run.ExitCode switch
        {
            GitRun.NotStarted => "git_unavailable",
            GitRun.TimedOut => "timeout",
            _ => "failed",
        };

    private static string? Message(GitRun run) => run.Succeeded ? null : Clean(run.Error.Length > 0 ? run.Error : run.Output);

    // What git said, without the lines of its progress: those of a checkout, and those of the clones of submodules.
    private static string WithoutProgress(string error)
        => string.Join('\n', error.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static line => !IsProgress(line.StartsWith("remote: ", StringComparison.Ordinal) ? line["remote: ".Length..] : line)));

    private static bool IsProgress(string line)
    {
        foreach (var prefix in (ReadOnlySpan<string>)["Updating files:", "Receiving objects:", "Resolving deltas:", "Counting objects:",
                     "Compressing objects:", "Enumerating objects:", "Total "])
        {
            if (line.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    // What git said, on one line, bounded, and without what a terminal would interpret.
    internal static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var builder = new StringBuilder(Math.Min(text.Length, MaximumMessageLength));
        var space = false;
        foreach (var character in text.Trim())
        {
            if (builder.Length >= MaximumMessageLength)
            {
                builder.Append('…');
                break;
            }

            if (char.IsControl(character) || char.IsWhiteSpace(character))
            {
                space = builder.Length > 0;
                continue;
            }

            if (space)
            {
                builder.Append(' ');
                space = false;
            }

            builder.Append(character);
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    private static string? FirstLine(string text) => Lines(text).FirstOrDefault();

    private static IEnumerable<string> Lines(string text)
        => text.Split('\n').Select(static line => line.TrimEnd('\r')).Where(static line => line.Length > 0);

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    // The first line of a small file, or null when there is no such file.
    internal static string? ReadStart(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new byte[4096];
        var text = Encoding.UTF8.GetString(buffer, 0, stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false));
        var end = text.AsSpan().IndexOfAny('\r', '\n');
        return (end < 0 ? text : text[..end]).Trim();
    }
}
