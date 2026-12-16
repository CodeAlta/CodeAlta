using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeAlta.Fleet.Protocol.Api;

/// <summary>
/// The ways a person signs in to a server (<c>doc/fleet/identity.md</c>, linked sign-in methods). A sign-in grants
/// nothing by itself: it lets the person enroll a new device of theirs, which a device of theirs, their recovery key or
/// the owner then signs into the device list.
/// </summary>
public static class FleetSignInMethods
{
    /// <summary>A passkey (WebAuthn) registered at the server, through the server's own sign-in page.</summary>
    public const string Passkey = "passkey";

    /// <summary>A Microsoft account, personal or work, through the public client of the CodeAlta project.</summary>
    public const string Microsoft = "microsoft";

    /// <summary>A Google account, through the public client of the CodeAlta project.</summary>
    public const string Google = "google";

    /// <summary>
    /// A GitHub account, through the device flow of the CodeAlta GitHub App: the person enters a code at GitHub, the
    /// server asks GitHub until it answers; no redirect and no client secret.
    /// </summary>
    public const string GitHub = "github";

    /// <summary>The OpenID Connect provider of the company, which the owner configures.</summary>
    public const string Company = "company";

    /// <summary>Gets every method, in the order a sign-in page shows them.</summary>
    public static IReadOnlyList<string> All { get; } = [Company, Passkey, Microsoft, Google, GitHub];

    /// <summary>Gets whether a text is a sign-in method.</summary>
    /// <param name="method">The text.</param>
    /// <returns>Whether it is one of <see cref="All"/>.</returns>
    public static bool IsKnown(string? method) => method is Passkey or Microsoft or Google or GitHub or Company;

    /// <summary>Gets whether a method signs in with a code the person enters at the provider (a device flow), rather than through a redirect.</summary>
    /// <param name="method">The method.</param>
    /// <returns>Whether the device polls the server (<c>POST /api/v1/sign-in/poll</c>) instead of listening on a loopback address.</returns>
    public static bool UsesDeviceCode(string? method) => method is GitHub;
}

/// <summary>Why a sign-in starts.</summary>
public static class FleetSignInPurposes
{
    /// <summary>A person signs in on a new device to enroll it: the request is signed by the key of the new device.</summary>
    public const string Enroll = "enroll";

    /// <summary>A person links a sign-in method (or registers a passkey) from an approved controller device of theirs.</summary>
    public const string Link = "link";

    /// <summary>
    /// A person signs in again, from an approved controller device of theirs, with a method linked to them, to confirm a
    /// dangerous action (changing the company sign-in): the sign-in gives a single-use confirmation of a few minutes.
    /// </summary>
    public const string Confirm = "confirm";
}

/// <summary>A sign-in method as a server offers it.</summary>
/// <param name="Id">The method (<see cref="FleetSignInMethods"/>).</param>
/// <param name="DisplayName">Its name for people, such as the name of the company's provider.</param>
/// <param name="Enabled">Whether the owner enabled it.</param>
/// <param name="Available">Whether the server can use it: a public client id is registered, or the company's provider is configured.</param>
/// <param name="BreakGlass">Whether it stays only for the break-glass owner, while the organization requires company sign-in.</param>
/// <param name="RedirectPort">
/// For company sign-in, the port of the loopback address the browser comes back to, which the owner fixed for a provider
/// that compares it; null lets the device choose one. Left out of the JSON when null.
/// </param>
public sealed record SignInMethodDto(string Id, string DisplayName, bool Enabled, bool Available, bool BreakGlass = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RedirectPort = null);

/// <summary>The answer of <c>GET /api/v1/sign-in/methods</c>, which needs no device.</summary>
/// <param name="Organization">The name of the organization, or null while the server has no owner.</param>
/// <param name="Methods">The methods a person may sign in with now: enabled and available.</param>
/// <param name="SsoRequired">Whether the organization requires its company sign-in.</param>
public sealed record SignInMethodsResponse(string? Organization, IReadOnlyList<SignInMethodDto> Methods, bool SsoRequired);

