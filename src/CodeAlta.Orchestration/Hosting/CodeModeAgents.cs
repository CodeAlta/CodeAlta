using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Catalog.ModelTiers;
using CodeAlta.Catalog.Worktrees;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.Scripts;
using CodeAlta.Orchestration.Runtime.SystemPrompts;

namespace CodeAlta.Orchestration.Hosting;

/// <summary>
/// The sessions scripts start, through the headless driver of the host. A child is created by kind <c>workflow</c>, in the
/// project of the script's session, as its child: it is in its tree (aborts, retention), takes the sandbox and the tools
/// its creator gives the sessions it creates, and its answer goes to the script. A run may have
/// <see cref="MaxAtWork"/> sessions at work, and starts as many in all as its work needs (research over a hundred topics),
/// its <c>budget_tokens</c> bounding what they cost; a script of a session a script started may start sessions too,
/// <see cref="MaxDepth"/> levels deep. A session a script keeps (<c>session()</c>) is closed when the script closes it, or
/// when its run ends.
/// </summary>
public sealed class CodeModeAgents : ICodeModeAgents, IAsyncDisposable
{
    /// <summary>The most sessions of one run at work at the same time; the others wait for one to end.</summary>
    public const int MaxAtWork = 8;

    /// <summary>
    /// The most levels of sessions started by scripts of sessions started by scripts: a script whose sessions run the same
    /// script would otherwise multiply without end.
    /// </summary>
    public const int MaxDepth = 3;

    private readonly CodeAltaHost _host;
    private readonly HeadlessSessionDriver _driver;
    private readonly ConcurrentDictionary<string, RunState> _runs = new(StringComparer.Ordinal);
    private readonly Lazy<GitWorktreeService> _worktrees;

