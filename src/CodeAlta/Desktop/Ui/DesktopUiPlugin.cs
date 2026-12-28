using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodeAlta.Agent;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;
using XenoAtom.CommandLine;
using Command = XenoAtom.CommandLine.Command;

namespace CodeAlta.Desktop.Ui;

/// <summary>A session currently blocking person-only Desktop actions because it is actively driving UI tools.</summary>
internal sealed record DesktopUiBlockingSession(string SessionId, string? Title);

/// <summary>
/// The sessions that turned the UI tools on, and where each of them works.
/// </summary>
/// <remarks>
/// A session has the tools from the moment it asks for them until it gives them back or the application exits:
/// like the MCP servers a session activates, this is not kept from one run of the application to the next.
/// </remarks>
internal sealed class DesktopUiSessions
{
    private readonly Lock _gate = new();
    private readonly HashSet<string> _active = new(StringComparer.Ordinal);
    private readonly HashSet<string> _revoked = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _inFlightBySession = new(StringComparer.Ordinal);
    private int _anonymousInFlight;
    private Func<string, CancellationToken, ValueTask<string?>>? _workFolder;

    /// <summary>
    /// Gets or sets how the folder a session works in is found: its git worktree, or the folder of its project.
    /// Null until the host that knows the sessions exists.
    /// </summary>
    internal Func<string, CancellationToken, ValueTask<string?>>? WorkFolder
    {
        get => Volatile.Read(ref _workFolder);
        set => Volatile.Write(ref _workFolder, value);
    }

    private Func<string, bool>? _reviewed;

    /// <summary>
    /// Gets or sets what says whether the user reviews the commands of a session. Null until the host that knows
    /// the sessions exists: no session is reviewed.
    /// </summary>
    internal Func<string, bool>? Reviewed
    {
        get => Volatile.Read(ref _reviewed);
        set => Volatile.Write(ref _reviewed, value);
    }

    /// <summary>
    /// Whether the user reviews the commands of a session. Such a session does not drive the window: it could
    /// answer the review itself, there or on the card of another session.
    /// </summary>
    internal bool IsReviewed(string? sessionId) => !string.IsNullOrWhiteSpace(sessionId) && Reviewed?.Invoke(sessionId) == true;

    private Func<string, CancellationToken, ValueTask<bool>>? _shellTurnedOff;

    /// <summary>
    /// Gets or sets what says whether the <c>shell_command</c> tool of a session is turned off. Null until the host
    /// that knows the sessions exists: no session is without it.
    /// </summary>
    internal Func<string, CancellationToken, ValueTask<bool>>? ShellTurnedOff
    {
        get => Volatile.Read(ref _shellTurnedOff);
        set => Volatile.Write(ref _shellTurnedOff, value);
    }

    private Func<string, CancellationToken, ValueTask<bool>>? _sandboxed;

    /// <summary>
    /// Gets or sets what says whether a session is sandboxed. Null until the host that knows the sessions exists: no
    /// session is sandboxed.
    /// </summary>
    internal Func<string, CancellationToken, ValueTask<bool>>? Sandboxed
    {
        get => Volatile.Read(ref _sandboxed);
        set => Volatile.Write(ref _sandboxed, value);
    }

    private Func<string, CancellationToken, ValueTask<bool>>? _confidentialOrTainted;

    /// <summary>
    /// Gets or sets what says whether a session is confidential or tainted by untrusted external context.
    /// Such sessions are refused Desktop UI automation so they cannot operate person-only controls.
    /// </summary>
    internal Func<string, CancellationToken, ValueTask<bool>>? ConfidentialOrTainted
    {
        get => Volatile.Read(ref _confidentialOrTainted);
        set => Volatile.Write(ref _confidentialOrTainted, value);
    }

    private Func<string, (bool Running, string? Title)>? _sessionRunning;