/// <summary>
/// The body of <c>POST /api/v1/sign-in/start</c>, signed with the key it names: the server makes the state, the nonce
/// and the PKCE verifier of an authorization request whose answer comes back to the loopback address of the device; or,
/// for a method that uses a device code (<see cref="FleetSignInMethods.UsesDeviceCode"/>), asks the provider for the
/// code the person enters, and keeps the provider's device code to itself.
/// </summary>
/// <param name="Method">The method (<see cref="FleetSignInMethods"/>).</param>
/// <param name="PublicKey">The public key of the device that signs in: the new device to enroll, or the approved device that links.</param>
/// <param name="RedirectUri">
/// The loopback address the browser comes back to: <c>http://127.0.0.1:&lt;port&gt;/&lt;path&gt;</c>; null for a method
/// that uses a device code.
/// </param>
/// <param name="Purpose">Why (<see cref="FleetSignInPurposes"/>); <see cref="FleetSignInPurposes.Enroll"/> when absent.</param>
/// <param name="Confirmation">
/// For a link: the confirmation of a sign-in of the person with a way in they already have (<see cref="FleetSignInPurposes.Confirm"/>),
/// from the same device, used once. A link needs it, or <paramref name="ApprovalId"/>, unless it is the person's first way in,
/// linked soon after the device joined.
/// </param>
/// <param name="ApprovalId">
/// For a link, instead of <paramref name="Confirmation"/>: an approval of this link (its method, from this device) that another
/// approved controller device of the person signed (<c>POST /api/v1/sign-in/link-approvals</c>), used once.
/// </param>
public sealed record StartSignInRequest(string Method, string PublicKey, string? RedirectUri, string? Purpose = null, string? Confirmation = null,
    string? ApprovalId = null);

/// <summary>A sign-in that started.</summary>
/// <param name="AttemptId">The attempt, which only its device completes.</param>
/// <param name="AuthorizationUrl">The address to open in the system browser: the provider's sign-in, or the page where the person enters <paramref name="UserCode"/>.</param>
/// <param name="State">The state the browser brings back with the code, which the device checks; null for a device code.</param>
/// <param name="ExpiresAt">When the attempt stops working.</param>
/// <param name="UserCode">The code the person enters at <paramref name="AuthorizationUrl"/>, for a method that uses a device code; null otherwise.</param>
/// <param name="PollInterval">How many seconds the device waits between two polls, for a device code; null otherwise.</param>
public sealed record StartSignInResponse(string AttemptId, string AuthorizationUrl, string? State, DateTimeOffset ExpiresAt, string? UserCode = null, int? PollInterval = null);

/// <summary>The body of <c>POST /api/v1/sign-in/complete</c>, signed by the key that started the attempt.</summary>
/// <param name="AttemptId">The attempt.</param>
/// <param name="Code">The code the browser brought back to the loopback address.</param>
/// <param name="State">The state it brought back.</param>
public sealed record CompleteSignInRequest(string AttemptId, string Code, string State);

/// <summary>The person a sign-in proved.</summary>
/// <param name="Id">The person.</param>
/// <param name="DisplayName">Their name.</param>
/// <param name="Email">The email the method gave, or null.</param>
/// <param name="HasDevices">Whether they have an approved controller device, which approves the new one; otherwise the owner does.</param>
public sealed record SignInPersonDto(string Id, string DisplayName, string? Email, bool HasDevices);

/// <summary>What a sign-in gave.</summary>
/// <param name="Method">The method.</param>
/// <param name="Person">The person.</param>
/// <param name="Grant">
/// For an enrollment, the single-use grant that lets the device of the attempt enroll as a controller device of the
/// person (<see cref="EnrollRequest.SignInGrant"/>), valid a few minutes; for a confirmation, the single-use
/// confirmation that this device's person signed in again (<see cref="SetSignInSettingsRequest.Confirmation"/>); null for a link.
/// </param>
/// <param name="GrantExpiresAt">When the grant stops working; null for a link.</param>
/// <param name="Linked">Whether a method was linked to the person (or a passkey registered).</param>
public sealed record CompleteSignInResponse(string Method, SignInPersonDto Person, string? Grant, DateTimeOffset? GrantExpiresAt, bool Linked);

