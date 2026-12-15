using CodeAlta.Agent;
using XenoAtom.CommandLine;

namespace CodeAlta.LiveTool;

/// <summary>
/// Classifies an <c>alta</c> command for policy, audit, and capability discovery.
/// </summary>
public sealed record AltaCommandPolicy
{
    /// <summary>Gets the command path without the executable name, for example <c>session send</c>.</summary>
    public required string Path { get; init; }

    /// <summary>Gets a value indicating whether the command requires the running in-process host.</summary>
    public bool RequiresInProcessRuntime { get; init; }

    /// <summary>Gets a value indicating whether the command mutates runtime or catalog state.</summary>
    public bool IsMutating { get; init; }

    /// <summary>Gets a value indicating whether the command is disruptive.</summary>
    public bool IsDisruptive { get; init; }

    /// <summary>Gets a value indicating whether the command can run with catalog-only services.</summary>
    public bool SupportsCatalogOnlyContext { get; init; }
}

/// <summary>
/// Per-invocation context for <c>alta</c> command handlers.
/// </summary>
public sealed record AltaCommandContext
{
    // Unresolved is not permission. Synchronous descriptor/help callers cannot prove a session unrestricted.
    internal bool UnrestrictedSession { get; init; }
    internal bool PluginGitAllowed { get; init; }
    internal bool AllowsExternalPlugins => UnrestrictedSession || (Caller.SourceSessionId is null && Caller.Kind is "cli" or "host");
    internal bool RestrictPlugins => !UnrestrictedSession
        && (Caller.SourceSessionId is not null || Caller.Kind is not ("cli" or "host" or "plugin" or "mcp" or "automation"))
        && (Services.Get<AltaSandboxedSessions>() is not null || Services.Get<CodeAlta.Orchestration.Runtime.SessionRuntimeService>() is not null
            || (Services.Get<AltaPluginWorkshop>()?.Runtime ?? Services.Get<CodeAlta.Plugins.PluginRuntimeManager>())?.LastInventory?.Entries
                .Any(static entry => !entry.Origin.Allows(false)) == true);

    internal AltaCommandRetentionLifetime? RetentionLifetime { get; init; }

    /// <summary>Gets the caller identity.</summary>
    public required AltaCallerIdentity Caller { get; init; }

    /// <summary>Gets host services available to command handlers.</summary>
    public required IServiceProvider Services { get; init; }

    /// <summary>Gets the command stdin stream.</summary>
    public required TextReader Stdin { get; init; }

    /// <summary>Gets the command stdout writer for JSONL result records.</summary>
    public required TextWriter Stdout { get; init; }

    /// <summary>Gets the command stderr writer for JSONL diagnostic records.</summary>
    public required TextWriter Stderr { get; init; }

    /// <summary>Gets the current working directory supplied by the caller, when any.</summary>
    public string? Cwd { get; init; }

    /// <summary>Gets the correlation id shared by result and diagnostic records.</summary>
    public required string CorrelationId { get; init; }

    /// <summary>Gets the maximum number of command records to return, when set.</summary>
    public int? MaxOutputRecords { get; init; }

    /// <summary>Gets the maximum transcript byte count to return, when set.</summary>
    public int? MaxOutputBytes { get; init; }

    /// <summary>Gets the cancellation token for bounded current work.</summary>
    public CancellationToken CancellationToken { get; init; }

    /// <summary>
    /// Gets the time limit of the call, whose token is <see cref="CancellationToken"/>; null when the call has none.
    /// </summary>
    public AltaTimeLimit? TimeLimit { get; init; }

    /// <summary>
    /// Stops the time limit of the call while the command waits for the user to answer a card: the user answers when
    /// they see it, and a card taken back by the limit would read as a denial.
    /// </summary>
    /// <returns>What resumes the time limit when disposed.</returns>
    public IDisposable PauseTimeLimit() => TimeLimit?.Pause() ?? NoPause.Instance;

    private sealed class NoPause : IDisposable
    {
        public static NoPause Instance { get; } = new();

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// Gets what attaches the view of an MCP App to the result of the invocation (<see cref="AltaCommandResult.App"/>), so
    /// that the call of the <c>alta</c> tool that ran the command shows it; null when the invocation keeps none.
    /// </summary>
    public Action<AgentToolAppResult>? AttachApp { get; init; }
}

/// <summary>
/// Context passed while building a fresh command tree for one invocation.
/// </summary>
public sealed record AltaCommandContributionContext
{
    /// <summary>Gets the invocation context captured by command actions.</summary>
    public required AltaCommandContext Invocation { get; init; }
}

/// <summary>
/// Contributes fresh command nodes to the <c>alta</c> command registry.
/// </summary>
public interface IAltaCommandContributor
{
    /// <summary>Creates fresh command-line nodes for a new command tree.</summary>
    /// <param name="context">The contribution context.</param>
    /// <returns>Fresh command nodes.</returns>
    IEnumerable<CommandNode> CreateCommandLineNodes(AltaCommandContributionContext context);

    /// <summary>Gets policy metadata for contributed command paths.</summary>
    /// <param name="context">The contribution context.</param>
    /// <returns>Command policy entries.</returns>
    IEnumerable<AltaCommandPolicy> GetCommandPolicies(AltaCommandContributionContext context);
}

/// <summary>
/// Result returned by an in-process <c>alta</c> dispatch.
/// </summary>
public sealed record AltaCommandResult
{
    /// <summary>Gets the process-style exit code.</summary>
    public required int ExitCode { get; init; }

    /// <summary>Gets captured stdout or the flat live-tool transcript after formatting.</summary>
    public required string Stdout { get; init; }

    /// <summary>Gets captured stderr.</summary>
    public required string Stderr { get; init; }

    /// <summary>Gets a model-visible text result. This is stdout for help and the flat transcript for live-tool calls.</summary>
    public string Transcript => Stdout;

    /// <summary>Gets a value indicating whether this result is help text rather than JSONL.</summary>
    public bool IsHelp { get; init; }

    /// <summary>Gets a value indicating whether output was truncated by dispatcher limits.</summary>
    public bool Truncated { get; init; }

    /// <summary>Gets the command correlation id.</summary>
    public required string CorrelationId { get; init; }

    /// <summary>Gets the elapsed command execution duration.</summary>
    public required TimeSpan Duration { get; init; }

    /// <summary>Gets the requested maximum output record count, when any.</summary>
    public int? MaxOutputRecords { get; init; }

    /// <summary>Gets the requested maximum output byte count, when any.</summary>
    public int? MaxOutputBytes { get; init; }

    /// <summary>Gets a short error summary, when the command failed.</summary>
    public string? Error { get; init; }

    /// <summary>
    /// Gets the view of an MCP App the command attached (<see cref="AltaCommandContext.AttachApp"/>), or null. It is shown
    /// with the call of the <c>alta</c> tool and is never part of the transcript.
    /// </summary>
    public AgentToolAppResult? App { get; init; }
}
