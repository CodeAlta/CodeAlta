using System.Globalization;
using System.Text;
using CodeAlta.Catalog.Storage;

namespace CodeAlta.Catalog.WorkItems;

/// <summary>Why a task was not created.</summary>
public enum WorkTaskRefusal
{
    /// <summary>The user turned task proposals off in the settings.</summary>
    Disabled,

    /// <summary>The session already has as many open proposals as one session can have.</summary>
    TooManyProposals,

    /// <summary>The project already has as many tasks as a project can have.</summary>
    TooManyTasks,
}

/// <summary>What creating a task gave.</summary>
/// <param name="Task">The task that was written; null when it was refused.</param>
/// <param name="Refusal">Why it was refused; null when it was written.</param>
public sealed record WorkTaskCreation(WorkTask? Task, WorkTaskRefusal? Refusal);

/// <summary>
/// The tasks and the plans of projects: the files under <c>.alta/tasks/</c> and <c>.alta/plans/</c> of each
/// project, and what this computer knows of the sessions that proposed them and that carry them out.
/// </summary>
/// <remarks>
/// The files are read at each call: agents and people write them directly. <see cref="Changed"/> tells of the
/// changes made through this service; a file written directly is seen at the next read.
/// </remarks>
public sealed partial class WorkItemService
{
    /// <summary>The most tasks or plans of a project that are listed.</summary>
    public const int MaximumItems = 300;

    /// <summary>The most open tasks one session can have proposed.</summary>
    public const int MaximumProposals = 5;

    private readonly CodeAltaConfigStore _config;
    private readonly WorkItemLinkStore _links;
    private readonly WorkTagProposalStore _tagProposals;
    private readonly TimeProvider _time;
    private long _settingsSavedAt;