/// <summary>
/// The body of <c>POST /api/v1/sign-in/poll</c>, signed by the key that started an attempt with a device code: the server
/// asks the provider whether the person entered the code, at most once per interval.
/// </summary>
/// <param name="AttemptId">The attempt.</param>
public sealed record PollSignInRequest(string AttemptId);

/// <summary>The answer of a poll: still waiting for the person, or what the sign-in gave, once.</summary>
/// <param name="Pending">Whether the person has not entered the code yet.</param>
/// <param name="PollInterval">How many seconds the device waits before the next poll.</param>
/// <param name="Completed">What the sign-in gave, once it is done; null while it waits.</param>
public sealed record PollSignInResponse(bool Pending, int PollInterval, CompleteSignInResponse? Completed);

/// <summary>The body of <c>POST /api/v1/sign-in/passkey/options</c>, sent by the server's sign-in page.</summary>
/// <param name="AttemptId">The attempt the page was opened for.</param>
public sealed record PasskeyOptionsRequest(string AttemptId);

/// <summary>The options of a passkey ceremony, as the browser takes them.</summary>
/// <param name="Ceremony"><c>create</c> to register a passkey, <c>get</c> to sign in with one.</param>
/// <param name="OptionsJson">The JSON of <c>PublicKeyCredentialCreationOptions</c> or <c>PublicKeyCredentialRequestOptions</c>.</param>
public sealed record PasskeyOptionsResponse(string Ceremony, string OptionsJson);

/// <summary>The body of <c>POST /api/v1/sign-in/passkey/finish</c>: what the browser's ceremony answered.</summary>
/// <param name="AttemptId">The attempt.</param>
/// <param name="CredentialJson">The JSON of the credential (<c>PublicKeyCredential.toJSON()</c>).</param>
public sealed record PasskeyFinishRequest(string AttemptId, string CredentialJson);

/// <summary>Where the page sends the browser once the ceremony is done: the loopback address of the device, with a code and the state.</summary>
/// <param name="RedirectUrl">The address.</param>
public sealed record PasskeyFinishResponse(string RedirectUrl);

/// <summary>The company's OpenID Connect provider, as the server shows it (never its secret).</summary>
/// <param name="Issuer">The issuer, whose discovery document the server reads.</param>
/// <param name="ClientId">The client id the owner registered at the provider.</param>
/// <param name="HasClientSecret">Whether a client secret is set; the server never gives it back.</param>
/// <param name="DisplayName">The name of the provider for people, such as "Contoso".</param>
/// <param name="GroupsClaim">The claim of the ID token that holds the groups (<c>groups</c> or <c>roles</c>).</param>
/// <param name="GroupRoles">The groups that give a role at each company sign-in; empty when roles are set by hand only.</param>
/// <param name="AllowedDomains">The email domains it lets in (a verified email of one of them); empty or null for none named.</param>
/// <param name="AllowedTenants">The tenant ids it lets in (the <c>tid</c> of Entra ID); empty or null for none named.</param>
/// <param name="EveryAccount">
/// Whether every account of the provider is let in: the owner named no domain and no tenant. False with none named, in
/// settings kept before they had to be named, lets nobody in.
/// </param>
/// <param name="NewPersonRole">
/// The role of a person at their first company sign-in, and, when groups give roles, of a person in none of them at each
/// one: <c>member</c>, <c>auditor</c>, <c>guest</c>, <c>admin</c>, or <see cref="FleetNewPersonRoles.Refuse"/> when groups
/// give roles; null for <c>member</c>.
/// </param>
/// <param name="RedirectPort">The port of the loopback address a company sign-in comes back to, for a provider that compares it; null for any port.</param>
public sealed record CompanySignInDto(string Issuer, string ClientId, bool HasClientSecret, string? DisplayName, string GroupsClaim,
    IReadOnlyList<GroupRoleDto>? GroupRoles = null, IReadOnlyList<string>? AllowedDomains = null, IReadOnlyList<string>? AllowedTenants = null, bool EveryAccount = false,
    string? NewPersonRole = null, int? RedirectPort = null);