    /// <summary>Creates the service of a host.</summary>
    /// <param name="host">The host, borrowed.</param>
    /// <exception cref="ArgumentNullException"><paramref name="host"/> is null.</exception>
    public CodeModeAgents(CodeAltaHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
        _driver = new HeadlessSessionDriver(host);
        // The worktrees of sessions are made where `alta session create --worktree` makes them, under the settings of the user.
        _worktrees = new Lazy<GitWorktreeService>(() => new GitWorktreeService(host.CatalogOptions, new CodeAltaConfigStore(host.CatalogOptions)),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <inheritdoc />
    public async Task<CodeModeAgentResult> RunAsync(string parentSessionId, CodeModeAgentRequest request, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentSessionId);
        ArgumentNullException.ThrowIfNull(request);
        var clock = Stopwatch.StartNew();
        var state = _runs.GetOrAdd(request.RunId, static _ => new RunState());
        await state.AtWork.WaitAsync(cancellationToken).ConfigureAwait(false);
        HeadlessSession? session = null;
        try
        {
            if (request.Machine is not null) return await RunRemoteAsync(parentSessionId, request, clock, cancellationToken).ConfigureAwait(false);
            var (opened, refusal, warning) = await OpenCoreAsync(parentSessionId, request, state, cancellationToken).ConfigureAwait(false);
            if (opened is null) return refusal! with { Warning = warning };
            session = opened;
            return await AskCoreAsync(opened, request.RunId, request.StepId, request.Prompt, request.Schema, request.Timeout, clock, cancellationToken).ConfigureAwait(false)
                with { Warning = warning, WorktreeFolder = opened.Worktree?.Folder, WorktreeBranch = opened.Worktree?.Branch };
        }
        finally
        {
            if (session is not null) await _driver.CloseAsync(session).ConfigureAwait(false);
            state.AtWork.Release();
        }
    }

    /// <inheritdoc />
    public async Task<CodeModeAgentResult> OpenAsync(string parentSessionId, CodeModeAgentRequest request, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentSessionId);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Machine is not null)
            return new CodeModeAgentResult(null, false, "refused", null, "session() keeps sessions of this machine: start a session of another machine with agent(prompt, { machine }).",
                SessionUsageTotals.None, TimeSpan.Zero);
        var state = _runs.GetOrAdd(request.RunId, static _ => new RunState());
        var (opened, refusal, warning) = await OpenCoreAsync(parentSessionId, request, state, cancellationToken).ConfigureAwait(false);
        if (opened is null) return refusal! with { Warning = warning };
        state.Kept[opened.SessionId] = (opened, request.StepId);
        // ForgetRun may have closed the run while the host was preparing this child.
        if (!_runs.TryGetValue(request.RunId, out var current) || current != state)
        {
            state.Kept.TryRemove(opened.SessionId, out _);
            await _driver.CloseAsync(opened.Session).ConfigureAwait(false);
            return new(opened.SessionId, false, "refused", null, "The script already ended.", SessionUsageTotals.None, TimeSpan.Zero);
        }
        return new CodeModeAgentResult(opened.SessionId, true, "opened", null, null, SessionUsageTotals.None, TimeSpan.Zero)
        {
            Warning = warning,
            WorktreeFolder = opened.Worktree?.Folder,
            WorktreeBranch = opened.Worktree?.Branch,
        };
    }

    /// <inheritdoc />
    public async Task<CodeModeAgentResult> AskAsync(string runId, string sessionId, string prompt, JsonElement? schema, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        var clock = Stopwatch.StartNew();
        if (!_runs.TryGetValue(runId, out var state) || !state.Kept.TryGetValue(sessionId, out var kept))
            return new(sessionId, false, "refused", null, $"The session '{sessionId}' is not a session this script keeps open.", SessionUsageTotals.None, clock.Elapsed);
        if (schema is { } asked && StructuredAnswer.Inspect(asked) is { Count: > 0 } problems)
            return new(sessionId, false, "refused", null, SchemaRefusal(problems), SessionUsageTotals.None, clock.Elapsed);
        // One prompt at a time per session; the session takes a slot of the run while it works.
        await kept.Session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await state.AtWork.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await AskCoreAsync(kept.Session.Session, runId, kept.StepId, prompt, schema, timeout, clock, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                state.AtWork.Release();
            }
        }
        finally
        {
            kept.Session.Gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task CloseAsync(string runId, string sessionId)
    {
        if (_runs.TryGetValue(runId, out var state) && state.Kept.TryRemove(sessionId, out var kept))
        {
            await _driver.CloseAsync(kept.Session.Session).ConfigureAwait(false);
        }
    }

    /// <summary>Closes the sessions a run kept open, and forgets its counts.</summary>
    /// <param name="runId">The run.</param>
    /// <returns>A task that completes when they are closed.</returns>
    public async Task ForgetRunAsync(string runId)
    {
        if (!_runs.TryRemove(runId, out var state)) return;
        foreach (var (_, kept) in state.Kept)
        {
            await _driver.CloseAsync(kept.Session.Session).ConfigureAwait(false);
        }

        state.Kept.Clear();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _driver.DisposeAsync();

    private async Task<(KeptSession? Session, CodeModeAgentResult? Refusal, string? Warning)> OpenCoreAsync(string parentSessionId, CodeModeAgentRequest request, RunState state,
        CancellationToken cancellationToken)
    {
        var runtime = _host.RuntimeService;
        var parent = await runtime.TryGetResumableSessionAsync(parentSessionId, cancellationToken).ConfigureAwait(false);
        if (parent is null) return Refused($"The session '{parentSessionId}' that runs the script is not known.");
        if (!(await runtime.GetSessionOptionsAsync(parentSessionId, cancellationToken).ConfigureAwait(false)).SubSessions)
            return Refused(SessionRuntimeService.SubSessionsOffMessage);
        if (await DepthAsync(parent, cancellationToken).ConfigureAwait(false) >= MaxDepth)
            return Refused($"A script of a session started by scripts {MaxDepth} levels deep starts no session.");
        if (request.BudgetTokens is { } budget && Interlocked.Read(ref state.SpentTokens) is var spent && spent >= budget)
            return Refused($"The budget of this script is spent: its sessions used {spent:N0} tokens of {budget:N0}.");
        if (request.Schema is { } asked && StructuredAnswer.Inspect(asked) is { Count: > 0 } problems) return Refused(SchemaRefusal(problems));
        if (request.Sandbox is { } sandbox && await RefuseSandboxAsync(parentSessionId, sandbox, cancellationToken).ConfigureAwait(false) is { } sandboxRefusal)
            return Refused(sandboxRefusal);
        if (await RefuseWiderToolsAsync(parent, request.AgentPromptId, cancellationToken).ConfigureAwait(false) is { } toolRefusal) return Refused(toolRefusal);

        ModelTier? tier = null;
        if (request.Tier is { } tierName && (tier = ModelTier.TryParse(tierName, out var parsedTier) ? parsedTier : null) is null)
            return Refused($"'{tierName}' is not a tier: name complex, standard, quick or a tier of your own.");
        if (request.ModelRef is not null && tier is not null) return Refused("Name either a model or a tier, not both.");

        // Scripts are examples people copy into any profile: a tier that is not set up there (no model for it, or no tiers
        // at all) runs on the model of the session that runs the script, and the run is told once per tier. A tier that
        // has models keeps its fallback, and its error when none of them can run.
        string? warning = null;
        if (tier is { } askedTier)
        {
            var scope = await runtime.LoadModelTierScopeAsync(parent.SpaceId, parent.ProjectRef, cancellationToken).ConfigureAwait(false);
            if (scope.Tiers.Get(askedTier).Count == 0)
            {
                tier = null;
                if (state.WarnedTiers.TryAdd(askedTier, 0))
                {
                    var problem = scope.Tiers.Contains(askedTier) ? "is not set up" : "is not defined in this space's settings";
                    warning = $"tier `{askedTier.Name}` {problem}: its sessions use this session's model ({ModelRefOf(parent) ?? parent.ResolvedProviderKey}).";
                }
            }
        }

        // A child works in the project of its parent, in the worktree of its parent, or in a new one of its own when asked.
        var project = parent.ProjectRef is { } projectId ? await _host.ProjectCatalog.GetByIdAsync(projectId, cancellationToken).ConfigureAwait(false) : null;
        GitWorktreeCreation? worktree = null;
        if (request.Worktree)
        {
            if (project is null) return Refused("A worktree is a checkout of a project: the session that runs the script has none. Leave `worktree` out.");
            if (request.WorktreeBase is { } baseReference && !GitWorktreeService.IsReferenceName(baseReference))
                return Refused($"'{baseReference}' is not a name of a branch or a commit: `base` is the one the worktree starts from.");
            // The files are the session's to write: a session without the shell, or in a sandbox, has git run none of its hooks.
            var withoutHooks = (await runtime.GetDisabledToolsAsync(parentSessionId, cancellationToken).ConfigureAwait(false)).Contains(PromptToolConditions.ShellCommand)
                || (await runtime.GetSessionSandboxAsync(parentSessionId, cancellationToken).ConfigureAwait(false)).IsSandboxed;
            worktree = await _worktrees.Value.CreateAsync(project, request.WorktreeBase, progress: null, withoutHooks, cancellationToken).ConfigureAwait(false);
            if (!worktree.Succeeded)
                return Refused($"The worktree could not be created ({worktree.Status}){(worktree.Message is { Length: > 0 } why ? ": " + why : ".")}");
        }

        HeadlessSessionOpenResult opened;
        try
        {
            opened = await OpenChildAsync(parent, project, worktree?.Folder ?? (project is null ? null : parent.WorktreeDirectory), request, tier, parentSessionId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (worktree is not null)
        {
            await RemoveUnusedWorktreeAsync(project!, worktree).ConfigureAwait(false);
            throw;
        }

        if (opened.Session is not { } created)
        {
            if (worktree is not null) await RemoveUnusedWorktreeAsync(project!, worktree).ConfigureAwait(false);
            return (null, new(null, false, "refused", null, opened.Message ?? $"The session could not be created ({opened.Status}).", SessionUsageTotals.None, TimeSpan.Zero), warning);
        }

        _host.CodeModeRuns.Record(request.RunId, AgentWorkflowEventKind.SessionStarted, record => record with
        {
            ChildSessionId = created.SessionId,
            StepId = request.StepId,
            Title = request.Title ?? created.Descriptor.Title,
            ProviderKey = created.ProviderKey,
            ModelId = created.ModelId,
        });
        return (new KeptSession(created) { Worktree = worktree }, null, warning);

        static (KeptSession?, CodeModeAgentResult?, string?) Refused(string message) => (null, new(null, false, "refused", null, message, SessionUsageTotals.None, TimeSpan.Zero), null);
    }

    // A session of another machine (doc/fleet/orchestration.md, "Workflows across machines"): it gets at most what the
    // script's session has, the machine decides, and its answer comes back to the script through the deliveries.
    private async Task<CodeModeAgentResult> RunRemoteAsync(string parentSessionId, CodeModeAgentRequest request, Stopwatch clock, CancellationToken cancellationToken)
    {
        var runtime = _host.RuntimeService;
        if (runtime.RemoteChildren is not { } remote) return Refused("This computer reaches no other machine: leave `machine` out.");
        var parent = await runtime.TryGetResumableSessionAsync(parentSessionId, cancellationToken).ConfigureAwait(false);
        if (parent is null) return Refused($"The session '{parentSessionId}' that runs the script is not known.");
        var options = await runtime.GetSessionOptionsAsync(parentSessionId, cancellationToken).ConfigureAwait(false);
        if (!options.SubSessions) return Refused(SessionRuntimeService.SubSessionsOffMessage);
        if (options.Private) return Refused("This session is Private: nothing of it reaches another machine.");
        if (request.Worktree || request.Tier is not null)
            return Refused("Where a session of another machine works, and its tiers, are that machine's: leave `worktree` and `tier` out with `machine`.");
        if (request.Schema is { } asked && StructuredAnswer.Inspect(asked) is { Count: > 0 } problems) return Refused(SchemaRefusal(problems));
        if (request.Sandbox is { } sandboxAsked && await RefuseSandboxAsync(parentSessionId, sandboxAsked, cancellationToken).ConfigureAwait(false) is { } sandboxRefusal)
            return Refused(sandboxRefusal);
        // The fleet is never a way out of a sandbox: the child is at least as confined as the script's session, by its own
        // sandbox, or by the one asked when it has none, as this computer resolves it; a profile without the fleet starts nothing.
        var floor = await runtime.GetFleetFloorAsync(parentSessionId, cancellationToken).ConfigureAwait(false);
        if (floor.Refusal is { } fleetRefusal) return Refused(fleetRefusal);
        var (sandbox, confinement) = floor.IsSandboxed ? (floor.Sandbox, floor.Confinement)
            : (request.Sandbox, request.Sandbox is { } askedSandbox ? runtime.ResolveSandboxConfinement(askedSandbox) : null);
        if (sandbox is not null && confinement is null) return Refused($"This computer has no sandbox profile '{sandbox}' that can be used: leave `sandbox` out, or name one of its profiles.");
        var disabled = (await runtime.GetDisabledToolsAsync(parentSessionId, cancellationToken).ConfigureAwait(false))
            .Union(runtime.GetDisabledToolPatterns(parentSessionId), StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
        string? provider = null, model = null;
        var reasoning = request.Effort;
        if (request.ModelRef is { } reference)
        {
            if (!ModelTierTarget.TryParse(reference, out var target, out var error) || target.Reasoning.Count > 1)
                return Refused(error ?? $"'{reference}' names more than one reasoning effort.");
            (provider, model) = (target.ProviderKey, target.ModelId);
            reasoning ??= target.PreferredReasoning;
        }

        var created = await remote.CreateAsync(new RemoteChildRequest(parentSessionId, request.Machine!)
        {
            Prompt = request.Schema is { } schema ? request.Prompt + StructuredAnswer.Instruction(schema) : request.Prompt,
            Global = parent.ProjectRef is null,
            Title = request.Title,
            SpaceId = parent.SpaceId ?? "default",
            ProviderKey = provider,
            ModelId = model,
            ReasoningEffort = reasoning?.ToString(),
            AgentPromptId = request.AgentPromptId,
            DisabledTools = disabled,
            PermissionMode = floor.PermissionMode,
            Sandbox = sandbox,
            Confinement = confinement,
            SubSessions = request.SubSessions,
            ForScript = true,
        }, cancellationToken).ConfigureAwait(false);
        if (created.Status != "created" || created.SessionId is not { } childId)
            return Refused(created.Code == "guarded" ? created.Message ?? "This session is guarded: it starts no session on another machine."
                : $"{created.MachineName ?? request.Machine} refused the session ({created.Code}): {created.Message}");
        _host.CodeModeRuns.Record(request.RunId, AgentWorkflowEventKind.SessionStarted, record => record with
        {
            ChildSessionId = childId,
            StepId = request.StepId,
            Title = request.Title ?? $"on {created.MachineName}",
            ProviderKey = created.ProviderKey,
        });
        var answer = await remote.WaitForAnswerAsync(childId, request.Timeout, cancellationToken).ConfigureAwait(false);
        string? value = null;
        var status = answer.Status;
        var failure = answer.Failure;
        if (request.Schema is { } expected && status == "completed")
        {
            var (json, errors) = StructuredAnswer.Check(answer.Answer, expected);
            if (json is null) (status, failure) = ("failed", $"The answer does not match the schema: {string.Join(" ", errors)}");
            value = json;
        }

        _host.CodeModeRuns.Record(request.RunId, AgentWorkflowEventKind.SessionEnded, record => record with
        {
            ChildSessionId = childId,
            StepId = request.StepId,
            Status = status,
            Message = status == "completed" ? null : failure,
            DurationMs = (long)clock.Elapsed.TotalMilliseconds,
        });
        return new CodeModeAgentResult(childId, status == "completed", status, answer.Answer, status == "completed" ? null : failure ?? $"The session ended: {status}.",
            SessionUsageTotals.None, clock.Elapsed) { Value = value };

        static CodeModeAgentResult Refused(string message) => new(null, false, "refused", null, message, SessionUsageTotals.None, TimeSpan.Zero);
    }

    // A child takes the tools its parent does without by the command line of its run (the patterns of OpenChildAsync),
    // and is refused, as `alta session create` refuses it, when its own settings would give it one of the others.
    private async Task<string?> RefuseWiderToolsAsync(SessionViewDescriptor parent, string? agentPromptId, CancellationToken cancellationToken)
    {
        var runtime = _host.RuntimeService;
        var own = await runtime.GetDisabledToolsAsync(parent.SessionId, cancellationToken).ConfigureAwait(false);
        if (own.Count == 0) return null;
        var prompt = agentPromptId ?? AgentPromptCatalog.DefaultPromptName;
        var child = new SessionViewDescriptor
        {
            ProjectRef = parent.ProjectRef,
            ParentSessionId = parent.SessionId,
            CreatedBy = new AltaActorProvenance { Kind = AltaActorProvenance.WorkflowKind, SourceSessionId = parent.SessionId },
        };
        var theirs = await runtime.GetDisabledToolsAsync(child, prompt, cancellationToken).ConfigureAwait(false);
        var wider = own.Where(tool => !theirs.Contains(tool)).Order(StringComparer.Ordinal).ToArray();
        return wider.Length == 0 ? null
            : $"This session does without {string.Join(", ", wider.Select(static tool => $"`{tool}`"))} (in the settings of the user, of its space or of its agent prompt), " +
              $"and a session under the agent prompt '{prompt}' would have {(wider.Length == 1 ? "it" : "them")}: name an agent prompt that does without them too (`agent`), or do the work here.";
    }

    private Task<HeadlessSessionOpenResult> OpenChildAsync(SessionViewDescriptor parent, ProjectDescriptor? project, string? worktreeDirectory, CodeModeAgentRequest request,
        ModelTier? tier, string parentSessionId, CancellationToken cancellationToken)
    {
        var runtime = _host.RuntimeService;
        return _driver.OpenAsync(new HeadlessSessionRequest
        {
            ProjectFolder = project?.ProjectPath ?? parent.WorktreeDirectory ?? parent.WorkingDirectory,
            WorktreeDirectory = worktreeDirectory,
            ModelRef = request.ModelRef ?? (tier is null ? ModelRefOf(parent) : null),
            Tier = tier,
            Reasoning = request.Effort ?? (request.ModelRef is null && tier is null ? parent.ReasoningEffort : null),
            AgentPromptId = request.AgentPromptId,
            Title = request.Title,
            Sandbox = request.Sandbox,
            SessionOptions = request.SubSessions ? null : new AgentSessionOptions { SubSessions = false },
            DisabledToolPatterns = runtime.GetDisabledToolPatterns(parentSessionId),
            ParentSessionId = parentSessionId,
            CreatedBy = new AltaActorProvenance
            {
                Kind = AltaActorProvenance.WorkflowKind,
                SourceSessionId = parentSessionId,
                SourceProjectId = parent.ProjectRef,
                CorrelationId = request.StepId is null ? $"workflow:{request.RunId}" : $"workflow:{request.RunId}/{request.StepId}",
                PromptProvenance = AgentPromptProvenance.Workflow,
                CreatedAt = DateTimeOffset.UtcNow,
            },
        }, cancellationToken);
    }

    // Nothing was written there yet: the checkout no session will use goes with its branch, and the failure stays what it is.
    private async Task RemoveUnusedWorktreeAsync(ProjectDescriptor project, GitWorktreeCreation worktree)
    {
        try
        {
            await _worktrees.Value.RemoveAsync(project.ProjectPath, worktree.Root!, force: false, deleteBranch: true, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
        }
    }

    private async Task<CodeModeAgentResult> AskCoreAsync(HeadlessSession session, string runId, string? stepId, string prompt, JsonElement? schema, TimeSpan? timeout,
        Stopwatch clock, CancellationToken cancellationToken)
    {
        var text = schema is { } asked ? prompt + StructuredAnswer.Instruction(asked) : prompt;
        var run = await _driver.RunAsync(session, new HeadlessPrompt(text) { Provenance = AgentPromptProvenance.Workflow }, timeout, cancellationToken).ConfigureAwait(false);
        string? value = null;
        if (schema is { } expected && run.Status == HeadlessRunStatus.Completed)
        {
            // An answer that does not match is asked once more, with what is wrong; a second one fails the session.
            var (json, errors) = StructuredAnswer.Check(run.FinalMessage, expected);
            if (json is null)
            {
                var usage = run.Usage;
                run = await _driver.RunAsync(session, new HeadlessPrompt(
                    $"Your final answer is not the JSON value asked for: {string.Join(" ", errors)} Answer again with only one JSON value that matches the schema.")
                    { Provenance = AgentPromptProvenance.Workflow }, timeout, cancellationToken).ConfigureAwait(false);
                run = run with { Usage = Add(usage, run.Usage) };
                (json, errors) = run.Status == HeadlessRunStatus.Completed ? StructuredAnswer.Check(run.FinalMessage, expected) : (null, []);
                if (json is null && run.Status == HeadlessRunStatus.Completed)
                    run = run with { Status = HeadlessRunStatus.Failed, FailureMessage = $"The answer does not match the schema: {string.Join(" ", errors)}" };
            }

            value = json;
        }

        var status = run.Status.ToString().ToLowerInvariant();
        if (_runs.TryGetValue(runId, out var state)) Interlocked.Add(ref state.SpentTokens, run.Usage.InputTokens + run.Usage.OutputTokens);
        _host.CodeModeRuns.Record(runId, AgentWorkflowEventKind.SessionEnded, record => record with
        {
            ChildSessionId = session.SessionId,
            StepId = stepId,
            Status = status,
            Message = run.Status == HeadlessRunStatus.Completed ? null : run.FailureMessage,
            DurationMs = (long)run.Duration.TotalMilliseconds,
            InputTokens = run.Usage.InputTokens,
            OutputTokens = run.Usage.OutputTokens,
        });
        return new CodeModeAgentResult(session.SessionId, run.Status == HeadlessRunStatus.Completed, status, run.FinalMessage,
            run.Status == HeadlessRunStatus.Completed ? null : run.FailureMessage ?? $"The session ended: {status}.", run.Usage, clock.Elapsed) { Value = value };
    }

    // The sandbox a script asks for its session, under the rules of the model's own `alta session create --sandbox`: a
    // session started by the script of a sandboxed session has that sandbox and no other, and a script turns a sandbox on,
    // never off. Null when the choice stands.
    private async Task<string?> RefuseSandboxAsync(string parentSessionId, string asked, CancellationToken cancellationToken)
    {
        var own = await _host.RuntimeService.GetSessionSandboxAsync(parentSessionId, cancellationToken).ConfigureAwait(false);
        if (own.IsSandboxed)
            return $"The session that runs the script is sandboxed (profile '{own.Choice.Profile}'): the sessions it starts have its sandbox, and the script chooses no other. Leave `sandbox` out.";
        var wanted = asked.Trim();
        return wanted.Equals(CodeAlta.Sandbox.SandboxProfiles.Off, StringComparison.OrdinalIgnoreCase) || wanted.Equals(OwnedSessionCommandService.ScopeSandbox, StringComparison.OrdinalIgnoreCase)
            ? "A script turns a sandbox on, never off: the user chooses where sessions run without one. Leave `sandbox` out, or name a profile."
            : null;
    }

    private static string SchemaRefusal(IReadOnlyList<string> problems)
        => $"The schema uses what the check does not cover: {string.Join("; ", problems)}. It checks {string.Join(", ", StructuredAnswer.CheckedKeywords)}.";

    // How many sessions started by scripts are above this one.
    private async Task<int> DepthAsync(SessionViewDescriptor session, CancellationToken cancellationToken)
    {
        var depth = 0;
        for (var current = session; current is { CreatedBy.Kind: AltaActorProvenance.WorkflowKind, ParentSessionId: { } parentId } && depth <= MaxDepth;)
        {
            depth++;
            current = await _host.RuntimeService.TryGetResumableSessionAsync(parentId, cancellationToken).ConfigureAwait(false);
        }

        return depth;
    }

    private static SessionUsageTotals Add(SessionUsageTotals a, SessionUsageTotals b)
        => new(a.OperationCount + b.OperationCount, a.InputTokens + b.InputTokens, a.OutputTokens + b.OutputTokens, a.CachedInputTokens + b.CachedInputTokens,
            a.ReasoningTokens + b.ReasoningTokens, a.CacheWriteTokens + b.CacheWriteTokens,
            a.Cost is null && b.Cost is null ? null : (a.Cost ?? 0) + (b.Cost ?? 0), a.CostUnit ?? b.CostUnit);

    private static string? ModelRefOf(SessionViewDescriptor session)
        => string.IsNullOrWhiteSpace(session.ModelId) ? null : $"{session.ResolvedProviderKey}:{session.ModelId}";

    // A session of the driver, and the gate of the prompts sent to it.
    private sealed class KeptSession(HeadlessSession session)
    {
        public HeadlessSession Session { get; } = session;

        // The worktree made for the session, or null; it stays when the session closes, with the work on its branch.
        public GitWorktreeCreation? Worktree { get; init; }

        public SemaphoreSlim Gate { get; } = new(1, 1);

        public string SessionId => Session.SessionId;

        public static implicit operator HeadlessSession(KeptSession kept) => kept.Session;
    }

    private sealed class RunState
    {
        public readonly SemaphoreSlim AtWork = new(MaxAtWork, MaxAtWork);
        public readonly ConcurrentDictionary<string, (KeptSession Session, string? StepId)> Kept = new(StringComparer.OrdinalIgnoreCase);
        public readonly ConcurrentDictionary<ModelTier, byte> WarnedTiers = new();
        public long SpentTokens;
    }
}