    /// <summary>
    /// Gets or sets what reports whether a session is actively executing right now and its current title.
    /// Null until the host that knows the sessions exists; when null, any session with UI tools activated is
    /// conservatively treated as running.
    /// </summary>
    internal Func<string, (bool Running, string? Title)>? SessionRunning
    {
        get => Volatile.Read(ref _sessionRunning);
        set => Volatile.Write(ref _sessionRunning, value);
    }

    /// <summary>Whether any Desktop UI tool call is currently executing in flight.</summary>
    internal bool HasInFlightToolCall
    {
        get { lock (_gate) return _anonymousInFlight > 0 || _inFlightBySession.Count > 0; }
    }

    /// <summary>
    /// Whether any agent session is currently actively driving Desktop UI automation (either holding UI tools while
    /// actively running, or currently executing a UI tool call).
    /// </summary>
    internal bool HasActiveUiSession => GetBlockingSessions().Count > 0;

    /// <summary>
    /// Returns the sessions that are currently actively driving Desktop UI automation. Idle sessions that activated
    /// UI tools in an earlier turn keep their tools for later turns without blocking person-only actions.
    /// </summary>
    internal IReadOnlyList<DesktopUiBlockingSession> GetBlockingSessions()
    {
        string[] activeIds;
        string[] inFlightIds;
        bool hasAnonymousInFlight;
        lock (_gate)
        {
            activeIds = _active.Count > 0 ? [.. _active] : [];
            inFlightIds = _inFlightBySession.Count > 0 ? [.. _inFlightBySession.Keys] : [];
            hasAnonymousInFlight = _anonymousInFlight > 0;
        }

        if (activeIds.Length == 0 && inFlightIds.Length == 0 && !hasAnonymousInFlight) return [];

        var sessionRunning = SessionRunning;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<DesktopUiBlockingSession>();

        foreach (var sessionId in inFlightIds)
        {
            if (!seen.Add(sessionId)) continue;
            var title = sessionRunning is not null ? sessionRunning(sessionId).Title : null;
            result.Add(new DesktopUiBlockingSession(sessionId, title));
        }

        foreach (var sessionId in activeIds)
        {
            if (seen.Contains(sessionId)) continue;
            if (sessionRunning is null)
            {
                seen.Add(sessionId);
                result.Add(new DesktopUiBlockingSession(sessionId, null));
            }
            else
            {
                var (running, title) = sessionRunning(sessionId);
                if (running)
                {
                    seen.Add(sessionId);
                    result.Add(new DesktopUiBlockingSession(sessionId, title));
                }
            }
        }

        if (hasAnonymousInFlight && result.Count == 0)
        {
            result.Add(new DesktopUiBlockingSession(string.Empty, null));
        }

        return result;
    }