/// <summary>
/// A group of the company's provider and the organization role its members get at each company sign-in (<c>doc/fleet/identity.md</c>,
/// company SSO): by the group's id, as the groups claim gives it. Never the owner role.
/// </summary>
/// <param name="Group">The id of the group (or the app role) in the claim.</param>
/// <param name="Role">The role: <c>admin</c>, <c>member</c>, <c>auditor</c> or <c>guest</c>.</param>
public sealed record GroupRoleDto(string Group, string Role);

/// <summary>The sign-in settings of the organization (<c>GET /api/v1/sign-in/settings</c>), for an owner's controller device.</summary>
/// <param name="Methods">Every method, with whether it is enabled and available.</param>
/// <param name="Company">The company's provider, or null when none is configured.</param>
/// <param name="RequireSso">Whether people sign in with the company's provider only.</param>
/// <param name="BreakGlassPersonId">The owner who keeps a passkey while company sign-in is required.</param>
/// <param name="Version">The version of the settings, which the next change names.</param>
/// <param name="UpdatedAt">When they were last set, or null for the defaults.</param>
public sealed record SignInSettingsDto(IReadOnlyList<SignInMethodDto> Methods, CompanySignInDto? Company, bool RequireSso, string? BreakGlassPersonId, long Version,
    DateTimeOffset? UpdatedAt)
{
    /// <summary>Gets whether this server enforces the role of new people, including refusal outside the configured groups.</summary>
    public bool SupportsNewPersonRole { get; init; }
}

/// <summary>The kinds of company providers, which decide who the server can let in with no domain named.</summary>
public static class FleetCompanyProviderKinds
{
    /// <summary>A provider of the company's own (Authentik, Keycloak, Authelia...): domains are optional.</summary>
    public const string Own = "own";

    /// <summary>Entra ID with one tenant: the server takes the tenant from the address.</summary>
    public const string EntraOneTenant = "entra";

    /// <summary>Entra ID with several tenants (<c>organizations</c>, <c>common</c>): the tenant ids are needed.</summary>
    public const string EntraSeveralTenants = "entra-multi";

    /// <summary>Google: the email domains are needed, since anyone has a Google account.</summary>
    public const string Google = "google";
}

/// <summary>What a company sign-in gives a person in none of the groups that give a role.</summary>
public static class FleetNewPersonRoles
{
    /// <summary>Their company sign-in is refused: no person is made, and a person already made is refused at their next one (never an owner).</summary>
    public const string Refuse = "refuse";
}

/// <summary>The body of <c>POST /api/v1/sign-in/settings/probe</c>, sent by an owner's controller device.</summary>
/// <param name="Issuer">The address of the provider: its issuer, or its discovery URL.</param>
public sealed record ProbeSignInProviderRequest(string Issuer);

/// <summary>What the server read at the address of a company provider, without saving it.</summary>
/// <param name="Issuer">The issuer it would save.</param>
/// <param name="Kind">The kind of provider (<see cref="FleetCompanyProviderKinds"/>).</param>
/// <param name="TenantId">The tenant of Entra ID with one tenant, as the server would let it in; null otherwise.</param>
public sealed record ProbeSignInProviderResponse(string Issuer, string Kind, string? TenantId);

/// <summary>The company's provider in a change of the settings.</summary>
/// <param name="Issuer">
/// The issuer: an <c>https://</c> address, or its discovery URL (<c>/.well-known/openid-configuration</c> is removed). For
/// Entra ID with one tenant, the server saves the issuer its discovery document names, and lets in that tenant.
/// </param>
/// <param name="ClientId">The client id.</param>
/// <param name="ClientSecret">The client secret; null keeps the one set for the same issuer, empty removes it (a public client with PKCE).</param>
/// <param name="DisplayName">The name for people, or null.</param>
/// <param name="GroupsClaim">The claim of the groups; null for <c>groups</c>.</param>
/// <param name="GroupRoles">The groups that give a role at each company sign-in; null keeps the ones set, empty removes them.</param>
/// <param name="AllowedDomains">
/// The email domains it lets in: an identity is let in only with a verified email (<c>email_verified</c>) of one of them.
/// Null for both keeps the ones set. None named (empty) lets in every account of the provider, except for Google and
/// Entra ID with several tenants, which need them (Entra ID needs its tenants).
/// </param>
/// <param name="AllowedTenants">The tenant ids it lets in (the <c>tid</c> claim; Entra ID needs them, its emails are not verified).</param>
/// <param name="NewPersonRole">The role of new people and of people in no group (<see cref="CompanySignInDto.NewPersonRole"/>); null keeps the one set.</param>
/// <param name="RedirectPort">
/// The port of the loopback address the browser comes back to, from 1024 to 65535, for a provider that compares it; null
/// keeps the one set, 0 lets each device choose one again.
/// </param>
public sealed record CompanySignInSettings(string Issuer, string ClientId, string? ClientSecret = null, string? DisplayName = null, string? GroupsClaim = null,
    IReadOnlyList<GroupRoleDto>? GroupRoles = null, IReadOnlyList<string>? AllowedDomains = null, IReadOnlyList<string>? AllowedTenants = null, string? NewPersonRole = null,
    int? RedirectPort = null);

