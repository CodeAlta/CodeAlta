using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.Extensions.AI;

namespace CodeAlta.Plugin.CopilotSdk;

// Only the process boundary is replaced by tests. Configuration and SDK event/permission types are real.
internal interface ICopilotSdkClientFactory
{
    Task<ICopilotSdkClient> StartAsync(CopilotClientOptions options, CancellationToken ct);
}

internal interface ICopilotSdkClient : IAsyncDisposable
{
    Task<GetAuthStatusResponse> AuthAsync(CancellationToken ct);
    Task<ModelList> ModelsAsync(CancellationToken ct);
    Task<ICopilotSdkSession> OpenAsync(SessionOptionsBase options, string? resumeId, CancellationToken ct);
    Task DeleteAsync(string id, CancellationToken ct);
}

internal interface ICopilotSdkSession : IAsyncDisposable
{
    string Id { get; }
    PermissionsSetModeResult? PermissionModeResult { get; }
    Task<PermissionsSetModeResult> SetPermissionModeAsync(PermissionMode mode, CancellationToken ct);
    Task<PermissionsCapabilities> GetPermissionCapabilitiesAsync(CancellationToken ct);
    IDisposable Subscribe(Action<SessionEvent> receive);
    Task SendAndWaitAsync(MessageOptions message, CancellationToken ct);
    Task SendAsync(MessageOptions message, CancellationToken ct);
    Task SetToolsAsync(ICollection<AIFunctionDeclaration> tools, CancellationToken ct);
    Task SetModelAsync(string model, SetModelOptions options, CancellationToken ct);
    Task<ModelSwitchAutoTierResult> SetFusionTierAsync(FusionTier tier, CancellationToken ct);
    Task<ModelSwitchAutoTierResult> SetAutoTierAsync(AutoTier? tier, CancellationToken ct);
    Task<HistoryCompactResult> CompactAsync(string? instructions, CancellationToken ct);
    Task AbortAsync(CancellationToken ct);
}

internal sealed class CopilotSdkClientFactory : ICopilotSdkClientFactory
{
    public async Task<ICopilotSdkClient> StartAsync(CopilotClientOptions options, CancellationToken ct)
    {
        var client = new CopilotClient(options);
        try
        {
            await client.StartAsync(ct).ConfigureAwait(false);
            return new Client(client);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class Client(CopilotClient client) : ICopilotSdkClient
    {
        public Task<GetAuthStatusResponse> AuthAsync(CancellationToken ct) => client.GetAuthStatusAsync(ct);
        public Task<ModelList> ModelsAsync(CancellationToken ct) => client.Rpc.Models.ListAsync(new(), ct);
        public async Task<ICopilotSdkSession> OpenAsync(SessionOptionsBase options, string? resumeId, CancellationToken ct) => new Session(resumeId is null
            ? await client.CreateSessionAsync((CreateSessionOptions)options, ct).ConfigureAwait(false)
            : await client.ResumeSessionAsync(resumeId, (ResumeSessionOptions)options, ct).ConfigureAwait(false));
        public Task DeleteAsync(string id, CancellationToken ct) => client.DeleteSessionAsync(id, ct);
        public ValueTask DisposeAsync() => client.DisposeAsync();
    }

    private sealed class Session(CopilotSession session) : ICopilotSdkSession
    {
        public string Id => session.SessionId;
        public PermissionsSetModeResult? PermissionModeResult => session.PermissionModeResult;
        public Task<PermissionsSetModeResult> SetPermissionModeAsync(PermissionMode mode, CancellationToken ct) => session.Rpc.Permissions.SetModeAsync(mode, cancellationToken: ct);
        public Task<PermissionsCapabilities> GetPermissionCapabilitiesAsync(CancellationToken ct) => session.Rpc.Permissions.GetCapabilitiesAsync(ct);
        public IDisposable Subscribe(Action<SessionEvent> receive) => session.On(receive);
        public Task SendAndWaitAsync(MessageOptions message, CancellationToken ct) => session.SendAndWaitAsync(message, Timeout.InfiniteTimeSpan, ct);
        public Task SendAsync(MessageOptions message, CancellationToken ct) => session.SendAsync(message, ct);
        public Task SetToolsAsync(ICollection<AIFunctionDeclaration> tools, CancellationToken ct) => session.SetToolsAsync(tools, ct);
        public Task SetModelAsync(string model, SetModelOptions options, CancellationToken ct) => session.SetModelAsync(model, options, ct);
        public Task<ModelSwitchAutoTierResult> SetFusionTierAsync(FusionTier tier, CancellationToken ct) => session.SetFusionTierAsync(tier, ct);
        public Task<ModelSwitchAutoTierResult> SetAutoTierAsync(AutoTier? tier, CancellationToken ct) => session.SetAutoTierAsync(tier, ct);
        public Task<HistoryCompactResult> CompactAsync(string? instructions, CancellationToken ct) => session.Rpc.History.CompactAsync(new() { CustomInstructions = instructions }, ct);
        public Task AbortAsync(CancellationToken ct) => session.AbortAsync(ct);
        public ValueTask DisposeAsync() => session.DisposeAsync();
    }
}
