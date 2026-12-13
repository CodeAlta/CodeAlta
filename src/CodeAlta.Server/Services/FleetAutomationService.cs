using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CodeAlta.Fleet.Protocol;
using CodeAlta.Fleet.Protocol.Api;
using CodeAlta.Server.Control;
using CodeAlta.Server.Storage;
using Microsoft.Extensions.Logging;

namespace CodeAlta.Server.Services;

/// <summary>
/// The automations a person gives the machines of the organization (<c>doc/fleet/orchestration.md</c>): a controller device
/// of that person signs each version for one of the person's machines, sealed for the machine and the person's controller
/// devices, and sends it with <c>PUT /api/v1/automations/{id}</c>; the server checks the signature and the facts it reads,
/// keeps the version, and delivers it as signed to its machine, now or when it connects
/// (<see cref="FleetAutomationMethods.Assigned"/>). The machine verifies it against its own anchored device list before it
/// takes it: the server alone cannot make it run anything. The machines claim their due times here and report their runs.
/// </summary>
internal sealed class FleetAutomationService
{
    /// <summary>
    /// Gets or sets who answers the approvals of the runs of an automation: by access control, its owner, the members of
    /// the team that owns it and who is granted them; the seam where on-call resolvers come too. Null: the person whose
    /// version the server holds.
    /// </summary>
    internal Func<AutomationRecord, FleetAutomationRunFact?, CancellationToken, Task<IReadOnlyList<string>>>? ApprovalRecipients { get; init; }

    /// <summary>
    /// Gets or sets whether a person who did not place an automation answers its approvals, and so takes its runs over: a
    /// member of the team that owns it, a person granted to approve it. Null: only the person who placed it. The machine
    /// checks it again against the signed access document.
    /// </summary>
    internal Func<AutomationRecord, string, CancellationToken, Task<bool>>? MayTakeOver { get; init; }

    /// <summary>Gets or sets the notifications of the people, which tell them a run waits for their approval; null tells nobody.</summary>
    internal NotificationService? Notifications { get; init; }

    /// <summary>The most runs kept per automation.</summary>
    internal const int RunsKept = 200;

    /// <summary>
    /// How long the run that took a due time or an event is kept, beyond the runs shown: what arbitrates the claims of the
    /// machines (one run per occurrence), longer than a machine keeps its own claims and than a schedule catches up. A due
    /// time at or before the latest one forgotten is not claimed any more: it can no longer be told whether a run took it.
    /// </summary>
    internal static readonly TimeSpan ClaimsKeptFor = TimeSpan.FromDays(60);

    /// <summary>The status of a run that waits for a person.</summary>
    internal const string WaitingStatus = "waiting";

    private const int MaxRunsPerReport = 100;
    // The latest runs of an automation a take-over is looked for in: a run that waits for a person is among its latest.
    private const int MaxRunsChecked = 1000;
    private const int MaxMessageLength = 500;
    private const int MaxRunIdLength = 128;
    private const int MaxOccurrenceLength = 256;
    private static readonly TimeSpan PushTimeout = TimeSpan.FromSeconds(5);
    // The take-overs waiting for the answer of their machine, by machine, automation and run.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource<FleetAutomationTakeOverAck>> _takeOvers = new(StringComparer.Ordinal);
    // Highest version already pushed on each live connection, so SendPendingAsync on connect never duplicates a concurrent PutAsync.
    private readonly ConditionalWeakTable<ControlSession, SessionDeliveryState> _delivered = new();
    private static readonly TimeSpan MaxLease = TimeSpan.FromHours(1);

    private readonly ICoordinatorStore _store;
    private readonly IAutomationStore _automations;
    private readonly PresenceRegistry _presence;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    /// <summary>Initializes a new instance of the <see cref="FleetAutomationService"/> class.</summary>
    /// <param name="store">The store of the devices and the audit.</param>
    /// <param name="automations">The store of the automations.</param>
    /// <param name="presence">The devices online, to deliver a version to its machine at once.</param>
    /// <param name="time">The clock.</param>
    /// <param name="logger">The log.</param>
    public FleetAutomationService(ICoordinatorStore store, IAutomationStore automations, PresenceRegistry presence, TimeProvider time, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(automations);
        ArgumentNullException.ThrowIfNull(presence);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        (_store, _automations, _presence, _time, _logger) = (store, automations, presence, time, logger);
    }

    /// <summary>Gets the owners of resources, by which an automation given to another owner takes nothing more from its former one; null for none.</summary>
    public IAccessStore? Access { get; init; }

    /// <summary>Lists the automations of the person of the calling controller device, per machine.</summary>
    /// <param name="actor">The calling device.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The automations.</returns>
    /// <exception cref="CoordinatorException">The caller is not a controller device of a person.</exception>
    public async Task<AutomationListDto> ListAsync(DeviceRecord actor, CancellationToken cancellationToken)
    {
        var person = RequirePersonController(actor);
        var records = (await _automations.ListAutomationsAsync(actor.OrganizationId, person, cancellationToken).ConfigureAwait(false)).ToList();
        // The automations of the teams this person maintains, whoever of its maintainers gave them: they read, change and run them.
        foreach (var record in await TeamAutomationsAsync(actor.OrganizationId, person, cancellationToken).ConfigureAwait(false))
        {
            if (!records.Any(other => other.AutomationId == record.AutomationId && other.MachineId == record.MachineId)) records.Add(record);
        }

        return new AutomationListDto([.. records.Select(ToDto)]);
    }

