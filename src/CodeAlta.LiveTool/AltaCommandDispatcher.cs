using System.Globalization;
using CodeAlta.Agent;

namespace CodeAlta.LiveTool;

/// <summary>
/// Convenience service that captures stdout/stderr and returns the compact live-tool transcript.
/// </summary>
public sealed class AltaCommandDispatcher
{
    private readonly AltaCommandRegistry _registry;
    private readonly IServiceProvider _services;

    // Harness providers may use their own session ids. A host without session lookup keeps its canonical
    // binding for those calls, but cannot authorize external contributions. A run always names itself.
    internal string? SourceSessionOf(AgentToolInvocation invocation, AltaSessionToolOptions options)
    {
        if (invocation.RunTools is null && _services.Get<AltaSandboxedSessions>() is null
            && _services.Get<Orchestration.Runtime.SessionRuntimeService>() is null)
            return options.SourceSessionIdProvider?.Invoke() ?? options.SourceSessionId;
        return string.IsNullOrWhiteSpace(invocation.SessionId) ? null : invocation.SessionId;
    }

    /// <summary>Initializes a new dispatcher.</summary>
    /// <param name="registry">The command registry.</param>
    /// <param name="services">Host services used by command handlers.</param>
    public AltaCommandDispatcher(AltaCommandRegistry registry, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(services);
        _registry = registry;
        _services = services;
    }

    /// <summary>Invokes <c>alta</c> and returns help text or a flat JSONL transcript.</summary>
    public ValueTask<AltaCommandResult> InvokeAsync(
        IReadOnlyList<string> args,
        string? stdin = null,
        AltaCallerIdentity? caller = null,
        string? cwd = null,
        int? maxOutputRecords = null,
        int? maxOutputBytes = null,
        CancellationToken cancellationToken = default)
        => InvokeAsync(args, stdin, caller, cwd, maxOutputRecords, maxOutputBytes, null, cancellationToken);

    /// <summary>Invokes <c>alta</c> within a time limit and returns help text or a flat JSONL transcript.</summary>
    /// <param name="args">Command arguments excluding the executable name.</param>
    /// <param name="stdin">The text the command reads with <c>--stdin</c>.</param>
    /// <param name="caller">The caller; the host when null.</param>
    /// <param name="cwd">The folder of the call.</param>
    /// <param name="maxOutputRecords">The most records of the transcript, when set.</param>
    /// <param name="maxOutputBytes">The most bytes of the transcript, when set.</param>
    /// <param name="timeLimit">The time limit of the call, which the command pauses while it waits for the user; null for none.</param>
    /// <param name="cancellationToken">Cancels the command: the token of <paramref name="timeLimit"/> when there is one.</param>
    /// <returns>The result of the command.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="args"/> is null.</exception>
    public ValueTask<AltaCommandResult> InvokeAsync(
        IReadOnlyList<string> args,
        string? stdin,
        AltaCallerIdentity? caller,
        string? cwd,
        int? maxOutputRecords,
        int? maxOutputBytes,
        AltaTimeLimit? timeLimit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        AgentToolAppResult? app = null;
        var context = new AltaCommandContext
        {
            Caller = caller ?? AltaCallerIdentity.Host,
            Services = _services,
            Stdin = new StringReader(stdin ?? string.Empty),
            Stdout = new StringWriter(CultureInfo.InvariantCulture),
            Stderr = new StringWriter(CultureInfo.InvariantCulture),
            Cwd = cwd,
            CorrelationId = CreateCorrelationId(),
            MaxOutputRecords = maxOutputRecords,
            MaxOutputBytes = maxOutputBytes,
            CancellationToken = cancellationToken,
            TimeLimit = timeLimit,
            // The last view a command attached is the one of the call.
            AttachApp = attached => app = attached,
        };
        return AwaitAndFlattenAsync(_registry.InvokeAsync(args, context), () => app);

        static async ValueTask<AltaCommandResult> AwaitAndFlattenAsync(ValueTask<AltaCommandResult> resultTask, Func<AgentToolAppResult?> app)
            => AltaTranscriptFormatter.FlattenForLiveTool(await resultTask.ConfigureAwait(false)) with { App = app() };
    }

