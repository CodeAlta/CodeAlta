import type { FleetSignInApprovalView, FleetSignInCodeView, FleetSignInLoginView, FleetSignInMethodView, FleetSignInSettingsView } from "#neoastra";
import type { MessageKey } from "../localization";

/** The sign-in methods a server may offer, in the order the page shows them. */
export const signInMethodOrder = ["company", "passkey", "microsoft", "google", "github"] as const;

/** The sign-in methods a person links from one of their computers, the company's account first. */
export const linkableMethods = ["company", "passkey", "microsoft", "google", "github"] as const;

/**
 * What Link… offers: a passkey always, and an account of each method the server offers now (`offered`, as it tells every
 * person), else of each an owner's settings turn on; from a server that says neither, every account but the company's.
 */
export function linkOffers(offered: readonly { id: string }[] | null | undefined, settings: FleetSignInSettingsView | null): string[] {
  const ids = offered ? offered.map(method => method.id) : settings ? settings.methods.filter(method => method.enabled && method.available).map(method => method.id) : null;
  return linkableMethods.filter(method => method === "passkey" || (ids ? ids.includes(method) : method !== "company"));
}

/**
 * Whether an owner turned company sign-in on without linking their own account to it: signing in with it on another
 * computer would then make a second person.
 */
export function companyLinkMissing(settings: FleetSignInSettingsView | null, logins: readonly FleetSignInLoginView[]): boolean {
  return !!settings?.methods.some(method => method.id === "company" && method.enabled && method.available) && !logins.some(login => login.method === "company");
}

/** The methods a server offers, ordered: the company's first. */
export function orderedSignInMethods(methods: readonly FleetSignInMethodView[]): FleetSignInMethodView[] {
  const rank = (id: string) => { const at = signInMethodOrder.indexOf(id as typeof signInMethodOrder[number]); return at < 0 ? signInMethodOrder.length : at; };
  return [...methods].sort((left, right) => rank(left.id) - rank(right.id));
}

/** A line of a change to approve: what it names, and its value when it has one. */
export type ApprovalLine = Readonly<{ key: MessageKey; value?: string }>;

/**
 * Every field of a change of the company sign-in that decides who signs in, as the computer that approves it shows it:
 * the provider, its name and secret, who it lets in, the roles its groups give and their claim, the methods, whether it
 * is required and its break-glass owner, and what it turns off compared with the settings held (when this computer read them).
 */
export function approvalLines(approval: FleetSignInApprovalView, held: FleetSignInSettingsView | null): ApprovalLine[] {
  const lines: ApprovalLine[] = [];
  if (!approval.issuer) lines.push({ key: "SSO removed" });
  else {
    lines.push({ key: "Issuer", value: `${approval.issuer} · ${approval.clientId ?? ""}` });
    if (approval.displayName) lines.push({ key: "Name shown", value: approval.displayName });
    lines.push({ key: "Groups claim", value: approval.groupsClaim ?? "groups" });
  }
  if (approval.companyOff && approval.issuer) lines.push({ key: "SSO turned off" });
  if (approval.allowedDomains.length > 0) lines.push({ key: "Email domains let in", value: approval.allowedDomains.join(", ") });
  if (approval.allowedTenants.length > 0) lines.push({ key: "Tenant ids let in", value: approval.allowedTenants.join(", ") });
  // No domain and no tenant lets in every account of the provider (Entra ID with one tenant lets in that tenant, read from its address).
  if (approval.everyAccount) lines.push({ key: "Anyone with an account at this provider can ask to join." });
  if (approval.groupRoles) lines.push(approval.groupRoles.length === 0 ? { key: "Roles from groups removed" }
    : { key: "Roles from groups", value: approval.groupRoles.map(role => `${role.group} → ${role.role}`).join(", ") });
  const role = approval.newPersonRole?.trim().toLowerCase();
  if (role === "refuse") lines.push({ key: "People in no group cannot sign in" });
  else if (role) lines.push({ key: (approval.groupRoles ?? held?.groupRoles)?.length ? "People in no group" : "Role of new people", value: role });
  lines.push({ key: "Sign in with", value: approval.enabled.join(", ") });
  if (approval.requireSso) {
    lines.push({ key: "Require SSO" });
    lines.push(approval.breakGlassPersonId ? { key: "Break-glass owner", value: approval.breakGlassPersonId } : { key: "Break-glass owner: you" });
  } else if (held?.requireSso) lines.push({ key: "SSO no longer required" });
  if (approval.secretRemoved) lines.push({ key: "Client secret removed" });
  else if (approval.secretChanges) lines.push({ key: "A new client secret" });
  return lines;
}

