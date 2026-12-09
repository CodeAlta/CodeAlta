using System.Collections.Frozen;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Harness;
using CodeAlta.Agent.Runtime;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace CodeAlta.Plugin.CopilotSdk;

internal sealed partial class CopilotSdkSession(string sessionId, CopilotSdkRuntimeOptions options, bool standalone = false) : IAsyncDisposable
{
    public const string InstructionsChannel = "copilot-sdk-instructions";
    internal static JsonElement EmptyObject { get; } = JsonElement.Parse("{}");
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HarnessToolCallBridge _bridge = new();
    private volatile AgentProviderRunContext? _run;
    private volatile AgentTurnRequest? _request;
    private volatile string? _mode;
    private bool _interactive;
    private volatile IReadOnlyDictionary<string, AgentToolDefinition> _tools = FrozenDictionary<string, AgentToolDefinition>.Empty;
    private ICopilotSdkClient? _client;
    private ICopilotSdkSession? _session;
    private volatile CopilotSdkTurn? _turn;
    private string? _instructions, _instructionsHash, _model, _effort;
    private ContextTier? _contextTier;
    private FusionTier? _fusionTier;
    private AutoTier? _autoTier;
    private int _users, _assistants;
    private int _disposed;

    public void AttachRun(AgentProviderRunContext context) => _run = context;
    public AgentToolDefinition? ResolveTool(AgentMessagePart.ToolCall call, AgentToolDefinition? registered)
        => _bridge.Resolve(call, registered, "A tool run by GitHub Copilot.", AbortAsync);
    public Task? WhenToolStarts(AgentMessagePart.ToolCall call) => _bridge.WhenStarted(call.CallId);
    public AgentMessagePart.ToolCall? GetCurrentToolCall(AgentMessagePart.ToolCall call) => _bridge.GetCurrent(call);
    public IDisposable? SubscribeToolCallUpdates(AgentMessagePart.ToolCall call, Action<AgentMessagePart.ToolCall> onUpdated)
        => _bridge.SubscribeUpdates(call.CallId, onUpdated);
    public IDisposable? SubscribeToolCallUpdates(AgentMessagePart.ToolCall call, Action<AgentMessagePart.ToolCall> onUpdated, out AgentMessagePart.ToolCall? current)
        => _bridge.SubscribeUpdates(call, onUpdated, out current);