/// <summary>The body of <c>PUT /api/v1/sign-in/settings</c>, sent by an owner's controller device.</summary>
/// <param name="Version">The version it changes (<see cref="SignInSettingsDto.Version"/>).</param>
/// <param name="EnabledMethods">The methods enabled.</param>
/// <param name="Company">The company's provider; null removes it.</param>
/// <param name="RequireSso">Whether people sign in with the company's provider only (it must be configured and enabled).</param>
/// <param name="BreakGlassPersonId">The owner who keeps a passkey while company sign-in is required; null for the caller's person.</param>
/// <param name="Confirmation">
/// The confirmation of a sign-in of the caller's person with <see cref="FleetSignInPurposes.Confirm"/>, from the calling
/// device, used once: needed when the change touches the company sign-in (its provider, its secret, who it lets in,
/// whether it is on or required, the break-glass owner).
/// </param>
/// <param name="ApprovalId">
/// Instead of <paramref name="Confirmation"/>: an approval of exactly this change that another controller device of the
/// caller's person signed (<c>POST /api/v1/sign-in/settings/approvals</c>), used once.
/// </param>
public sealed record SetSignInSettingsRequest(long Version, IReadOnlyList<string> EnabledMethods, CompanySignInSettings? Company, bool RequireSso,
    string? BreakGlassPersonId = null, string? Confirmation = null, string? ApprovalId = null);

/// <summary>
/// A change of the sign-in settings as an approver sees it, and as its digest covers it: the client secret given only as
/// its SHA-256 (base64url), so that no approval and no other device ever holds it.
/// </summary>
/// <param name="Version">The version the change starts from.</param>
/// <param name="EnabledMethods">The methods enabled.</param>
/// <param name="Issuer">The issuer of the company's provider, or null when the change removes it.</param>
/// <param name="ClientId">Its client id, or null.</param>
/// <param name="ClientSecretSha256">The SHA-256 of a new client secret, empty to remove it, null to keep the one set.</param>
/// <param name="DisplayName">Its name for people, or null.</param>
/// <param name="GroupsClaim">Its groups claim, or null.</param>
/// <param name="GroupRoles">The roles its groups give, or null to keep them.</param>
/// <param name="AllowedDomains">The email domains it lets in, or null.</param>
/// <param name="AllowedTenants">The tenant ids it lets in, or null.</param>
/// <param name="RequireSso">Whether company sign-in is required.</param>
/// <param name="BreakGlassPersonId">The break-glass owner, or null.</param>
/// <param name="NewPersonRole">
/// The role of new people and of people in no group, or null to keep it. Left out of the JSON when null, as every field
/// added after the first version: the digest is made from that JSON, so a change that does not use a field keeps the
/// digest computers of the version before compute, and one that uses it is refused by them (they do not see it, so the
/// digest they compute is not the server's).
/// </param>
/// <param name="EveryAccount">
/// True when the change lets in every account of its provider (no domain and no tenant named, a provider that allows it);
/// null otherwise. Left out of the JSON when null, as <paramref name="NewPersonRole"/>: a computer of the version before,
/// which reads empty lists as letting nobody in, refuses such a change rather than signing it without seeing it.
/// </param>
public sealed record SignInChangeDto(long Version, IReadOnlyList<string> EnabledMethods, string? Issuer, string? ClientId, string? ClientSecretSha256, string? DisplayName,
    string? GroupsClaim, IReadOnlyList<GroupRoleDto>? GroupRoles, IReadOnlyList<string>? AllowedDomains, IReadOnlyList<string>? AllowedTenants, bool RequireSso,
    string? BreakGlassPersonId, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NewPersonRole = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? EveryAccount = null);