    /// <summary>Creates the service.</summary>
    /// <param name="config">The configuration, where the user's choices for tasks are.</param>
    /// <param name="stateRoot">The state folder of this instance of the application, where the links to its sessions are kept.</param>
    /// <param name="time">The clock; the system's when null.</param>
    /// <exception cref="ArgumentNullException"><paramref name="config"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stateRoot"/> is blank.</exception>
    public WorkItemService(CodeAltaConfigStore config, string stateRoot, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config;
        _links = new WorkItemLinkStore(stateRoot);
        _tagProposals = new WorkTagProposalStore(stateRoot);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Raised after a change made through this service.</summary>
    public event Action? Changed;

    /// <summary>
    /// Raised after the configured plans folder changed: with the project id when a project override changed, or
    /// <see langword="null"/> when the global default changed.
    /// </summary>
    public event Action<string?>? PlansFolderChanged;

    /// <summary>
    /// Raised after this service deleted the file of a plan (removed, or done when completed plans are not kept),
    /// with the project, the folder the plan was in (the project folder or a worktree) and its path relative to that
    /// folder: what was said of the plan, such as its review, goes with it.
    /// </summary>
    public event Action<ProjectDescriptor, string, string>? PlanDeleted;

    /// <summary>Gets the user's choices, as the configuration file has them now.</summary>
    public WorkItemSettings Settings
    {
        get
        {
            try
            {
                return WorkItemSettings.Read(_config.LoadGlobal().WorkItems);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or FormatException)
            {
                return WorkItemSettings.Default;
            }
        }
    }

    /// <summary>Saves the user's choices.</summary>
    /// <param name="settings">The choices.</param>
    /// <exception cref="ArgumentNullException"><paramref name="settings"/> is null.</exception>
    /// <exception cref="ArgumentException"><see cref="WorkItemSettings.PlansFolder"/> is not a valid relative project folder.</exception>
    public void SaveSettings(WorkItemSettings settings)
    {
        var previousPlansFolder = Settings.PlansFolder;
        _config.SaveGlobalWorkItemSettings(settings);
        Volatile.Write(ref _settingsSavedAt, _time.GetUtcNow().Ticks);
        Changed?.Invoke();
        if (!string.Equals(previousPlansFolder, Settings.PlansFolder, StringComparison.Ordinal))
        {
            PlansFolderChanged?.Invoke(null);
        }
    }

    /// <summary>
    /// Resolves the effective plans folder for a project: its effective <c>.alta/config.toml</c> (including inherited
    /// repository layers for a sub-project), else global <c>config.toml</c>, else <see cref="WorkItemFiles.PlansFolder"/>.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <returns>The normalized relative plans folder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> is null.</exception>
    public string GetPlansFolder(ProjectDescriptor project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return _config.LoadEffectivePlansFolder(project.ProjectPath);
    }

    /// <summary>Resolves the effective plans folder for a project folder path, or the global default when null or blank.</summary>
    /// <param name="projectPath">The project folder path.</param>
    /// <returns>The normalized relative plans folder.</returns>
    public string GetPlansFolder(string? projectPath)
        => _config.LoadEffectivePlansFolder(projectPath);

    /// <summary>Gets the plans folder explicitly set in a project's own <c>.alta/config.toml</c>, or null when inherited.</summary>
    /// <param name="project">The project.</param>
    /// <returns>The normalized relative plans folder set directly on the project, or null.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> is null.</exception>
    public string? GetProjectOwnPlansFolder(ProjectDescriptor project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return _config.LoadProjectOwnPlansFolder(project.ProjectPath);
    }

    /// <summary>
    /// Gets the plans folder a project inherits when its own <c>.alta/config.toml</c> sets none, together with its source
    /// (<c>repository</c>, <c>global</c> or <c>default</c>).
    /// </summary>
    /// <param name="project">The project.</param>
    /// <returns>The inherited relative folder and where it comes from.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> is null.</exception>
    public (string Folder, string Source) GetInheritedPlansFolder(ProjectDescriptor project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return _config.LoadInheritedPlansFolder(project.ProjectPath);
    }

    /// <summary>
    /// Resolves the project's plans folder layer by layer: effective folder, project's own override, inherited fallback,
    /// effective source, and whether the project shares the global configuration file.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <returns>The resolved plans folder details.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> is null.</exception>
    public (string Effective, string? Own, string Inherited, string Source, bool SharesGlobalConfig) GetProjectPlansFolderInfo(ProjectDescriptor project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return _config.ResolveProjectPlansFolder(project.ProjectPath);
    }

    /// <summary>Saves or clears the project-level plans folder override in the project's <c>.alta/config.toml</c>.</summary>
    /// <param name="project">The project.</param>
    /// <param name="plansFolder">The relative folder to set, or null/blank to clear the override.</param>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="plansFolder"/> is invalid.</exception>
    /// <exception cref="InvalidOperationException">The project shares the global configuration file.</exception>
    public void SaveProjectPlansFolder(ProjectDescriptor project, string? plansFolder)
    {
        ArgumentNullException.ThrowIfNull(project);
        _config.SaveProjectPlansFolder(project.ProjectPath, plansFolder);
        Changed?.Invoke();
        PlansFolderChanged?.Invoke(project.Id);
    }

    /// <summary>Notifies listeners that underlying configuration or files may have changed outside this service.</summary>
    public void NotifyChanged() => Changed?.Invoke();

    /// <summary>Gets whether <see cref="SaveSettings"/> wrote the user's choices within <paramref name="window"/>.</summary>
    /// <param name="window">The duration to check.</param>
    /// <returns>True when the settings were saved less than <paramref name="window"/> ago.</returns>
    public bool SettingsSavedWithin(TimeSpan window)
    {
        var saved = Volatile.Read(ref _settingsSavedAt);
        if (saved == 0 || window <= TimeSpan.Zero)
        {
            return false;
        }

        var elapsed = _time.GetUtcNow().Ticks - saved;
        return elapsed >= 0 && elapsed < window.Ticks;
    }

    /// <summary>Lists the tasks of a project, the newest first.</summary>
    /// <param name="project">The project.</param>
    /// <returns>The tasks whose files can be read, up to <see cref="MaximumItems"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> is null.</exception>
    public IReadOnlyList<WorkTask> ListTasks(ProjectDescriptor project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var tasks = new List<WorkTask>();
        foreach (var path in Files(project.ProjectPath, WorkItemFiles.TasksDirectory(project.ProjectPath)))
        {
            if (WorkItemFiles.ReadHead(path, plan: false) is { } text)
            {
                tasks.Add(WorkItemFiles.ParseTask(path, text));
            }
        }

        return tasks;
    }

    /// <summary>Reads one task.</summary>
    /// <param name="project">The project.</param>
    /// <param name="id">The id of the task.</param>
    /// <returns>The task, or null when the project has none with this id.</returns>
    public WorkTask? GetTask(ProjectDescriptor project, string id)
    {
        ArgumentNullException.ThrowIfNull(project);
        return TaskPath(project, id) is { } path && File.Exists(path) && WorkItemFiles.ReadHead(path, plan: false) is { } text
            ? WorkItemFiles.ParseTask(path, text)
            : null;
    }

    /// <summary>
    /// Finds the tasks a reference names: the task of that id, else the one whose file has that name
    /// (<see cref="WorkItemFiles.IdsOf"/>), else the tasks whose short id it is. Two checkouts of a project can each
    /// write a task with the same short id, which then names both.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <param name="reference">The id of a task, the name of its file, or its short id (<see cref="WorkItemFiles.ShortIdOf"/>).</param>
    /// <returns>The tasks it names: none, one, or several when a short id is shared.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public IReadOnlyList<WorkTask> FindTasks(ProjectDescriptor project, string reference)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(reference);
        foreach (var id in WorkItemFiles.IdsOf(reference))
        {
            if (GetTask(project, id) is { } task)
            {
                return [task];
            }
        }

        // A short id is written alone, or as the name of a file (`p53b.md`), as an id is.
        var shortId = WorkItemFiles.IdsOf(reference).Select(static id => id.ToLowerInvariant()).FirstOrDefault(static id => WorkItemFiles.IsShortId(id));
        return shortId is not null ? [.. ListTasks(project).Where(candidate => candidate.ShortId == shortId)] : [];
    }