    public async Task<AgentTurnResponse> ExecuteTurnAsync(AgentTurnRequest request, Func<AgentTurnDelta, CancellationToken, ValueTask> update, Func<AgentTurnSessionUpdate, CancellationToken, ValueTask> status, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        var ct = stop.Token;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var sandbox = SandboxOf(request);
            var previous = CopilotSdkProviderState.Read(request.State.ProviderState);
            // The journal may have left earlier messages unread. Use its verified counts when this is
            // the very session they belong to; reconstruct the history only for a new session or a branch.
            var earlier = !standalone && request.State.ProviderBranch is null && request.EarlierConversation is { Messages: null } prefix
                ? CopilotSdkProviderState.Read(prefix.State.ProviderState) : null;
            if (earlier is not null && (previous?.SessionId != earlier.SessionId || previous.Users < earlier.Users ||
                previous.Assistants != earlier.Assistants + request.Conversation.Count(m => m.Role == AgentConversationRole.Assistant) ||
                previous.Users > earlier.Users + HarnessHistory.WithoutTrailingUserMessages(request.Conversation).Count(m => m.Role == AgentConversationRole.User))) earlier = null;
            var conversation = earlier is null ? await AgentEarlierConversation.GetWholeConversationAsync(request, ct).ConfigureAwait(false) : request.Conversation;
            var users = (earlier?.Users ?? 0) + conversation.Count(m => m.Role == AgentConversationRole.User);
            var assistants = (earlier?.Assistants ?? 0) + conversation.Count(m => m.Role == AgentConversationRole.Assistant);
            var prior = HarnessHistory.WithoutTrailingUserMessages(conversation);
            var interactive = !standalone && conversation.LastOrDefault(m => m.Role == AgentConversationRole.User)?.IsInteractiveUserInput == true;
            if (_session is not null && (request.State.ProviderBranch is not null || users < _users || assistants < _assistants ||
                _request?.WorkingDirectory != request.WorkingDirectory || !Equals(_request?.Environment, request.Environment) ||
                _request?.ProcessHost?.Key != request.ProcessHost?.Key || (_turn is null && interactive != _interactive) ||
                (_turn is not null && _request?.RunId != request.RunId)))
            {
                await AbortAsync().ConfigureAwait(false);
                await CloseAsync().ConfigureAwait(false);
            }
            _request = request;
            var exposed = CopilotSdkToolBridge.Exposed(standalone ? [] : request.Tools);
            var toolsChanged = exposed.Count != _tools.Count || exposed.Any(pair => !_tools.TryGetValue(pair.Key, out var old) || old.Spec != pair.Value.Spec);
            _tools = exposed;
            var instructions = Instructions(request);
            var hash = HarnessInstructions.Hash(instructions);
            string? preamble = null;
            if (_session is null)
            {
                var priorUsers = (earlier?.Users ?? 0) + prior.Count(m => m.Role == AgentConversationRole.User);
                var resume = !standalone && request.State.ProviderBranch is null && previous?.Assistants == assistants && previous.Users <= priorUsers ? previous : null;
                _users = resume?.Users ?? priorUsers;
                _instructions = null;
                _instructionsHash = resume?.Instructions ?? hash;
                if (resume is null) preamble = HarnessHistory.CreatePreviousConversation(prior);
                await OpenAsync(request, resume?.SessionId, instructions, sandbox, interactive, ct).ConfigureAwait(false);
            }
            else
            {
                await SetPermissionModeAsync(request.PermissionMode, ct, onlyIfChanged: true).ConfigureAwait(false);
                if (toolsChanged) await _session.SetToolsAsync(CopilotSdkToolBridge.Wrap(_tools, InvokeAsync), ct).ConfigureAwait(false);
                await SwitchModelAsync(request, ct).ConfigureAwait(false);
            }
            if (hash != _instructionsHash) preamble = HarnessInstructions.CreateUpdate(_instructions, instructions, "your appended CodeAlta instructions");
            var newMessages = conversation.Where(m => m.Role == AgentConversationRole.User).Skip(_users - (earlier?.Users ?? 0)).ToArray();
            var sent = true;
            if (_turn is null)
            {
                _bridge.ForgetCompleted();
                _turn = new(_session!, _bridge, name => _tools.ContainsKey(name), standalone, _lifetime.Token);
                _turn.Start(Prompt(newMessages, preamble, false));
            }
            else
            {
                if (newMessages.Length > 0 || preamble is not null)
                {
                    sent = _turn.CanInterject;
                    if (sent) await _session!.SendAsync(Prompt(newMessages, preamble, true), ct).ConfigureAwait(false);
                }
                // Supply the actual result recorded by CodeAlta (including permission denials), only after
                // refreshing the definitions: a tool activated by this call is visible on the next model step.
                _turn.SupplyResults(conversation);
            }
            if (sent)
            {
                _users = users;
                _instructions = instructions;
                _instructionsHash = hash;
            }
            var response = await _turn.ReadAsync(update, status, ct).ConfigureAwait(false);
            if (_turn.Finished)
            {
                await _turn.DisposeAsync().ConfigureAwait(false);
                _turn = null;
                if (!sent && newMessages.Length > 0) response = response with { RequiresProviderFollowUp = true };
            }
            _assistants = assistants + (response.AssistantMessage.Parts.Count > 0 || !response.RequiresProviderFollowUp ? 1 : 0);
            return standalone ? response : response with { ProviderSessionId = _session!.Id, ProviderState = new CopilotSdkProviderState(CopilotSdkPlugin.PluginId, _session.Id, _users, _assistants, _instructionsHash).ToJson() };
        }
        catch (Exception ex)
        {
            await AbortAsync().ConfigureAwait(false);
            await CloseAsync().ConfigureAwait(false);
            if (ex is RemoteRpcException rpc) throw RpcFailure(rpc);
            if (ex is CopilotSdkSignedOutException) throw new AgentProviderFailureException(ex.Message, new(AgentFailureKind.Auth));
            throw;
        }
        finally { _gate.Release(); }
    }

    private static AgentSandboxSpecification? SandboxOf(AgentTurnRequest request) => request.ProcessHost switch
    {
        null => null,
        IAgentSandboxProcessHost { SandboxSpecification: { } specification } => specification,
        _ => throw new NotSupportedException("The Copilot SDK provider requires a resolved native sandbox policy from the process host."),
    };

    private static SandboxConfig SandboxConfigOf(AgentSandboxSpecification spec) => new()
    {
        Enabled = true, AddCurrentWorkingDirectory = spec.ReadWritePaths.Count == 0, AllowTempStorage = false,
        AllowBypass = spec.AllowBypass, AllowDevToolAccess = spec.AllowDevToolAccess, SandboxMcpServers = true, SandboxExtensions = true, SandboxLspServers = true,
        UserPolicy = new()
        {
            Filesystem = new() { ReadwritePaths = [.. spec.ReadWritePaths], ReadonlyPaths = [.. spec.ReadOnlyPaths], DeniedPaths = [.. spec.DeniedPaths] },
            Network = new()
            {
                AllowOutbound = spec.AllowOutboundNetwork, AllowLocalNetwork = spec.AllowLocalNetwork,
                AllowedHosts = spec.AllowedHosts is null ? null : [.. spec.AllowedHosts.Union(["api.githubcopilot.com", "*.githubcopilot.com", "api.github.com", "github.com"], StringComparer.OrdinalIgnoreCase)],
                // The SDK's local toggle covers loopback, not private or link-local destinations.
                BlockedHosts = spec.AllowLocalNetwork ? null : ["0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12", "192.168.0.0/16", "224.0.0.0/3", "::/128", "::1/128", "fc00::/7", "fe80::/10", "fec0::/10", "ff00::/8"],
            },
        },
    };

    private Task<AgentToolResult> InvokeAsync(ToolInvocation call, CancellationToken ct) => _turn?.InvokeAsync(call, ct) ?? Task.FromResult(HarnessToolCallBridge.Failure("No active Copilot turn."));

    private async Task OpenAsync(AgentTurnRequest request, string? resumeId, string instructions, AgentSandboxSpecification? sandbox, bool interactive, CancellationToken ct)
    {
        var cwd = sandbox?.WorkingDirectory ?? request.WorkingDirectory ?? Directory.CreateDirectory(options.ProbeDirectory).FullName;
        _client = await options.StartAsync(cwd, ct, request.Environment, sandbox?.Environment).ConfigureAwait(false);
        SessionOptionsBase config = resumeId is null ? new CreateSessionOptions() : new ResumeSessionOptions { ContinuePendingWork = false };
        var selection = ModelOptionsOf(request);
        config.Model = _model = request.ModelId;
        config.Inference.ReasoningEffort = _effort = selection.ReasoningEffort;
        config.Inference.ContextTier = _contextTier = selection.ContextTier;
        config.WorkingDirectory = cwd;
        config.SystemMessage = new() { Mode = SystemMessageMode.Append, Content = instructions };
        config.Instructions.SkipCustomInstructions = true;
        config.Events.Streaming = true;
        config.Permissions.OnRequest = DecideAsync;
        config.Permissions.Mode = MapSdkPermissionMode(request.PermissionMode);
        if (sandbox is not null) config.Permissions.Sandbox = SandboxConfigOf(sandbox);
        config.GitHub = options.SessionGitHub(_lifetime.Token);
        config.GitHub.InteractiveUser = _interactive = interactive;
        (_fusionTier, _autoTier) = (selection.FusionTier, selection.AutoTier);
        if (_fusionTier is not null || _autoTier is not null)
            config.GitHub.Capi = new() { FusionTier = _fusionTier, AutoTier = _autoTier };
        config.Hooks.Handlers = Hooks();
        config.Hooks.EnableRepositoryHooks = false;
        config.EnableConfigDiscovery = false;
        config.Tools.Definitions = CopilotSdkToolBridge.Wrap(_tools, InvokeAsync);
        config.Tools.ExcludedTools = [.. NativeExclusions().Select(name => "builtin:" + name)];
        if (standalone) { config.Tools.AvailableTools = []; config.Tools.ExcludedTools = null; }
        await _modeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _session = await _client.OpenAsync(config, resumeId, ct).ConfigureAwait(false);
            ApplyMode(request.PermissionMode, _session.PermissionModeResult);
        }
        finally { _modeGate.Release(); }
        // An omitted tier on resume restores the thread's last committed tier, not the provider default.
        if (resumeId is not null && selection.ResetAutoTier) await _session.SetAutoTierAsync(null, ct).ConfigureAwait(false);
    }

    private SetModelOptions ModelOptionsOf(AgentTurnRequest request)
    {
        var selection = new SetModelOptions { ReasoningEffort = request.ReasoningEffort?.ToString().ToLowerInvariant(), ContextTier = ContextTierOf(request) };
        if (request.ModelId is not { } model) return selection;
        if (CopilotSdkModels.IsFusion(model))
            selection.FusionTier = CopilotSdkModels.ParseFusionTier(options.ModelOptions.Selected(model, CopilotSdkModels.FusionOption, request.ModelInfo));
        else if (CopilotSdkModels.IsAuto(model) &&
            options.ModelOptions.Selected(model, CopilotSdkModels.AutoOption, request.ModelInfo) is { } auto && !string.IsNullOrWhiteSpace(auto))
        {
            if (auto == "default") selection.ResetAutoTier = true;
            else selection.AutoTier = new AutoTier(auto);
        }
        return selection;
    }

    private async Task SwitchModelAsync(AgentTurnRequest request, CancellationToken ct)
    {
        var selection = ModelOptionsOf(request);
        if (request.ModelId is { } model)
        {
            if (!string.Equals(_model, model, StringComparison.OrdinalIgnoreCase) || _effort != selection.ReasoningEffort || _contextTier != selection.ContextTier)
                await _session!.SetModelAsync(model, selection, ct).ConfigureAwait(false);
            else if (selection.FusionTier is { } tier && _fusionTier != tier)
                await _session!.SetFusionTierAsync(tier, ct).ConfigureAwait(false);
            else if (CopilotSdkModels.IsAuto(model) && _autoTier != selection.AutoTier)
                await _session!.SetAutoTierAsync(selection.AutoTier, ct).ConfigureAwait(false);
        }
        (_model, _effort, _contextTier, _fusionTier, _autoTier) = (request.ModelId, selection.ReasoningEffort, selection.ContextTier, selection.FusionTier, selection.AutoTier);
    }

    private static string Instructions(AgentTurnRequest request) => """
        # CodeAlta
        You are running in CodeAlta. Use your own file, search, and shell tools wherever the instructions below name CodeAlta's built-in tools (for example read_file, write_file, replace_in_file, grep, list_dir, or shell_command).
        CodeAlta's other tools are called directly by name. When `alta` is available, `alta <command>` means a call to the `alta` tool with those arguments, never a shell command. Use it for CodeAlta operations, including session delegation.
        """ + "\n\n" + AgentInstructionText.Compose(request);

    private static ContextTier? ContextTierOf(AgentTurnRequest request) => request.ModelInfo?.ContextSizes is { Count: > 1 } sizes
        ? request.ContextSize > sizes[0] ? ContextTier.LongContext : ContextTier.Default : null;

    private IEnumerable<string> NativeExclusions()
    {
        if (_tools.ContainsKey("alta") || _request?.DisabledTools?.Contains("shell_command") == true)
            foreach (var name in (string[])["task", "read_agent", "write_agent", "list_agents", "send_inbox"]) yield return name;
        if (_request?.DisabledTools?.Contains("shell_command") == true)
            foreach (var name in (string[])["bash", "powershell", "read_bash", "write_bash", "stop_bash", "read_powershell", "write_powershell", "stop_powershell"]) yield return name;
    }

    private bool IsExcluded(string name) => NativeExclusions().Contains(name, StringComparer.Ordinal) || _request?.DisabledTools?.Contains(NormalizeName(name)) == true || AgentToolPatterns.IsDisabled(name, _request?.DisabledToolPatterns)
        || (_request?.DisabledTools?.Contains("shell_command") == true && !_tools.ContainsKey(name) && name is not ("view" or "grep" or "glob" or "edit" or "create"));

    internal static string NormalizeName(string name) => name switch { "bash" or "powershell" => "shell_command", "view" => "read_file", "create" => "write_file", "edit" => "replace_in_file", _ => HarnessToolCallBridge.SanitizeName(name) };

    private MessageOptions Prompt(IReadOnlyList<AgentConversationMessage> messages, string? preamble, bool steer)
    {
        List<string> texts = [];
        List<Attachment> attachments = [];
        foreach (var part in messages.SelectMany(message => message.Parts))
        {
            switch (part)
            {
                case AgentMessagePart.Text text: texts.Add(text.Value); break;
                case AgentMessagePart.Uri uri: texts.Add(uri.Value); break;
                case AgentMessagePart.Data image when image.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase):
                    attachments.Add(new AttachmentBlob { MimeType = image.MediaType, Data = image.Base64Data, DisplayName = image.Name }); break;
            }
        }
        var prompt = string.Join("\n\n", texts);
        var message = new MessageOptions { Prompt = preamble is null ? prompt : preamble + "\n\n" + prompt, DisplayPrompt = preamble is null ? null : prompt, Attachments = attachments.Count == 0 ? null : attachments, Mode = steer ? "immediate" : null };
        // A replay, instruction update, background prompt or mixed batch must never mint authority as a human message.
        message.Source = preamble is not null || messages.Count == 0 ? MessageSource.System
            : !standalone && messages.All(m => m.IsInteractiveUserInput) ? MessageSource.User : MessageSource.Automation(_request!.RunId.Value);
        // HydraFusion rejects structured response formats before admission, including on a steering message.
        if (CopilotSdkModels.IsFusion(_model)) message.ResponseSchema = null;
        return message;
    }

    public async Task<AgentCompactionOutcome> CompactAsync(AgentTurnRequest request, CancellationToken cancellationToken)
    {
        var sandbox = SandboxOf(request);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        var ct = stop.Token;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_turn is not null) return new(false, "The Copilot turn is still active.");
            if (_session is not null && _request?.ProcessHost?.Key != request.ProcessHost?.Key) await CloseAsync().ConfigureAwait(false);
            if (_session is null)
            {
                if (CopilotSdkProviderState.Read(request.State.ProviderState) is not { } state || request.State.ProviderBranch is not null) return new(true, "Copilot has no context to compact.");
                _request = request;
                _users = state.Users;
                _assistants = state.Assistants;
                _instructionsHash = state.Instructions;
                _tools = CopilotSdkToolBridge.Exposed(request.Tools);
                await OpenAsync(request, state.SessionId, Instructions(request), sandbox, false, ct).ConfigureAwait(false);
            }
            var compacted = await _session!.CompactAsync(request.CompactionInstructions, ct).ConfigureAwait(false);
            return new(compacted.Success, compacted.Success ? $"Compacted Copilot context ({compacted.TokensRemoved} tokens removed)." : "Copilot did not compact its context.");
        }
        catch (Exception ex)
        {
            await CloseAsync().ConfigureAwait(false);
            if (ex is RemoteRpcException rpc) throw RpcFailure(rpc);
            throw;
        }
        finally { _gate.Release(); }
    }

    private static AgentProviderFailureException RpcFailure(RemoteRpcException ex) => new(
        ex.ErrorData is { ValueKind: JsonValueKind.Object } data && data.TryGetProperty("code", out var code)
            && code.ValueKind == JsonValueKind.String && code.ValueEquals("managed_sandbox_policy_conflict")
            ? "Copilot refused the session sandbox because it conflicts with your organization's managed sandbox policy."
            : $"Copilot RPC failed (code {ex.ErrorCode}).", new(AgentFailureKind.Other));

    private async Task AbortAsync()
    {
        if (_session is null || _turn is null) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await _session.AbortAsync(timeout.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or RemoteRpcException or ObjectDisposedException) { }
    }

    private async Task CloseAsync()
    {
        // A live setMode RPC may be running outside the turn gate. Finish it before disposing its transport.
        ICopilotSdkSession? closing;
        await _modeGate.WaitAsync().ConfigureAwait(false);
        try { closing = _session; _session = null; }
        finally { _modeGate.Release(); }
        try
        {
            if (_turn is not null) { await _turn.DisposeAsync().ConfigureAwait(false); _turn = null; }
            if (closing is not null)
            {
                var id = closing.Id;
                await closing.DisposeAsync().ConfigureAwait(false);
                if (standalone && _client is not null) await _client.DeleteAsync(id, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            if (_client is not null) { await _client.DisposeAsync().ConfigureAwait(false); _client = null; }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _lifetime.CancelAsync().ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await AbortAsync().ConfigureAwait(false); await CloseAsync().ConfigureAwait(false); }
        finally { _gate.Release(); _lifetime.Dispose(); }
    }
}
