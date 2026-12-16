using CodeAlta.Desktop.Fleet;
using CodeAlta.Fleet.Protocol;
using CodeAlta.Fleet.Protocol.Api;
using CodeAlta.Fleet.Server;
using NeoAstra.Rpc;

namespace CodeAlta.Desktop.Rpc;

// Sign-in (doc/fleet/identity.md): the methods of a server, Join an organization through the system browser (or, for
// GitHub, with a code the person enters at GitHub, which the page shows: two calls, no channel), the methods linked to
// this computer's person, and the settings an owner changes. No token reaches the page.
internal sealed partial class FleetServerService
{
    /// <summary>The ways a person may sign in to a server now.</summary>
    [NeoRpcMethod("signInMethods")]
    public async Task<FleetSignInMethodsResult> SignInMethodsAsync(FleetSignInMethodsRequest request, CancellationToken cancellationToken)
    {
        if (Refuse(request?.ExpectedEpoch) is { } refused) return new(refused, null, [], false, null);
        if (!FleetServerAddress.TryParse(request!.Url, out var address, out var pin)) return new("invalid_url", null, [], false, null);
        try
        {
            var methods = await _servers!.GetSignInMethodsAsync(address, pin, cancellationToken).ConfigureAwait(false);
            return new("ok", methods.Organization, [.. methods.Methods.Select(static method => new FleetSignInMethodView(method.Id, method.DisplayName, method.BreakGlass))],
                methods.SsoRequired, null);
        }
        catch (Exception exception) when (Failure(exception) is { } failure)
        {
            return new(failure.Status, null, [], false, failure.Message);
        }
    }