    /// <summary>
    /// Stores a version the calling controller device signed for one machine of its person (or a removal), when it is
    /// newer than the one held for that machine, and delivers it to the machine.
    /// </summary>
    /// <param name="actor">The calling device.</param>
    /// <param name="id">The automation the path names.</param>
    /// <param name="request">The signed version.</param>
    /// <param name="origin">Where the request comes from.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The version held now.</returns>
    /// <exception cref="CoordinatorException">The caller, the version or its machine does not hold, or it is not newer.</exception>
    public async Task<AutomationDto> PutAsync(DeviceRecord actor, string id, PutAutomationRequest? request, RequestOrigin origin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(origin);
        var person = RequirePersonController(actor);
        if (request?.Version is not { Payload.Length: > 0, Signature.Length: > 0 } signed || signed.Payload.Length > FleetAutomationVersionDocuments.MaxPayloadLength)
            throw Invalid("The request needs a version of the automation signed by the calling device.");
        if (!FleetDevicePublicKey.TryParse(actor.PublicKey, out var key)) throw new InvalidOperationException("The key of a device in the table does not read.");
        if (!key.Verify(FleetAutomationVersionDocuments.GetSignedBytes(signed.Payload), signed.Signature))
            throw Invalid("The signature of the version does not verify with the key of the calling device.");
        if (!FleetAutomationVersionDocuments.TryParse(signed.Payload, out var version)) throw Invalid("The version does not read.");
        if (FleetAutomationVersionDocuments.Check(version) is { } reason) throw Invalid($"The version does not hold: {reason}.");
        if (!string.Equals(version.AutomationId, id, StringComparison.Ordinal)) throw Invalid("The version names another automation than the path.");
        if (!string.Equals(version.SignerDeviceId, actor.Id, StringComparison.Ordinal) || !string.Equals(version.SignerKey, actor.PublicKey, StringComparison.Ordinal))
            throw Invalid("The version must name the device that signs it, with its key.");
        if (!string.Equals(version.OrganizationId, actor.OrganizationId, StringComparison.Ordinal)) throw Invalid("The version must name the organization of the server.");
        // What an automation does is for its machine and its person: the server takes it sealed, never in clear.
        if (version.Definition is not null) throw Invalid("A version given to the server holds its definition sealed for its machine, never in clear.");
        var machine = await _store.GetDeviceAsync(version.MachineId, cancellationToken).ConfigureAwait(false);
        if (machine is null || machine.OrganizationId != actor.OrganizationId || machine.Kind != FleetDeviceKinds.Node)
            throw CoordinatorException.NotFound(CoordinatorErrorCodes.DeviceNotFound, "No machine of the organization has this id.");
        if (machine.Status != DeviceStatuses.Approved) throw CoordinatorException.Conflict(CoordinatorErrorCodes.DeviceState, "The machine is not a member of the device list.");
        var scope = await ScopeGivenAsync(actor.OrganizationId, version, machine, person, cancellationToken).ConfigureAwait(false);
        await RequireAccountProviderAsync(actor.OrganizationId, version, cancellationToken).ConfigureAwait(false);
        if (!version.Removed) await RequireOwnedAsync(actor.OrganizationId, version.AutomationId, person, cancellationToken).ConfigureAwait(false);

        var record = new AutomationRecord(actor.OrganizationId, version.AutomationId, version.MachineId, person, version.Number, version.Removed, version.Enabled,
            JsonSerializer.Serialize(version.Triggers, FleetAutomationApiJsonContext.Default.IReadOnlyListString), signed.Payload, signed.Signature, actor.Id,
            _time.GetUtcNow(), AutomationDeliveryStates.Pending, null);
        var audit = origin.Audit(version.Removed ? "automation.remove" : "automation.put", actor, version.AutomationId, details: Details(version));
        if (!await _automations.PutAutomationAsync(record, audit, CancellationToken.None).ConfigureAwait(false))
        {
            var held = await _automations.GetAutomationAsync(actor.OrganizationId, version.AutomationId, version.MachineId, cancellationToken).ConfigureAwait(false);
            throw CoordinatorException.Conflict(CoordinatorErrorCodes.AutomationConflict,
                $"The server holds version {held?.Number ?? version.Number} of this automation for this machine: a version is never replaced by one that is not newer.");
        }

        // An automation of a team is the team's from its first version: its maintainers change it, and its runs act as the team.
        if (scope is { } owner && !version.Removed && Access is { } access
            && (await access.ReadAccessAsync(actor.OrganizationId, cancellationToken).ConfigureAwait(false)).Owner(FleetResourceKinds.Automation, version.AutomationId) is null)
        {
            await access.PutResourceOwnerAsync(new ResourceOwnerRecord(actor.OrganizationId, FleetResourceKinds.Automation, version.AutomationId, owner.Kind, owner.Id, person,
                null, false, _time.GetUtcNow()), origin.Audit("owner.set", actor, version.AutomationId, details: $"{{\"{owner.Kind}\":\"{owner.Id}\"}}"),
                CancellationToken.None).ConfigureAwait(false);
        }

        _logger.LogInformation("Automation {Automation} version {Number} for {Machine} was {Action} by {Device}", version.AutomationId, version.Number, version.MachineId,
            version.Removed ? "removed" : "stored", actor.Id);
        if (_presence.Get(version.MachineId) is { } session) _ = DeliverAsync(session, [record]);
        return ToDto(record);
    }

