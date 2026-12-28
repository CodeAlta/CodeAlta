using System.Globalization;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Fleet.Protocol;
using CodeAlta.Fleet.Server;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Fleet.NodeApi;

public sealed partial class FleetNodeService
{
    private const int MaxSelectionKeyLength = 256;

    // Reads the idle provider-selection context of a session on this node, keeping only the providers that are
    // enabled, in the session's space, ready on this node, and allowed for this caller and organization policy.
    private async Task<FleetSessionProviderChoices> SessionProviderChoicesAsync(FleetNodeCall call, FleetSessionRef parameters, CancellationToken cancellationToken)
    {
        var sessionId = RequireSessionId(parameters.SessionId);
        await RequireSwitchAccessAsync(sessionId, cancellationToken).ConfigureAwait(false);
        RequireNotHalted();
        await PrepareProvidersAsync(cancellationToken).ConfigureAwait(false);
        var session = await RequireViewedSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (_host.RuntimeService.IsScriptChildBusy(sessionId))
            return new FleetSessionProviderChoices("busy", sessionId, null, null, null, null, []);

        var context = await _host.Commands.GetProviderSelectionAsync(sessionId).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (context is null)
            return new FleetSessionProviderChoices("unavailable", sessionId, null, null, null, null, []);

        var space = await _host.SpaceCatalog.ResolveSessionSpaceAsync(session.SpaceId, session.ProjectRef, cancellationToken).ConfigureAwait(false);
        var ready = _host.ModelProviderInitializationService.CurrentStates
            .Where(static state => state.Descriptor.IsEnabled && state.Availability == ModelProviderAvailability.Ready)
            .ToDictionary(static state => state.ProviderId.Value, StringComparer.Ordinal);
        var offered = new List<FleetSessionProviderChoice>(Math.Min(context.Providers.Count, MaxListedProviders));
        foreach (var provider in context.Providers)
        {
            if (offered.Count >= MaxListedProviders) break;
            if (!ready.TryGetValue(provider.ProviderId.Value, out var state)) continue;
            var decision = await CheckSwitchAsync(call.Device, session, provider, space.Id, state.SelectedModelId, cancellationToken).ConfigureAwait(false);
            if (decision.Refusal is not null) continue;

            offered.Add(new FleetSessionProviderChoice(
                provider.ProviderId.Value,
                string.IsNullOrWhiteSpace(provider.DisplayName) ? provider.ProviderId.Value : provider.DisplayName)
            {
                Type = string.IsNullOrWhiteSpace(provider.ProviderType) ? null : provider.ProviderType,
            });
        }

        await RequireSwitchAccessAsync(sessionId, cancellationToken).ConfigureAwait(false);
        RequireNotHalted();
        return new FleetSessionProviderChoices("ok", sessionId, context.RuntimeInstanceId, context.AttachmentGeneration,
            context.ProviderKey, context.Revision, offered);
    }

    // Switches an idle session to another ready provider on this node, bound to the exact runtime instance, attachment
    // generation, expected provider and revision observed by sessions.provider.choices. A retry with the same
    // idempotency key returns the first result.
    private async Task<FleetSelectProviderResult> SelectSessionProviderAsync(FleetNodeCall call, FleetSelectProviderParams parameters, CancellationToken cancellationToken)
    {
        RequireSessionId(parameters.SessionId);
        if (parameters.RuntimeInstanceId == Guid.Empty
            || parameters.AttachmentGeneration is <= 0
            || !IsSelectionKey(parameters.ExpectedProviderKey)
            || !IsSelectionKey(parameters.ProviderKey)
            || !IsRevision(parameters.Revision))
        {
            throw new FleetException(FleetErrorCodes.InvalidParams, null, "Switching providers requires the runtime, expected provider, revision and target provider of sessions.provider.choices.");
        }

        // A replay still requires access to the session. A stop prevents new work, not the receipt of a committed switch.
        await RequireSwitchAccessAsync(parameters.SessionId, cancellationToken).ConfigureAwait(false);
        return await Once(call, FleetNodeJsonContext.Default.FleetSelectProviderResult, () => SelectSessionProviderCoreAsync(call, parameters)).ConfigureAwait(false);
    }

    private async Task RequireSwitchAccessAsync(string sessionId, CancellationToken token)
    {
        if (_host.RuntimeService.Relinquishments.Read(sessionId) is { IsRelinquished: true }) throw SessionNotFound(sessionId);
        _ = await RequireRemoteSessionAsync(sessionId, token).ConfigureAwait(false);
    }