    private static string ShortSuffix()
        => string.Create(WorkItemFiles.ShortIdLength, 0, static (span, _) =>
        {
            foreach (ref var character in span)
            {
                character = WorkItemFiles.ShortIdAlphabet[Random.Shared.Next(WorkItemFiles.ShortIdAlphabet.Length)];
            }
        });

    /// <summary>Writes a new task in the project.</summary>
    /// <param name="project">The project.</param>
    /// <param name="draft">What the task is.</param>
    /// <param name="proposedBy">The session that proposes it, which then shows it; null when a person or a tool outside a session does.</param>
    /// <returns>The task, or why it was refused.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The title or the body is blank or too long, the summary is too long, the kind is not one, or a tag is not a tag name.</exception>
    /// <exception cref="IOException">The file could not be written.</exception>
    public WorkTaskCreation CreateTask(ProjectDescriptor project, WorkTaskDraft draft, string? proposedBy)
        => CreateTask(project, draft, proposedBy, runsWith: null);

    /// <summary>
    /// Writes a new task of a project, and records what the session that proposes it runs with.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <param name="draft">What the task is.</param>
    /// <param name="proposedBy">The session that proposes it, which then shows it; null when a person or a tool outside a session does.</param>
    /// <param name="runsWith">The provider, the model and the effort of that session, which a session started for the task takes; null when they are not known.</param>
    /// <returns>The task, or why it was refused.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> or <paramref name="draft"/> is null.</exception>
    /// <exception cref="ArgumentException">The title or the body is blank or too long, the summary is too long, the kind is not one, or a tag is not a tag name.</exception>
    /// <exception cref="IOException">The file could not be written.</exception>
    public WorkTaskCreation CreateTask(ProjectDescriptor project, WorkTaskDraft draft, string? proposedBy, WorkItemSelection? runsWith)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(draft);
        var title = OneLine(draft.Title);
        var summary = OneLine(draft.Summary);
        var body = draft.Body?.ReplaceLineEndings("\n").Trim() ?? string.Empty;
        var kind = string.IsNullOrWhiteSpace(draft.Kind) ? WorkItemFiles.TaskKinds[^1] : draft.Kind.Trim().ToLowerInvariant();
        if (title is null || title.Length > WorkItemFiles.MaximumTitle)
        {
            throw new ArgumentException($"A task needs a title of at most {WorkItemFiles.MaximumTitle} characters.", nameof(draft));
        }

        if (body.Length == 0 || body.Length > WorkItemFiles.MaximumTaskBody)
        {
            throw new ArgumentException($"A task needs a description of at most {WorkItemFiles.MaximumTaskBody} characters.", nameof(draft));
        }

        if (summary is { Length: > WorkItemFiles.MaximumSummary })
        {
            throw new ArgumentException($"The summary of a task has at most {WorkItemFiles.MaximumSummary} characters.", nameof(draft));
        }

        if (!WorkItemFiles.TaskKinds.Contains(kind))
        {
            throw new ArgumentException($"The kind of a task is one of: {string.Join(", ", WorkItemFiles.TaskKinds)}.", nameof(draft));
        }

        var tags = (draft.Tags ?? []).Select(tag => WorkItemFiles.TagNameOf(tag) ?? throw new ArgumentException(
            $"'{tag}' is not a tag name: lower case letters, digits and single hyphens, at most {WorkItemFiles.MaximumTagName} characters.", nameof(draft)))
            .Distinct(StringComparer.Ordinal).ToList();

        if (proposedBy is not null && !Settings.Propose)
        {
            return new(null, WorkTaskRefusal.Disabled);
        }

        var existing = ExpireClosedTasks(project, ListTasks(project));
        if (existing.Count >= MaximumItems)
        {
            return new(null, WorkTaskRefusal.TooManyTasks);
        }

        if (proposedBy is not null)
        {
            var open = existing.Where(static task => task.Status == WorkTaskStatus.Pending).Select(static task => task.Id).ToHashSet(StringComparer.Ordinal);
            var proposed = _links.All().Count(link => link.Kind == WorkItemKinds.Task && link.ProjectId == project.Id
                && string.Equals(link.ProposedBy, proposedBy, StringComparison.Ordinal) && link.Runner is null && open.Contains(link.Id));
            if (proposed >= MaximumProposals)
            {
                return new(null, WorkTaskRefusal.TooManyProposals);
            }
        }