/** What a failed sign-in says, for the statuses of sign-in; null for the others. */
export function signInProblem(status: string): MessageKey | null {
  switch (status) {
    case "sign_in.cancelled": return "The sign-in was cancelled.";
    case "sign_in.denied": return "The sign-in was refused at the provider.";
    case "sign_in.expired": return "The code expired before it was entered: start the sign-in again.";
    case "sign_in.browser": return "The browser of this computer did not open the sign-in.";
    case "sign_in.port_taken": return "The port of this computer where SSO comes back is in use: close what uses it, then sign in again.";
    case "sign_in.timeout": case "sign_in.invalid_attempt": return "The sign-in took too long: start it again.";
    case "sign_in.method_disabled": return "This server does not offer this sign-in.";
    case "sign_in.sso_required": return "Your organization requires SSO.";
    case "sign_in.not_linked": return "No one at this server linked this account: sign in on one of your computers and link it first.";
    case "sign_in.linked_elsewhere": return "This account is linked to another person of the organization: remove that person in People and access, then link it again.";
    case "sign_in.provider_unavailable": return "The sign-in provider does not answer.";
    case "sign_in.invalid_settings": return "These sign-in settings do not hold.";
    case "sign_in.approval_mismatch": return "The change shown is not the one the server would apply: nothing was approved.";
    // Refused for its domain, its tenant or its groups: the detail of the server says which.
    case "sign_in.identity_not_allowed": return "Your organization does not let this account in.";
    case "sign_in.last_way_in": return "This is your last way to sign in, and you have no recovery key: make your recovery key first, or link another way.";
    case "sign_in.managed_by_organization": return "Managed by your organization: an admin removes a person in People and access";
    case "sign_in.login_not_found": return "This way to sign in was removed already.";
    case "sign_in.first_way_in_expired": return "Link your first way to sign in soon after a computer of yours joins the server: from one that just joined.";
    case "sign_in.confirmation_required": return "Adding a way to sign in needs you to sign in again with one you have, or to approve it on another of your computers.";
    case "sign_in.code_refused": case "sign_in.invalid_token": case "sign_in.wrong_audience": case "sign_in.wrong_issuer": case "sign_in.wrong_nonce":
    case "sign_in.token_expired": case "sign_in.not_fresh": case "sign_in.invalid_passkey": case "sign_in.state_mismatch": case "sign_in.invalid_grant":
      return "The sign-in did not verify: start it again.";
    default: return null;
  }
}

/**
 * Whether the row offers to remove a way in: a linked account or a passkey the server gave an id. A company account is
 * the organization's (an admin removes the person in People and access), and a server before ids removes nothing.
 */
export function removableLogin(login: Pick<FleetSignInLoginView, "method" | "id">): boolean {
  return login.method !== "company" && typeof login.id === "string" && login.id.length > 0;
}

/**
 * The ways a person may confirm a change with, each once, as a refusal of a confirmation names them: the accounts they linked
 * of the method they just used (by their names, as the server lists them) first, then every other linked method by its name.
 */
export function confirmWays(method: string, logins: readonly Pick<FleetSignInLoginView, "method" | "name">[], methodName: (method: string) => string): string[] {
  const ways: string[] = [];
  const add = (way: string) => { if (!ways.includes(way)) ways.push(way); };
  for (const login of logins) if (login.method === method && login.method !== "passkey") add(login.name);
  for (const login of logins) if (login.method !== method || login.method === "passkey") add(methodName(login.method));
  return ways;
}

/** The code of a GitHub sign-in, as the page shows it, with the handle the host continues it with. */
export type SignInCode = Readonly<{ handle: string; userCode: string; url: string }>;

/** The code the host gave, when it is one to show: a short printable code and an https:// page (or one on the loopback, in tests); null otherwise. */
export function signInCode(view: FleetSignInCodeView | null | undefined): SignInCode | null {
  if (!view || typeof view.userCode !== "string" || !/^[\x21-\x7e]{1,64}$/u.test(view.userCode) || typeof view.handle !== "string" || !/^[0-9a-f]{8,64}$/u.test(view.handle)) return null;
  let url: URL;
  try { url = new URL(view.url); } catch { return null; }
  const loopback = url.protocol === "http:" && ["127.0.0.1", "localhost", "[::1]"].includes(url.hostname);
  return url.protocol === "https:" || loopback ? { handle: view.handle, userCode: view.userCode, url: url.href } : null;
}