    /// <summary>
    /// Why a session does not drive the window, or null when it does. A session whose commands the user reviews
    /// could answer the review itself; a session without the shell could open a terminal there, or turn the shell
    /// back on in the settings; a sandboxed session could do there what its sandbox keeps from it; a confidential
    /// or tainted session could operate person-only memory or approval controls.
    /// </summary>
    /// <param name="sessionId">The session; null for a caller that is none.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    internal async ValueTask<string?> RefusalAsync(string? sessionId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        if (IsReviewed(sessionId)) return DesktopUiPlugin.ReviewedRefusal;
        if (ShellTurnedOff is { } shellTurnedOff && await shellTurnedOff(sessionId, cancellationToken).ConfigureAwait(false)) return DesktopUiPlugin.ShellTurnedOffRefusal;
        if (Sandboxed is { } sandboxed && await sandboxed(sessionId, cancellationToken).ConfigureAwait(false)) return DesktopUiPlugin.SandboxedRefusal;
        return ConfidentialOrTainted is { } restricted && await restricted(sessionId, cancellationToken).ConfigureAwait(false)
            ? DesktopUiPlugin.ConfidentialOrTaintedRefusal
            : null;
    }

    private Action<string>? _activated;

    /// <summary>
    /// Gets or sets what is told when a session turns the UI tools on: the browser plugin takes back its tools, which
    /// have the same names. Null while no other set of these names exists.
    /// </summary>
    internal Action<string>? Activated
    {
        get => Volatile.Read(ref _activated);
        set => Volatile.Write(ref _activated, value);
    }

    /// <summary>Whether a session has the tools.</summary>
    internal bool IsActive(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return false;
        lock (_gate) return _active.Contains(sessionId);
    }

    /// <summary>Whether a session's UI tools were explicitly deactivated or released and must refuse calls in the running turn.</summary>
    internal bool IsRevoked(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return false;
        lock (_gate) return _revoked.Contains(sessionId);
    }

    /// <summary>Gives a session the tools, or takes them back.</summary>
    /// <returns>Whether this changed anything.</returns>
    internal bool Set(string sessionId, bool active)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        lock (_gate)
        {
            if (active)
            {
                _revoked.Remove(sessionId);
                return _active.Add(sessionId);
            }

            var removed = _active.Remove(sessionId);
            if (removed) _revoked.Add(sessionId);
            return removed;
        }
    }

    /// <summary>
    /// Atomically releases Desktop UI tools from all sessions unless a UI tool call is currently executing in flight,
    /// so an agent running <c>click</c> or <c>evaluate_script</c> cannot release its own UI tools during the call.
    /// </summary>
    /// <param name="releasedCount">The number of sessions whose UI tools were released when this returns <see langword="true"/>.</param>
    /// <returns><see langword="true"/> if released; <see langword="false"/> if refused because a UI tool call is in flight.</returns>
    internal bool TryReleaseAll(out int releasedCount)
    {
        lock (_gate)
        {
            if (_anonymousInFlight > 0 || _inFlightBySession.Count > 0)
            {
                releasedCount = 0;
                return false;
            }

            releasedCount = _active.Count;
            foreach (var sessionId in _active) _revoked.Add(sessionId);
            _active.Clear();
            return true;
        }
    }

    /// <summary>Removes all tracking state for a deleted session.</summary>
    internal void Forget(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        lock (_gate)
        {
            _active.Remove(sessionId);
            _revoked.Remove(sessionId);
        }
    }

    /// <summary>Marks an in-flight Desktop UI tool invocation so person-only actions stay blocked until it completes.</summary>
    internal ToolCallScope BeginToolCall(string? sessionId)
    {
        var key = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;
        lock (_gate)
        {
            if (key is null)
            {
                _anonymousInFlight++;
            }
            else
            {
                _inFlightBySession.TryGetValue(key, out var count);
                _inFlightBySession[key] = count + 1;
            }
        }

        return new ToolCallScope(this, key);
    }

    private void EndToolCall(string? key)
    {
        lock (_gate)
        {
            if (key is null)
            {
                if (_anonymousInFlight > 0) _anonymousInFlight--;
            }
            else if (_inFlightBySession.TryGetValue(key, out var count))
            {
                if (count <= 1) _inFlightBySession.Remove(key);
                else _inFlightBySession[key] = count - 1;
            }
        }
    }

    internal struct ToolCallScope(DesktopUiSessions owner, string? key) : IDisposable
    {
        private DesktopUiSessions? _owner = owner;

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.EndToolCall(key);
        }
    }

    /// <summary>
    /// Where a session may have a tool save a file: the folder it works in, which a relative path starts from,
    /// and the folder of the tools.
    /// </summary>
    /// <param name="ui">The tools.</param>
    /// <param name="sessionId">The session; null for a caller that is none.</param>
    /// <param name="fallback">The folder to use when the one of the session is not known.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    internal async ValueTask<DesktopUiFiles> FilesAsync(IDesktopUi ui, string? sessionId, string? fallback, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ui);
        string? folder = null;
        if (!string.IsNullOrWhiteSpace(sessionId) && WorkFolder is { } resolve)
        {
            try
            {
                folder = await resolve(sessionId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The session is not known any more: it writes where every caller may.
            }
        }

        folder = string.IsNullOrWhiteSpace(folder) ? fallback : folder;
        return string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)
            ? new DesktopUiFiles(ui.FilesDirectory, [ui.FilesDirectory])
            : new DesktopUiFiles(folder, [folder, ui.FilesDirectory]);
    }
}