    /// <summary>
    /// Starts a sign-in that uses a code (GitHub), to join a server (<c>url</c>) or to link the account from this computer
    /// (<c>linkId</c>): the code the person enters at the provider, and the handle that <c>joinWithSignIn</c> or
    /// <c>linkSignIn</c> continues with and <c>openSignInPage</c> opens the page of.
    /// </summary>
    [NeoRpcMethod("startSignInCode")]
    public async Task<FleetSignInCodeResult> StartSignInCodeAsync(FleetSignInCodeRequest request, CancellationToken cancellationToken)
    {
        if (Refuse(request?.ExpectedEpoch) is { } refused) return new(refused, null, null);
        if (!FleetSignInMethods.UsesDeviceCode(request!.Method)) return new("invalid_request", null, null);
        try
        {
            FleetSignInCode code;
            if (request.LinkId is not null)
            {
                if (!FleetServerLinkStore.IsValidId(request.LinkId) || request.Purpose is not (null or FleetSignInPurposes.Link or FleetSignInPurposes.Confirm))
                    return new("invalid_request", null, null);
                if (request.Purpose == FleetSignInPurposes.Confirm)
                {
                    code = await _servers!.StartConfirmCodeAsync(request.LinkId, request.Method, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    // A link that is not the person's first way in: they sign in again with one they have first.
                    var (confirmation, approval) = await AuthorizeLinkAsync(request.LinkId, request.Method, request.ConfirmWith, request.ConfirmHandle, request.RecoveryWords,
                        cancellationToken).ConfigureAwait(false);
                    code = await _servers!.StartLinkCodeAsync(request.LinkId, request.Method, confirmation, approval, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                if (!FleetServerAddress.TryParse(request.Url, out var address, out var pin)) return new("invalid_url", null, null);
                code = await _servers!.StartJoinCodeAsync(address, request.Method, pin, cancellationToken).ConfigureAwait(false);
            }

            return new("ok", new FleetSignInCodeView(code.Handle, code.UserCode, code.Page.AbsoluteUri, Time(code.ExpiresAt)), null);
        }
        catch (DesktopSignInException exception) { return new(exception.Code, null, exception.Message); }
        catch (InvalidOperationException exception) { return new("already_linked", null, exception.Message); }
        catch (Exception exception) when (Failure(exception) is { } failure) { return new(failure.Status, null, failure.Message); }
    }

    /// <summary>Opens, in the browser of the system, the page where the person enters the code of a sign-in that waits; no other address.</summary>
    [NeoRpcMethod("openSignInPage")]
    public FleetServerActionResult OpenSignInPage(FleetSignInPageRequest request)
    {
        if (Refuse(request?.ExpectedEpoch) is { } refused) return new(refused, null);
        return _servers!.OpenSignInPage(request!.Handle) ? new("ok", null) : new("sign_in.browser", null);
    }

    /// <summary>
    /// Joins a server by signing in through the system browser with one of its methods, or, for GitHub, by waiting until
    /// the person entered the code of <c>startSignInCode</c>: this computer then waits, pending, for a device of the
    /// person, their recovery key or the owner.
    /// </summary>
    [NeoRpcMethod("joinWithSignIn")]
    public async Task<FleetSignInJoinResult> JoinWithSignInAsync(FleetSignInJoinRequest request, CancellationToken cancellationToken)
    {
        if (Refuse(request?.ExpectedEpoch) is { } refused) return new(refused, null, null, false, null);
        if (!FleetServerAddress.TryParse(request!.Url, out var address, out var pin)) return new("invalid_url", null, null, false, null);
        if (!FleetSignInMethods.IsKnown(request.Method)) return new("invalid_request", null, null, false, null);
        try
        {
            var (link, person) = await _servers!.JoinWithSignInAsync(address, request.Method, request.Handle, pin, cancellationToken).ConfigureAwait(false);
            ChangedLocally?.Invoke();
            return new("ok", Result(link).Server, person.DisplayName, person.HasDevices, null);
        }
        catch (DesktopSignInException exception) { return new(exception.Code, null, null, false, exception.Message); }
        catch (InvalidOperationException exception) { return new("already_linked", null, null, false, exception.Message); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return new("sign_in.cancelled", null, null, false, null); }
        catch (Exception exception) when (Failure(exception) is { } failure) { return new(failure.Status, null, null, false, failure.Message); }
    }

    /// <summary>
    /// Links a sign-in method to the person of this computer at a server, or registers a passkey, through the system
    /// browser; or, for GitHub, waits until the person entered the code of <c>startSignInCode</c>.
    /// </summary>
    [NeoRpcMethod("linkSignIn")]
    public async Task<FleetServerActionResult> LinkSignInAsync(FleetSignInLinkRequest request, CancellationToken cancellationToken)
    {
        if (Refuse(request?.ExpectedEpoch) is { } refused) return new(refused, null);
        if (!FleetServerLinkStore.IsValidId(request!.LinkId) || !FleetSignInMethods.IsKnown(request.Method)) return new("invalid_request", null);
        try
        {
            // A method through the browser takes the confirmation or the approval here; one with a code took it when its code started.
            var (confirmation, approval) = FleetSignInMethods.UsesDeviceCode(request.Method) ? (null, null)
                : await AuthorizeLinkAsync(request.LinkId, request.Method, request.ConfirmWith, request.ConfirmHandle, request.RecoveryWords, cancellationToken).ConfigureAwait(false);
            await _servers!.LinkSignInAsync(request.LinkId, request.Method, request.Handle, confirmation, approval, cancellationToken).ConfigureAwait(false);
            return new("ok", null);
        }
        catch (DesktopSignInException exception) { return new(exception.Code, exception.Message); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return new("sign_in.cancelled", null); }
        catch (Exception exception) when (Failure(exception) is { } failure) { return new(failure.Status, failure.Message); }
    }

    /// <summary>
    /// How people sign in to the organization of a server: the methods linked to this computer's person and, for an owner,
    /// the methods of the organization, its company sign-in and whether it is required; never a secret.
    /// </summary>
    [NeoRpcMethod("signInSettings")]
    public async Task<FleetSignInSettingsResult> SignInSettingsAsync(FleetServerLinkRequest request, CancellationToken cancellationToken)
    {
        if (Refuse(request?.ExpectedEpoch) is { } refused) return new(refused, null, [], null);
        if (!FleetServerLinkStore.IsValidId(request!.LinkId)) return new("invalid_request", null, [], null);
        try
        {
            var logins = await _servers!.ListSignInLoginsAsync(request.LinkId, cancellationToken).ConfigureAwait(false);
            FleetSignInSettingsView? settings = null;
            FleetSignInApprovalView[] approvals = [];
            // The links of ways to sign in another computer of this person asks this one to approve: for every person.
            FleetSignInLinkApprovalView[] linkApprovals = [];
            try
            {
                linkApprovals = [.. (await _servers.ListLinkApprovalsAsync(request.LinkId, cancellationToken).ConfigureAwait(false)).Select(static approval =>
                    new FleetSignInLinkApprovalView(approval.Id, approval.RequesterName ?? approval.RequesterDeviceId, approval.Method, approval.Digest, Time(approval.ExpiresAt)))];
            }
            catch (Exception exception) when (exception is FleetServerException or FleetDeviceListException)
            {
                // A server before link approvals has none; a device list that does not verify shows none to approve.
            }

            // The methods the server offers, which are the ones the person may link: for every person, an owner's settings aside.
            FleetSignInMethodView[]? offered = null;
            try
            {
                offered = [.. (await _servers.GetLinkedSignInMethodsAsync(request.LinkId, cancellationToken).ConfigureAwait(false)).Methods
                    .Select(static method => new FleetSignInMethodView(method.Id, method.DisplayName, method.BreakGlass))];
            }
            catch (Exception exception) when (exception is FleetServerException or HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                // Without them, the page offers what an owner's settings or the methods of its own say.
            }

            try
            {
                settings = SettingsView(await _servers.GetSignInSettingsAsync(request.LinkId, cancellationToken).ConfigureAwait(false));
                // The changes of the company sign-in another computer of this person asks this one to approve.
                approvals = [.. (await _servers.ListSignInApprovalsAsync(request.LinkId, cancellationToken).ConfigureAwait(false)).Select(ApprovalView)];
            }
            catch (FleetServerException exception) when (exception.Code == FleetErrorCodes.Forbidden)
            {
                // A member sees the methods of their person only.
            }

            return new("ok", settings, [.. logins.Select(static login => new FleetSignInLoginView(login.Method, login.Name, Time(login.CreatedAt),
                login.LastUsedAt is { } used ? Time(used) : null, login.Id))], null, approvals, linkApprovals, offered);
        }
        catch (Exception exception) when (Failure(exception) is { } failure)
        {
            return new(failure.Status, null, [], failure.Message);
        }
    }

    /// <summary>
    /// Removes a way the person of this computer signs in at a server, a linked account or a passkey: it signs them in no
    /// more. The server keeps a company account and the last way in of an owner without a recovery key, and says why.
    /// </summary>
    [NeoRpcMethod("removeSignInLogin")]
    public async Task<FleetServerActionResult> RemoveSignInLoginAsync(FleetSignInLoginRemoveRequest request, CancellationToken cancellationToken)
    {
        if (Refuse(request?.ExpectedEpoch) is { } refused) return new(refused, null);
        if (!FleetServerLinkStore.IsValidId(request!.LinkId) || request.LoginId is not { Length: > 0 and <= 128 } loginId) return new("invalid_request", null);
        try
        {
            await _servers!.RemoveSignInLoginAsync(request.LinkId, loginId, cancellationToken).ConfigureAwait(false);
            ChangedLocally?.Invoke();
            return new("ok", null);
        }
        catch (Exception exception) when (Failure(exception) is { } failure)
        {
            return new(failure.Status, failure.Message);
        }
    }

    /// <summary>Changes how people sign in to the organization of a server; an owner's computer only.</summary>
    [NeoRpcMethod("setSignInSettings")]
    public async Task<FleetSignInSettingsResult> SetSignInSettingsAsync(FleetSignInSettingsRequest request, CancellationToken cancellationToken)
    {
        if (Refuse(request?.ExpectedEpoch) is { } refused) return new(refused, null, [], null);
        if (!FleetServerLinkStore.IsValidId(request!.LinkId) || request.Enabled is not { Length: <= 8 } enabled || enabled.Any(static method => !FleetSignInMethods.IsKnown(method))
            || request.Issuer is { Length: > MaximumText } || request.ClientId is { Length: > 512 } || request.ClientSecret is { Length: > MaximumText }
            || request.DisplayName is { Length: > 128 } || request.GroupsClaim is { Length: > 64 } || request.AllowedDomains is { Length: > 50 }
            || request.AllowedTenants is { Length: > 50 } || request.AllowedDomains?.Any(static value => value is null or { Length: > 253 }) == true
            || request.AllowedTenants?.Any(static value => value is null or { Length: > 64 }) == true
            || request.ConfirmWith is not null && !FleetSignInMethods.IsKnown(request.ConfirmWith) && request.ConfirmWith != ConfirmOnDevice
            || request.NewPersonRole is { Length: > 16 } || request.RedirectPort is < 0 or (> 0 and < 1024) or > 65535
            || request.GroupRoles is { Length: > 200 } || request.GroupRoles?.Any(static role => role is null || role.Group is not { Length: > 0 and <= 256 } || role.Role is not { Length: <= 16 }) == true)
            return new("invalid_request", null, [], null);
        var company = string.IsNullOrWhiteSpace(request.Issuer) && string.IsNullOrWhiteSpace(request.ClientId)
            ? null
            : new CompanySignInSettings(request.Issuer?.Trim() ?? string.Empty, request.ClientId?.Trim() ?? string.Empty, request.ClientSecret,
                string.IsNullOrWhiteSpace(request.DisplayName) ? null : request.DisplayName.Trim(), string.IsNullOrWhiteSpace(request.GroupsClaim) ? null : request.GroupsClaim.Trim(),
                request.GroupRoles is null ? null : [.. request.GroupRoles.Select(static role => new GroupRoleDto(role.Group.Trim(), role.Role))],
                request.AllowedDomains, request.AllowedTenants, request.NewPersonRole, request.RedirectPort);
        try
        {
            // A change of the company sign-in asks the person to sign in again first, or another of their computers to approve
            // exactly this change: the page names the way once the server asked.
            var change = new SetSignInSettingsRequest(request.Version, enabled, company, request.RequireSso);
            if (request.ConfirmWith == ConfirmOnDevice)
                change = change with { ApprovalId = await _servers!.ApproveOnAnotherDeviceAsync(request.LinkId, change, cancellationToken).ConfigureAwait(false) };
            else if (request.ConfirmWith is { } method)
                change = change with { Confirmation = await _servers!.ConfirmSignInAsync(request.LinkId, method, request.Handle, cancellationToken).ConfigureAwait(false) };
            var settings = await _servers!.SetSignInSettingsAsync(request.LinkId, change, cancellationToken).ConfigureAwait(false);
            return new("ok", SettingsView(settings), [], null);
        }
        catch (DesktopSignInException exception) { return new(exception.Code, null, [], exception.Message); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return new("sign_in.cancelled", null, [], null); }
        catch (Exception exception) when (Failure(exception) is { } failure)
        {
            return new(failure.Status, null, [], failure.Message);
        }
    }

    /// <summary>
    /// Has the server read the address of a company provider, without saving it, while an owner types it: the issuer it
    /// would save and the kind of provider, which decides what the window asks.
    /// </summary>
    [NeoRpcMethod("probeSignInProvider")]
    public async Task<FleetSignInProbeResult> ProbeSignInProviderAsync(FleetSignInProbeRequest request, CancellationToken cancellationToken)
    {
        if (Refuse(request?.ExpectedEpoch) is { } refused) return new(refused, null, null, null, null);
        if (!FleetServerLinkStore.IsValidId(request!.LinkId) || request.Issuer is not { Length: > 0 and <= MaximumText }) return new("invalid_request", null, null, null, null);
        try
        {
            var probed = await _servers!.ProbeSignInProviderAsync(request.LinkId, request.Issuer.Trim(), cancellationToken).ConfigureAwait(false);
            return new("ok", null, probed.Issuer, probed.Kind, probed.TenantId);
        }
        catch (Exception exception) when (Failure(exception) is { } failure)
        {
            return new(failure.Status, failure.Message, null, null, null);
        }
    }

    /// <summary>
    /// Approves, from this computer, a change of the company sign-in another computer of this person asks for: this computer
    /// checks the change against its digest and signs it.
    /// </summary>
    [NeoRpcMethod("approveSignInChange")]
    public async Task<FleetServerActionResult> ApproveSignInChangeAsync(FleetSignInApprovalRequest request, CancellationToken cancellationToken)
    {
        if (Refuse(request?.ExpectedEpoch) is { } refused) return new(refused, null);
        // The digest of the change the page showed: what this computer signs, or nothing.
        if (!FleetServerLinkStore.IsValidId(request!.LinkId) || request.ApprovalId is not { Length: > 0 and <= 128 } || request.Digest is not { Length: > 0 and <= 128 })
            return new("invalid_request", null);
        try
        {
            await _servers!.ApproveSignInChangeAsync(request.LinkId, request.ApprovalId, request.Digest, cancellationToken).ConfigureAwait(false);
            return new("ok", null);
        }
        catch (InvalidOperationException exception) { return new("sign_in.approval_mismatch", exception.Message); }
        catch (Exception exception) when (Failure(exception) is { } failure) { return new(failure.Status, failure.Message); }
    }

    // The way of confirming a change of the company sign-in by an approval on another computer of the person.
    private const string ConfirmOnDevice = "device";

    // The way of confirming a link with the recovery key of the person, on this computer.
    private const string ConfirmWithRecoveryKey = "recovery";

    // What lets a link add a way in: the person signs in again with one they have (its confirmation), another computer of
    // theirs approves this link ("device", its approval), or their recovery key does here ("recovery"); nothing for a first way in.
    private async Task<(string? Confirmation, string? Approval)> AuthorizeLinkAsync(string linkId, string method, string? confirmWith, string? confirmHandle,
        string? recoveryWords, CancellationToken cancellationToken)
    {
        if (confirmWith is null) return (null, null);
        if (confirmWith == ConfirmOnDevice) return (null, await _servers!.ApproveLinkOnAnotherDeviceAsync(linkId, method, cancellationToken).ConfigureAwait(false));
        if (confirmWith == ConfirmWithRecoveryKey)
        {
            if (recoveryWords is not { Length: > 0 and <= 1024 } words) throw new DesktopSignInException("invalid_request", "The words of the recovery key are missing.");
            // A word that is no word of a recovery key is said by its position, as in a recovery.
            if (FleetRecoveryKey.UnknownWordPosition(words) is > 0 and var position)
                throw new DesktopSignInException("recovery.unknown_word", position.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return (null, await _servers!.ApproveLinkWithRecoveryKeyAsync(linkId, method, words, cancellationToken).ConfigureAwait(false));
        }

        if (!FleetSignInMethods.IsKnown(confirmWith)) throw new DesktopSignInException("invalid_request", "The way to sign in again is not a sign-in method.");
        return (await _servers!.ConfirmSignInAsync(linkId, confirmWith, confirmHandle, cancellationToken).ConfigureAwait(false), null);
    }

    /// <summary>
    /// Approves, from this computer, a link of a way to sign in another computer of this person asks for: exactly the link
    /// the page showed, by its digest.
    /// </summary>
    [NeoRpcMethod("approveSignInLink")]
    public async Task<FleetServerActionResult> ApproveSignInLinkAsync(FleetSignInLinkApprovalRequest request, CancellationToken cancellationToken)
    {
        if (Refuse(request?.ExpectedEpoch) is { } refused) return new(refused, null);
        if (!FleetServerLinkStore.IsValidId(request!.LinkId) || request.ApprovalId is not { Length: > 0 and <= 128 } || request.Digest is not { Length: > 0 and <= 128 })
            return new("invalid_request", null);
        try
        {
            await _servers!.ApproveLinkAsync(request.LinkId, request.ApprovalId, request.Digest, cancellationToken).ConfigureAwait(false);
            return new("ok", null);
        }
        catch (InvalidOperationException exception) { return new("sign_in.approval_mismatch", exception.Message); }
        catch (KeyNotFoundException exception) { return new("sign_in.invalid_attempt", exception.Message); }
        catch (Exception exception) when (Failure(exception) is { } failure) { return new(failure.Status, failure.Message); }
    }

    // A change to approve as the page shows it: every field that decides who signs in, never the client secret (only whether
    // it changes), and the digest this computer computed of exactly that, which the page sends back to approve it.
    private static FleetSignInApprovalView ApprovalView(SignInApprovalDto approval)
    {
        var change = approval.Change;
        return new(approval.Id, approval.RequesterName ?? approval.RequesterDeviceId, change.Issuer, change.ClientId, change.ClientSecretSha256 is not null,
            [.. change.AllowedDomains ?? []], [.. change.AllowedTenants ?? []], change.RequireSso, [.. change.EnabledMethods], Time(approval.ExpiresAt),
            FleetSignInApprovals.Digest(change), change.DisplayName, change.GroupsClaim,
            change.GroupRoles is { } roles ? [.. roles.Select(static role => new FleetSignInGroupRoleView(role.Group, role.Role))] : null,
            change.ClientSecretSha256 is { Length: 0 }, change.BreakGlassPersonId, !change.EnabledMethods.Contains(FleetSignInMethods.Company), change.NewPersonRole,
            change.EveryAccount == true);
    }

    /// <summary>The sign-in settings as the page shows them: never the client secret, only whether one is set.</summary>
    /// <param name="settings">The settings as the server gives them.</param>
    /// <returns>The view.</returns>
    internal static FleetSignInSettingsView SettingsView(SignInSettingsDto settings)
        => new([.. settings.Methods.Select(static method => new FleetSignInMethodSettingView(method.Id, method.DisplayName, method.Enabled, method.Available))],
            settings.Company?.Issuer, settings.Company?.ClientId, settings.Company?.HasClientSecret ?? false, settings.Company?.DisplayName, settings.Company?.GroupsClaim ?? "groups",
            [.. (settings.Company?.GroupRoles ?? []).Select(static role => new FleetSignInGroupRoleView(role.Group, role.Role))], settings.RequireSso, (int)Math.Min(settings.Version, int.MaxValue), settings.UpdatedAt is { } updated ? Time(updated) : null,
            [.. settings.Company?.AllowedDomains ?? []], [.. settings.Company?.AllowedTenants ?? []], settings.Company?.EveryAccount ?? false, settings.Company?.NewPersonRole,
            settings.Company?.RedirectPort);
}

/// <summary>The address of a company provider for the server to read, without saving it.</summary>
/// <param name="ExpectedEpoch">The host epoch the page knows.</param>
/// <param name="LinkId">The link of the server.</param>
/// <param name="Issuer">The address as the owner typed it: the issuer, or the discovery URL.</param>
internal sealed record FleetSignInProbeRequest(string ExpectedEpoch, string LinkId, string Issuer);

/// <summary>What the server read at the address of a company provider.</summary>
/// <param name="Status"><c>ok</c>, the code of the server's refusal (<c>sign_in.invalid_settings</c> when it could not read the provider), <c>unreachable</c>, <c>not_found</c>, <c>invalid_request</c>, <c>stale_epoch</c> or <c>unavailable</c>.</param>
/// <param name="Message">What the failure said.</param>
/// <param name="Issuer">The issuer the server would save.</param>
/// <param name="Kind">The kind of provider: <c>own</c>, <c>entra</c> (one tenant), <c>entra-multi</c> or <c>google</c>.</param>
/// <param name="TenantId">The tenant of Entra ID with one tenant, which the server lets in; null otherwise.</param>
internal sealed record FleetSignInProbeResult(string Status, string? Message, string? Issuer, string? Kind, string? TenantId);

/// <summary>A request for the sign-in methods of a server.</summary>
/// <param name="ExpectedEpoch">The host epoch the page knows.</param>
/// <param name="Url">The address of the server.</param>
internal sealed record FleetSignInMethodsRequest(string ExpectedEpoch, string Url);

/// <summary>A sign-in method a server offers.</summary>
/// <param name="Id">The method: <c>company</c>, <c>passkey</c>, <c>microsoft</c>, <c>google</c> or <c>github</c>.</param>
/// <param name="Name">Its name, such as the name of the company's provider.</param>
/// <param name="BreakGlass">Whether only the break-glass owner may use it, while company sign-in is required.</param>
internal sealed record FleetSignInMethodView(string Id, string Name, bool BreakGlass);

/// <summary>The sign-in methods of a server.</summary>
/// <param name="Status"><c>ok</c>, <c>invalid_url</c>, <c>unreachable</c>, the code of the server's refusal, <c>stale_epoch</c> or <c>unavailable</c>.</param>
/// <param name="Organization">The name of the organization, once set up.</param>
/// <param name="Methods">The methods offered.</param>
/// <param name="SsoRequired">Whether the organization requires its company sign-in.</param>
/// <param name="Message">What the failure said.</param>
internal sealed record FleetSignInMethodsResult(string Status, string? Organization, FleetSignInMethodView[] Methods, bool SsoRequired, string? Message);

/// <summary>A server to join by signing in.</summary>
/// <param name="ExpectedEpoch">The host epoch the page knows.</param>
/// <param name="Url">The address of the server.</param>
/// <param name="Method">The method.</param>
/// <param name="Handle">The handle of <c>startSignInCode</c>, for GitHub; null otherwise.</param>
internal sealed record FleetSignInJoinRequest(string ExpectedEpoch, string Url, string Method, string? Handle = null);

/// <summary>The outcome of a join by sign-in.</summary>
/// <param name="Status">
/// <c>ok</c>, <c>invalid_url</c>, <c>invalid_request</c>, <c>already_linked</c>, <c>unreachable</c>, <c>sign_in.cancelled</c>,
/// <c>sign_in.browser</c>, <c>sign_in.timeout</c>, the code of the server's refusal (<c>sign_in.*</c>), <c>stale_epoch</c> or <c>unavailable</c>.
/// </param>
/// <param name="Server">The server, once linked (pending).</param>
/// <param name="Person">The name of the person who signed in.</param>
/// <param name="HasDevices">Whether the person has another device, which approves this one; otherwise the owner does.</param>
/// <param name="Message">What the failure said.</param>
internal sealed record FleetSignInJoinResult(string Status, FleetServerView? Server, string? Person, bool HasDevices, string? Message);

/// <summary>A sign-in that uses a code (GitHub) to start: to join a server, or to link the account from this computer.</summary>
/// <param name="ExpectedEpoch">The host epoch the page knows.</param>
/// <param name="Method">The method: <c>github</c>.</param>
/// <param name="Url">The address of the server to join; null for a link.</param>
/// <param name="LinkId">The link whose person links the account; null to join.</param>
/// <param name="Purpose"><c>confirm</c> for a sign-in that confirms a change of the settings; null to link (with a link) or join.</param>
/// <param name="ConfirmWith">For a link, the method the person signs in again with first (one they have); null for their first way in.</param>
/// <param name="ConfirmHandle">The handle of the <c>confirm</c> code of <paramref name="ConfirmWith"/>, for GitHub; null otherwise.</param>
/// <param name="RecoveryWords">The words of the recovery key, when <paramref name="ConfirmWith"/> is <c>recovery</c>; null otherwise. They stay on this computer.</param>
internal sealed record FleetSignInCodeRequest(string ExpectedEpoch, string Method, string? Url, string? LinkId, string? Purpose = null, string? ConfirmWith = null,
    string? ConfirmHandle = null, string? RecoveryWords = null);

/// <summary>The code a person enters at the provider to finish a sign-in (GitHub).</summary>
/// <param name="Handle">What <c>joinWithSignIn</c>, <c>linkSignIn</c> and <c>openSignInPage</c> name it by.</param>
/// <param name="UserCode">The code.</param>
/// <param name="Url">The page where it is entered.</param>
/// <param name="ExpiresAt">When it stops working.</param>
internal sealed record FleetSignInCodeView(string Handle, string UserCode, string Url, string ExpiresAt);

/// <summary>The code of a sign-in that started.</summary>
/// <param name="Status"><c>ok</c>, <c>invalid_url</c>, <c>invalid_request</c>, <c>already_linked</c>, <c>unreachable</c>, <c>sign_in.busy</c>, the code of the server's refusal, <c>stale_epoch</c> or <c>unavailable</c>.</param>
/// <param name="Code">The code, once started.</param>
/// <param name="Message">What the failure said.</param>
internal sealed record FleetSignInCodeResult(string Status, FleetSignInCodeView? Code, string? Message);

/// <summary>The page of a code to open in the browser.</summary>
/// <param name="ExpectedEpoch">The host epoch the page knows.</param>
/// <param name="Handle">The handle of the code.</param>
internal sealed record FleetSignInPageRequest(string ExpectedEpoch, string Handle);

/// <summary>A method to link to this computer's person at a server.</summary>
/// <param name="ExpectedEpoch">The host epoch the page knows.</param>
/// <param name="LinkId">The id of the link.</param>
/// <param name="Method">The method; <c>passkey</c> registers a passkey.</param>
/// <param name="Handle">The handle of <c>startSignInCode</c>, for GitHub; null otherwise.</param>
/// <param name="ConfirmWith">The method the person signs in again with first (one they have), for a method through the browser; null for their first way in.</param>
/// <param name="ConfirmHandle">The handle of the <c>confirm</c> code of <paramref name="ConfirmWith"/>, for GitHub; null otherwise.</param>
/// <param name="RecoveryWords">The words of the recovery key, when <paramref name="ConfirmWith"/> is <c>recovery</c>; null otherwise. They stay on this computer.</param>
internal sealed record FleetSignInLinkRequest(string ExpectedEpoch, string LinkId, string Method, string? Handle = null, string? ConfirmWith = null, string? ConfirmHandle = null,
    string? RecoveryWords = null);

/// <summary>A method of the organization as an owner sees it.</summary>
/// <param name="Id">The method.</param>
/// <param name="Name">Its name.</param>
/// <param name="Enabled">Whether it is enabled.</param>
/// <param name="Available">Whether the server can use it.</param>
internal sealed record FleetSignInMethodSettingView(string Id, string Name, bool Enabled, bool Available);

/// <summary>How people sign in to an organization, for its owner.</summary>
/// <param name="Methods">Every method.</param>
/// <param name="Issuer">The issuer of the company's provider, or null.</param>
/// <param name="ClientId">Its client id, or null.</param>
/// <param name="HasClientSecret">Whether a client secret is set.</param>
/// <param name="DisplayName">Its name for people, or null.</param>
/// <param name="GroupsClaim">The claim of the groups.</param>
/// <param name="GroupRoles">The groups that give a role at each company sign-in.</param>
/// <param name="RequireSso">Whether company sign-in is required.</param>
/// <param name="Version">The version, which a change names.</param>
/// <param name="UpdatedAt">When they were last set, or null.</param>
/// <param name="AllowedDomains">The email domains company sign-in lets in.</param>
/// <param name="AllowedTenants">The tenant ids company sign-in lets in.</param>
/// <param name="EveryAccount">Whether company sign-in lets in every account of its provider (none named); false with none named lets nobody in.</param>
/// <param name="NewPersonRole">The role of new people and of people in no group (<c>refuse</c> refuses them); null for <c>member</c>.</param>
/// <param name="RedirectPort">The port a company sign-in comes back to, fixed for a provider that compares it; null for any port.</param>
internal sealed record FleetSignInSettingsView(FleetSignInMethodSettingView[] Methods, string? Issuer, string? ClientId, bool HasClientSecret, string? DisplayName, string GroupsClaim,
    FleetSignInGroupRoleView[] GroupRoles, bool RequireSso, int Version, string? UpdatedAt, string[] AllowedDomains, string[] AllowedTenants, bool EveryAccount, string? NewPersonRole,
    int? RedirectPort = null);

/// <summary>A group of the company's provider and the role its members get at each company sign-in.</summary>
/// <param name="Group">The id of the group in the groups claim.</param>
/// <param name="Role">The role: <c>admin</c>, <c>member</c>, <c>auditor</c> or <c>guest</c>.</param>
internal sealed record FleetSignInGroupRoleView(string Group, string Role);

/// <summary>A method linked to this computer's person.</summary>
/// <param name="Method">The method.</param>
/// <param name="Name">What it shows: an email, a login, a passkey.</param>
/// <param name="CreatedAt">When it was linked.</param>
/// <param name="LastUsedAt">When it last signed in, or null.</param>
/// <param name="Id">What removes it (<c>removeSignInLogin</c>); null from a server that removes none.</param>
internal sealed record FleetSignInLoginView(string Method, string Name, string CreatedAt, string? LastUsedAt, string? Id = null);

/// <summary>A way the person of this computer signs in at a server, to remove.</summary>
/// <param name="ExpectedEpoch">The host epoch the page knows.</param>
/// <param name="LinkId">The link of the server.</param>
/// <param name="LoginId">The id of the way in.</param>
internal sealed record FleetSignInLoginRemoveRequest(string ExpectedEpoch, string LinkId, string LoginId);

/// <summary>How people sign in to an organization.</summary>
/// <param name="Status"><c>ok</c>, the code of the server's refusal, <c>unreachable</c>, <c>not_found</c>, <c>invalid_request</c>, <c>stale_epoch</c> or <c>unavailable</c>.</param>
/// <param name="Settings">The settings of the organization, for an owner; null for a member.</param>
/// <param name="Logins">The methods linked to this computer's person.</param>
/// <param name="Message">What the failure said.</param>
/// <param name="Approvals">For an owner, the changes of the company sign-in other computers of theirs ask this one to approve.</param>
/// <param name="LinkApprovals">The links of ways to sign in other computers of this person ask this one to approve.</param>
/// <param name="Offered">The methods the server offers now, which the person may link; null when the server did not say.</param>
internal sealed record FleetSignInSettingsResult(string Status, FleetSignInSettingsView? Settings, FleetSignInLoginView[] Logins, string? Message,
    FleetSignInApprovalView[]? Approvals = null, FleetSignInLinkApprovalView[]? LinkApprovals = null, FleetSignInMethodView[]? Offered = null);

/// <summary>A link of a way to sign in another computer of this person asks this one to approve.</summary>
/// <param name="Id">The approval.</param>
/// <param name="RequestedBy">The computer that links.</param>
/// <param name="Method">The method it links: <c>passkey</c>, <c>company</c>, <c>microsoft</c>, <c>google</c> or <c>github</c>.</param>
/// <param name="Digest">The digest of the link, which <c>approveSignInLink</c> names.</param>
/// <param name="ExpiresAt">When it stops waiting.</param>
internal sealed record FleetSignInLinkApprovalView(string Id, string RequestedBy, string Method, string Digest, string ExpiresAt);

/// <summary>A link to approve from this computer.</summary>
/// <param name="ExpectedEpoch">The host epoch the page knows.</param>
/// <param name="LinkId">The link of the server.</param>
/// <param name="ApprovalId">The approval.</param>
/// <param name="Digest">The digest of the link the page showed: this computer signs that link or nothing.</param>
internal sealed record FleetSignInLinkApprovalRequest(string ExpectedEpoch, string LinkId, string ApprovalId, string Digest);

/// <summary>A change of the company sign-in another computer of this person asks this one to approve.</summary>
/// <param name="Id">The approval.</param>
/// <param name="RequestedBy">The computer that asks.</param>
/// <param name="Issuer">The issuer it sets, or null to remove the company sign-in.</param>
/// <param name="ClientId">The client id it sets.</param>
/// <param name="SecretChanges">Whether it sets or removes the client secret.</param>
/// <param name="AllowedDomains">The email domains it lets in.</param>
/// <param name="AllowedTenants">The tenant ids it lets in.</param>
/// <param name="RequireSso">Whether it requires company sign-in.</param>
/// <param name="Enabled">The methods it enables.</param>
/// <param name="ExpiresAt">When it stops waiting.</param>
/// <param name="Digest">The digest this computer computed of the change shown, which <c>approveSignInChange</c> names.</param>
/// <param name="DisplayName">The name of the company's provider it sets, or null.</param>
/// <param name="GroupsClaim">The claim of the groups it sets, or null for <c>groups</c>.</param>
/// <param name="GroupRoles">The roles the groups give that it sets; null keeps the ones set, empty removes them.</param>
/// <param name="SecretRemoved">Whether it removes the client secret.</param>
/// <param name="BreakGlassPersonId">The break-glass owner it names; null for the person of the computer that asks (yours).</param>
/// <param name="CompanyOff">Whether company sign-in is off after it.</param>
/// <param name="NewPersonRole">The role of new people and of people in no group it sets (<c>refuse</c> refuses them), or null to keep it.</param>
/// <param name="EveryAccount">Whether it lets in every account of the provider: no domain and no tenant named.</param>
internal sealed record FleetSignInApprovalView(string Id, string RequestedBy, string? Issuer, string? ClientId, bool SecretChanges, string[] AllowedDomains, string[] AllowedTenants,
    bool RequireSso, string[] Enabled, string ExpiresAt, string Digest, string? DisplayName, string? GroupsClaim, FleetSignInGroupRoleView[]? GroupRoles, bool SecretRemoved,
    string? BreakGlassPersonId, bool CompanyOff, string? NewPersonRole = null, bool EveryAccount = false);

/// <summary>A change to approve from this computer.</summary>
/// <param name="ExpectedEpoch">The host epoch the page knows.</param>
/// <param name="LinkId">The link of the server.</param>
/// <param name="ApprovalId">The approval.</param>
/// <param name="Digest">The digest of the change the page showed (<see cref="FleetSignInApprovalView.Digest"/>): this computer signs that change or nothing.</param>
internal sealed record FleetSignInApprovalRequest(string ExpectedEpoch, string LinkId, string ApprovalId, string Digest);

/// <summary>A change of how people sign in to an organization.</summary>
/// <param name="ExpectedEpoch">The host epoch the page knows.</param>
/// <param name="LinkId">The id of the link.</param>
/// <param name="Version">The version the page read.</param>
/// <param name="Enabled">The methods enabled.</param>
/// <param name="Issuer">The issuer of the company's provider; empty with the client id for none.</param>
/// <param name="ClientId">Its client id.</param>
/// <param name="ClientSecret">Its client secret; null keeps the one set, empty removes it.</param>
/// <param name="DisplayName">Its name for people.</param>
/// <param name="GroupsClaim">The claim of the groups; null for <c>groups</c>.</param>
/// <param name="RequireSso">Whether company sign-in is required.</param>
/// <param name="GroupRoles">The groups that give a role at each company sign-in; null keeps the ones set.</param>
/// <param name="AllowedDomains">The email domains company sign-in lets in.</param>
/// <param name="AllowedTenants">The tenant ids company sign-in lets in.</param>
/// <param name="ConfirmWith">
/// The method the person signs in again with to confirm a change of the company sign-in (the server answered
/// <c>sign_in.confirmation_required</c>); null for none.
/// </param>
/// <param name="Handle">The handle of <c>startSignInCode</c> with the purpose <c>confirm</c>, for GitHub; null otherwise.</param>
/// <param name="NewPersonRole">The role of new people and of people in no group (<c>refuse</c> refuses them); null keeps the one set.</param>
/// <param name="RedirectPort">The port a company sign-in comes back to, from 1024 to 65535; null keeps the one set, 0 lets each computer choose one.</param>
internal sealed record FleetSignInSettingsRequest(string ExpectedEpoch, string LinkId, int Version, string[] Enabled, string? Issuer, string? ClientId, string? ClientSecret,
    string? DisplayName, string? GroupsClaim, bool RequireSso, FleetSignInGroupRoleView[]? GroupRoles = null, string[]? AllowedDomains = null, string[]? AllowedTenants = null,
    string? ConfirmWith = null, string? Handle = null, string? NewPersonRole = null, int? RedirectPort = null);