    /// <summary>Forgets an automation for a machine once the machine took away what it held (an acknowledged removal).</summary>
    /// <param name="actor">The calling device.</param>
    /// <param name="id">The automation.</param>
    /// <param name="machineId">The machine.</param>
    /// <param name="origin">Where the request comes from.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task that completes once it is forgotten.</returns>
    /// <exception cref="CoordinatorException">It is not the caller's, or the machine has not taken it away yet.</exception>
    public async Task DeleteAsync(DeviceRecord actor, string id, string? machineId, RequestOrigin origin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(origin);
        var person = RequirePersonController(actor);
        if (string.IsNullOrEmpty(machineId)) throw Invalid("Name the machine: ?machine=<device id>.");
        var held = await _automations.GetAutomationAsync(actor.OrganizationId, id, machineId, cancellationToken).ConfigureAwait(false);
        if (held is null || held.OwnerPersonId != person) throw CoordinatorException.NotFound(CoordinatorErrorCodes.AutomationNotFound, "No automation of yours has this id on this machine.");
        if (!held.Removed || held.DeliveryState != AutomationDeliveryStates.Applied)
            throw CoordinatorException.Conflict(CoordinatorErrorCodes.AutomationConflict,
                "The machine still holds this automation: give it a signed removal first, and forget it once the machine took it away.");
        await _automations.DeleteAutomationAsync(actor.OrganizationId, id, machineId, origin.Audit("automation.delete", actor, id), CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Passes a run the calling controller device asked by hand, and signed, to the machine of an automation it gave
    /// through this server; the machine verifies the request and reports the run as the others. The server keeps nothing
    /// of it: a machine that is offline does not get it.
    /// </summary>
    /// <param name="actor">The calling device.</param>
    /// <param name="id">The automation the path names.</param>
    /// <param name="request">The signed run request.</param>
    /// <param name="origin">Where the request comes from.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The run as asked, <c>requested</c>.</returns>
    /// <exception cref="CoordinatorException">The caller or the request does not hold, the server holds no such automation for the machine, or the machine is offline.</exception>
    public async Task<AutomationRunDto> RunAsync(DeviceRecord actor, string id, RunAutomationRequest? request, RequestOrigin origin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(origin);
        var person = RequirePersonController(actor);
        if (request?.Request is not { Payload.Length: > 0, Signature.Length: > 0 } signed) throw Invalid("The request needs a run signed by the calling device.");
        if (!FleetDevicePublicKey.TryParse(actor.PublicKey, out var key)) throw new InvalidOperationException("The key of a device in the table does not read.");
        if (!FleetAutomationRunRequestDocuments.TryRead(signed.Payload, out var run, out var reason)) throw Invalid($"The run request does not hold: {reason}.");
        if (!key.Verify(FleetAutomationRunRequestDocuments.GetSignedBytes(signed.Payload), signed.Signature))
            throw Invalid("The signature of the run request does not verify with the key of the calling device.");
        if (run.AutomationId != id) throw Invalid("The run request names another automation than the path.");
        if (run.Action is not (null or FleetAutomationRunRequest.TryAction)) throw Invalid("A request to take a run over is sent to its run, not to run the automation.");
        if (run.SignerDeviceId != actor.Id || run.SignerKey != actor.PublicKey) throw Invalid("The run request must name the device that signs it, with its key.");
        if (run.OrganizationId != actor.OrganizationId) throw Invalid("The run request must name the organization of the server.");
        var held = await _automations.GetAutomationAsync(actor.OrganizationId, id, run.MachineId, cancellationToken).ConfigureAwait(false);
        // Run by hand by who the machine lets run it (it checks the signed request): the person who gave it, who answers for its scope.
        var granted = false;
        if (held is null || held.Removed || held.OwnerPersonId != person && !await MaintainsAsync(actor.OrganizationId, id, person, cancellationToken).ConfigureAwait(false)
            && !(granted = await RunsByGrantAsync(actor.OrganizationId, id, held.OwnerPersonId, person, cancellationToken).ConfigureAwait(false)))
            throw CoordinatorException.NotFound(CoordinatorErrorCodes.AutomationNotFound, "No automation of yours has this id on this machine.");
        // Who runs it by a grant gives it no version: whether its former owner may still run it is for who placed or answers for it.
        if (!granted) await RequireOwnedAsync(actor.OrganizationId, id, person, cancellationToken).ConfigureAwait(false);
        if (FleetAutomationVersionDocuments.TryParse(held.Payload, out var running))
            await RequireAccountProviderAsync(actor.OrganizationId, running, cancellationToken).ConfigureAwait(false);
        if (_presence.Get(run.MachineId) is not { } session)
            throw CoordinatorException.Conflict(CoordinatorErrorCodes.AutomationConflict, "The machine is offline: it runs this automation by its triggers, and by hand once it is online.");
        try
        {
            using var timeout = new CancellationTokenSource(PushTimeout);
            await session.Connection.SendEventAsync(new FleetEvent(FleetAutomationMethods.Run,
                JsonSerializer.SerializeToElement(signed, FleetAutomationRunRequestJsonContext.Default.FleetSignedAutomationRunRequest)), timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FleetException or FleetConnectionClosedException or OperationCanceledException or InvalidOperationException)
        {
            throw CoordinatorException.Conflict(CoordinatorErrorCodes.AutomationConflict, "The machine did not take the request: try again once it is online.");
        }

        _logger.LogInformation("Automation {Automation} was asked to run on {Machine} by {Device} (run {Run})", id, run.MachineId, actor.Id, run.RunId);
        await _store.AppendAuditAsync(origin.Audit("automation.run", actor, id), CancellationToken.None).ConfigureAwait(false);
        return new AutomationRunDto(run.RunId, id, run.MachineId, held.Number, "manual", "requested", run.Time, null, null, null, null, null);
    }

    /// <summary>
    /// Passes the take-over of a run in progress the calling controller device asked, and signed, to the machine of the
    /// automation: the machine verifies it, and the run then waits for that person, whatever its approval timeout. The
    /// server keeps nothing of it; a machine offline does not get it.
    /// </summary>
    /// <param name="actor">The calling device.</param>
    /// <param name="id">The automation the path names.</param>
    /// <param name="runId">The run the path names.</param>
    /// <param name="request">The signed request, whose action is <see cref="FleetAutomationRunRequest.TakeOverAction"/>.</param>
    /// <param name="origin">Where the request comes from.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The run as asked, <c>takeover</c>.</returns>
    /// <exception cref="CoordinatorException">The caller or the request does not hold, the server holds no such automation for the machine, or the machine is offline.</exception>
    public async Task<AutomationRunDto> TakeOverAsync(DeviceRecord actor, string id, string runId, RunAutomationRequest? request, RequestOrigin origin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(origin);
        var person = RequirePersonController(actor);
        if (request?.Request is not { Payload.Length: > 0, Signature.Length: > 0 } signed) throw Invalid("The request needs a take-over signed by the calling device.");
        if (!FleetDevicePublicKey.TryParse(actor.PublicKey, out var key)) throw new InvalidOperationException("The key of a device in the table does not read.");
        if (!FleetAutomationRunRequestDocuments.TryRead(signed.Payload, out var run, out var reason)) throw Invalid($"The take-over does not hold: {reason}.");
        if (!key.Verify(FleetAutomationRunRequestDocuments.GetSignedBytes(signed.Payload), signed.Signature))
            throw Invalid("The signature of the take-over does not verify with the key of the calling device.");
        if (run.Action != FleetAutomationRunRequest.TakeOverAction) throw Invalid("The request does not take a run over.");
        if (run.AutomationId != id || run.RunId != runId) throw Invalid("The take-over names another automation or run than the path.");
        if (run.SignerDeviceId != actor.Id || run.SignerKey != actor.PublicKey) throw Invalid("The take-over must name the device that signs it, with its key.");
        if (run.OrganizationId != actor.OrganizationId) throw Invalid("The take-over must name the organization of the server.");
        var held = await _automations.GetAutomationAsync(actor.OrganizationId, id, run.MachineId, cancellationToken).ConfigureAwait(false);
        if (held is null || held.Removed
            || held.OwnerPersonId != person && (MayTakeOver is not { } may || !await may(held, person, cancellationToken).ConfigureAwait(false)))
            throw CoordinatorException.NotFound(CoordinatorErrorCodes.AutomationNotFound, "No automation whose approvals you answer has this id on this machine.");
        // The run must be one the machine reported for this automation: a take-over authorized for one automation is never
        // forwarded for the run of another (the machine checks it too).
        if (!(await _automations.ListAutomationRunsAsync(actor.OrganizationId, id, MaxRunsChecked, cancellationToken).ConfigureAwait(false))
                .Any(reported => reported.RunId == runId && reported.MachineId == run.MachineId))
            throw CoordinatorException.NotFound(CoordinatorErrorCodes.AutomationNotFound, "No run of this automation has this id on this machine.");
        if (_presence.Get(run.MachineId) is not { } session)
            throw CoordinatorException.Conflict(CoordinatorErrorCodes.AutomationConflict, "The machine is offline: its run goes on as its automation says until it is online.");
        // What the machine answers is awaited: the person is told the run is theirs only once its machine took it over.
        var waitingFor = TakeOverKey(run.MachineId, id, runId);
        var answer = new TaskCompletionSource<FleetAutomationTakeOverAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        _takeOvers[waitingFor] = answer;
        FleetAutomationTakeOverAck? answered;
        try
        {
            try
            {
                using var timeout = new CancellationTokenSource(PushTimeout);
                await session.Connection.SendEventAsync(new FleetEvent(FleetAutomationMethods.TakeOver,
                    JsonSerializer.SerializeToElement(signed, FleetAutomationRunRequestJsonContext.Default.FleetSignedAutomationRunRequest)), timeout.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is FleetException or FleetConnectionClosedException or OperationCanceledException or InvalidOperationException)
            {
                throw CoordinatorException.Conflict(CoordinatorErrorCodes.AutomationConflict, "The machine did not take the request: try again once it is online.");
            }

            // A machine that does not answer take-overs, or not in time: asked, not confirmed.
            try { answered = await answer.Task.WaitAsync(TakeOverAnswerWait, _time, cancellationToken).ConfigureAwait(false); }
            catch (TimeoutException) { answered = null; }
        }
        finally
        {
            _takeOvers.TryRemove(new KeyValuePair<string, TaskCompletionSource<FleetAutomationTakeOverAck>>(waitingFor, answer));
        }

        if (answered is { Accepted: false } refused)
        {
            _logger.LogInformation("Run {Run} of automation {Automation} on {Machine} was not taken over by {Device}: the machine refused it", runId, id, run.MachineId, actor.Id);
            throw CoordinatorException.Conflict(CoordinatorErrorCodes.AutomationConflict, $"The machine refused the take-over: {Line(refused.Message) ?? "it gave no reason"}.");
        }

        _logger.LogInformation("Run {Run} of automation {Automation} on {Machine} was {Outcome} by {Device}", runId, id, run.MachineId,
            answered is null ? "asked to be taken over" : "taken over", actor.Id);
        await _store.AppendAuditAsync(origin.Audit("automation.takeover", actor, id), CancellationToken.None).ConfigureAwait(false);
        return new AutomationRunDto(runId, id, run.MachineId, held.Number, "manual", answered is null ? AutomationRunDto.TakeOverRequested : FleetAutomationRunRequest.TakeOverAction,
            run.Time, null, null, null, null, null);
    }

    /// <summary>Gets or sets how long a take-over waits for its machine to say what it did with it.</summary>
    internal TimeSpan TakeOverAnswerWait { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Takes the answer of a machine to a take-over it was given: the person who asked is told it.</summary>
    /// <param name="device">The machine.</param>
    /// <param name="ack">Its answer.</param>
    internal void AcknowledgeTakeOver(DeviceRecord device, FleetAutomationTakeOverAck? ack)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (ack is not { AutomationId.Length: > 0 and <= MaxRunIdLength, RunId.Length: > 0 and <= MaxRunIdLength }) return;
        // Only the machine the take-over went to answers it.
        if (_takeOvers.TryGetValue(TakeOverKey(device.Id, ack.AutomationId, ack.RunId), out var waiting)) waiting.TrySetResult(ack);
    }

    private static string TakeOverKey(string machineId, string automationId, string runId) => machineId + "\n" + automationId + "\n" + runId;

    // The scheduler's check of the credential kind (doc/fleet/orchestration.md, credentials of unattended runs), beside the
    // machine's own before each run: an automation of a team or of the organization runs with a provider its machine says runs
    // with the credentials of an account. A machine that says nothing of its providers is left to its own check.
    private async Task RequireAccountProviderAsync(string organizationId, FleetAutomationVersion version, CancellationToken cancellationToken)
    {
        if (version.Scope is null || version.Removed) return;
        var machine = (await _store.ListMachinesAsync(organizationId, cancellationToken).ConfigureAwait(false)).FirstOrDefault(record => record.DeviceId == version.MachineId);
        if (machine?.ReadInventory().AccountProviders is not { } accounts) return;
        if (version.Provider is not { } provider || !accounts.Contains(provider, StringComparer.Ordinal))
            throw CoordinatorException.Conflict(CoordinatorErrorCodes.AutomationConflict,
                $"On {machine.ReadInventory().Name}, the provider '{version.Provider}' does not run with the key of an account: an automation of a team or of the organization runs with account credentials only.");
    }

    // The service identity a machine says a run acted as, kept when it is one the owner of the automation turned on.
    private async Task<string?> ActingAsAsync(string organizationId, FleetAutomationRunFact run, CancellationToken cancellationToken)
    {
        if (run.ActingAs is not { Length: > 0 and <= 128 } identity || Access is not { } access) return null;
        var snapshot = await access.ReadAccessAsync(organizationId, cancellationToken).ConfigureAwait(false);
        return snapshot.Owner(FleetResourceKinds.Automation, run.AutomationId) is { } owner
            && snapshot.ServiceIdentities.Any(other => other.Id == identity && other.Enabled && other.OwnerKind == owner.OwnerKind && other.OwnerId == owner.OwnerId)
            ? identity : null;
    }

    // Whether a person holds a capability on an automation (doc/fleet/access-control.md, team roles and grants): the person who
    // gave the version held, else by access control on its owner (its team's roles, a grant, the roles of the organization).
    private async Task<bool> MayAsync(string organizationId, string automationId, string? giver, string person, string capability, CancellationToken cancellationToken)
    {
        if (giver == person) return true;
        if (Access is not { } access) return false;
        var snapshot = await access.ReadAccessAsync(organizationId, cancellationToken).ConfigureAwait(false);
        var owner = snapshot.Owner(FleetResourceKinds.Automation, automationId);
        // Without a record of its own, an automation is the person's who gave it, as the access service names its owner too.
        giver ??= owner is null
            ? (await _automations.ListAutomationHoldersAsync(organizationId, cancellationToken).ConfigureAwait(false))
                .Where(holder => holder.AutomationId == automationId && snapshot.Person(holder.PersonId) is not null).Select(static holder => holder.PersonId).FirstOrDefault()
            : null;
        if (giver == person) return true;
        var (ownerKind, ownerId) = owner is not null ? (owner.OwnerKind, owner.OwnerId) : giver is not null ? (FleetPrincipalKinds.Person, giver) : (null, null);
        return ownerKind is not null && ownerId is not null
            && AccessPolicy.Allows(snapshot, person, capability, AccessTarget.Resource(FleetResourceKinds.Automation, automationId, ownerKind, ownerId), _time.GetUtcNow());
    }

    // Whether a person runs an automation by hand by a grant of automation.run, which the signed access document names for its machine.
    private async Task<bool> RunsByGrantAsync(string organizationId, string automationId, string giver, string person, CancellationToken cancellationToken)
    {
        if (Access is not { } access) return false;
        var snapshot = await access.ReadAccessAsync(organizationId, cancellationToken).ConfigureAwait(false);
        var (ownerKind, ownerId) = snapshot.Owner(FleetResourceKinds.Automation, automationId) is { } owner ? (owner.OwnerKind, owner.OwnerId) : (FleetPrincipalKinds.Person, giver);
        return AccessPolicy.RunnersWithEnds(snapshot, AccessTarget.Resource(FleetResourceKinds.Automation, automationId, ownerKind, ownerId), _time.GetUtcNow())
            .Any(runner => runner.PersonId == person);
    }

    // Whether the person answers for an automation of a scope: a maintainer of its team, an owner or admin for the organization.
    private async Task<bool> MaintainsAsync(string organizationId, string automationId, string person, CancellationToken cancellationToken)
        => Access is { } access && (await access.ReadAccessAsync(organizationId, cancellationToken).ConfigureAwait(false)) is var snapshot
            && snapshot.Owner(FleetResourceKinds.Automation, automationId) is { } owner && Answers(snapshot, owner, person);

    private static bool Administers(AccessSnapshot snapshot, string person) => snapshot.Person(person) is { IsActive: true } held && FleetOrganizationRoles.Administers(held.Role);

    private static bool Answers(AccessSnapshot snapshot, ResourceOwnerRecord owner, string person) => owner.OwnerKind switch
    {
        FleetPrincipalKinds.Team => snapshot.TeamRole(owner.OwnerId, person) == FleetTeamRoles.Maintainer,
        FleetPrincipalKinds.Organization => Administers(snapshot, person),
        _ => false,
    };

    // The versions of the automations owned by the teams a person maintains.
    private async Task<IReadOnlyList<AutomationRecord>> TeamAutomationsAsync(string organizationId, string person, CancellationToken cancellationToken)
    {
        if (Access is not { } access) return [];
        var snapshot = await access.ReadAccessAsync(organizationId, cancellationToken).ConfigureAwait(false);
        var ids = snapshot.Owners.Where(owner => owner.ResourceKind == FleetResourceKinds.Automation && Answers(snapshot, owner, person))
            .Select(static owner => owner.ResourceId).ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0) return [];
        var found = new List<AutomationRecord>();
        foreach (var giver in (await _automations.ListAutomationHoldersAsync(organizationId, cancellationToken).ConfigureAwait(false)).Where(holder => ids.Contains(holder.AutomationId))
            .Select(static holder => holder.PersonId).Distinct(StringComparer.Ordinal))
        {
            found.AddRange((await _automations.ListAutomationsAsync(organizationId, giver, cancellationToken).ConfigureAwait(false)).Where(record => ids.Contains(record.AutomationId)));
        }

        return found;
    }

    // An automation given to another owner (doc/fleet/access-control.md, ownership over time) takes no new version and no run
    // by hand from its former owner: only its removal from their machines. Its new owner gives it versions of their own.
    private async Task RequireOwnedAsync(string organizationId, string automationId, string person, CancellationToken cancellationToken)
    {
        if (Access is not { } access) return;
        var snapshot = await access.ReadAccessAsync(organizationId, cancellationToken).ConfigureAwait(false);
        if (snapshot.Owner(FleetResourceKinds.Automation, automationId) is { } owner && !(owner.OwnerKind == FleetPrincipalKinds.Person && owner.OwnerId == person)
            && !(owner.OwnerKind == FleetPrincipalKinds.Team && snapshot.TeamRole(owner.OwnerId, person) == FleetTeamRoles.Maintainer)
            && !(owner.OwnerKind == FleetPrincipalKinds.Organization && Administers(snapshot, person)))
            throw CoordinatorException.Forbidden(FleetErrorCodes.Forbidden, "This automation was given to another owner: its former owner only takes it off their machines.");
    }

    // Who may give a machine a version (doc/fleet/orchestration.md, scopes): its owner, for a personal machine; for a machine of a
    // team, a maintainer of that team, and a member when the team runs the automations of its members. An automation of a team
    // (scope team:<id>) is signed by a maintainer of that team for one of its machines. Gives the team of a version of a team.
    private async Task<(string Kind, string Id)?> ScopeGivenAsync(string organizationId, FleetAutomationVersion version, DeviceRecord machine, string person,
        CancellationToken cancellationToken)
    {
        var snapshot = Access is { } access ? await access.ReadAccessAsync(organizationId, cancellationToken).ConfigureAwait(false) : null;
        // A machine of the organization takes the automations of the organization, from its owners and admins only.
        var ofOrganization = snapshot?.Owner(FleetResourceKinds.Machine, machine.Id) is { OwnerKind: FleetPrincipalKinds.Organization };
        if (version.IsOrganizationScope || ofOrganization)
        {
            if (!version.IsOrganizationScope || !ofOrganization || snapshot!.Person(person) is not { IsActive: true } giver || !FleetOrganizationRoles.Administers(giver.Role))
                throw CoordinatorException.Forbidden(FleetErrorCodes.Forbidden, "An automation of the organization is given by an owner or an admin to a machine of the organization, which runs no other.");
            return (FleetPrincipalKinds.Organization, organizationId);
        }

        var held = snapshot?.Owner(FleetResourceKinds.Machine, machine.Id) is { OwnerKind: FleetPrincipalKinds.Team } owner ? owner.OwnerId : null;
        var role = held is null ? null : snapshot!.TeamRole(held, person);
        if (version.TeamId is { } team)
        {
            if (held != team || role != FleetTeamRoles.Maintainer)
                throw CoordinatorException.Forbidden(FleetErrorCodes.Forbidden, "An automation of a team is given by one of its maintainers to a machine of that team.");
            return (FleetPrincipalKinds.Team, team);
        }

        if (held is null)
        {
            // A personal machine given to another person is theirs, whom the device list does not name.
            var machineOwner = snapshot?.Owner(FleetResourceKinds.Machine, machine.Id) is { OwnerKind: FleetPrincipalKinds.Person } given ? given.OwnerId : machine.OwnerPersonId;
            if (!string.Equals(machineOwner, person, StringComparison.Ordinal))
                throw CoordinatorException.Forbidden(FleetErrorCodes.Forbidden, "A person gives automations to the machines they own only.");
            return null;
        }

        if (role == FleetTeamRoles.Maintainer || role == FleetTeamRoles.Member && snapshot!.Teams.FirstOrDefault(other => other.Id == held)?.RunsMemberAutomations == true)
            return null;
        throw CoordinatorException.Forbidden(FleetErrorCodes.Forbidden, "A machine of a team takes the automations of its maintainers, and of its members when the team allows it.");
    }

    /// <summary>Lists the runs of an automation of the caller's person, as its machines reported them, the newest first.</summary>
    /// <param name="actor">The calling device.</param>
    /// <param name="id">The automation.</param>
    /// <param name="limit">The most runs; null for 50.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The runs.</returns>
    /// <exception cref="CoordinatorException">No automation of the caller's person has this id.</exception>
    public async Task<AutomationRunListDto> ListRunsAsync(DeviceRecord actor, string id, int? limit, CancellationToken cancellationToken)
    {
        var person = RequirePersonController(actor);
        var records = await _automations.ListAutomationsAsync(actor.OrganizationId, person, cancellationToken).ConfigureAwait(false);
        // Its runs are read by the person who gave it, and by who holds automation.view on it: its team, a grant, the organization's roles.
        if (!records.Any(record => record.AutomationId == id) && !await MayAsync(actor.OrganizationId, id, null, person, "automation.view", cancellationToken).ConfigureAwait(false))
            throw CoordinatorException.NotFound(CoordinatorErrorCodes.AutomationNotFound, "No automation of yours has this id.");
        var runs = await _automations.ListAutomationRunsAsync(actor.OrganizationId, id, Math.Clamp(limit ?? 50, 1, RunsKept), cancellationToken).ConfigureAwait(false);
        return new AutomationRunListDto([.. runs.Select(static run => new AutomationRunDto(run.RunId, run.AutomationId, run.MachineId, run.Number, run.Trigger, run.Status,
            run.StartedAt, run.EndedAt, run.Occurrence, run.LeaseUntil, run.SessionId, run.Message)
        {
            InputTokens = run.InputTokens, OutputTokens = run.OutputTokens, Cost = run.Cost, CostUnit = run.CostUnit, ActingAs = run.ActingAs,
        })]);
    }

    /// <summary>Sends a machine that connects the versions it has not taken yet.</summary>
    /// <param name="session">Its control connection.</param>
    /// <returns>A task that completes once they were sent or could not be.</returns>
    public async Task SendPendingAsync(ControlSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.Device.Kind != FleetDeviceKinds.Node) return;
        try
        {
            var pending = await _automations.ListPendingAutomationsAsync(session.Device.OrganizationId, session.Device.Id).ConfigureAwait(false);
            if (pending.Count > 0) await DeliverAsync(session, pending).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            _logger.LogDebug("The automations were not sent to {Device}: {Reason}", session.Device.Id, exception.Message);
        }
    }

    /// <summary>Records what a machine did with the versions delivered to it.</summary>
    /// <param name="device">The machine.</param>
    /// <param name="acks">Its answers.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task that completes once they are recorded.</returns>
    /// <exception cref="CoordinatorException">The answers do not read.</exception>
    public async Task AcknowledgeAsync(DeviceRecord device, FleetAutomationAcks? acks, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (acks?.Acks is not { Count: > 0 and <= 1000 } list || list.Any(static ack => string.IsNullOrEmpty(ack?.AutomationId) || ack.Number <= 0))
            throw CoordinatorException.BadRequest(CoordinatorErrorCodes.PublicationInvalid, "automations.ack needs one answer per version.");
        foreach (var ack in list)
        {
            var state = ack.Applied ? AutomationDeliveryStates.Applied : AutomationDeliveryStates.Refused;
            if (await _automations.AcknowledgeAutomationAsync(device.OrganizationId, ack.AutomationId, device.Id, ack.Number, state, Line(ack.Message), cancellationToken)
                    .ConfigureAwait(false) && !ack.Applied)
                _logger.LogWarning("Machine {Device} refused version {Number} of automation {Automation}: {Reason}", device.Id, ack.Number, ack.AutomationId, Line(ack.Message));
        }
    }

    /// <summary>
    /// Claims a due time of an automation for a run of a machine: granted when no run took it, on any machine; the server
    /// keeps the claim, so that the automation given to another machine later does not run that time again.
    /// </summary>
    /// <param name="device">The machine.</param>
    /// <param name="request">The claim.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Whether the run may start.</returns>
    /// <exception cref="CoordinatorException">The claim does not read.</exception>
    public async Task<FleetAutomationClaimResult> ClaimAsync(DeviceRecord device, FleetAutomationClaimRequest? request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (request is not { AutomationId.Length: > 0, Occurrence.Length: > 0 and <= MaxOccurrenceLength, RunId.Length: > 0 and <= MaxRunIdLength } || request.Number <= 0)
            throw CoordinatorException.BadRequest(CoordinatorErrorCodes.PublicationInvalid, "automations.claim needs an automation, a version, a due time and a run.");
        var held = await _automations.GetAutomationAsync(device.OrganizationId, request.AutomationId, device.Id, cancellationToken).ConfigureAwait(false);
        if (held is null || held.Removed) return new FleetAutomationClaimResult(false, "The server holds this automation for another machine, or for none.");
        var now = _time.GetUtcNow();
        var lease = request.LeaseUntil < now ? now : request.LeaseUntil > now + MaxLease ? now + MaxLease : request.LeaseUntil;
        var outcome = await _automations.ClaimAutomationOccurrenceAsync(new AutomationRunRecord(device.OrganizationId, request.RunId, request.AutomationId, device.Id,
            request.Number, request.Occurrence.StartsWith("event:", StringComparison.Ordinal) ? "event" : "schedule", AutomationRunRecord.Claimed, request.Occurrence, now, null, lease, null, null, now), cancellationToken).ConfigureAwait(false);
        if (outcome.Granted) return new FleetAutomationClaimResult(true, null);
        // A due time at or before what the server forgot of its claims: it may have run, and is not given again.
        if (outcome.Holder is not { } holder)
            return new FleetAutomationClaimResult(false, "This due time is older than the claims the server keeps: whether a run took it can no longer be told.");
        // The machines of a pool each claim every due time and event: the one that took it is named, so that the others record nothing.
        return new FleetAutomationClaimResult(false, holder.MachineId == device.Id
            ? "This due time was already taken by another run of this machine."
            : $"This due time was already taken by a run of another machine ({holder.MachineId}).") { TakenBy = holder.MachineId };
    }

    /// <summary>Records the runs a machine reports, for automations the server holds for it.</summary>
    /// <param name="device">The machine.</param>
    /// <param name="facts">The runs.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task that completes once they are recorded.</returns>
    /// <exception cref="CoordinatorException">The runs do not read.</exception>
    public async Task RecordRunsAsync(DeviceRecord device, FleetAutomationRunFacts? facts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (facts?.Runs is not { Count: <= MaxRunsPerReport } runs || runs.Count == 0 && facts.Schedules is not { Count: > 0 }
            || facts.Schedules is { Count: > MaxRunsPerReport } || facts.Schedules?.Any(static schedule => schedule is not { AutomationId.Length: > 0 }) == true
            || runs.Any(static run => run is not { RunId.Length: > 0 and <= MaxRunIdLength, AutomationId.Length: > 0, Trigger.Length: > 0 and <= 32, Status.Length: > 0 and <= 32 }
                || run.SessionId is { Length: > 128 }))
            throw CoordinatorException.BadRequest(CoordinatorErrorCodes.PublicationInvalid, $"automations.runs needs 1 to {MaxRunsPerReport} runs, each with its ids, trigger and status.");
        var now = _time.GetUtcNow();
        var known = new Dictionary<string, bool>(StringComparer.Ordinal);
        var records = new List<AutomationRunRecord>(runs.Count);
        foreach (var run in runs)
        {
            // Only the runs of what this server gave the machine: the automations of its own profile stay with its owner.
            if (!known.TryGetValue(run.AutomationId, out var held))
            {
                held = await _automations.GetAutomationAsync(device.OrganizationId, run.AutomationId, device.Id, cancellationToken).ConfigureAwait(false) is not null;
                known[run.AutomationId] = held;
            }

            if (!held) continue;
            records.Add(new AutomationRunRecord(device.OrganizationId, run.RunId, run.AutomationId, device.Id, Math.Max(0, run.Number), run.Trigger, run.Status, null,
                run.StartedAt, run.EndedAt, run.EndedAt, run.SessionId, Line(run.Message), now)
            {
                // Facts of what the session used; a value that does not hold is dropped, not the run.
                InputTokens = run.InputTokens is >= 0 ? run.InputTokens : null, OutputTokens = run.OutputTokens is >= 0 ? run.OutputTokens : null,
                Cost = run.Cost is { } cost && double.IsFinite(cost) && cost >= 0 && IsUnit(run.CostUnit) ? cost : null,
                CostUnit = run.Cost is { } priced && double.IsFinite(priced) && priced >= 0 && IsUnit(run.CostUnit) ? run.CostUnit : null,
                ActingAs = await ActingAsAsync(device.OrganizationId, run, cancellationToken).ConfigureAwait(false),
            });
        }

        // Who a run of a team or of the organization acted as is in the audit log, once per run.
        var audited = new List<AutomationRunRecord>();
        foreach (var group in records.Where(static run => run.ActingAs is not null).GroupBy(static run => run.AutomationId, StringComparer.Ordinal))
        {
            var seen = (await _automations.ListAutomationRunsAsync(device.OrganizationId, group.Key, RunsKept, cancellationToken).ConfigureAwait(false))
                .Where(static run => run.ActingAs is not null).Select(static run => run.RunId).ToHashSet(StringComparer.Ordinal);
            audited.AddRange(group.Where(run => !seen.Contains(run.RunId)));
        }

        if (records.Count > 0) await _automations.RecordAutomationRunsAsync(records, RunsKept, now - ClaimsKeptFor, cancellationToken).ConfigureAwait(false);
        foreach (var run in audited)
        {
            await _store.AppendAuditAsync(new AuditEntry("automation.run_as", AuditEntry.Success, null, device.Id, run.AutomationId, null, null,
                $"{{\"run\":\"{run.RunId}\",\"as\":\"{run.ActingAs}\"}}"), CancellationToken.None).ConfigureAwait(false);
        }

        // A run that waits for an approval is told to who answers it: the facts only, never what the run asks. The subject is
        // the automation and the detail the run, which a person takes over from the message.
        if (Notifications is { } notifications)
        {
            foreach (var run in records.Where(static run => run.Status == WaitingStatus))
            {
                if (await _automations.GetAutomationAsync(device.OrganizationId, run.AutomationId, device.Id, cancellationToken).ConfigureAwait(false) is not { } automation) continue;
                // What the run says of who answers it, bounded: the server matches it against who answers the approvals, never trusts it alone.
                var fact = runs.FirstOrDefault(other => other.RunId == run.RunId);
                fact = fact is null ? null : fact with
                {
                    Approvers = fact.Approvers is { Length: > 0 and <= 32 } said ? said : null,
                    OnCall = fact.OnCall is { } named ? [.. named.Where(static identity => identity is { Length: > 0 and <= 256 }).Take(20)] : null,
                };
                var recipients = ApprovalRecipients is { } resolve ? await resolve(automation, fact, cancellationToken).ConfigureAwait(false) : [automation.OwnerPersonId];
                // Once per approval the run waits for, when the machine names it (each one is told, also after the first was read),
                // to who answers it when it waits: the person on call then.
                var key = "approval:" + run.RunId + (fact?.Approval is { Length: > 0 and <= 64 } approval ? ":" + approval : string.Empty);
                foreach (var person in recipients.Distinct(StringComparer.Ordinal))
                {
                    await notifications.NotifyAsync(device.OrganizationId, person, key, FleetNotificationKinds.Approval, "warning", null, device.Id, null,
                        run.AutomationId, run.RunId, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        // When its schedules are next due, for what the server holds for the machine (the store ignores the rest).
        if (facts.Schedules is { Count: > 0 } schedules)
            await _automations.SetAutomationNextDueAsync(device.OrganizationId, device.Id, [.. schedules.Select(static schedule => (schedule.AutomationId, schedule.NextDue))],
                cancellationToken).ConfigureAwait(false);
    }

    private async Task DeliverAsync(ControlSession session, IReadOnlyList<AutomationRecord> records)
    {
        var state = _delivered.GetOrCreateValue(session);
        await state.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            // One version per event: a version may be large, and a frame of the connection is bounded.
            foreach (var record in records)
            {
                if (state.Sent.TryGetValue(record.AutomationId, out var sent) && sent >= record.Number) continue;
                using var timeout = new CancellationTokenSource(PushTimeout);
                var delivery = new FleetAutomationDelivery([new FleetSignedAutomationVersion(record.Payload, record.Signature)]);
                await session.Connection.SendEventAsync(new FleetEvent(FleetAutomationMethods.Assigned,
                    JsonSerializer.SerializeToElement(delivery, FleetAutomationServerJsonContext.Default.FleetAutomationDelivery)), timeout.Token).ConfigureAwait(false);
                state.Sent[record.AutomationId] = record.Number;
            }
        }
        catch (Exception exception) when (exception is FleetException or FleetConnectionClosedException or OperationCanceledException or InvalidOperationException)
        {
            // The machine gets it when it connects next: it stays pending until the machine answers.
            _logger.LogDebug("The automations were not delivered to {Device}: {Reason}", session.Device.Id, exception.Message);
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private sealed class SessionDeliveryState
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public Dictionary<string, long> Sent { get; } = new(StringComparer.Ordinal);
    }

    // Personal automations: a controller device of a person, who gives automations to the machines they own.
    private static string RequirePersonController(DeviceRecord actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (actor.Kind != FleetDeviceKinds.Controller || actor.OwnerPersonId is not { } person)
            throw CoordinatorException.Forbidden(FleetErrorCodes.Forbidden, "Only a controller device of a person gives automations to machines.");
        return person;
    }

    private static AutomationDto ToDto(AutomationRecord record)
    {
        IReadOnlyList<string> triggers;
        try { triggers = JsonSerializer.Deserialize(record.Triggers, FleetAutomationApiJsonContext.Default.IReadOnlyListString) ?? []; }
        catch (JsonException) { triggers = []; }
        return new AutomationDto(record.AutomationId, record.MachineId, record.Number, record.Removed, record.Enabled, triggers, record.SignerDeviceId, record.UpdatedAt,
            record.DeliveryState, record.DeliveryMessage, new FleetSignedAutomationVersion(record.Payload, record.Signature)) { NextDue = record.Removed ? null : record.NextDue };
    }

    private static bool IsUnit(string? unit) => unit is { Length: > 0 and <= 32 } && !unit.Any(char.IsControl);

    private static string? Line(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        var line = message.ReplaceLineEndings(" ").Trim();
        return line.Length <= MaxMessageLength ? line : line[..MaxMessageLength];
    }

    private static string Details(FleetAutomationVersion version)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("machine", version.MachineId);
            writer.WriteNumber("number", version.Number);
            writer.WriteBoolean("enabled", version.Enabled);
            writer.WriteStartArray("triggers");
            foreach (var trigger in version.Triggers) writer.WriteStringValue(trigger);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static CoordinatorException Invalid(string message) => CoordinatorException.BadRequest(CoordinatorErrorCodes.AutomationInvalid, message);
}
