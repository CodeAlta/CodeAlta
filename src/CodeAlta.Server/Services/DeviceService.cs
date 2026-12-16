using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using CodeAlta.Fleet.Protocol;
using CodeAlta.Fleet.Protocol.Api;
using CodeAlta.Server.Api;
using CodeAlta.Server.Control;
using CodeAlta.Server.Identity;
using CodeAlta.Server.Storage;

namespace CodeAlta.Server.Services;

/// <summary>
/// The devices of the organization (<c>doc/fleet/identity.md</c>, enrolling nodes): enrollment tokens, the pending
/// devices they let register, their approval by a controller device that signs them into the device list, and
/// revocation. The server signs nothing: what makes a device a member is an entry signed by a controller device.
/// </summary>
public sealed class DeviceService
{
    /// <summary>The shortest life of an enrollment token.</summary>
    public static readonly TimeSpan MinTokenLifetime = TimeSpan.FromMinutes(10);

    /// <summary>The longest life of an enrollment token.</summary>
    public static readonly TimeSpan MaxTokenLifetime = TimeSpan.FromHours(24);

    /// <summary>The life of an enrollment token when none is asked.</summary>
    public static readonly TimeSpan DefaultTokenLifetime = TimeSpan.FromHours(1);

    private const string TokenPrefix = "aet_";

    private readonly ICoordinatorStore _store;
    private readonly RequestAuthenticator _authenticator;
    private readonly PresenceRegistry _presence;
    private readonly Control.RelayHub? _relays;
    private readonly TimeProvider _time;

