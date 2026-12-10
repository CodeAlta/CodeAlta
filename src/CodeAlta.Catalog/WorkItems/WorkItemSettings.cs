namespace CodeAlta.Catalog.WorkItems;

/// <summary>What becomes of the file of a task or a plan that is closed.</summary>
public enum WorkItemClosing
{
    /// <summary>The file is deleted.</summary>
    Delete,

    /// <summary>The file is kept, with the status it ended with.</summary>
    Keep,

    /// <summary>
    /// The file is kept, with the status it ended with, then deleted once the task has been closed for
    /// <see cref="WorkItemSettings.ClosedTaskDays"/> days. For tasks only: a plan reads it as <see cref="Keep"/>.
    /// </summary>
    KeepForDays,
}

/// <summary>Where the work of a task or a plan is started.</summary>
public enum WorkItemStart
{
    /// <summary>A new session in a new git worktree.</summary>
    Worktree,

    /// <summary>A new session in the folder of the project.</summary>
    Session,

    /// <summary>The session that shows the item, after its current work.</summary>
    Here,
}

/// <summary>
/// The user's choices for tasks and plans: the <c>[work_items]</c> table of the user's configuration file.
/// </summary>
/// <param name="Propose">Whether agents may propose follow-up tasks.</param>
/// <param name="Notify">Whether a session shows what it proposed as cards.</param>
/// <param name="CompletedTasks">What becomes of a completed task.</param>
/// <param name="DismissedTasks">What becomes of a dismissed task.</param>
/// <param name="CompletedPlans">What becomes of a plan once it is done.</param>
/// <param name="Start">The way of starting that the cards put first.</param>
public sealed record WorkItemSettings(bool Propose, bool Notify, WorkItemClosing CompletedTasks, WorkItemClosing DismissedTasks, WorkItemClosing CompletedPlans, WorkItemStart Start)
{
    /// <summary>The name of <see cref="WorkItemClosing.Delete"/> in the configuration file.</summary>
    public const string DeleteName = "delete";

    /// <summary>The name of <see cref="WorkItemClosing.Keep"/> in the configuration file.</summary>
    public const string KeepName = "keep";

    /// <summary>The name of <see cref="WorkItemClosing.KeepForDays"/> in the configuration file.</summary>
    public const string KeepForDaysName = "keep_for_days";

    /// <summary>The days a closed task is kept when its closing is <see cref="WorkItemClosing.KeepForDays"/>, unless the user chose others.</summary>
    public const int DefaultClosedTaskDays = 14;

    /// <summary>The fewest days a closed task can be kept for.</summary>
    public const int MinimumClosedTaskDays = 1;

    /// <summary>The most days a closed task can be kept for.</summary>
    public const int MaximumClosedTaskDays = 365;

    /// <summary>The name of <see cref="WorkItemStart.Worktree"/> in the configuration file.</summary>
    public const string WorktreeName = "worktree";

    /// <summary>The name of <see cref="WorkItemStart.Session"/> in the configuration file.</summary>
    public const string SessionName = "session";

    /// <summary>The name of <see cref="WorkItemStart.Here"/> in the configuration file.</summary>
    public const string HereName = "here";

    /// <summary>
    /// The choices of a configuration file that says nothing: a closed task is deleted, and a plan that is done is
    /// kept, as plans always were.
    /// </summary>
    public static WorkItemSettings Default { get; } = new(true, true, WorkItemClosing.Delete, WorkItemClosing.Delete, WorkItemClosing.Keep, WorkItemStart.Worktree);

    /// <summary>
    /// Gets the days a task closed with <see cref="WorkItemClosing.KeepForDays"/> is kept, between
    /// <see cref="MinimumClosedTaskDays"/> and <see cref="MaximumClosedTaskDays"/>.
    /// </summary>
    public int ClosedTaskDays { get; init; } = DefaultClosedTaskDays;

    /// <summary>
    /// Gets the default folder of plan files, relative to each project root (<see cref="WorkItemFiles.PlansFolder"/> when absent).
    /// </summary>
    public string PlansFolder { get; init; } = WorkItemFiles.PlansFolder;

    /// <summary>Gets whether a closed task can expire: its completion or its dismissal keeps it for a number of days.</summary>
    public bool ClosedTasksExpire => CompletedTasks == WorkItemClosing.KeepForDays || DismissedTasks == WorkItemClosing.KeepForDays;

    /// <summary>Reads the choices from a configuration document; what is absent or not known reads as the default.</summary>
    /// <param name="document">The <c>[work_items]</c> table, or null when the file has none.</param>
    /// <returns>The choices.</returns>
    public static WorkItemSettings Read(CodeAltaWorkItemSettingsDocument? document)
        => document is null ? Default : new(
            document.Propose ?? Default.Propose,
            document.Notify ?? Default.Notify,
            ParseClosing(document.CompletedTasks) ?? Default.CompletedTasks,
            ParseClosing(document.DismissedTasks) ?? Default.DismissedTasks,
            ParsePlanClosing(document.CompletedPlans) ?? Default.CompletedPlans,
            ParseStart(document.Start) ?? Default.Start)
        {
            ClosedTaskDays = document.ClosedTaskDays is >= MinimumClosedTaskDays and <= MaximumClosedTaskDays and var days ? days : DefaultClosedTaskDays,
            PlansFolder = WorkItemFiles.NormalizePlansFolderOrDefault(document.PlansFolder),
        };

    /// <summary>Gets the name of a closing in the configuration file.</summary>
    /// <param name="closing">The closing.</param>
    /// <returns><c>delete</c>, <c>keep</c> or <c>keep_for_days</c>.</returns>
    public static string NameOf(WorkItemClosing closing)
        => closing switch
        {
            WorkItemClosing.Keep => KeepName,
            WorkItemClosing.KeepForDays => KeepForDaysName,
            _ => DeleteName,
        };

    /// <summary>Gets the name of a way of starting in the configuration file.</summary>
    /// <param name="start">The way of starting.</param>
    /// <returns><c>worktree</c>, <c>session</c> or <c>here</c>.</returns>
    public static string NameOf(WorkItemStart start)
        => start switch
        {
            WorkItemStart.Session => SessionName,
            WorkItemStart.Here => HereName,
            _ => WorktreeName,
        };

    /// <summary>Reads a closing by its name.</summary>
    /// <param name="name">The name as written.</param>
    /// <returns>The closing, or null when the name is not one.</returns>
    public static WorkItemClosing? ParseClosing(string? name)
        => name?.Trim().ToLowerInvariant() switch
        {
            DeleteName => WorkItemClosing.Delete,
            KeepName => WorkItemClosing.Keep,
            KeepForDaysName => WorkItemClosing.KeepForDays,
            _ => null,
        };

    /// <summary>Reads the closing of a plan by its name: a plan is deleted or kept, never kept for a number of days.</summary>
    /// <param name="name">The name as written.</param>
    /// <returns>The closing, or null when the name is not one a plan has.</returns>
    public static WorkItemClosing? ParsePlanClosing(string? name)
        => ParseClosing(name) is { } closing and not WorkItemClosing.KeepForDays ? closing : null;

    /// <summary>Reads a way of starting by its name.</summary>
    /// <param name="name">The name as written.</param>
    /// <returns>The way of starting, or null when the name is not one.</returns>
    public static WorkItemStart? ParseStart(string? name)
        => name?.Trim().ToLowerInvariant() switch
        {
            WorktreeName => WorkItemStart.Worktree,
            SessionName => WorkItemStart.Session,
            HereName => WorkItemStart.Here,
            _ => null,
        };
}