/// <summary>
/// The built-in plugin of the desktop application that gives a session the tools that see and drive the window
/// it runs in, when the session asks for them.
/// </summary>
/// <remarks>
/// <para>
/// The tools are real tools, not <c>alta</c> commands: their results hold images, which a command cannot
/// return. They are a few dozen, so a session does not carry them until it calls <c>alta ui activate</c>; they
/// then join the running turn and come with each later run of that session. A line of the instructions says
/// whether the session has them and how to get them.
/// </para>
/// <para>
/// A plugin reaches every session of the host the same way: a session the window sends to, and a session that
/// another one creates and drives with <c>alta session</c>.
/// </para>
/// </remarks>
[Plugin(Id, DisplayName = "UI tools", Description = "Gives a session that asks for them the tools that see and drive the CodeAlta Desktop window.")]
internal sealed class DesktopUiPlugin : PluginBase
{
    /// <summary>The id of the plugin, as in <c>[plugins.ui]</c> of the configuration.</summary>
    internal const string Id = "ui";

    /// <summary>Refusal message when a confidential or external-context-tainted session asks to drive the Desktop window.</summary>
    internal const string ConfidentialOrTaintedRefusal = "Confidential or external-context-tainted sessions cannot activate UI automation tools.";

    /// <summary>Refusal message when a session invokes a UI tool after its UI tools were deactivated or released.</summary>
    internal const string DeactivatedRefusal = "UI tools are no longer active for this session. Call `alta ui activate` if you need them again.";

    private readonly IDesktopUi _ui;
    private readonly DesktopUiSessions _sessions;

    /// <summary>Creates the plugin over the tools of a window.</summary>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    internal DesktopUiPlugin(IDesktopUi ui, DesktopUiSessions sessions)
    {
        ArgumentNullException.ThrowIfNull(ui);
        ArgumentNullException.ThrowIfNull(sessions);
        _ui = ui;
        _sessions = sessions;
    }

    /// <summary>The definition a host lists among its built-in plugins.</summary>
    internal static BuiltInPluginDefinition Definition(IDesktopUi ui, DesktopUiSessions sessions)
    {
        ArgumentNullException.ThrowIfNull(ui);
        ArgumentNullException.ThrowIfNull(sessions);
        return new BuiltInPluginDefinition
        {
            Id = Id, DisplayName = "UI tools",
            Description = "Gives a session that asks for them the tools that see and drive the CodeAlta Desktop window.",
            PluginType = typeof(DesktopUiPlugin), Factory = () => new DesktopUiPlugin(ui, sessions),
        };
    }

    /// <inheritdoc />
    public override IEnumerable<PluginAltaCommandContribution> GetAltaCommands()
    {
        yield return new PluginAltaCommandContribution
        {
            Path = "ui",
            Description = "Turn on the tools that see and drive the CodeAlta Desktop window.",
            Policy = new PluginAltaCommandPolicy { RequiresInProcessRuntime = true, IsMutating = true, SupportsCatalogOnlyContext = false },
            CreateCommandNode = CreateCommand,
        };
    }

    /// <inheritdoc />
    public override IEnumerable<PluginSystemPromptContribution> GetSystemPromptContributions()
    {
        yield return Prompt.Dynamic(
            PluginPromptChannel.Developer,
            async (context, cancellationToken) => await _sessions.RefusalAsync(context.SessionId, cancellationToken).ConfigureAwait(false) switch
            {
                ReviewedRefusal => ReviewedGuidance,
                ShellTurnedOffRefusal => ShellTurnedOffGuidance,
                SandboxedRefusal => SandboxedGuidance,
                _ => Guidance(_sessions.IsActive(context.SessionId)),
            },
            title: "UI tools",
            kind: PluginPromptPartKind.ToolGuidance,
            order: 60);
        // The same for every session, so that the prompt cache holds: what is in the windows is asked with the command.
        yield return Prompt.Static(PluginPromptChannel.Developer, WindowsGuidance, title: "Windows", kind: PluginPromptPartKind.ToolGuidance, order: 61);
        // Models write what they believe is rendered: without it, formulas come as Unicode or code and notes as text.
        yield return Prompt.Static(PluginPromptChannel.Developer, MarkdownGuidance, title: "Markdown", kind: PluginPromptPartKind.Guidance, order: 62);
    }