/** The settings of sign-in as the form edits them. */
export interface SignInDraft {
  enabled: string[];
  issuer: string;
  clientId: string;
  /** The secret typed; empty keeps the one set. */
  clientSecret: string;
  displayName: string;
  groupsClaim: string;
  /** The groups that give a role at each company sign-in. */
  groupRoles: { group: string; role: string }[];
  /** The email domains company sign-in lets in, separated by commas or spaces. */
  allowedDomains: string;
  /** The tenant ids company sign-in lets in, separated by commas or spaces. */
  allowedTenants: string;
  requireSso: boolean;
  /** The role of new people and, when groups give roles, of people in none of them: a role of `groupRoleChoices`, or `refuse`. */
  newPersonRole: string;
  /** The port SSO comes back to, fixed for a provider that compares it, as typed; empty for any port. */
  redirectPort: string;
}

/** The roles a group may give: every role but owner, from the widest. */
export const groupRoleChoices = ["admin", "member", "auditor", "guest"] as const;

/** The values of a list typed with commas or spaces, trimmed, in lower case, once each. */
export function allowedValues(text: string): string[] {
  return [...new Set(text.split(/[\s,;]+/u).map(value => value.trim().toLowerCase()).filter(value => value.length > 0))];
}

/** The draft of settings as the server holds them. */
export function signInDraft(view: FleetSignInSettingsView): SignInDraft {
  return {
    enabled: view.methods.filter(method => method.enabled).map(method => method.id), issuer: view.issuer ?? "", clientId: view.clientId ?? "", clientSecret: "",
    displayName: view.displayName ?? "", groupsClaim: view.groupsClaim || "groups", groupRoles: (view.groupRoles ?? []).map(role => ({ ...role })),
    allowedDomains: (view.allowedDomains ?? []).join(", "), allowedTenants: (view.allowedTenants ?? []).join(", "), requireSso: view.requireSso,
    newPersonRole: view.newPersonRole || "member", redirectPort: view.redirectPort ? String(view.redirectPort) : "",
  };
}

/** The port typed, from 1024 to 65535; null when none is typed, NaN when what is typed is not one. */
export function redirectPortOf(draft: Pick<SignInDraft, "redirectPort">): number | null {
  const text = draft.redirectPort.trim();
  if (!text) return null;
  const port = /^\d{1,5}$/u.test(text) ? Number(text) : Number.NaN;
  return port >= 1024 && port <= 65535 ? port : Number.NaN;
}

/** The address SSO comes back to, to register at the provider: on the port fixed, or on any. */
export function companyRedirect(port: number | null): string {
  return port && Number.isFinite(port) ? `http://localhost:${port}/callback` : "http://localhost/callback";
}

/** The port a change sends: null when the draft keeps the one held, 0 when it lets each computer choose one again. */
export function redirectPortChange(draft: Pick<SignInDraft, "redirectPort">, view: Pick<FleetSignInSettingsView, "redirectPort">): number | null {
  const port = redirectPortOf(draft) ?? 0;
  return port === (view.redirectPort ?? 0) ? null : port;
}

/** The value of the role of new people that refuses the company sign-in of people in no group. */
export const refuseNewPerson = "refuse";

/**
 * The kind of a company provider, from its address as typed (an issuer or a discovery URL), as the server tells it:
 * `google` and Entra ID with several tenants (`entra-multi`) need whom they let in named; Entra ID with one tenant
 * (`entra`) lets in that tenant; a provider of the company's own (`own`) may let in every account. Null for no address.
 */
export function providerKind(issuer: string): "own" | "entra" | "entra-multi" | "google" | null {
  let url: URL;
  try { url = new URL(issuer.trim()); } catch { return null; }
  const host = url.hostname.toLowerCase().replace(/\.+$/u, "");
  if (host === "accounts.google.com") return "google";
  if (!isEntraIssuer(issuer)) return "own";
  // One tenant only as the server reads it from the address, `<tenant>/v2.0` (a discovery URL of it too): any other
  // Entra ID address (`sts.windows.net/<tenant>/`, `organizations`) needs the tenant ids named.
  const segments = url.pathname.replace(/\/\.well-known\/openid-configuration\/?$/iu, "").split("/").filter(segment => segment.length > 0);
  const tenant = segments.length === 2 && segments[1] === "v2.0" ? segments[0].toLowerCase() : null;
  return !tenant || tenant === "organizations" || tenant === "common" || tenant === "consumers" ? "entra-multi" : "entra";
}

/** The tenant ids a change sends: none for Entra ID with one tenant, whose tenant the server reads from the address. */
export function companyTenants(draft: Pick<SignInDraft, "allowedTenants">, kind: string | null): string[] {
  return kind === "entra" ? [] : allowedValues(draft.allowedTenants);
}

/**
 * Whether the draft lets in every account of its provider: a provider of the company's own with no domain and no tenant
 * named. The window warns of it, and its confirmation says it again.
 */