    private async Task<FleetSelectProviderResult> SelectSessionProviderCoreAsync(FleetNodeCall call, FleetSelectProviderParams parameters)
    {
        RequireWork();
        RequireNotHalted();
        var sessionId = parameters.SessionId;
        _ = await RequireViewedSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
        if (_hasQueuedSend(sessionId)) return new(SessionViewChangeRefusedException.QueuePending);
        if (_host.RuntimeService.IsScriptChildBusy(sessionId)) return new("busy");
        if (_host.ModelProviderInitializationService.CurrentStates.Any(state => state.ProviderId.Value == parameters.ProviderKey
            && state.Availability is ModelProviderAvailability.Unknown or ModelProviderAvailability.Probing))
            await PrepareProvidersAsync(CancellationToken.None).ConfigureAwait(false);

        var expected = new OwnedProviderSelectionContext(sessionId, parameters.RuntimeInstanceId, parameters.AttachmentGeneration,
            parameters.ExpectedProviderKey, parameters.Revision, []);
        FleetException? denied = null;
        var status = await _host.Commands.SelectRemoteProviderAsync(expected, parameters.ProviderKey, async (session, target, space, token) =>
        {
            // Access, policy and the session mode may have changed during preparation. Check the actor's snapshot.
            try
            {
                var device = Authorize(call.Caller, Access.Drive);
                RequireOwnSession(device, parameters);
                var state = _host.ModelProviderInitializationService.CurrentStates.FirstOrDefault(value => value.ProviderId == target.ProviderId);
                if (state is not { Availability: ModelProviderAvailability.Ready, Descriptor.IsEnabled: true }) return ("provider_unavailable", null);
                var decision = await CheckSwitchAsync(device, session, target, space, state.SelectedModelId, token).ConfigureAwait(false);
                RequireNotHalted();
                denied = decision.Refusal;
                return (denied?.Error.Code, decision.Mode);
            }
            catch (FleetException exception)
            {
                denied = exception;
                return (exception.Error.Code, null);
            }
        }).ConfigureAwait(false);
        // Keep protocol errors distinct from command outcomes. Once forgets a failed call and replays an answered one.
        if (denied is not null) throw denied;
        if (status == "session_missing") throw SessionNotFound(sessionId);
        if (status is "ok" or "selected_cleanup_required")
            LogInfo($"{Capitalized(Who(call))} switched the provider of session {sessionId} from {parameters.ExpectedProviderKey} to {parameters.ProviderKey}.");
        return new(status);
    }

    private async ValueTask<(FleetException? Refusal, string? Mode)> CheckSwitchAsync(Identity.TrustedDevice? device,
        SessionViewDescriptor session, ModelProviderDescriptor target, string spaceId, string? selectedModel, CancellationToken token)
    {
        var key = target.ProviderId.Value;
        if (!AllowsProvider(device, target)) return (new FleetException(FleetErrorCodes.Forbidden, null, PersonalPlanRefusal(target)), null);
        if (await CheckOthersWorkProviderAsync(session, key, token).ConfigureAwait(false) is { } personal)
            return (new FleetException(FleetErrorCodes.Forbidden, null, personal), null);

        var rules = Policy?.RulesFor(spaceId);
        var model = selectedModel ?? target.DefaultModelId;
        if (rules is not null)
        {
            if (FleetPolicyGuard.Refusal(rules, target.ProviderType, key, model) is { } problem) return (Refused(problem), null);
            if (rules.Sandbox is not null || rules.Network is not null)
            {
                var next = await _host.RuntimeService.ResolveSandboxAsync(session.Sandbox, key, model, session.ProjectRef, spaceId, token).ConfigureAwait(false);
                var profile = next.Choice.Profile;
                // KeptSandboxAsync carries an inherited sandbox over when the new provider supplies none.
                if (profile is null && string.IsNullOrWhiteSpace(session.Sandbox))
                    profile = (await _host.RuntimeService.GetSessionSandboxAsync(session.SessionId, token).ConfigureAwait(false)).Choice.Profile;
                if (PolicySandboxProblem(profile, rules) is { } sandboxProblem) return (Refused(sandboxProblem), null);
            }
        }

        var own = session.PermissionMode ?? _host.RuntimeService.GetNewSessionPermissionMode(session.ResolvedProviderKey);
        var ceiling = rules?.PermissionMode is { } limit && SessionPermissionModes.Rank(limit) < SessionPermissionModes.Rank(own) ? limit : own;
        return TryPermissionMode(key, ceiling, out var mode) ? (null, mode)
            : (Refused($"The provider '{key}' offers no permission mode as narrow as '{ceiling}'."), null);
    }

    private static bool IsSelectionKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxSelectionKeyLength || value != value.Trim()) return false;
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsControl(value[i])) return false;
            if (char.IsSurrogate(value[i]) && (!char.IsHighSurrogate(value[i]) || ++i == value.Length || !char.IsLowSurrogate(value[i]))) return false;
        }

        return true;
    }

    private static bool IsRevision(string? value)
        => value is { Length: > 0 and <= 20 }
            && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            && parsed >= 0
            && parsed.ToString(CultureInfo.InvariantCulture) == value;
}