    /// <summary>What the instructions of a session say of the Markdown the window renders in answers, in one line.</summary>
    internal const string MarkdownGuidance = "Markdown: CodeAlta Desktop renders LaTeX, so write every formula, even a short one, in it (`$O(n \\log n)$` inline, `$$…$$` on lines of their own, " +
        "`\\ce{…}` for chemistry), never in Unicode or code; cite sources with footnotes (`[^1]`); draw flows and exchanges as `mermaid` diagrams, not ASCII art; " +
        "chart data as a Vega-Lite spec in a `vega-lite` block, its data inline or a CSV/JSON file of the project (`\"data\": {\"url\": \"out/results.csv\"}`); use alerts (`> [!WARNING]`) for what can go wrong, task lists and tables where they help.";

    /// <summary>What the instructions of a session say about the windows of CodeAlta Desktop.</summary>
    internal const string WindowsGuidance = "Windows: `alta window list --tabs` shows the windows of CodeAlta Desktop (the main one and the ones that hold tabs moved out of it), their tabs and the monitors; " +
        "`alta window tab move`, `alta window place` and `alta window set` arrange and name them when the user asks for it.";

    /// <inheritdoc />
    public override async ValueTask<PluginBeforeAgentRunResult?> OnBeforeAgentRunAsync(PluginBeforeAgentRunContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        // A session whose commands are reviewed, or that does without the shell, keeps what it asked for, for the day
        // that changes, and runs without them.
        return _sessions.IsActive(context.SessionId) && await _sessions.RefusalAsync(context.SessionId, cancellationToken).ConfigureAwait(false) is null
            ? new PluginBeforeAgentRunResult { AdditionalTools = CreateTools(_ui, _sessions, context.ProjectPath) }
            : null;
    }

    /// <summary>What the instructions of a session say when the user reviews its commands.</summary>
    internal const string ReviewedGuidance = "UI tools: unavailable. The user reviews the commands of this session, which therefore cannot drive the window of CodeAlta Desktop.";

    /// <summary>What a tool, or the command that turns the tools on, answers such a session.</summary>
    internal const string ReviewedRefusal = "The user reviews the commands of this session: it cannot see or drive the window of CodeAlta Desktop, where its requests are answered.";

    /// <summary>What the instructions of a session say when its <c>shell_command</c> is turned off.</summary>
    internal const string ShellTurnedOffGuidance = "UI tools: unavailable. `shell_command` is turned off for this session, which therefore cannot drive the window of CodeAlta Desktop.";

    /// <summary>What a tool, or the command that turns the tools on, answers a session whose <c>shell_command</c> is turned off.</summary>
    internal const string ShellTurnedOffRefusal = "`shell_command` is turned off for this session: it cannot see or drive the window of CodeAlta Desktop, where it could open a terminal or turn the shell back on.";

    /// <summary>What the instructions of a sandboxed session say.</summary>
    internal const string SandboxedGuidance = "UI tools: unavailable. This session is sandboxed, and the window of CodeAlta Desktop is outside its sandbox.";

    /// <summary>What a tool, or the command that turns the tools on, answers a sandboxed session.</summary>
    internal const string SandboxedRefusal = "This session is sandboxed: it cannot see or drive the window of CodeAlta Desktop, which is outside its sandbox.";