export function letsInEveryAccount(draft: SignInDraft, kind: string | null = providerKind(draft.issuer)): boolean {
  return hasCompany(draft) && kind === "own" && allowedValues(draft.allowedDomains).length === 0 && allowedValues(draft.allowedTenants).length === 0;
}

/** Whether the draft names a company provider. */
export function hasCompany(draft: SignInDraft): boolean {
  return draft.issuer.trim().length > 0 || draft.clientId.trim().length > 0;
}

/** Whether an issuer is Microsoft Entra ID's (its host): a provider that never confirms an email, so its accounts are let in by tenant id. */
export function isEntraIssuer(issuer: string): boolean {
  try {
    const host = new URL(issuer.trim()).hostname.toLowerCase().replace(/\.+$/u, "");
    return host === "login.microsoftonline.com" || host === "login.microsoft.com" || host === "sts.windows.net";
  } catch { return false; }
}

/** Whether a provider address is an https:// (or loopback http:// for tests) URL with no userinfo, query or fragment. */
export function isValidProviderAddress(issuer: string): boolean {
  let url: URL;
  const text = issuer.trim();
  if (text.length > 2048 || /[?#]/u.test(text)) return false;
  try { url = new URL(text); } catch { return false; }
  return (url.protocol === "https:" || url.protocol === "http:" && ["127.0.0.1", "localhost", "[::1]"].includes(url.hostname))
    && !url.username && !url.password;
}

/**
 * The role of new people a change sends: null when the draft keeps the one held. A change that does not touch it then
 * leaves it out of its approval, whose digest computers of the version before compute the same.
 */
export function newPersonRoleChange(draft: SignInDraft, view: Pick<FleetSignInSettingsView, "newPersonRole">): string | null {
  return draft.newPersonRole === (view.newPersonRole || "member") ? null : draft.newPersonRole;
}

/** Requiring SSO keeps the owner's passkey as their way in when the provider fails. */
export const requireSsoPasskeyProblem = "Requiring SSO needs a passkey of yours first, to sign in if the provider fails: add one with Link… > Add a passkey.";

/** The problems of a draft that only say a field is not filled yet: shown once the owner tries to save, not while they type. */
export const unfilledDraftProblems: ReadonlySet<MessageKey> = new Set<MessageKey>(["The issuer is an https:// address.", "SSO needs its client id.",
  "SSO needs its issuer and client id.", "Each group needs its id.", "The port is a number from 1024 to 65535."]);

/**
 * Why a draft cannot be saved; null when it can. The kind of provider is told by its address, or by what the server read
 * there when it read it (`kind`). Requiring SSO needs a passkey of the owner who saves it (`hasPasskey`): the server keeps
 * it as their way in when the provider fails.
 */
export function signInDraftProblem(draft: SignInDraft, kind: string | null = providerKind(draft.issuer), hasPasskey = true): MessageKey | null {
  if (hasCompany(draft)) {
    if (!isValidProviderAddress(draft.issuer))
      return "The issuer is an https:// address.";
    if (!draft.clientId.trim()) return "SSO needs its client id.";
    if (Number.isNaN(redirectPortOf(draft))) return "The port is a number from 1024 to 65535.";
    // Anyone has a Google account, and Entra ID with several tenants lets in any company's: they need whom they let in named.
    if (kind === "google" && allowedValues(draft.allowedDomains).length === 0) return "Google needs the email domains it lets in: anyone has a Google account.";
    if (kind === "entra-multi" && allowedValues(draft.allowedTenants).length === 0) return "Entra ID for several companies needs the tenant ids it lets in.";
  } else if (draft.enabled.includes("company")) {
    return "SSO needs its issuer and client id.";
  }
  if (draft.requireSso && (!hasCompany(draft) || !draft.enabled.includes("company"))) return "Requiring SSO needs SSO on.";
  if (draft.requireSso && !hasPasskey) return requireSsoPasskeyProblem;
  if (!hasCompany(draft)) return null;
  const groups = draft.groupRoles.map(role => role.group.trim());
  if (groups.some(group => !group)) return "Each group needs its id.";
  if (new Set(groups).size !== groups.length) return "A group gives one role.";
  if (draft.newPersonRole === refuseNewPerson && groups.length === 0) return "Refusing the people in no group needs the groups that give a role.";
  return null;
}

/** What the row of sign-in says: the methods on, and whether company sign-in is required. */
export function signInSummary(view: FleetSignInSettingsView): { key: MessageKey; methods: string } {
  const names = view.methods.filter(method => method.enabled && method.available).map(method => method.name);
  return { key: view.requireSso ? "SSO required" : names.length === 0 ? "No sign-in: enrollment codes only" : "Sign in with {methods}", methods: names.join(", ") };
}