    /// <summary>Initializes a new instance of the <see cref="DeviceService"/> class.</summary>
    /// <param name="store">The store.</param>
    /// <param name="authenticator">Checks the signature of an enrollment with the key it names.</param>
    /// <param name="presence">The devices online, to disconnect a revoked one.</param>
    /// <param name="time">The clock.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public DeviceService(ICoordinatorStore store, RequestAuthenticator authenticator, PresenceRegistry presence, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(authenticator);
        ArgumentNullException.ThrowIfNull(presence);
        ArgumentNullException.ThrowIfNull(time);
        _store = store;
        _authenticator = authenticator;
        _presence = presence;
        _time = time;
    }

    /// <summary>Initializes a new instance of the <see cref="DeviceService"/> class, which also closes the relays of a revoked device.</summary>
    /// <param name="store">The store.</param>
    /// <param name="authenticator">Checks the signature of an enrollment with the key it names.</param>
    /// <param name="presence">The devices online, to disconnect a revoked one.</param>
    /// <param name="time">The clock.</param>
    /// <param name="relays">The relays, to close those of a revoked device.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public DeviceService(ICoordinatorStore store, RequestAuthenticator authenticator, PresenceRegistry presence, TimeProvider time, Control.RelayHub relays)
        : this(store, authenticator, presence, time)
    {
        ArgumentNullException.ThrowIfNull(relays);
        _relays = relays;
    }

    /// <summary>Gets the instruments of enrollments and approvals; null for none.</summary>
    public Telemetry.ServerMetrics? Metrics { get; init; }

    /// <summary>Gets the grants of sign-ins, which let a device enroll as a controller device of the person who signed in; null for none.</summary>
    public Identity.SignIn.SignInAttempts? SignInGrants { get; init; }

    /// <summary>Gets the store of the devices that sign-ins register; null for none.</summary>
    public ISignInStore? SignInStore { get; init; }

    /// <summary>Gets what is told, with its organization, that a device was approved or revoked: grants of sealed content are keyed again for it; null tells nobody.</summary>
    public Action<string>? DevicesChanged { get; init; }

    /// <summary>Gets the watchers of the directory, told that a revoked machine left; null tells none (tests of the service alone).</summary>
    public Control.DirectoryHub? Directory { get; init; }

    /// <summary>Gets the limits of the attempts in the name of a person (recovery); null for none.</summary>
    public AuthenticationRateLimiter? RateLimiter { get; init; }

    /// <summary>
    /// Gets how long after it joined independently (the setup code, a sign-in, the recovery key) a controller device of a
    /// person with no way to sign in admits another controller device or a recovery key with its key alone.
    /// </summary>
    public TimeSpan FirstWayInWindow { get; init; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Gets what tells whether a controller device may revoke a device of another person (<c>doc/fleet/access-control.md</c>):
    /// an owner or admin, or a maintainer for a team machine. Null lets a controller revoke only the devices of its own person.
    /// </summary>
    public Func<DeviceRecord, DeviceRecord, CancellationToken, Task<bool>>? MayRevokeOther { get; set; }

    /// <summary>Makes an enrollment token; only a controller device may.</summary>
    /// <param name="actor">The calling device.</param>
    /// <param name="request">The request.</param>
    /// <param name="origin">Where it comes from.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The token, whose value is shown once.</returns>
    /// <exception cref="CoordinatorException">The device is not a controller, or the lifetime is out of bounds.</exception>
    public async Task<EnrollmentTokenResponse> CreateEnrollmentTokenAsync(DeviceRecord actor, EnrollmentTokenRequest? request, RequestOrigin origin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        RequireController(actor);
        var lifetime = request?.TtlSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : DefaultTokenLifetime;
        if (lifetime < MinTokenLifetime || lifetime > MaxTokenLifetime)
        {
            throw CoordinatorException.BadRequest(CoordinatorErrorCodes.InvalidBody,
                $"ttlSeconds must be from {MinTokenLifetime.TotalSeconds:0} to {MaxTokenLifetime.TotalSeconds:0}.");
        }

        var label = request?.Label is null ? null : SetupService.RequireName(request.Label, "label");
        Span<byte> secret = stackalloc byte[32];
        RandomNumberGenerator.Fill(secret);
        var token = TokenPrefix + Base64Url.EncodeToString(secret);
        var now = _time.GetUtcNow();
        var record = new EnrollmentTokenRecord(SetupService.NewId(), actor.OrganizationId, HashToken(token), label, actor.OwnerPersonId, actor.Id, now, now + lifetime, null, null);
        await _store.CreateEnrollmentTokenAsync(record, origin.Audit("enrollment_token.create", actor, record.Id), cancellationToken).ConfigureAwait(false);
        return new EnrollmentTokenResponse(record.Id, token, record.ExpiresAt);
    }

    /// <summary>
    /// Registers a device as pending with an enrollment token; the request is signed by the device's key. A desktop
    /// enrolls as a controller device, which a controller device of the same person approves and which then approves
    /// others; a node enrolls as an execution device, which never signs an entry of the device list.
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="signed">The signature of the request.</param>
    /// <param name="origin">Where it comes from.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The pending device.</returns>
    /// <exception cref="CoordinatorException">The request does not verify, the kind is unknown, the token is unknown, used or expired, or the device exists.</exception>
    public async Task<EnrollResponse> EnrollAsync(EnrollRequest? request, SignedRequestData signed, RequestOrigin origin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(signed);
        ArgumentNullException.ThrowIfNull(origin);
        if (request is not null && !string.IsNullOrEmpty(request.SignInGrant)) return await EnrollSignedInAsync(request, signed, origin, cancellationToken).ConfigureAwait(false);
        if (request is null || string.IsNullOrEmpty(request.Token) || request.Token.Length > 128)
        {
            throw CoordinatorException.BadRequest(CoordinatorErrorCodes.InvalidBody, "The request needs an enrollment token, a public key and a device name.");
        }

        var name = SetupService.RequireName(request.DeviceName, "deviceName");
        var kind = request.Kind ?? FleetDeviceKinds.Node;
        if (!FleetDeviceKinds.IsKnown(kind))
        {
            throw CoordinatorException.BadRequest(CoordinatorErrorCodes.InvalidBody, $"kind must be '{FleetDeviceKinds.Controller}' or '{FleetDeviceKinds.Node}'.");
        }

        if (!FleetDevicePublicKey.TryParse(request.PublicKey, out var key))
        {
            throw CoordinatorException.BadRequest(CoordinatorErrorCodes.InvalidBody, "publicKey must be the base64 of the SubjectPublicKeyInfo of a P-256 key.");
        }

        _authenticator.VerifyWithKey(signed, key);
        var now = _time.GetUtcNow();
        // Organization, owner and enroller come from the token, in the store's transaction.
        var device = new DeviceRecord(key.DeviceId, string.Empty, name, kind, key.Text, key.Fingerprint, null, DeviceStatuses.Pending, null, null, now, null, null, 1);
        var audit = new AuditEntry("device.enroll", AuditEntry.Success, null, key.DeviceId, key.DeviceId, origin.SourceAddress, origin.RequestId, $"{{\"kind\":\"{kind}\"}}");
        var (outcome, enrolled) = await _store.EnrollDeviceAsync(HashToken(request.Token), device, now, audit, cancellationToken).ConfigureAwait(false);
        if (outcome != EnrollmentOutcome.Enrolled)
        {
            var (code, message) = outcome switch
            {
                EnrollmentOutcome.TokenUsed => (CoordinatorErrorCodes.EnrollmentTokenUsed, "The enrollment token was already used: ask for a new one."),
                EnrollmentOutcome.TokenExpired => (CoordinatorErrorCodes.EnrollmentTokenExpired, "The enrollment token expired: ask for a new one."),
                EnrollmentOutcome.DeviceExists => (CoordinatorErrorCodes.DeviceExists, "A device with this key is already registered."),
                _ => (CoordinatorErrorCodes.EnrollmentTokenInvalid, "The enrollment token is not known to this server."),
            };
            // A server that has no owner has no token: what was typed is its setup code, and the person is told so.
            if (code == CoordinatorErrorCodes.EnrollmentTokenInvalid && await _store.GetOrganizationAsync(cancellationToken).ConfigureAwait(false) is null)
            {
                (code, message) = (CoordinatorErrorCodes.EnrollmentServerNotSetUp, "This server has no owner yet: set it up with its setup code (altaserver setup-code prints it).");
            }

            await _store.AppendAuditAsync(audit with { Result = code }, cancellationToken).ConfigureAwait(false);
            Metrics?.Enrollment(code);
            throw outcome == EnrollmentOutcome.DeviceExists ? CoordinatorException.Conflict(code, message) : CoordinatorException.Unauthenticated(code, message);
        }

        Metrics?.Enrollment("enrolled");
        return new EnrollResponse(enrolled!.ToDto(false));
    }

    // A person who signed in on this device enrolls it as a pending controller device of theirs: the grant names the
    // person and the device, and works once. It is a member only once a device of theirs, their recovery key or, for a
    // person without a device, the owner signs it into the device list.
    private async Task<EnrollResponse> EnrollSignedInAsync(EnrollRequest request, SignedRequestData signed, RequestOrigin origin, CancellationToken cancellationToken)
    {
        if (SignInGrants is null || SignInStore is null) throw CoordinatorException.BadRequest(CoordinatorErrorCodes.InvalidBody, "This server takes no sign-in grant.");
        var name = SetupService.RequireName(request.DeviceName, "deviceName");
        if ((request.Kind ?? FleetDeviceKinds.Controller) != FleetDeviceKinds.Controller)
            throw CoordinatorException.BadRequest(CoordinatorErrorCodes.InvalidBody, "A sign-in enrolls a person's controller device; a machine enrolls with a token.");
        if (!FleetDevicePublicKey.TryParse(request.PublicKey, out var key))
            throw CoordinatorException.BadRequest(CoordinatorErrorCodes.InvalidBody, "publicKey must be the base64 of the SubjectPublicKeyInfo of a P-256 key.");
        _authenticator.VerifyWithKey(signed, key);
        var audit = new AuditEntry("device.enroll", AuditEntry.Success, null, key.DeviceId, key.DeviceId, origin.SourceAddress, origin.RequestId, "{\"kind\":\"controller\",\"by\":\"sign_in\"}");
        var grant = SignInGrants.TakeGrant(request.SignInGrant, key.DeviceId);
        if (grant is null)
        {
            await _store.AppendAuditAsync(audit with { Result = Identity.SignIn.SignInErrorCodes.GrantInvalid }, cancellationToken).ConfigureAwait(false);
            Metrics?.Enrollment(Identity.SignIn.SignInErrorCodes.GrantInvalid);
            throw CoordinatorException.Unauthenticated(Identity.SignIn.SignInErrorCodes.GrantInvalid, "The sign-in is used or expired: sign in again.");
        }

        var device = new DeviceRecord(key.DeviceId, grant.OrganizationId, name, FleetDeviceKinds.Controller, key.Text, key.Fingerprint, grant.PersonId, DeviceStatuses.Pending,
            null, null, _time.GetUtcNow(), null, null, 1);
        if (!await SignInStore.RegisterSignedInDeviceAsync(device, audit with { ActorPersonId = grant.PersonId, Details = $"{{\"kind\":\"controller\",\"by\":\"{grant.Method}\"}}" },
                cancellationToken).ConfigureAwait(false))
        {
            if (await _store.GetPersonAsync(grant.PersonId, cancellationToken).ConfigureAwait(false) is not { IsActive: true })
            {
                await _store.AppendAuditAsync(audit with { ActorPersonId = grant.PersonId, Result = Identity.SignIn.SignInErrorCodes.GrantInvalid }, cancellationToken).ConfigureAwait(false);
                throw CoordinatorException.Unauthenticated(Identity.SignIn.SignInErrorCodes.GrantInvalid, "This sign-in is no longer valid.");
            }
            await _store.AppendAuditAsync(audit with { Result = CoordinatorErrorCodes.DeviceExists }, cancellationToken).ConfigureAwait(false);
            throw CoordinatorException.Conflict(CoordinatorErrorCodes.DeviceExists, "A device with this key is already registered.");
        }

        Metrics?.Enrollment("enrolled");
        return new EnrollResponse(device.ToDto(false));
    }

    /// <summary>
    /// Approves a pending device: the calling controller device signed the entry that adds it to the device list, which
    /// must follow the last entry and say exactly what the server holds of the device.
    /// </summary>
    /// <param name="actor">The calling device.</param>
    /// <param name="deviceId">The device to approve.</param>
    /// <param name="request">The request, with the signed entry.</param>
    /// <param name="origin">Where it comes from.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The approved device.</returns>
    /// <exception cref="CoordinatorException">The caller is not a controller, the device is unknown or not pending, or the entry is wrong, badly signed or behind the list.</exception>
    public Task<DeviceDto> ApproveAsync(DeviceRecord actor, string deviceId, DeviceListChangeRequest? request, RequestOrigin origin, CancellationToken cancellationToken)
        => CountedAsync("approve", () => ApproveCoreAsync(actor, deviceId, request, origin, cancellationToken), actor?.OrganizationId);

    private async Task<DeviceDto> ApproveCoreAsync(DeviceRecord actor, string deviceId, DeviceListChangeRequest? request, RequestOrigin origin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        RequireController(actor);
        var device = await RequireDeviceAsync(actor, deviceId, cancellationToken).ConfigureAwait(false);
        if (device.Status != DeviceStatuses.Pending) throw CoordinatorException.Conflict(CoordinatorErrorCodes.DeviceState, $"The device is {device.Status}, not pending.");
        // A controller device signs others in: a controller device of its own person lets it in, or the owner's for the
        // first device of a person who has none (a person company sign-in created).
        var firstOfPerson = false;
        if (device.Kind == FleetDeviceKinds.Controller && (device.OwnerPersonId is null || device.OwnerPersonId != actor.OwnerPersonId))
        {
            firstOfPerson = device.OwnerPersonId is not null && await IsOwnerApprovingFirstDeviceAsync(actor, device, request?.DeviceListEntry, cancellationToken).ConfigureAwait(false);
            if (!firstOfPerson)
                throw CoordinatorException.Forbidden(FleetErrorCodes.Forbidden, "A controller device is approved by a controller device of its own person, or by the owner for a person's first device.");
        }

        var (payload, record) = await ReadEntryAsync(actor, request?.DeviceListEntry, cancellationToken).ConfigureAwait(false);
        DeviceListChain.Require(payload.Operation == FleetDeviceListOperations.Add, "add the device");
        DeviceListChain.Require(payload.DeviceId == device.Id && payload.PublicKey == device.PublicKey, "name the device and its key as the server holds them");
        DeviceListChain.Require(payload.Kind == device.Kind, $"add the device as a {device.Kind}");
        // A controller signs the devices of its own person: a personal machine is its owner's (team machines and their signers come later).
        var expectedOwner = firstOfPerson ? device.OwnerPersonId : actor.OwnerPersonId;
        DeviceListChain.Require(payload.OwnerId is not null && payload.OwnerId == expectedOwner,
            firstOfPerson ? "give the device to the person who signed in on it" : "give the device to the person of the signing device");
        // A controller device that joined with an enrollment token of its person brings no proof of them: the token is made
        // by a device key, which a thief may hold. One that signed in brought it already; the owner who approves the first
        // device of another person vouches for that person, who gets no factor of the owner's.
        if (device.Kind == FleetDeviceKinds.Controller && device.EnrollmentTokenId is not null && !firstOfPerson)
            await RequireStepUpAsync(actor, request?.Confirmation, cancellationToken).ConfigureAwait(false);

        var audit = origin.Audit("device.approve", actor, device.Id, details: $"{{\"seq\":{payload.Sequence}}}");
        var (outcome, approved) = await _store.AppendDeviceListEntryAsync(record, DeviceStatuses.Pending, DeviceStatuses.Approved, payload.OwnerId, audit, cancellationToken)
            .ConfigureAwait(false);
        ThrowIfNotAppended(outcome, approved);
        return approved!.ToDto(_presence.IsOnline(approved!.Id));
    }

    /// <summary>
    /// Revokes a device: an approved device leaves the device list by an entry the calling controller device signed; a
    /// pending one is refused without an entry. Its control connection is closed.
    /// </summary>
    /// <param name="actor">The calling device.</param>
    /// <param name="deviceId">The device to revoke.</param>
    /// <param name="request">The request, with the signed entry for an approved device.</param>
    /// <param name="origin">Where it comes from.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The revoked device.</returns>
    /// <exception cref="CoordinatorException">The caller is not a controller, the device is unknown, revoked or the last controller, or the entry is wrong.</exception>
    public Task<DeviceDto> RevokeAsync(DeviceRecord actor, string deviceId, DeviceListChangeRequest? request, RequestOrigin origin, CancellationToken cancellationToken)
        => CountedAsync("revoke", () => RevokeCoreAsync(actor, deviceId, request, origin, cancellationToken), actor?.OrganizationId);

    private async Task<DeviceDto> RevokeCoreAsync(DeviceRecord actor, string deviceId, DeviceListChangeRequest? request, RequestOrigin origin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        RequireController(actor);
        var device = await RequireDeviceAsync(actor, deviceId, cancellationToken).ConfigureAwait(false);
        if (device.OwnerPersonId != actor.OwnerPersonId && (MayRevokeOther is not { } mayRevoke || !await mayRevoke(actor, device, cancellationToken).ConfigureAwait(false)))
            throw CoordinatorException.Forbidden(FleetErrorCodes.Forbidden, "A device of another person is revoked by an owner or an admin, or by a maintainer of its team.");
        DeviceRecord revoked;
        switch (device.Status)
        {
            case DeviceStatuses.Pending:
                revoked = await _store.RefusePendingDeviceAsync(device.Id, _time.GetUtcNow(), origin.Audit("device.refuse", actor, device.Id), cancellationToken).ConfigureAwait(false)
                    ?? throw CoordinatorException.Conflict(CoordinatorErrorCodes.DeviceState, "The device is no longer pending.");
                break;
            case DeviceStatuses.Approved:
                if (device.Kind == FleetDeviceKinds.Controller)
                {
                    var devices = await _store.ListDevicesAsync(actor.OrganizationId, cancellationToken).ConfigureAwait(false);
                    if (devices.Count(static other => other.Kind == FleetDeviceKinds.Controller && other.Status == DeviceStatuses.Approved) <= 1)
                    {
                        throw CoordinatorException.Conflict(CoordinatorErrorCodes.LastController, "The last controller device cannot be revoked: approve another one first.");
                    }
                }

                var (payload, record) = await ReadEntryAsync(actor, request?.DeviceListEntry, cancellationToken).ConfigureAwait(false);
                DeviceListChain.Require(payload.Operation == FleetDeviceListOperations.Remove && payload.DeviceId == device.Id, "remove the device");
                // The person's recovery key leaves only for the new one that replaces it, with the same step up, which the new
                // one then takes: a stolen device key alone neither removes it nor loses it on the way.
                if (device.Kind == FleetDeviceKinds.Recovery && device.OwnerPersonId == actor.OwnerPersonId)
                    await RequireStepUpAsync(actor, request?.Confirmation, cancellationToken, take: false).ConfigureAwait(false);
                var audit = origin.Audit("device.revoke", actor, device.Id, details: $"{{\"seq\":{payload.Sequence}}}");
                var (outcome, changed) = await _store.AppendDeviceListEntryAsync(record, DeviceStatuses.Approved, DeviceStatuses.Revoked, null, audit, cancellationToken)
                    .ConfigureAwait(false);
                ThrowIfNotAppended(outcome, changed);
                revoked = changed!;
                break;
            default:
                throw CoordinatorException.Conflict(CoordinatorErrorCodes.DeviceState, "The device is already revoked.");
        }

        await _presence.DisconnectAsync(revoked.Id, new FleetError(FleetErrorCodes.Revoked, null, "The device was revoked.")).ConfigureAwait(false);
        // What it had in progress ends with it: a way to sign in its page was adding, a confirmation it held.
        SignInGrants?.ForgetDevice(revoked.Id);
        if (_relays is not null) await _relays.CloseDeviceAsync(revoked.Id).ConfigureAwait(false);
        // The watchers forget it: a revoked machine is no machine of the organization, online or offline. Each of its sessions is
        // removed by itself first, for those who see a session (a grant, one they started) but not the machine, whose id is never
        // sent to them; the removal of the machine goes to those who see it. The revoke committed: they are told whether its caller
        // still waits or not, with no token of the request.
        if (Directory is { } directory)
        {
            // From now on, what it publishes is announced no more; what was announced before is listed below.
            directory.MarkRemoved(revoked.Id);
            foreach (var session in (await _store.ListSessionsAsync(revoked.OrganizationId, CancellationToken.None).ConfigureAwait(false)).Where(session => session.MachineId == revoked.Id))
                directory.Publish(revoked.OrganizationId, new FleetDirectoryChange(FleetServerMethods.ChangeKinds.SessionRemoved, session.Id, Session: session.ToDirectory()));
            directory.Publish(revoked.OrganizationId, new FleetDirectoryChange(FleetServerMethods.ChangeKinds.MachineRemoved, revoked.Id));
        }
        return revoked.ToDto(false);
    }

    /// <summary>
    /// Records the recovery key of the calling controller device's person (<c>doc/fleet/security-and-privacy.md</c>, keys):
    /// the entry that adds it to the device list, signed by that device, and the anchor of the list sealed with it.
    /// </summary>
    /// <param name="actor">The calling device.</param>
    /// <param name="request">The key, its entry and its sealed anchor.</param>
    /// <param name="origin">Where it comes from.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The recovery key as a device of the list.</returns>
    /// <exception cref="CoordinatorException">The caller is not a controller of a person, the request does not read, the entry is wrong or behind the list, or the key exists.</exception>
    public Task<DeviceDto> AddRecoveryKeyAsync(DeviceRecord actor, CreateRecoveryKeyRequest? request, RequestOrigin origin, CancellationToken cancellationToken)
        => CountedAsync("recovery_key", () => AddRecoveryKeyCoreAsync(actor, request, origin, cancellationToken));

    private async Task<DeviceDto> AddRecoveryKeyCoreAsync(DeviceRecord actor, CreateRecoveryKeyRequest? request, RequestOrigin origin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(origin);
        RequireController(actor);
        if (actor.OwnerPersonId is null) throw CoordinatorException.Forbidden(FleetErrorCodes.Forbidden, "A recovery key is made by a controller device of a person.");
        if (request is null || !FleetDevicePublicKey.TryParse(request.PublicKey, out var key) || request.SealedAnchor is not { Length: > 0 and <= 4096 } anchor
            || anchor.Any(char.IsControl))
        {
            throw CoordinatorException.BadRequest(CoordinatorErrorCodes.InvalidBody, "The request needs the public key of the recovery key, the entry that adds it and its sealed anchor.");
        }

        var (payload, record) = await ReadEntryAsync(actor, request.DeviceListEntry, cancellationToken).ConfigureAwait(false);
        DeviceListChain.Require(payload.Operation == FleetDeviceListOperations.Add && payload.DeviceId == key.DeviceId && payload.PublicKey == key.Text, "add the recovery key and its key");
        DeviceListChain.Require(payload.Kind == FleetDeviceKinds.Recovery && payload.OwnerId == actor.OwnerPersonId, "add it as the recovery key of the person of the signing device");
        // A recovery key approves links and recovers devices: a new one is a factor, which the device key alone does not make.
        await RequireStepUpAsync(actor, request.Confirmation, cancellationToken).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        var device = new DeviceRecord(key.DeviceId, actor.OrganizationId, "Recovery key", FleetDeviceKinds.Recovery, key.Text, key.Fingerprint, actor.OwnerPersonId,
            DeviceStatuses.Approved, actor.Id, null, now, now, null, 1);
        var audit = origin.Audit("recovery_key.create", actor, device.Id, details: $"{{\"seq\":{payload.Sequence}}}");
        var (outcome, added) = await _store.AddDeviceWithEntryAsync(device, record, new RecoveryKeyRecord(device.Id, actor.OrganizationId, actor.OwnerPersonId, anchor, now), audit,
            cancellationToken).ConfigureAwait(false);
        ThrowIfNotAdded(outcome);
        return added!.ToDto(false);
    }

    /// <summary>
    /// Signs a new device in with the recovery key of its person, when every device of theirs is lost: the request is signed
    /// by the new device's key, and the entry that adds it as a controller device of that person by the recovery key.
    /// </summary>
    /// <param name="request">The new device and the entry.</param>
    /// <param name="signed">The signature of the request.</param>
    /// <param name="origin">Where it comes from.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The new device, approved.</returns>
    /// <exception cref="CoordinatorException">The request does not verify, the entry is not signed by a recovery key of the organization, does not add this device, or is behind the list.</exception>
    public Task<DeviceDto> RecoverAsync(RecoverRequest? request, SignedRequestData signed, RequestOrigin origin, CancellationToken cancellationToken)
        => CountedAsync("recover", () => RecoverCoreAsync(request, signed, origin, cancellationToken));

    private async Task<DeviceDto> RecoverCoreAsync(RecoverRequest? request, SignedRequestData signed, RequestOrigin origin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(signed);
        ArgumentNullException.ThrowIfNull(origin);
        if (request is null || !FleetDevicePublicKey.TryParse(request.PublicKey, out var key))
            throw CoordinatorException.BadRequest(CoordinatorErrorCodes.InvalidBody, "The request needs the public key and the name of the new device, and the entry that adds it.");
        var name = SetupService.RequireName(request.DeviceName, "deviceName");
        _authenticator.VerifyWithKey(signed, key);
        if (request.DeviceListEntry is null || !FleetDeviceListEntries.TryParsePayload(request.DeviceListEntry.Payload, out var claimed))
            throw CoordinatorException.BadRequest(CoordinatorErrorCodes.EntryInvalid, "The request needs the entry the recovery key signed.");
        var signer = string.IsNullOrEmpty(claimed!.SignerDeviceId) ? null : await _store.GetDeviceAsync(claimed.SignerDeviceId, cancellationToken).ConfigureAwait(false);
        if (signer is not { Kind: FleetDeviceKinds.Recovery, Status: DeviceStatuses.Approved, OwnerPersonId: not null }
            || await _store.GetRecoveryKeyAsync(signer.Id, cancellationToken).ConfigureAwait(false) is null)
        {
            throw CoordinatorException.Forbidden(CoordinatorErrorCodes.RecoveryRefused, "The entry is not signed by a recovery key of this server.");
        }

        // The person of the recovery key is known before its signature is checked: attempts in their name are counted, with a slow path.
        if (RateLimiter is { } limiter) await limiter.RequirePersonAsync(RateLimitedActions.Recover, signer.OwnerPersonId, origin, _store).ConfigureAwait(false);
        var (payload, record) = await ReadEntryAsync(signer, request.DeviceListEntry, cancellationToken).ConfigureAwait(false);
        DeviceListChain.Require(payload.Operation == FleetDeviceListOperations.Add && payload.DeviceId == key.DeviceId && payload.PublicKey == key.Text
            && payload.Kind == FleetDeviceKinds.Controller && payload.OwnerId == signer.OwnerPersonId, "add the device that sends it as a controller device of the person of the recovery key");
        var now = _time.GetUtcNow();
        var audit = origin.Audit("device.recover", signer, key.DeviceId, details: $"{{\"seq\":{payload.Sequence}}}");
        // A device the person signed in on waits as pending: the recovery key confirms it rather than adding it again.
        if (await _store.GetDeviceAsync(key.DeviceId, cancellationToken).ConfigureAwait(false) is { Status: DeviceStatuses.Pending, Kind: FleetDeviceKinds.Controller } pending
            && pending.OwnerPersonId == signer.OwnerPersonId && pending.OrganizationId == signer.OrganizationId)
        {
            var (appended, confirmed) = await _store.AppendDeviceListEntryAsync(record, DeviceStatuses.Pending, DeviceStatuses.Approved, signer.OwnerPersonId, audit, cancellationToken)
                .ConfigureAwait(false);
            ThrowIfNotAppended(appended, confirmed);
            return confirmed!.ToDto(false);
        }

        var device = new DeviceRecord(key.DeviceId, signer.OrganizationId, name, FleetDeviceKinds.Controller, key.Text, key.Fingerprint, signer.OwnerPersonId,
            DeviceStatuses.Approved, signer.Id, null, now, now, null, 1);
        var (outcome, added) = await _store.AddDeviceWithEntryAsync(device, record, null, audit, cancellationToken).ConfigureAwait(false);
        ThrowIfNotAdded(outcome);
        return added!.ToDto(false);
    }

    /// <summary>
    /// The calling device leaves the server: what it published there (facts and sealed metadata, statistics, inventory,
    /// run reports), its copies of keys and the automations given to it are withdrawn, and it is refused from then on. A
    /// controller device that is not the last one sends the entry that removes it from the device list, so that the keys
    /// it held get new epochs.
    /// </summary>
    /// <param name="actor">The calling device.</param>
    /// <param name="request">The request, with the entry that removes the device, or none.</param>
    /// <param name="origin">Where it comes from.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>What was withdrawn.</returns>
    /// <exception cref="CoordinatorException">The entry is not the removal of the calling device, is badly signed, or is behind the list.</exception>
    public async Task<LeaveResponse> LeaveAsync(DeviceRecord actor, LeaveRequest? request, RequestOrigin origin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(origin);
        DeviceListEntryRecord? record = null;
        if (request?.DeviceListEntry is { } entry)
        {
            RequireController(actor);
            var (payload, read) = await ReadEntryAsync(actor, entry, cancellationToken).ConfigureAwait(false);
            DeviceListChain.Require(payload.Operation == FleetDeviceListOperations.Remove && payload.DeviceId == actor.Id, "remove the device that leaves");
            record = read;
        }

        var left = await _store.LeaveAsync(actor.Id, record, _time.GetUtcNow(), origin.Audit("device.leave", actor, actor.Id), cancellationToken).ConfigureAwait(false)
            ?? throw CoordinatorException.Conflict(CoordinatorErrorCodes.EntryConflict, "The device list moved on: read it again and sign an entry that follows its last one.");
        await _presence.DisconnectAsync(actor.Id, new FleetError(FleetErrorCodes.Revoked, null, "The device left the server.")).ConfigureAwait(false);
        if (_relays is not null) await _relays.CloseDeviceAsync(actor.Id).ConfigureAwait(false);
        return left;
    }

    /// <summary>Gives a recovery key the anchor of the device list it sealed when it was made.</summary>
    /// <param name="actor">The calling device: the recovery key.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The sealed anchor.</returns>
    /// <exception cref="CoordinatorException">The caller is not a recovery key the server keeps an anchor for.</exception>
    public async Task<RecoveryAnchorDto> GetRecoveryAnchorAsync(DeviceRecord actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var recovery = actor.Kind == FleetDeviceKinds.Recovery ? await _store.GetRecoveryKeyAsync(actor.Id, cancellationToken).ConfigureAwait(false) : null;
        if (recovery is null) throw CoordinatorException.NotFound(CoordinatorErrorCodes.RecoveryKeyNotFound, "The calling device is not a recovery key of this server.");
        return new RecoveryAnchorDto(actor.Id, recovery.SealedAnchor);
    }

    // A new key that signs for its person (a controller device, a recovery key) is admitted with a step up: the device key
    // alone, which a thief may hold, makes no second factor that would then approve what the first one asks. A person with
    // a way to sign in signs in again with it from the acting device; a person with none admits it soon after the acting
    // device joined independently, when the device could link a first way in by itself anyway. Taken last: a request
    // refused for another reason does not use the confirmation up.
    private async Task RequireStepUpAsync(DeviceRecord actor, string? confirmation, CancellationToken cancellationToken, bool take = true)
    {
        if (actor.OwnerPersonId is not { } person || SignInGrants is not { } grants || SignInStore is not { } signIn)
            throw CoordinatorException.Forbidden(FleetErrorCodes.Forbidden, "A controller device of a person adds a computer or a recovery key.");
        string code, message;
        if ((await signIn.ListLoginsAsync(person, cancellationToken).ConfigureAwait(false)).Count > 0 || (await signIn.ListPasskeysAsync(person, cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            if ((take ? grants.TakeConfirmation(confirmation, actor.Id) : grants.FindConfirmation(confirmation, actor.Id)) is { } confirmed && confirmed.PersonId == person
                && confirmed.OrganizationId == actor.OrganizationId) return;
            (code, message) = (Identity.SignIn.SignInErrorCodes.ConfirmationRequired, "Adding a computer or a recovery key needs you to sign in again with a way you have, from this device.");
        }
        else
        {
            if (await IsInFirstWayInWindowAsync(_store, actor, _time.GetUtcNow(), FirstWayInWindow, cancellationToken).ConfigureAwait(false)) return;
            (code, message) = (Identity.SignIn.SignInErrorCodes.FirstWayInExpired,
                "Adding a computer or a recovery key needs a way to sign in, to sign in again with: link one first.");
        }

        // The endpoint audits the refusal.
        throw CoordinatorException.Forbidden(code, message);
    }

    /// <summary>
    /// Gets whether a controller device stands where its key alone may give its person a first factor: it joined a short
    /// while ago independently of the keys of its own person (the setup code, a sign-in, the recovery key, the invitation
    /// of another person; not an enrollment token a device of its person made, whose key would otherwise renew the window at will).
    /// </summary>
    /// <param name="store">The store, to read the device that made its enrollment token.</param>
    /// <param name="device">The device.</param>
    /// <param name="now">The time now.</param>
    /// <param name="window">How long after it joined.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Whether it does.</returns>
    internal static async Task<bool> IsInFirstWayInWindowAsync(ICoordinatorStore store, DeviceRecord device, DateTimeOffset now, TimeSpan window,
        CancellationToken cancellationToken)
    {
        if (device.ApprovedAt is not { } approved || now - approved > window) return false;
        if (device.EnrollmentTokenId is null) return true;
        var enroller = device.EnrolledByDeviceId is { } id ? await store.GetDeviceAsync(id, cancellationToken).ConfigureAwait(false) : null;
        return enroller is not null && enroller.OwnerPersonId != device.OwnerPersonId;
    }

    // The owner who set the server up signs people in: their controller device, already bound to their person in the
    // list (so that this entry cannot bind it to another), adds the first device of a person who holds none.
    private async Task<bool> IsOwnerApprovingFirstDeviceAsync(DeviceRecord actor, DeviceRecord device, FleetSignedDeviceListEntry? entry, CancellationToken cancellationToken)
    {
        var person = actor.OwnerPersonId is null ? null : await _store.GetPersonAsync(actor.OwnerPersonId, cancellationToken).ConfigureAwait(false);
        if (person is null || person.Role != PersonRoles.Owner) return false;
        var entries = await _store.ListDeviceListAsync(actor.OrganizationId, cancellationToken).ConfigureAwait(false);
        var list = FleetDeviceListVerifier.Verify(entries.Select(static entry => new FleetSignedDeviceListEntry(entry.Payload, entry.Signature)), actor.OrganizationId,
            FleetDeviceListMode.Tolerant);
        if (!list.IsValid) return false;
        var state = list.State;
        if (!state.Members.TryGetValue(actor.Id, out var signer)) return false;
        // The owner's first device, whose person the list does not know yet (its first entry named none), names it in the
        // entry ("sowner"), so that every device's replay gives it to the owner rather than to the person it adds.
        var named = signer.OwnerId is null && actor.Id == state.FirstDeviceId && FleetDeviceListEntries.TryParsePayload(entry?.Payload, out var payload)
            ? payload!.SignerOwnerId
            : null;
        if ((signer.OwnerId ?? named) != actor.OwnerPersonId) return false;
        var first = state.FirstDeviceId is { } id ? state.Tenures.GetValueOrDefault(id)?.Member.OwnerId ?? (id == actor.Id ? named : null) : null;
        return first == actor.OwnerPersonId && !state.Members.Values.Any(member => member.OwnerId == device.OwnerPersonId);
    }

    private static void ThrowIfNotAdded(DeviceListAppendOutcome outcome)
    {
        switch (outcome)
        {
            case DeviceListAppendOutcome.Conflict:
                throw CoordinatorException.Conflict(CoordinatorErrorCodes.EntryConflict, "The device list moved on: read it again and sign an entry that follows its last one.");
            case DeviceListAppendOutcome.DeviceStateChanged:
                throw CoordinatorException.Conflict(CoordinatorErrorCodes.DeviceExists, "A device with this key is registered already.");
        }
    }

    private async Task<DeviceDto> CountedAsync(string operation, Func<Task<DeviceDto>> change, string? organizationId = null)
    {
        try
        {
            var device = await change().ConfigureAwait(false);
            Metrics?.DeviceListChange(operation, null);
            if (DevicesChanged is { } changed && organizationId is not null) changed(organizationId);
            return device;
        }
        catch (CoordinatorException exception)
        {
            Metrics?.DeviceListChange(operation, exception.Code);
            throw;
        }
    }

    internal static string HashToken(string token) => Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private async Task<(FleetDeviceListEntryPayload Payload, DeviceListEntryRecord Record)> ReadEntryAsync(DeviceRecord actor, FleetSignedDeviceListEntry? entry,
        CancellationToken cancellationToken)
    {
        if (!FleetDevicePublicKey.TryParse(actor.PublicKey, out var key)) throw new InvalidOperationException("The key of a device in the table does not read.");
        var payload = DeviceListChain.ReadSigned(entry, key);
        DeviceListChain.Require(payload.SignerDeviceId == actor.Id, "be signed by the device that sends it");
        DeviceListChain.Require(payload.OrganizationId == actor.OrganizationId, "name the organization of the server");
        var list = await _store.ListDeviceListAsync(actor.OrganizationId, cancellationToken).ConfigureAwait(false);
        if (list.Count == 0) throw new InvalidOperationException("An organization without a device list.");
        var last = list[^1];
        if (payload.Sequence != last.Sequence + 1 || !string.Equals(payload.Previous, last.Hash, StringComparison.Ordinal))
        {
            throw CoordinatorException.Conflict(CoordinatorErrorCodes.EntryConflict,
                $"The entry must follow the last entry of the device list (seq {last.Sequence + 1}, prev {last.Hash}): read the list again.");
        }

        // The server keeps no entry the devices would refuse when they replay the list.
        DeviceListChain.RequireAppendable(list, entry!);

        return (payload, new DeviceListEntryRecord(actor.OrganizationId, payload.Sequence, payload.DeviceId, payload.Operation, actor.Id, entry!.Payload, entry.Signature,
            FleetDeviceListEntries.Hash(entry), _time.GetUtcNow()));
    }

    private async Task<DeviceRecord> RequireDeviceAsync(DeviceRecord actor, string deviceId, CancellationToken cancellationToken)
    {
        var device = string.IsNullOrEmpty(deviceId) ? null : await _store.GetDeviceAsync(deviceId, cancellationToken).ConfigureAwait(false);
        if (device is null || device.OrganizationId != actor.OrganizationId) throw CoordinatorException.NotFound(CoordinatorErrorCodes.DeviceNotFound, "No device has this id.");
        return device;
    }

    private static void ThrowIfNotAppended(DeviceListAppendOutcome outcome, DeviceRecord? device)
    {
        switch (outcome)
        {
            case DeviceListAppendOutcome.Conflict:
                throw CoordinatorException.Conflict(CoordinatorErrorCodes.EntryConflict, "The device list moved on: read it again and sign an entry that follows its last one.");
            case DeviceListAppendOutcome.DeviceStateChanged:
                throw CoordinatorException.Conflict(CoordinatorErrorCodes.DeviceState, $"The device is {device?.Status ?? "gone"} now.");
        }
    }

    private static void RequireController(DeviceRecord actor)
    {
        if (actor.Kind != FleetDeviceKinds.Controller)
        {
            throw CoordinatorException.Forbidden(FleetErrorCodes.Forbidden, "Only a controller device (a person's desktop or phone) may do this; a node acts only as itself.");
        }
    }
}