/// <summary>A change of the company sign-in that waits for another device of its owner to approve it.</summary>
/// <param name="Id">The approval.</param>
/// <param name="Status"><c>pending</c> or <c>approved</c>.</param>
/// <param name="RequesterDeviceId">The device that asks for the change, which alone applies it.</param>
/// <param name="RequesterName">Its name.</param>
/// <param name="Change">The change.</param>
/// <param name="Digest">The digest of the change (<see cref="FleetSignInApprovals.Digest"/>), which the approver checks and signs.</param>
/// <param name="ExpiresAt">When it stops working.</param>
/// <param name="ApprovedBy">The device that approved it, once approved.</param>
public sealed record SignInApprovalDto(string Id, string Status, string RequesterDeviceId, string? RequesterName, SignInChangeDto Change, string Digest,
    DateTimeOffset ExpiresAt, string? ApprovedBy = null);

/// <summary>The body of <c>POST /api/v1/sign-in/link-approvals</c>: a device asks another device of its person to approve a link.</summary>
/// <param name="Method">The method to link (<see cref="FleetSignInMethods"/>); <c>passkey</c> to register a passkey.</param>
public sealed record RequestLinkApprovalRequest(string Method);

/// <summary>
/// A link of a way to sign in that waits for another approved controller device of the person to approve it
/// (<c>doc/fleet/identity.md</c>, linked sign-in methods).
/// </summary>
/// <param name="Id">The approval.</param>
/// <param name="Status"><c>pending</c> or <c>approved</c>.</param>
/// <param name="RequesterDeviceId">The device that links, which alone uses the approval.</param>
/// <param name="RequesterName">Its name.</param>
/// <param name="Method">The method it links.</param>
/// <param name="Digest">The digest the approver signs (<see cref="FleetSignInApprovals.LinkDigest"/>), which it computes itself from what it is shown.</param>
/// <param name="ExpiresAt">When it stops working.</param>
/// <param name="ApprovedBy">The device that approved it, once approved.</param>
public sealed record SignInLinkApprovalDto(string Id, string Status, string RequesterDeviceId, string? RequesterName, string Method, string Digest, DateTimeOffset ExpiresAt,
    string? ApprovedBy = null);

/// <summary>
/// What a controller device signs to approve a change of the company sign-in that another device of its person asks for:
/// <c>{ "v", "org", "approval", "requester", "digest", "signer", "time" }</c>.
/// </summary>
/// <param name="Version">The version of the format: 1.</param>
/// <param name="OrganizationId">The organization.</param>
/// <param name="ApprovalId">The approval.</param>
/// <param name="RequesterDeviceId">The device that asks for the change.</param>
/// <param name="Digest">The digest of the change, as the approver computed it from what it was shown.</param>
/// <param name="SignerDeviceId">The approving device.</param>
/// <param name="Time">When it approved.</param>
public sealed record FleetSignInApproval(
    [property: JsonPropertyName("v")] int Version,
    [property: JsonPropertyName("org")] string OrganizationId,
    [property: JsonPropertyName("approval")] string ApprovalId,
    [property: JsonPropertyName("requester")] string RequesterDeviceId,
    [property: JsonPropertyName("digest")] string Digest,
    [property: JsonPropertyName("signer")] string SignerDeviceId,
    [property: JsonPropertyName("time")] DateTimeOffset Time);

/// <summary>A signed approval: the exact text signed, and the signature.</summary>
/// <param name="Payload">The JSON of a <see cref="FleetSignInApproval"/>.</param>
/// <param name="Signature">The ECDSA P-256 signature of <see cref="FleetSignInApprovals.GetSignedBytes"/>, r and s in base64url.</param>
public sealed record FleetSignedSignInApproval(string Payload, string Signature);