    /// <summary>What the instructions of a session say about the tools.</summary>
    internal static string Guidance(bool active) => active
        ? "UI tools: active. `take_snapshot`, `take_screenshot`, `click`, `fill`, `press_key`, `evaluate_script` and the other tools named as in Chrome DevTools MCP " +
          "see and drive the window of CodeAlta Desktop, the application this session runs in. A snapshot gives the uid that the tools acting on an element take."
        : "UI tools: inactive. `alta ui activate` gives this session tools that see and drive the window of CodeAlta Desktop, the application it runs in " +
          "(`take_snapshot`, `take_screenshot`, `click`, `fill`, `press_key`, `evaluate_script` and more, named as in Chrome DevTools MCP). They join the running turn.";

    /// <summary>
    /// The tools as agent tools. Their names, descriptions and schemas are the same for every session, which is
    /// what lets a session keep its attachment from one send to the next.
    /// </summary>
    /// <param name="ui">The tools of the window.</param>
    /// <param name="sessions">Where each session works.</param>
    /// <param name="projectPath">The folder of the project of the session, used when the session is not known.</param>
    internal static IReadOnlyList<AgentToolDefinition> CreateTools(IDesktopUi ui, DesktopUiSessions sessions, string? projectPath)
    {
        ArgumentNullException.ThrowIfNull(ui);
        ArgumentNullException.ThrowIfNull(sessions);
        return [.. ui.Tools.Select(tool => new AgentToolDefinition(
            new AgentToolSpec(tool.Name, tool.Description, tool.InputSchema),
            async (invocation, cancellationToken) =>
            {
                // The mode and the tools of a session can change after it was given the tools.
                if (sessions.IsRevoked(invocation.SessionId))
                    return new AgentToolResult(false, [new AgentToolResultItem.Text(DeactivatedRefusal)], DeactivatedRefusal);
                if (await sessions.RefusalAsync(invocation.SessionId, cancellationToken).ConfigureAwait(false) is { } refusal)
                    return new AgentToolResult(false, [new AgentToolResultItem.Text(refusal)], refusal);
                using var activeCall = sessions.BeginToolCall(invocation.SessionId);
                var files = await sessions.FilesAsync(ui, invocation.SessionId, projectPath, cancellationToken).ConfigureAwait(false);
                var result = await ui.CallAsync(tool.Name, invocation.Arguments, files, cancellationToken).ConfigureAwait(false);
                return new AgentToolResult(
                    !result.IsError,
                    [
                        new AgentToolResultItem.Text(result.Text),
                        .. result.Images.Select(static (image, index) => (AgentToolResultItem)new AgentToolResultItem.Image(
                            Convert.ToBase64String(image.Data.Span), image.MediaType, index == 0 ? "screenshot" : $"screenshot-{index + 1}")),
                    ],
                    result.IsError ? result.Text : null);
            }))];
    }

    private Command CreateCommand(PluginAltaCommandContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var command = Node("ui", "Turn on the tools that see and drive the CodeAlta Desktop window.");
        command.Add(CreateActivateCommand(context));
        command.Add(CreateDeactivateCommand(context));
        command.Add(CreateStatusCommand(context));
        AddHelpText(command,
            "The UI tools see and drive the window of CodeAlta Desktop this session runs in: take_snapshot, take_screenshot, click, fill, press_key, evaluate_script and more, with the names and the arguments of Chrome DevTools MCP.",
            "They are tools, not alta commands: `alta ui activate` registers them in the running turn, and you call them in the next step. They stay with the session until `alta ui deactivate`.",
            "take_snapshot lists the elements of the page with the uid the other tools take; take_screenshot gives a picture, or saves it with filePath (a path relative to the folder the session works in).",
            "Examples: `alta ui activate`; `alta ui status`; `alta ui deactivate`.");
        return command;
    }

