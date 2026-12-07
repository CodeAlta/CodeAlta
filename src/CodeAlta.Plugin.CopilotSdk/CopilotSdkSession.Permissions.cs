using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Tools;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace CodeAlta.Plugin.CopilotSdk;

internal sealed partial class CopilotSdkSession
{
    public static IReadOnlyList<string> PermissionModes { get; } = Array.AsReadOnly<string>(["default", "acceptEdits", "assisted", "bypassPermissions"]);
    private readonly SemaphoreSlim _modeGate = new(1, 1);
    private string? _requestedMode;
    private bool _modeKnown;

    private static PermissionMode MapSdkPermissionMode(string? mode) => mode switch
    {
        "assisted" => PermissionMode.Assisted,
        "bypassPermissions" => PermissionMode.AllowAll,
        _ => PermissionMode.Manual,
    };

    private bool ApplyMode(string? requested, PermissionsSetModeResult? result)
    {
        var applied = result is { Success: true, Reason: not "managed_policy" } && result.Mode == MapSdkPermissionMode(requested);
        // A narrower runtime mode can be honored in the callback. A wider or unknown native mode cannot:
        // the runtime can approve an action without ever calling us.
        _mode = applied ? requested : result?.Mode == PermissionMode.Manual ? "default"
            : result?.Mode == PermissionMode.Assisted && requested == "bypassPermissions" ? "assisted"
            : throw new AgentProviderFailureException("Copilot did not confirm a permission mode within the session's requested permissions.", new(AgentFailureKind.Other));
        _modeKnown = true;
        _requestedMode = requested;
        return applied;
    }

