namespace CodeAlta.LiveTool;

/// <summary>
/// The automations of a host that has some: in the desktop app, the prompts that start a session by themselves, on
/// a schedule or when the user asks. A host without automations registers no such service, and
/// <c>alta automation</c> is then not part of its commands.
/// </summary>
public interface IAltaAutomations
{
    /// <summary>Whether the trigger can give a script a structured event.</summary>
    bool CanSupplyScriptEventObject(string trigger) => false;

    /// <summary>Lists the automations, by name.</summary>
    /// <returns>The automations as their configuration files define them now.</returns>
    IReadOnlyList<AltaAutomation> List();

    /// <summary>Lists the runs of an automation, or of all, newest first.</summary>
    /// <param name="id">The identifier of the automation; null for the runs of all.</param>
    /// <param name="limit">The most runs to return.</param>
    /// <returns>The runs this instance of the application remembers.</returns>
    IReadOnlyList<AltaAutomationRun> ListRuns(string? id, int limit);

    /// <summary>Finds the run that started a session.</summary>
    /// <param name="sessionId">The identifier of the session.</param>
    /// <returns>The run, or null when the session was not started by an automation.</returns>
    AltaAutomationRun? FindRunOfSession(string sessionId);

    /// <summary>Runs an automation now, whatever its triggers.</summary>
    /// <param name="id">The identifier of the automation.</param>
    /// <param name="cancellationToken">Cancels before the session is created.</param>
    /// <returns>The run once its session exists or it failed to start; null when there is no such automation.</returns>
    Task<AltaAutomationRun?> RunAsync(string id, CancellationToken cancellationToken);

    /// <summary>Writes a new automation in the configuration of the user, or of the project it runs in.</summary>
    /// <param name="request">The automation.</param>
    /// <param name="cancellationToken">Cancels before the file is written.</param>
    /// <returns>
    /// The identifier of the automation with the status <c>ok</c>, or why it was refused: <c>refused</c>, or
    /// <c>denied</c> for a command trigger in a host that has the user review the commands of its sessions.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
    Task<AltaAutomationChange> CreateAsync(AltaAutomationRequest request, CancellationToken cancellationToken);

    /// <summary>Enables or disables the triggers of an automation.</summary>
    /// <param name="id">The identifier of the automation.</param>
    /// <param name="enabled">Whether its triggers start it.</param>
    /// <param name="cancellationToken">Cancels before the file is written.</param>
    /// <returns>
    /// The status <c>ok</c>, <c>not_found</c>, <c>refused</c> with the reason, or <c>denied</c> when enabling it
    /// would start a command in a host that has the user review the commands of its sessions.
    /// </returns>
    Task<AltaAutomationChange> SetEnabledAsync(string id, bool enabled, CancellationToken cancellationToken);

    /// <summary>Removes an automation from its configuration file. Its runs and their sessions stay.</summary>
    /// <param name="id">The identifier of the automation.</param>
    /// <param name="cancellationToken">Cancels before the file is written.</param>
    /// <returns>The status <c>ok</c>, <c>not_found</c>, or <c>refused</c> with the reason.</returns>
    Task<AltaAutomationChange> DeleteAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// A person takes a run in progress of an automation with autonomy over: what it asks waits for them as long as they
    /// take, and no timeout stops it any more. A run on another machine is taken over through its server.
    /// </summary>
    /// <param name="runId">The identifier of the run.</param>
    /// <param name="cancellationToken">Cancels before the request is passed on.</param>
    /// <returns>
    /// The status <c>ok</c>, with the session of the run as <see cref="AltaAutomationChange.Id"/> when this host has it;
    /// <c>not_found</c>; or <c>refused</c> with the reason.
    /// </returns>
    Task<AltaAutomationChange> TakeOverAsync(string runId, CancellationToken cancellationToken)
        => Task.FromResult(new AltaAutomationChange("refused", null, "This host takes no run over."));

    /// <summary>
    /// A person takes a run over on a machine of a server by the ids its server gave them, for a run of an automation they
    /// answer the approvals of without holding it here (a team's): the request is signed by this computer, and the server
    /// and the machine check that its person may.
    /// </summary>
    /// <param name="runId">The run.</param>
    /// <param name="machineId">The machine that runs it.</param>
    /// <param name="automationId">The automation.</param>
    /// <param name="cancellationToken">Cancels before the request is passed on.</param>
    /// <returns>The status <c>ok</c>, or <c>refused</c> with the reason.</returns>
    Task<AltaAutomationChange> TakeOverAsync(string runId, string machineId, string automationId, CancellationToken cancellationToken)
        => Task.FromResult(new AltaAutomationChange("refused", null, "This host takes no run of another machine over."));