    private Command CreateActivateCommand(PluginAltaCommandContext context)
    {
        var command = Node("activate", "Give this session the UI tools: they are registered in the running turn and on its later runs.");
        command.Add(async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(context.SourceSessionId)) return NoSession(context);
            if (await _sessions.RefusalAsync(context.SourceSessionId, context.CancellationToken).ConfigureAwait(false) is { } refusal) return Refused(context, refusal);
            _sessions.Set(context.SourceSessionId, active: true);
            // The browser tools have the same names: a session drives one target at a time.
            _sessions.Activated?.Invoke(context.SourceSessionId);
            // An agent run that called the command takes the tools at once: its next model request offers them, in place
            // of the browser tools of the same names.
            var tools = CreateTools(_ui, _sessions, context.WorkingDirectory);
            var registered = context.RunTools?.Set(tools) ?? [];
            var now = context.RunTools is { } run && tools.All(tool => run.Contains(tool.Spec.Name));
            WriteRecord(context.Stdout, new
            {
                type = "alta.ui.activate",
                version = 1,
                correlationId = context.CorrelationId,
                active = true,
                toolsAvailable = now ? "now" : "next_run",
                registeredToolCount = registered.Count,
                tools = tools.Select(static tool => tool.Spec.Name).ToArray(),
                note = now
                    ? "The tools are registered for this turn: call them in your next step, do not end the turn. They see and drive the window of CodeAlta Desktop this session runs in: " +
                      "take_screenshot gives a picture, and take_snapshot lists the elements with the uid that click, fill and hover take."
                    : "Activated: the tools come with the next agent run of this session.",
            });
            return 0;
        });
        AddHelpText(command, "Example: `alta ui activate`, then `take_snapshot` in the next step.");
        return command;
    }

    private Command CreateDeactivateCommand(PluginAltaCommandContext context)
    {
        var command = Node("deactivate", "Give the UI tools back: the next runs of this session do not carry them.");
        command.Add((_, _) =>
        {
            if (string.IsNullOrWhiteSpace(context.SourceSessionId)) return ValueTask.FromResult(NoSession(context));
            var changed = _sessions.Set(context.SourceSessionId, active: false);
            WriteRecord(context.Stdout, new
            {
                type = "alta.ui.deactivate",
                version = 1,
                correlationId = context.CorrelationId,
                active = false,
                changed,
                note = "The tools of the running turn stay until it ends, and answer that the UI tools are off; the next runs of this session do not have them.",
            });
            return ValueTask.FromResult(0);
        });
        return command;
    }

    private Command CreateStatusCommand(PluginAltaCommandContext context)
    {
        var command = Node("status", "Say whether this session has the UI tools, and list them.");
        command.Add((_, _) =>
        {
            WriteRecord(context.Stdout, new
            {
                type = "alta.ui.status",
                version = 1,
                correlationId = context.CorrelationId,
                active = _sessions.IsActive(context.SourceSessionId),
                tools = _ui.Tools.Select(static tool => tool.Name).ToArray(),
            });
            return ValueTask.FromResult(0);
        });
        return command;
    }

    private static int NoSession(PluginAltaCommandContext context)
    {
        WriteRecord(context.Stdout, new
        {
            type = "alta.ui.error",
            version = 1,
            correlationId = context.CorrelationId,
            code = "ui.noSession",
            message = "A session turns the UI tools on for itself, and no session calls this command.",
        });
        return 1;
    }

    private static int Refused(PluginAltaCommandContext context, string refusal)
    {
        WriteRecord(context.Stdout, new
        {
            type = "alta.ui.error",
            version = 1,
            correlationId = context.CorrelationId,
            code = "ui.activateDenied",
            message = refusal,
        });
        return CodeAlta.LiveTool.AltaExitCodes.PolicyDenied;
    }

    private static Command Node(string name, string description) => new(name, description) { new CommandUsage(), new HelpOption() };

    private static void AddHelpText(Command command, params string[] lines)
    {
        command.Add("");
        foreach (var line in lines) command.Add(line);
    }

    private static void WriteRecord(TextWriter writer, object record)
    {
        writer.Write(JsonSerializer.Serialize(record, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }));
        writer.WriteLine();
    }
}