    public async Task<bool> SetPermissionModeAsync(string? mode, CancellationToken ct, bool onlyIfChanged = false)
    {
        // A live change must not wait for the turn gate: the turn may itself be waiting for a permission decision.
        await _modeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_session is null) return false;
            if (onlyIfChanged && _modeKnown && mode == _requestedMode) return _mode == mode;
            _mode = "default"; // No local shortcut while the outcome is unknown.
            _modeKnown = false;
            return ApplyMode(mode, await _session.SetPermissionModeAsync(MapSdkPermissionMode(mode), ct).ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            await AbortAsync().ConfigureAwait(false);
            if (ex is RemoteRpcException rpc) throw RpcFailure(rpc);
            throw;
        }
        finally { _modeGate.Release(); }
    }

    private async Task<PermissionDecision> DecideAsync(PermissionRequest permission, PermissionInvocation invocation)
    {
        var request = _request;
        var turn = _turn;
        if (standalone || request is null || turn is null) return PermissionDecision.UserNotAvailable();
        if (permission is PermissionRequestShell && request.DisabledTools?.Contains("shell_command") == true) return PermissionDecision.Reject("Shell commands are disabled.");
        if (permission is PermissionRequestMemory && request.DisableNativeMemory) return PermissionDecision.Reject("CodeAlta Memory manages persistent memories for this session; use `alta memory` instead.");
        if (permission is PermissionRequestWrite file && request.WriteGuard is { } guard && guard.Check(Path.GetFullPath(file.ResolvedPath ?? file.FileName, request.WorkingDirectory ?? options.ProbeDirectory)) is { } refusal) return PermissionDecision.Reject(refusal);
        var assessment = invocation.AssistedApprovalAssessment;
        var bypass = permission is PermissionRequestShell { RequestSandboxBypass: true } or PermissionRequestRead { RequestSandboxBypass: true }
            or PermissionRequestWrite { RequestSandboxBypass: true } or PermissionRequestUrl { RequestSandboxBypass: true };
        if (bypass && request.ProcessHost is IAgentSandboxProcessHost { SandboxSpecification.AllowBypass: false }) return PermissionDecision.Reject("The sandbox does not allow exceptions.");
        var mode = _mode;
        var requiresUser = permission.ManagedApprovalRequired == true || bypass || mode is "assisted" or "default"
            || assessment is AssistedApprovalAssessmentCompleted or AssistedApprovalAssessmentExcluded or AssistedApprovalAssessmentFailed;
        if (!requiresUser && (mode == "bypassPermissions" || (mode == "acceptEdits" && permission is PermissionRequestWrite))) return PermissionDecision.ApproveOnce();
        var run = _run;
        if (run is null) return PermissionDecision.UserNotAvailable();
        var id = invocation.RequestId ?? Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        AgentPermissionRequest prompt = permission switch
        {
            PermissionRequestShell shell => new AgentCommandPermissionRequest(request.ProviderId, sessionId, now, run.RunId, id, null, shell.FullCommandText, shell.ResolvedWorkingDirectory ?? request.WorkingDirectory ?? options.ProbeDirectory, null, Review(shell.Intention), null, null, null) { OutsideSandbox = bypass && shell.RequestSandboxPermissive != true },
            PermissionRequestWrite write => new AgentFileChangePermissionRequest(request.ProviderId, sessionId, now, run.RunId, id, write.ResolvedPath ?? write.FileName, Review(write.Intention)),
            _ => new AgentGenericPermissionRequest(request.ProviderId, sessionId, now, run.RunId, id, "providerAction", EmptyObject) { ReviewDescription = Review(Describe(permission)) },
        };
        var answer = await run.OnPermissionRequest(prompt with { RequiresUserDecision = requiresUser, DenialTakesFeedback = true }, turn.Token).ConfigureAwait(false);
        if (answer.Source == AgentPermissionDecisionSource.Unattended || answer.Kind == AgentPermissionDecisionKind.Cancel || (requiresUser && answer.Source != AgentPermissionDecisionSource.User)) return PermissionDecision.UserNotAvailable();
        var decision = answer.Kind is AgentPermissionDecisionKind.AllowOnce or AgentPermissionDecisionKind.AllowAlways or AgentPermissionDecisionKind.AllowForSession ? PermissionDecision.ApproveOnce() : PermissionDecision.Reject(answer.UserFeedback ?? answer.Reason);
        if (answer.Source == AgentPermissionDecisionSource.User)
            decision.DecisionContext = new() { Source = PermissionDecisionSource.HumanResponse, ResponseCapability = PermissionResponseCapability.Interactive, Outcome = PermissionDecisionOutcome.PromptedUser, Surface = PermissionDecisionSurface.Sdk };
        return decision;

        string Review(string reason)
        {
            var note = assessment switch
            {
                AssistedApprovalAssessmentCompleted { Rationale: { } why } when !string.IsNullOrWhiteSpace(why) => "Copilot review: " + Concise(why),
                AssistedApprovalAssessmentExcluded excluded => "Copilot cannot auto-approve: " + Concise(excluded.Reason),
                AssistedApprovalAssessmentFailed failed => "Copilot review failed: " + Concise(failed.Reason),
                _ => null,
            };
            if (bypass) reason += " Requests a sandbox exception.";
            return note is null ? reason : $"{reason} — {note}";
        }
    }

    private static string Concise(string text) => text.Length <= 400 ? text.Trim() : text[..397].Trim() + "...";

    private static string Describe(PermissionRequest permission) => permission switch
    {
        PermissionRequestRead read => $"Read {read.Path}: {read.Intention}",
        PermissionRequestUrl url => $"Access {url.Url}: {url.Intention}",
        PermissionRequestMcp mcp => $"Call {mcp.ServerName}/{mcp.ToolName}: {mcp.Args}",
        PermissionRequestCustomTool tool => $"Call {tool.ToolName}: {tool.Args}",
        PermissionRequestHook hook => $"Run hook for {hook.ToolName}: {hook.HookMessage}",
        PermissionRequestMemory memory => $"{memory.Action} memory: {memory.Fact}",
        PermissionRequestWorkflow workflow => $"Run workflow {workflow.Name}: {workflow.Description}",
        PermissionRequestExtensionLaunch extension => $"Launch extension {extension.ExtensionName}",
        PermissionRequestExtensionManagement extension => $"{extension.Operation} extension {extension.ExtensionName}",
        PermissionRequestExtensionEnvAccess extension => $"Give {extension.ExtensionName} access to {string.Join(", ", extension.EnvironmentVariables)}",
        _ => $"Copilot requests {permission.Kind} permission.",
    };

    private SessionHooks Hooks() => new()
    {
        OnPreToolUse = async (input, _) =>
        {
            if (_turn is not { } turn || standalone || IsExcluded(input.ToolName)) return new() { PermissionDecision = "deny", PermissionDecisionReason = "Not available in this CodeAlta session." };
            if (_tools.ContainsKey(input.ToolName)) return null; // Host tools pass through their own interceptor.
            try
            {
                var call = HookCall(input.ToolName, input.ToolCallId, input.ToolArgs, input.WorkingDirectory, AgentToolHookCapabilities.Block);
                string? block = null;
                if (call.ShellCommand is { } shell && _request?.CommandGuard is { } check) block = await check(shell.Command, shell.WorkingDirectory, turn.Token).ConfigureAwait(false);
                if (block is null && input.ToolName is "edit" or "create" && _request?.WriteGuard is { } guard)
                    block = input.ToolArgs is { ValueKind: JsonValueKind.Object } args && args.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String
                        ? guard.Check(Path.GetFullPath(path.GetString()!, input.WorkingDirectory)) : "The write target is unknown.";
                if (block is null && _request?.ToolInterceptor is { } interceptor) block = (await interceptor.BeforeToolCallAsync(call, turn.Token).ConfigureAwait(false)).BlockMessage;
                return block is null ? null : new() { PermissionDecision = "deny", PermissionDecisionReason = block };
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return new() { PermissionDecision = "deny", PermissionDecisionReason = "CodeAlta could not check this tool call." }; }
        },
        OnPostToolUse = async (input, _) => { await ObserveAsync(input.ToolName, input.ToolCallId, input.ToolArgs, input.WorkingDirectory, input.ToolResult?.ToString() ?? "", true).ConfigureAwait(false); return null; },
        OnPostToolUseFailure = async (input, _) => { await ObserveAsync(input.ToolName, input.ToolCallId, input.ToolArgs, input.WorkingDirectory, input.Error, false).ConfigureAwait(false); return null; },
    };

    private AgentToolHookCall HookCall(string name, string? id, JsonElement? arguments, string cwd, AgentToolHookCapabilities capabilities)
        => AgentToolHookCall.Create(new(_request!.ProviderId, sessionId, id ?? name, NormalizeName(name), CopilotSdkToolBridge.Arguments(name, arguments)), null, cwd, capabilities, runByAgent: true);

    private async Task ObserveAsync(string name, string? id, JsonElement? args, string cwd, string text, bool success)
    {
        if (_request?.ToolInterceptor is { } interceptor && !_tools.ContainsKey(name) && _turn is { } turn)
            await interceptor.AfterToolCallAsync(HookCall(name, id, args, cwd, AgentToolHookCapabilities.None), new(success, [new AgentToolResultItem.Text(text)], success ? null : text), turn.Token).ConfigureAwait(false);
    }
}