    /// <summary>
    /// Lists the runs that wait for this person: those of this computer, and those of the machines of the servers that told
    /// them a run of an automation they answer the approvals of waits.
    /// </summary>
    /// <param name="cancellationToken">Cancels the reads of the servers.</param>
    /// <returns>The runs, the newest first.</returns>
    Task<IReadOnlyList<AltaWaitingRun>> ListWaitingAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<AltaWaitingRun>>([]);

    /// <summary>Ends a run that holds an issue of an <c>issue@ready</c> trigger, once: its work is done or it failed.</summary>
    /// <param name="runId">The run.</param>
    /// <param name="succeeded">Whether its work is done.</param>
    /// <param name="cancellationToken">Cancels the call; what was sent to GitHub, GitLab or Azure DevOps is finished all the same.</param>
    /// <returns><c>ok</c>; <c>failed</c> with what was left on the issue; <c>refused</c> for a run that holds none; <c>not_found</c>.</returns>
    Task<AltaAutomationChange> FinishWorkAsync(string runId, bool succeeded, CancellationToken cancellationToken)
        => Task.FromResult(new AltaAutomationChange("refused", null, "This host takes no issues as work."));
}

/// <summary>A run that waits for the person: an approval of a call it may not make by itself.</summary>
/// <param name="RunId">The run.</param>
/// <param name="AutomationId">Its automation.</param>
/// <param name="Name">The name of the automation, when known.</param>
/// <param name="MachineId">The machine that runs it; null for this computer.</param>
/// <param name="Machine">The name of that machine.</param>
/// <param name="SessionId">Its session, when known here.</param>
/// <param name="Since">When it started waiting, or started.</param>
public sealed record AltaWaitingRun(string RunId, string AutomationId, string? Name, string? MachineId, string? Machine, string? SessionId, DateTimeOffset Since);

/// <summary>An automation.</summary>
/// <param name="Id">Its identifier, a GUID.</param>
/// <param name="Name">Its name, which also names the sessions it starts.</param>
/// <param name="Enabled">Whether its triggers start it.</param>
/// <param name="Prompt">What it sends to the session it starts.</param>
/// <param name="ProjectId">The project it runs in; null when it runs as a chat.</param>
/// <param name="ProjectPath">The folder of that project.</param>
/// <param name="File">The configuration file that defines it.</param>
/// <param name="Model">The model it asks for, written <c>provider[:model][@effort]</c>; null for the default one.</param>
/// <param name="Agent">The agent prompt it asks for; null for the default one.</param>
/// <param name="Triggers">
/// Its triggers, such as <c>daily@09:00</c>, <c>hourly@15</c>, <c>weekly@mon,thu@08:30</c>, <c>cron@0 9 * * 1-5</c>,
/// <c>issue@opened</c>, <c>issue@labeled:bug</c>, <c>pull_request@updated</c> or <c>pull_request@labeled:review</c>,
/// the repository ones with <c>+anyone</c> when they run for every author, or <c>command@&lt;command line&gt;</c> for a
/// command it keeps running. None: it is run by hand.
/// </param>
/// <param name="Problem">Why it cannot run as defined; null when it can.</param>
/// <param name="NextRunAt">When a schedule of it is next due; null without one, when disabled or while the automations are paused.</param>
/// <param name="Running">Whether a run of it is in progress.</param>
/// <param name="Allowed">
/// Whether its triggers may start it. An automation kept with a project comes with its repository: its triggers
/// start it once the user allowed it in the application, as it is now. Running it when asked needs no allowance.
/// </param>
public sealed record AltaAutomation(string Id, string Name, bool Enabled, string Prompt, string? ProjectId, string? ProjectPath, string File,
    string? Model, string? Agent, IReadOnlyList<string> Triggers, string? Problem, DateTimeOffset? NextRunAt, bool Running, bool Allowed = true)
{
    /// <summary>
    /// Gets the tier of models its sessions run on in place of a model: <c>complex</c>, <c>standard</c>, <c>quick</c>,
    /// <c>adaptive</c> or <c>adaptive:&lt;level&gt;</c>; null when it runs on <see cref="Model"/>.
    /// </summary>
    public string? Tier { get; init; }

    /// <summary>The space the automation runs in; null to use its project’s single space or the default space.</summary>
    public string? Space { get; init; }

    /// <summary>Gets the script of the library it runs in place of a prompt; null when it sends its prompt.</summary>
    public string? Script { get; init; }

    /// <summary>Gets what its runs do without a person; null when they run as any session of their permission mode.</summary>
    public AltaAutomationAutonomy? Autonomy { get; init; }
}