        var today = Today();
        var directory = WorkItemFiles.TasksDirectory(project.ProjectPath);
        if (WorkItemFiles.IsLinked(project.ProjectPath, directory))
        {
            throw new IOException($"The folder of the tasks, {directory}, or a folder above it in the project, is a link: no task is written through it.");
        }

        Directory.CreateDirectory(directory);
        var stem = WorkItemFiles.NewId(today, title);
        var created = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var text = WorkItemFiles.SerializeTask(title, kind, WorkTaskStatus.Pending, created, summary, body, tags);
        for (var attempt = 1; ; attempt++)
        {
            // The id ends with a few random characters: two sessions that work in two checkouts of the project (a
            // worktree, another clone) and propose a task of the same title on the same day write two files, which
            // meet without a conflict when their branches are merged.
            var id = stem + "-" + ShortSuffix();
            var path = Path.Combine(directory, id + ".md");
            try
            {
                using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(Encoding.UTF8.GetBytes(text));
                }

                if (proposedBy is not null || runsWith is not null)
                {
                    _links.Update(project.Id, WorkItemKinds.Task, id, link => link with { ProposedBy = proposedBy, RunsWith = Normalize(runsWith) });
                }

                Changed?.Invoke();
                return new(WorkItemFiles.ParseTask(path, text), null);
            }
            catch (IOException) when (File.Exists(path) && attempt < 50)
            {
                // Another task of the day has this name: another end is drawn.
            }
        }
    }

    /// <summary>Changes the status of a task in its file, with the day it was closed when the status closes it.</summary>
    /// <param name="project">The project.</param>
    /// <param name="id">The id of the task.</param>
    /// <param name="status">The new status.</param>
    /// <returns>False when the project has no such task or its file could not be written.</returns>
    public bool SetTaskStatus(ProjectDescriptor project, string id, WorkTaskStatus status)
    {
        ArgumentNullException.ThrowIfNull(project);
        var closed = status is WorkTaskStatus.Done or WorkTaskStatus.Dismissed ? Today().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
        if (TaskPath(project, id) is not { } path
            || !Rewrite(path, text => WorkItemFiles.WithClosed(WorkItemFiles.WithStatus(text, WorkItemFiles.NameOf(status)), closed)))
        {
            return false;
        }

        if (status != WorkTaskStatus.Pending)
        {
            // A task that is set aside or closed is no longer one a session carries out.
            _links.Update(project.Id, WorkItemKinds.Task, id, static link => link with { Runner = null, StartedAt = null });
        }

        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Completes a task: its file is deleted, or kept with the status <c>done</c> when the user chose to keep
    /// completed tasks, always or for a number of days.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <param name="id">The id of the task.</param>
    /// <returns>False when the project has no such task.</returns>
    public bool CompleteTask(ProjectDescriptor project, string id) => Close(project, id, Settings.CompletedTasks, WorkTaskStatus.Done);

    /// <summary>
    /// Dismisses a task: its file is deleted, or kept with the status <c>dismissed</c> when the user chose to
    /// keep dismissed tasks, always or for a number of days.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <param name="id">The id of the task.</param>
    /// <returns>False when the project has no such task.</returns>
    public bool DismissTask(ProjectDescriptor project, string id) => Close(project, id, Settings.DismissedTasks, WorkTaskStatus.Dismissed);

    /// <summary>Deletes the file of a task, whatever the settings say.</summary>
    /// <param name="project">The project.</param>
    /// <param name="id">The id of the task.</param>
    /// <returns>False when the project has no such task or its file could not be deleted.</returns>
    public bool RemoveTask(ProjectDescriptor project, string id) => Close(project, id, WorkItemClosing.Delete, WorkTaskStatus.Dismissed);

    /// <summary>Lists the plans of a project, the newest first.</summary>
    /// <param name="project">The project.</param>
    /// <returns>The plans whose files can be read, up to <see cref="MaximumItems"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> is null.</exception>
    public IReadOnlyList<WorkPlan> ListPlans(ProjectDescriptor project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return ListPlansIn(project.ProjectPath, GetPlansFolder(project));
    }

    /// <summary>Lists the plans visible to a session, including plans found only in its worktree, the newest first.</summary>
    /// <param name="project">The project.</param>
    /// <param name="workingDirectory">
    /// The folder the session works in, or null for the project folder. A plan there takes precedence over the
    /// same plan in the project folder; plans found only in the project folder remain visible.
    /// </param>
    /// <returns>The plans whose files can be read, up to <see cref="MaximumItems"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> is null.</exception>
    public IReadOnlyList<WorkPlan> ListPlans(ProjectDescriptor project, string? workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(project);
        var plansFolder = GetPlansFolder(project);
        var plans = ListPlansIn(project.ProjectPath, plansFolder);
        if (string.IsNullOrWhiteSpace(workingDirectory)) return plans;
        return ListPlansIn(workingDirectory, plansFolder).Concat(plans)
            .DistinctBy(static plan => plan.Id, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .OrderByDescending(static plan => plan.Id, StringComparer.OrdinalIgnoreCase)
            .Take(MaximumItems)
            .ToArray();
    }

    /// <summary>Reads what describes one plan.</summary>
    /// <param name="project">The project.</param>
    /// <param name="id">The id of the plan.</param>
    /// <param name="workingDirectory">
    /// The folder a session works in. When it is another checkout of the project that has the plan, the plan is the
    /// one of that checkout: it is the copy the session keeps up to date.
    /// </param>
    /// <returns>The plan, or null when there is none with this id.</returns>
    public WorkPlan? GetPlan(ProjectDescriptor project, string id, string? workingDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        return PlanLocation(project, id, workingDirectory) is { } found && WorkItemFiles.ReadHead(found.Path, plan: true) is { } text
            ? WorkItemFiles.ParsePlan(found.Path, text)
            : null;
    }

    /// <summary>
    /// Finds the plan a reference names: the plan of that id, else the one whose file has that name
    /// (<see cref="WorkItemFiles.IdsOf"/>).
    /// </summary>
    /// <param name="project">The project.</param>
    /// <param name="reference">The id of a plan, or the name of its file.</param>
    /// <param name="workingDirectory">The folder a session works in, as for <see cref="GetPlan"/>.</param>
    /// <returns>The plan, or null when the reference names none.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> or <paramref name="reference"/> is null.</exception>
    public WorkPlan? FindPlan(ProjectDescriptor project, string reference, string? workingDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(reference);
        foreach (var id in WorkItemFiles.IdsOf(reference))
        {
            if (GetPlan(project, id, workingDirectory) is { } plan)
            {
                return plan;
            }
        }

        return null;
    }

    /// <summary>
    /// Changes the status of a plan in its file. A plan that is done is deleted instead when the user chose not to
    /// keep completed plans.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <param name="id">The id of the plan.</param>
    /// <param name="status">The new status.</param>
    /// <param name="workingDirectory">The folder of the session that changes it, as for <see cref="GetPlan"/>.</param>
    /// <returns>False when there is no such plan or its file could not be written.</returns>
    public bool SetPlanStatus(ProjectDescriptor project, string id, WorkPlanStatus status, string? workingDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (PlanLocation(project, id, workingDirectory) is not { } found)
        {
            return false;
        }

        var deleted = status == WorkPlanStatus.Done && Settings.CompletedPlans == WorkItemClosing.Delete;
        if (deleted ? !Delete(found.Path) : !Rewrite(found.Path, text => WorkItemFiles.WithStatus(text, WorkItemFiles.NameOf(status))))
        {
            return false;
        }

        if (deleted)
        {
            Deleted(project, found.Root, found.PlansFolder, found.Path);
        }

        if (deleted && PlanLocation(project, id, null) is null)
        {
            _links.Remove(project.Id, WorkItemKinds.Plan, id);
        }
        else if (status == WorkPlanStatus.Done)
        {
            // The copy of the project may still say what it said, until the branch of a worktree is merged: the
            // session that proposed the plan does not show it again.
            _links.Update(project.Id, WorkItemKinds.Plan, id, static link => link with { Runner = null, StartedAt = null, Acknowledged = true });
        }
        else if (status == WorkPlanStatus.Draft)
        {
            _links.Update(project.Id, WorkItemKinds.Plan, id, static link => link with { Runner = null, StartedAt = null });
        }

        Changed?.Invoke();
        return true;
    }

    /// <summary>Deletes the file of a plan.</summary>
    /// <param name="project">The project.</param>
    /// <param name="id">The id of the plan.</param>
    /// <returns>False when the project has no such plan or its file could not be deleted.</returns>
    public bool RemovePlan(ProjectDescriptor project, string id)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (PlanLocation(project, id, null) is not { } found || !Delete(found.Path))
        {
            return false;
        }

        Deleted(project, found.Root, found.PlansFolder, found.Path);
        _links.Remove(project.Id, WorkItemKinds.Plan, id);
        Changed?.Invoke();
        return true;
    }

    /// <summary>Reads the Markdown of a task or a plan, without its front matter.</summary>
    /// <param name="project">The project.</param>
    /// <param name="kind">One of <see cref="WorkItemKinds"/>.</param>
    /// <param name="id">The id of the item.</param>
    /// <param name="maximumLength">The most characters to return.</param>
    /// <param name="workingDirectory">The folder of the session that reads a plan, as for <see cref="GetPlan"/>.</param>
    /// <returns>The text and whether it was cut, or null when there is no such item.</returns>
    public (string Markdown, bool Truncated)? ReadMarkdown(ProjectDescriptor project, string kind, string id, int maximumLength, string? workingDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumLength);
        var path = kind == WorkItemKinds.Task ? TaskPath(project, id) : PlanLocation(project, id, workingDirectory)?.Path;
        if (path is null || !File.Exists(path))
        {
            return null;
        }

        try
        {
            using var stream = SharedTextFile.OpenRead(path);
            if (stream is null) return null;
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            // The front matter is small: one more block is enough to return a full window of the body.
            var buffer = new char[maximumLength + 4096];
            var read = reader.ReadBlock(buffer, 0, buffer.Length);
            var body = WorkItemFiles.Body(new string(buffer, 0, read));
            var truncated = read == buffer.Length && reader.Peek() >= 0 || body.Length > maximumLength;
            return (body.Length > maximumLength ? body[..maximumLength] : body, truncated);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Tells what gives an item to the session that carries it out, whoever starts the work: the window, a command or
    /// another device.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <param name="kind">One of <see cref="WorkItemKinds"/>.</param>
    /// <param name="id">The id of the item.</param>
    /// <param name="workingDirectory">The folder of a session that already exists and is given a plan, as for <see cref="GetPlan"/>; null for a session still to create.</param>
    /// <returns>The name of a session created for the item and its prompt, or null when there is no such item.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> is null.</exception>
    public WorkItemHandover? GetHandover(ProjectDescriptor project, string kind, string id, string? workingDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        return kind switch
        {
            WorkItemKinds.Task => GetTask(project, id) is { } task ? new(WorkItemPrompts.SessionTitle(task.Title), _ => WorkItemPrompts.ForTask(task)) : null,
            WorkItemKinds.Plan => GetPlan(project, id, workingDirectory) is { } plan
                ? new(WorkItemPrompts.SessionTitle(plan.Title), folder => WorkItemPrompts.ForPlan(plan, project.ProjectPath, folder, GetPlansFolder(project)))
                : null,
            _ => null,
        };
    }

    /// <summary>Gets what this computer knows of an item beside its file.</summary>
    /// <param name="projectId">The project.</param>
    /// <param name="kind">One of <see cref="WorkItemKinds"/>.</param>
    /// <param name="id">The id of the item.</param>
    /// <returns>The link, or null when nothing is known.</returns>
    public WorkItemLink? GetLink(string projectId, string kind, string id) => _links.Get(projectId, kind, id);

    /// <summary>Gets every link this computer keeps.</summary>
    public IReadOnlyList<WorkItemLink> Links => _links.All();

    /// <summary>Records the session that proposed an item, which shows it as a card until the user decides.</summary>
    /// <param name="projectId">The project.</param>
    /// <param name="kind">One of <see cref="WorkItemKinds"/>.</param>
    /// <param name="id">The id of the item.</param>
    /// <param name="sessionId">The session.</param>
    public void Propose(string projectId, string kind, string id, string sessionId)
        => Propose(projectId, kind, id, sessionId, runsWith: null);

    /// <summary>
    /// Records the session that proposed an item, which shows it as a card until the user decides, and what that
    /// session runs with.
    /// </summary>
    /// <param name="projectId">The project.</param>
    /// <param name="kind">One of <see cref="WorkItemKinds"/>.</param>
    /// <param name="id">The id of the item.</param>
    /// <param name="sessionId">The session.</param>
    /// <param name="runsWith">The provider, the model and the effort of that session; null keeps what was recorded.</param>
    /// <exception cref="ArgumentException"><paramref name="sessionId"/> is blank.</exception>
    public void Propose(string projectId, string kind, string id, string sessionId, WorkItemSelection? runsWith)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        Link(projectId, kind, id, link => link with { ProposedBy = sessionId, Acknowledged = false, RunsWith = Normalize(runsWith) ?? link.RunsWith });
    }

    // A selection without a provider says nothing; blank parts are left to the provider and to the model.
    private static WorkItemSelection? Normalize(WorkItemSelection? selection)
        => selection is null || string.IsNullOrWhiteSpace(selection.ProviderKey)
            ? null
            : new(selection.ProviderKey.Trim(),
                string.IsNullOrWhiteSpace(selection.ModelId) ? null : selection.ModelId.Trim(),
                string.IsNullOrWhiteSpace(selection.ReasoningEffort) ? null : selection.ReasoningEffort.Trim().ToLowerInvariant());

    /// <summary>
    /// Records that a session starts the work of an item, whoever started it: the window, a command or another device. A
    /// task that was set aside or closed waits again, since it is being done, and the session is the one that carries the
    /// item out: from then on the item is in progress, and nothing offers to start it a second time.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <param name="kind">One of <see cref="WorkItemKinds"/>.</param>
    /// <param name="id">The id of the item.</param>
    /// <param name="sessionId">The session that carries the item out.</param>
    /// <param name="acknowledge">Whether the user has seen it start, as for <see cref="SetRunner(string, string, string, string?, bool)"/>.</param>
    /// <returns>
    /// False when the file of a task that was set aside or closed could not be written. The session is recorded all the same,
    /// since it has the item; the task still says where it was, and the caller says so.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="sessionId"/> is blank, or the item is not a task or a plan of a project.</exception>
    public bool StartWork(ProjectDescriptor project, string kind, string id, string sessionId, bool acknowledge = true)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var waits = kind != WorkItemKinds.Task || GetTask(project, id) is not { Status: not WorkTaskStatus.Pending } || SetTaskStatus(project, id, WorkTaskStatus.Pending);
        SetRunner(project.Id, kind, id, sessionId, acknowledge);
        return waits;
    }

    /// <summary>Records the session that carries an item out.</summary>
    /// <param name="projectId">The project.</param>
    /// <param name="kind">One of <see cref="WorkItemKinds"/>.</param>
    /// <param name="id">The id of the item.</param>
    /// <param name="sessionId">The session; null when no session carries it out any more.</param>
    public void SetRunner(string projectId, string kind, string id, string? sessionId)
        => SetRunner(projectId, kind, id, sessionId, acknowledge: sessionId is not null);

    /// <summary>Records the session that carries an item out, and whether that puts its card away.</summary>
    /// <param name="projectId">The project.</param>
    /// <param name="kind">One of <see cref="WorkItemKinds"/>.</param>
    /// <param name="id">The id of the item.</param>
    /// <param name="sessionId">The session; null when no session carries it out any more.</param>
    /// <param name="acknowledge">
    /// Whether the user has seen it start: true when the user started it. A session that starts a task it proposed
    /// leaves its card, which then says that the session works on it until the user puts it away.
    /// </param>
    /// <exception cref="ArgumentException">The item is not a task or a plan of a project.</exception>
    public void SetRunner(string projectId, string kind, string id, string? sessionId, bool acknowledge)
        => Link(projectId, kind, id, link => link with { Runner = sessionId, StartedAt = sessionId is null ? null : _time.GetUtcNow(), Acknowledged = acknowledge || link.Acknowledged });

    /// <summary>Records that the user put the card of an item away without deciding.</summary>
    /// <param name="projectId">The project.</param>
    /// <param name="kind">One of <see cref="WorkItemKinds"/>.</param>
    /// <param name="id">The id of the item.</param>
    public void Acknowledge(string projectId, string kind, string id) => Link(projectId, kind, id, static link => link with { Acknowledged = true });

    internal static IReadOnlyList<WorkPlan> ListPlansIn(string projectPath, string plansFolder = WorkItemFiles.PlansFolder)
    {
        var plans = new List<WorkPlan>();
        foreach (var path in Files(projectPath, WorkItemFiles.PlansDirectory(projectPath, plansFolder)))
        {
            if (WorkItemFiles.ReadHead(path, plan: true) is { } text)
            {
                plans.Add(WorkItemFiles.ParsePlan(path, text));
            }
        }

        return plans;
    }

    private void Link(string projectId, string kind, string id, Func<WorkItemLink, WorkItemLink> change)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        if (kind is not (WorkItemKinds.Task or WorkItemKinds.Plan) || !WorkItemFiles.IsValidId(id))
        {
            throw new ArgumentException("The item is not a task or a plan of a project.", nameof(id));
        }

        _links.Update(projectId, kind, id, change);
        Changed?.Invoke();
    }

    private bool Close(ProjectDescriptor project, string id, WorkItemClosing closing, WorkTaskStatus kept)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (TaskPath(project, id) is not { } path || !File.Exists(path))
        {
            return false;
        }

        if (closing != WorkItemClosing.Delete)
        {
            if (!SetTaskStatus(project, id, kept))
            {
                return false;
            }
        }
        else
        {
            if (!Delete(path))
            {
                return false;
            }

            _links.Remove(project.Id, WorkItemKinds.Task, id);
            Changed?.Invoke();
        }

        ExpireClosedTasks(project, ListTasks(project));
        return true;
    }

    /// <summary>
    /// Deletes the closed tasks of a project whose time is up: those whose closing keeps them for a number of days
    /// (<see cref="WorkItemClosing.KeepForDays"/>), closed that many days ago or more. A task that does not say when
    /// it was closed counts from the day its file was last written.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <param name="tasks">Its tasks, as <see cref="ListTasks"/> gave them.</param>
    /// <returns>The tasks that are left, in the same order.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public IReadOnlyList<WorkTask> ExpireClosedTasks(ProjectDescriptor project, IReadOnlyList<WorkTask> tasks)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(tasks);
        var settings = Settings;
        if (!settings.ClosedTasksExpire)
        {
            return tasks;
        }

        var last = Today().AddDays(-settings.ClosedTaskDays);
        List<WorkTask>? left = null;
        for (var index = 0; index < tasks.Count; index++)
        {
            var task = tasks[index];
            var closing = task.Status switch
            {
                WorkTaskStatus.Done => settings.CompletedTasks,
                WorkTaskStatus.Dismissed => settings.DismissedTasks,
                _ => WorkItemClosing.Keep,
            };
            if (closing == WorkItemClosing.KeepForDays && ClosedOn(task) is { } closed && closed <= last && Delete(task.Path))
            {
                left ??= [.. tasks.Take(index)];
                _links.Remove(project.Id, WorkItemKinds.Task, task.Id);
                continue;
            }

            left?.Add(task);
        }

        if (left is null)
        {
            return tasks;
        }

        Changed?.Invoke();
        return left;
    }

    private DateOnly Today() => DateOnly.FromDateTime(_time.GetLocalNow().DateTime);

    // The day a task was closed: its file says it, or else the day the file was last written, as closing it rewrote it.
    private static DateOnly? ClosedOn(WorkTask task)
    {
        if (task.Closed is { } day && DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return parsed;
        }

        try
        {
            return File.Exists(task.Path) ? DateOnly.FromDateTime(File.GetLastWriteTime(task.Path)) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The file of a task, as its folder names it when it is there.
    private static string? TaskPath(ProjectDescriptor project, string id)
        => WorkItemFiles.IsValidId(id) && WorkItemFiles.TasksDirectory(project.ProjectPath) is var directory
           && (ItemFile(directory, id) ?? Path.Combine(directory, id + ".md")) is var path
           && !WorkItemFiles.IsLinked(project.ProjectPath, path)
            ? path
            : null;

    private void Deleted(ProjectDescriptor project, string checkoutRoot, string plansFolder, string path)
    {
        if (!string.IsNullOrWhiteSpace(checkoutRoot))
        {
            PlanDeleted?.Invoke(project, checkoutRoot, $"{plansFolder}/{Path.GetFileName(path)}");
        }
    }

    // The file of an item as its folder names it; null when the folder has none. On a volume that does not tell case apart,
    // `FIX` reads the file `fix.md`: the item is `fix`, the id its list gives and the one its session is recorded under.
    private static string? ItemFile(string directory, string id)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return null;
            }

            // The pattern is the name itself: an id has no wildcard. The file of that very name first, where the folder has two.
            var name = id + ".md";
            return Directory.EnumerateFiles(directory, name)
                .Where(found => string.Equals(Path.GetFileName(found), name, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(found => string.Equals(Path.GetFileName(found), name, StringComparison.Ordinal))
                .FirstOrDefault();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private (string Path, string Root, string PlansFolder)? PlanLocation(ProjectDescriptor project, string id, string? workingDirectory)
    {
        if (!WorkItemFiles.IsValidId(id))
        {
            return null;
        }

        var plansFolder = GetPlansFolder(project);

        // The folder a session works in, unless it is the folder of the project itself: `/work/Repo` is a worktree of
        // `/work/repo` on Linux, and the same folder on Windows, as for the other checkouts of the catalog.
        if (!string.IsNullOrWhiteSpace(workingDirectory) && !CheckoutPaths.Same(workingDirectory, project.ProjectPath)
            && ItemFile(WorkItemFiles.PlansDirectory(workingDirectory, plansFolder), id) is { } local)
        {
            return WorkItemFiles.IsLinked(workingDirectory, local) ? null : (local, workingDirectory, plansFolder);
        }

        return ItemFile(WorkItemFiles.PlansDirectory(project.ProjectPath, plansFolder), id) is { } path
            && !WorkItemFiles.IsLinked(project.ProjectPath, path)
            ? (path, project.ProjectPath, plansFolder)
            : null;
    }

    // The newest first: the names start with the day.
    private static IEnumerable<string> Files(string projectPath, string directory)
    {
        string[] files;
        try
        {
            if (!Directory.Exists(directory))
            {
                return [];
            }

            files = Directory.GetFiles(directory, "*.md", SearchOption.TopDirectoryOnly);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        return files.Where(path => WorkItemFiles.IsValidId(Path.GetFileNameWithoutExtension(path)) && !WorkItemFiles.IsLinked(projectPath, path))
            .OrderByDescending(static path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
            .Take(MaximumItems);
    }

    private static bool Rewrite(string path, Func<string, string> change)
    {
        try
        {
            byte[] bytes;
            using (var stream = SharedTextFile.OpenRead(path))
            {
                if (stream is null) return false;
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                bytes = copy.ToArray();
            }

            var bom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
            var text = Encoding.UTF8.GetString(bom ? bytes.AsSpan(3) : bytes);
            var next = change(text);
            if (!string.Equals(next, text, StringComparison.Ordinal))
            {
                // Replaced, never rewritten in place: a reader of the items finds the file whole.
                SharedTextFile.WriteAllText(path, next, new UTF8Encoding(bom));
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool Delete(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? OneLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var line = value.ReplaceLineEndings(" ").Trim();
        return line.Length == 0 ? null : line;
    }
}