/// <summary>The digests and the signed approvals of changes of the company sign-in (<c>doc/fleet/identity.md</c>, confirming dangerous actions).</summary>
public static class FleetSignInApprovals
{
    private const string SignDomain = "codealta-sign-in-approval/1\n";
    private const string DigestDomain = "codealta-sign-in-change/1\n";
    private const string LinkDigestDomain = "codealta-sign-in-link/1\n";

    /// <summary>
    /// Gets the digest of a link to approve: the organization, the device that links and the method, under a domain of its
    /// own, so that an approval of a link is never one of a change of the settings.
    /// </summary>
    /// <param name="organizationId">The organization.</param>
    /// <param name="requesterDeviceId">The device that links.</param>
    /// <param name="method">The method it links.</param>
    /// <returns>The base64url of the SHA-256.</returns>
    /// <exception cref="ArgumentException">An argument is null or empty.</exception>
    public static string LinkDigest(string organizationId, string requesterDeviceId, string method)
    {
        ArgumentException.ThrowIfNullOrEmpty(organizationId);
        ArgumentException.ThrowIfNullOrEmpty(requesterDeviceId);
        ArgumentException.ThrowIfNullOrEmpty(method);
        return Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(LinkDigestDomain + organizationId + "\n" + requesterDeviceId + "\n" + method)));
    }

    /// <summary>Describes a change as an approver sees it: the client secret by its SHA-256 only.</summary>
    /// <param name="request">The change.</param>
    /// <returns>The description.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
    public static SignInChangeDto Describe(SetSignInSettingsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var company = request.Company;
        var secret = company?.ClientSecret is { } given ? given.Length == 0 ? string.Empty : Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(given))) : null;
        return new SignInChangeDto(request.Version, [.. request.EnabledMethods], company?.Issuer, company?.ClientId, secret, company?.DisplayName, company?.GroupsClaim,
            company?.GroupRoles is { } roles ? [.. roles] : null, company?.AllowedDomains is { } domains ? [.. domains] : null,
            company?.AllowedTenants is { } tenants ? [.. tenants] : null, request.RequireSso, request.BreakGlassPersonId, company?.NewPersonRole,
            LetsInEveryAccount(company) ? true : null);
    }

    /// <summary>
    /// Whether a company provider as a change gives it lets in every account: no domain and no tenant named (both left
    /// out keeps the ones set), at a provider that is neither Google nor Entra ID. The server refuses Google and Entra ID
    /// with several tenants without them, and lets in its tenant for Entra ID with one.
    /// </summary>
    /// <param name="company">The provider, or null.</param>
    /// <returns>Whether every account of the provider is let in.</returns>
    public static bool LetsInEveryAccount(CompanySignInSettings? company)
    {
        if (company is null || company.AllowedDomains is null && company.AllowedTenants is null || company.AllowedDomains is { Count: > 0 } || company.AllowedTenants is { Count: > 0 }
            || !Uri.TryCreate(company.Issuer?.Trim(), UriKind.Absolute, out var issuer)) return false;
        var host = issuer.Host.TrimEnd('.');
        return !(host.Equals("accounts.google.com", StringComparison.OrdinalIgnoreCase) || host.Equals("login.microsoftonline.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("login.microsoft.com", StringComparison.OrdinalIgnoreCase) || host.Equals("sts.windows.net", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Gets the digest of a change: what an approval binds to, whatever device computes it.</summary>
    /// <param name="change">The change.</param>
    /// <returns>The base64url of the SHA-256 of its canonical JSON.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="change"/> is null.</exception>
    public static string Digest(SignInChangeDto change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var json = JsonSerializer.Serialize(change, FleetSignInApprovalJsonContext.Default.SignInChangeDto);
        return Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(DigestDomain + json)));
    }

    /// <summary>Writes the text of an approval, the text its signer signs.</summary>
    /// <param name="approval">The approval.</param>
    /// <returns>The JSON text.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="approval"/> is null.</exception>
    public static string Serialize(FleetSignInApproval approval)
    {
        ArgumentNullException.ThrowIfNull(approval);
        return JsonSerializer.Serialize(approval, FleetSignInApprovalJsonContext.Default.FleetSignInApproval);
    }

    /// <summary>Reads the text of an approval.</summary>
    /// <param name="payload">The JSON text.</param>
    /// <param name="approval">The approval, or null.</param>
    /// <returns>Whether it reads with its fields.</returns>
    public static bool TryParse(string? payload, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out FleetSignInApproval? approval)
    {
        approval = null;
        if (string.IsNullOrEmpty(payload) || payload.Length > 4096) return false;
        try
        {
            approval = JsonSerializer.Deserialize(payload, FleetSignInApprovalJsonContext.Default.FleetSignInApproval);
        }
        catch (JsonException)
        {
            return false;
        }

        if (approval is null || string.IsNullOrEmpty(approval.OrganizationId) || string.IsNullOrEmpty(approval.ApprovalId) || string.IsNullOrEmpty(approval.RequesterDeviceId)
            || string.IsNullOrEmpty(approval.Digest) || string.IsNullOrEmpty(approval.SignerDeviceId))
        {
            approval = null;
            return false;
        }

        return true;
    }

    /// <summary>Gets the bytes a signer signs for an approval.</summary>
    /// <param name="payload">The JSON text of the approval.</param>
    /// <returns>The UTF-8 of a domain line and the text.</returns>
    /// <exception cref="ArgumentException"><paramref name="payload"/> is null or empty.</exception>
    public static byte[] GetSignedBytes(string payload)
    {
        ArgumentException.ThrowIfNullOrEmpty(payload);
        return Encoding.UTF8.GetBytes(SignDomain + payload);
    }
}