/// <summary>
/// What the runs of an automation do without a person: they read, call the tools it lists within a rate, and wait for
/// a person for anything else, enforced on the machine that runs them.
/// </summary>
/// <param name="AllowedTools">The tools of other sources its runs call by themselves; empty for read only.</param>
/// <param name="MaxCallsPerHour">The most calls of those tools in an hour; null for no limit.</param>
/// <param name="ApprovalTimeout">The minutes an approval waits before <paramref name="OnTimeout"/>; null to wait as long as it takes.</param>
/// <param name="OnTimeout"><c>stop</c> to stop the run, or <c>wait</c> to keep waiting.</param>
/// <param name="Approvers">Who answers its approvals: <c>owner</c>.</param>
public sealed record AltaAutomationAutonomy(IReadOnlyList<string> AllowedTools, int? MaxCallsPerHour, int? ApprovalTimeout, string OnTimeout, string Approvers);

/// <summary>One time an automation was started.</summary>
/// <param name="Id">The identifier of the run.</param>
/// <param name="AutomationId">The automation.</param>
/// <param name="Name">The name of the automation when it ran.</param>
/// <param name="SessionId">The session the run started; null when it could not start one.</param>
/// <param name="ProjectId">The project of that session; null for a chat.</param>
/// <param name="StartedAt">When the run started.</param>
/// <param name="EndedAt">When it ended; null while it runs.</param>
/// <param name="Trigger">What started it: <c>manual</c>, or the kind of the trigger.</param>
/// <param name="Detail">What the trigger was about, such as the issue that was opened, or the last line its command wrote.</param>
/// <param name="Status"><c>running</c>, <c>waiting</c> (for the approval of a person), <c>completed</c>, <c>failed</c>, <c>cancelled</c>, <c>interrupted</c> or <c>skipped</c>.</param>
/// <param name="Message">Why the run failed or was skipped.</param>
public sealed record AltaAutomationRun(string Id, string AutomationId, string? Name, string? SessionId, string? ProjectId, DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt, string Trigger, string? Detail, string Status, string? Message)
{
    /// <summary>Gets the machine the run worked on, for a run of an automation placed on a machine or a pool; null for one of this computer.</summary>
    public string? MachineId { get; init; }
}

/// <summary>A new automation.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Prompt">What it sends to the session it starts; empty for one that runs a script.</param>
public sealed record AltaAutomationRequest(string Name, string Prompt)
{
    /// <summary>Gets the script of the library it runs in place of a prompt; null when it sends its prompt.</summary>
    public string? Script { get; init; }

    /// <summary>Gets the arguments of its script, a JSON object; null for none.</summary>
    public string? ScriptArguments { get; init; }

    /// <summary>Gets <c>direct</c> to run its script without a model, with no session; null for a session a model runs it in.</summary>
    public string? ScriptMode { get; init; }

    /// <summary>Gets, for a script without a model, <c>read</c> (null) or <c>write</c> to let it edit files and run commands.</summary>
    public string? ScriptAccess { get; init; }

    /// <summary>Gets the sandbox it runs in: a profile, <c>off</c>, or null for what the settings give.</summary>
    public string? Sandbox { get; init; }

    /// <summary>Gets the project it runs in; null to run as a chat.</summary>
    public string? ProjectId { get; init; }

    /// <summary>Gets whether it is written in the configuration of its project rather than of the user.</summary>
    public bool StoreInProject { get; init; }

    /// <summary>Gets the model it asks for, written <c>provider[:model][@effort]</c>.</summary>
    public string? Model { get; init; }

    /// <summary>
    /// Gets the tier of models its sessions run on in place of <see cref="Model"/>: <c>complex</c>, <c>standard</c>, <c>quick</c>,
    /// <c>adaptive</c> or <c>adaptive:&lt;level&gt;</c>; null for a model.
    /// </summary>
    public string? Tier { get; init; }

    /// <summary>The space the automation runs in; null to use its project’s single space or the default space.</summary>
    public string? Space { get; init; }

    /// <summary>Gets the agent prompt it asks for.</summary>
    public string? Agent { get; init; }

    /// <summary>Gets whether its triggers start it.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// Gets whether what was missed while the application was not running is run when it starts: once for a
    /// schedule, and for each issue or pull request of an event trigger.
    /// </summary>
    public bool CatchUp { get; init; }

    /// <summary>Gets which of its runs tell the user with a notification when they end: <c>always</c>, <c>failures</c>, or null for none.</summary>
    public string? Notify { get; init; }

    /// <summary>Gets the label for sessions the sessions of its runs get: the id or the name of a label; null for one of its name.</summary>
    public string? Label { get; init; }

    /// <summary>Gets its triggers, written as <see cref="AltaAutomation.Triggers"/> shows them.</summary>
    public IReadOnlyList<string> Triggers { get; init; } = [];
}

/// <summary>What a change to the automations gave.</summary>
/// <param name="Status"><c>ok</c>, <c>not_found</c>, <c>refused</c>, or <c>denied</c>.</param>
/// <param name="Id">The automation that was written.</param>
/// <param name="Message">Why the change was refused.</param>
public sealed record AltaAutomationChange(string Status, string? Id = null, string? Message = null);