    /// <summary>
    /// Invokes <c>alta</c> for a script of Code Mode: the records as the command wrote them, without the caps of the
    /// transcript the model reads, since the script, not the model, reads them.
    /// </summary>
    /// <param name="args">Command arguments excluding the executable name.</param>
    /// <param name="stdin">The text the command reads with <c>--stdin</c>.</param>
    /// <param name="caller">The caller: the session of the script, with its run and step.</param>
    /// <param name="cwd">The folder of the call.</param>
    /// <param name="cancellationToken">Cancels the command.</param>
    /// <returns>The result, with the raw JSONL of its output and its diagnostics.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="args"/> or <paramref name="caller"/> is null.</exception>
    public ValueTask<AltaCommandResult> InvokeRawAsync(
        IReadOnlyList<string> args,
        string? stdin,
        AltaCallerIdentity caller,
        string? cwd,
        CancellationToken cancellationToken)
        => InvokeRawAsync(args, stdin, caller, cwd, null, cancellationToken);

    /// <summary>
    /// Invokes <c>alta</c> for a script of Code Mode within a time limit: the records as the command wrote them, without
    /// the caps of the transcript the model reads.
    /// </summary>
    /// <param name="args">Command arguments excluding the executable name.</param>
    /// <param name="stdin">The text the command reads with <c>--stdin</c>.</param>
    /// <param name="caller">The caller: the session of the script, with its run and step.</param>
    /// <param name="cwd">The folder of the call.</param>
    /// <param name="timeLimit">The time limit of the call, which the command pauses while it waits for the user; null for none.</param>
    /// <param name="cancellationToken">Cancels the command: the token of <paramref name="timeLimit"/> when there is one.</param>
    /// <returns>The result, with the raw JSONL of its output and its diagnostics.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="args"/> or <paramref name="caller"/> is null.</exception>
    public ValueTask<AltaCommandResult> InvokeRawAsync(
        IReadOnlyList<string> args,
        string? stdin,
        AltaCallerIdentity caller,
        string? cwd,
        AltaTimeLimit? timeLimit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(caller);
        var context = new AltaCommandContext
        {
            Caller = caller,
            Services = _services,
            Stdin = new StringReader(stdin ?? string.Empty),
            Stdout = new StringWriter(CultureInfo.InvariantCulture),
            Stderr = new StringWriter(CultureInfo.InvariantCulture),
            Cwd = cwd,
            CorrelationId = CreateCorrelationId(),
            CancellationToken = cancellationToken,
            TimeLimit = timeLimit,
        };
        return _registry.InvokeAsync(args, context);
    }

    /// <summary>Describes the commands a caller gets, for the declarations of scripts.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="cwd">The folder of the caller.</param>
    /// <returns>The commands.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="caller"/> is null.</exception>
    public IReadOnlyList<Scripts.AltaCommandDescriptor> Describe(AltaCallerIdentity caller, string? cwd)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return _registry.Describe(CreateDescribeContext(caller, cwd, CancellationToken.None));
    }

    /// <summary>
    /// Describes the commands a caller gets after resolving session sub-session, sandbox, and plugin gates.
    /// </summary>
    /// <param name="caller">The caller.</param>
    /// <param name="cwd">The folder of the caller.</param>
    /// <param name="cancellationToken">Cancels the gate resolution.</param>
    /// <returns>The commands.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="caller"/> is null.</exception>
    public ValueTask<IReadOnlyList<Scripts.AltaCommandDescriptor>> DescribeAsync(
        AltaCallerIdentity caller,
        string? cwd,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return _registry.DescribeAsync(CreateDescribeContext(caller, cwd, cancellationToken));
    }

    private AltaCommandContext CreateDescribeContext(AltaCallerIdentity caller, string? cwd, CancellationToken cancellationToken)
        => new()
        {
            Caller = caller,
            Services = _services,
            Stdin = TextReader.Null,
            Stdout = TextWriter.Null,
            Stderr = TextWriter.Null,
            Cwd = cwd,
            CorrelationId = CreateCorrelationId(),
            CancellationToken = cancellationToken,
        };

    /// <summary>Creates a compact correlation id.</summary>
    public static string CreateCorrelationId()
        => Guid.CreateVersion7().ToString("N", CultureInfo.InvariantCulture);
}