/// <summary>The source-generated contracts of the approvals of sign-in changes; the order of their fields is the one of their digest.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(SignInChangeDto))]
[JsonSerializable(typeof(FleetSignInApproval))]
public sealed partial class FleetSignInApprovalJsonContext : JsonSerializerContext;

/// <summary>A sign-in method linked to a person.</summary>
/// <param name="Method">The method.</param>
/// <param name="Name">What the person sees of it: an email, a GitHub login, the name of a passkey.</param>
/// <param name="CreatedAt">When it was linked.</param>
/// <param name="LastUsedAt">When it last signed in, or null.</param>
/// <param name="Id">What removes it (<c>DELETE /api/v1/sign-in/logins/{id}</c>): opaque, it shows neither the account's issuer nor its subject; null from a server before it.</param>
public sealed record SignInLoginDto(string Method, string Name, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt, string? Id = null);

/// <summary>The source-generated contracts of sign-in.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SignInMethodsResponse))]
[JsonSerializable(typeof(StartSignInRequest))]
[JsonSerializable(typeof(StartSignInResponse))]
[JsonSerializable(typeof(CompleteSignInRequest))]
[JsonSerializable(typeof(CompleteSignInResponse))]
[JsonSerializable(typeof(PollSignInRequest))]
[JsonSerializable(typeof(PollSignInResponse))]
[JsonSerializable(typeof(PasskeyOptionsRequest))]
[JsonSerializable(typeof(PasskeyOptionsResponse))]
[JsonSerializable(typeof(PasskeyFinishRequest))]
[JsonSerializable(typeof(PasskeyFinishResponse))]
[JsonSerializable(typeof(SignInSettingsDto))]
[JsonSerializable(typeof(SetSignInSettingsRequest))]
[JsonSerializable(typeof(ProbeSignInProviderRequest))]
[JsonSerializable(typeof(ProbeSignInProviderResponse))]
[JsonSerializable(typeof(ListResponse<SignInLoginDto>))]
[JsonSerializable(typeof(SignInApprovalDto))]
[JsonSerializable(typeof(ListResponse<SignInApprovalDto>))]
[JsonSerializable(typeof(FleetSignedSignInApproval))]
[JsonSerializable(typeof(RequestLinkApprovalRequest))]
[JsonSerializable(typeof(SignInLinkApprovalDto))]
[JsonSerializable(typeof(ListResponse<SignInLinkApprovalDto>))]
public sealed partial class FleetSignInJsonContext : JsonSerializerContext;
