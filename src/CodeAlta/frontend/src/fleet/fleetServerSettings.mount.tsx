// Disposable page: Settings > Fleet > Server on a host that holds one server of this computer, the owner's, whose fleet sends
// its telemetry through it. Driven by fleetServerSettings.browser.test.ts through `fleetFixture`: what the page asks is recorded.
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import type { FleetDeviceView, FleetServerDeviceRequest, FleetServerRecoverRequest, FleetServerView, FleetSignInApprovalView, FleetSignInCodeRequest, FleetSignInLinkApprovalView, FleetSignInLinkRequest, FleetSignInLoginView, FleetSignInSettingsRequest,
  FleetSignInSettingsView, FleetTelemetryRequest, FleetTelemetryView, FleetUpdateCampaignView, FleetUpdatePolicyRequest, FleetUpdateStartRequest, FleetUpdatesView } from "#neoastra";
import { ShellLanguageContext } from "../shellLanguage";
import { FleetServerSettings, type FleetServerApi } from "./FleetServerSettings";

document.documentElement.classList.add("bp6-dark");

const calls: string[] = [];
// The owner has no recovery key yet; a laptop of theirs waits for its approval.
let recoveryKey = false;
const server = (): FleetServerView => ({ id: "home", url: "https://fleet.example", organization: "Home", link: "approved", connection: "online", problem: null, controller: true,
  spaces: [], recoveryKey, shareUrl: null, stop: null });
const recoveryWords = "acid acorn actor agent alarm album alien alpha amber anchor angel ankle apple apron arena arrow atlas attic autumn award bacon badge bagel baker "
  + "bamboo banjo barn basil basket beach beacon bear";
const pending: FleetDeviceView = { id: "laptop", name: "Laptop", kind: "controller", status: "pending", online: false, words: "otter river robin saddle salmon pearl",
  createdAt: "2026-11-03T08:00:00Z" };
let devices: FleetDeviceView[] = [pending];
// Entries of the device list a newer version wrote, which the host skipped; a test sets them.
let skippedEntries = 0;
// Changes of the company sign-in another computer of the owner asks this one to approve; a test adds one.
let approvals: FleetSignInApprovalView[] = [];
let linkApprovals: FleetSignInLinkApprovalView[] = [];
// The clipboard of the page is recorded, as headless Edge refuses to write the real one.
Object.defineProperty(navigator, "clipboard", { configurable: true, value: { writeText: async (text: string) => { calls.push(JSON.stringify({ copied: text })); } } });
let telemetry: FleetTelemetryView = { enabled: true, endpoint: "https://otlp.example:4318", protocol: "http/protobuf", route: "server", signals: ["traces", "metrics"],
  headers: [{ name: "x-api-key", masked: "••••6789" }], environment: null, updatedAt: null };
// Two nodes, one offline; no campaign until the page starts one.
let updates: FleetUpdatesView = { serverVersion: "4.0.1", serverPending: null, serverLastOutcome: null,
  policy: { mode: "manual", pinnedVersion: null, feed: null, window: null, timeZone: null, lastCheckAt: null, lastCheckMessage: null }, campaigns: [],
  machines: [{ id: "mac", name: "Mac mini", version: "4.0.1", online: true }, { id: "linux", name: "Linux box", version: "4.0.1", online: false }] };
const campaign = (request: FleetUpdateStartRequest): FleetUpdateCampaignView => ({ id: "c1", sequence: 1, state: request.notBefore ? "scheduled" : "updating_nodes",
  targetVersion: request.version ?? "4.0.2", feed: request.feed ?? "https://api.nuget.org/v3/index.json", notBefore: request.notBefore, timeZone: request.timeZone,
  automatic: false, rollback: false, serverState: "pending", serverMessage: null, createdAt: "2026-11-03T08:00:00Z",
  machines: updates.machines.filter(machine => !request.machines || request.machines.includes(machine.id)).map(machine => ({ id: machine.id, name: machine.name,
    state: machine.online ? "switching" : "pending", running: machine.version, message: null, online: machine.online })) });
// Passkeys, Microsoft and GitHub on, Google not registered by the project yet, no company sign-in; the owner linked nothing.
let signIn: FleetSignInSettingsView = { methods: [
  { id: "company", name: "SSO", enabled: false, available: false }, { id: "passkey", name: "Passkey", enabled: true, available: true },
  { id: "microsoft", name: "Microsoft", enabled: true, available: true }, { id: "google", name: "Google", enabled: true, available: false },
  { id: "github", name: "GitHub", enabled: true, available: true }], issuer: null, clientId: null, hasClientSecret: false, displayName: null, groupsClaim: "groups", groupRoles: [],
  requireSso: false, version: 0, updatedAt: null, allowedDomains: [], allowedTenants: [], everyAccount: false, newPersonRole: null, redirectPort: null };
let logins: FleetSignInLoginView[] = [];
const unavailable = async () => { throw new Error("not in this fixture"); };
// Left, the page is empty; the recovery key of the person links it again.
let linked = true;
// How long a read of the servers takes, and the changes the host announces, which a test sends.
let statusDelay = 0;
let reads = 0;
let announce: (() => void) | null = null;
let releaseProbe: (() => void) | null = null;
const api: FleetServerApi = {
  status: async () => {
    reads++;
    if (statusDelay) await new Promise(resolve => setTimeout(resolve, statusDelay));
    return { status: "ok", servers: linked ? [server()] : [], deviceId: "device-1", words: "apple river stone", personName: "Alex Example" };
  },
  leave: async () => { calls.push(JSON.stringify({ leave: "home" })); linked = false; return { status: "ok", message: null }; },
  recover: async (request: FleetServerRecoverRequest) => {
    calls.push(JSON.stringify({ recover: request.url, words: request.words }));
    // A word that is no word of a recovery key: the host says its position only.
    const typo = request.words.split(/\s+/u).filter(Boolean).findIndex(word => word === "zzzz");
    if (typo >= 0) return { status: "recovery.unknown_word", server: null, message: String(typo + 1), recoveryWords: null };
    if (request.words !== recoveryWords) return { status: "recovery.refused", server: null, message: null, recoveryWords: null };
    linked = true;
    recoveryKey = true;
    return { status: "ok", server: server(), message: null, recoveryWords: null };
  },
  devices: async () => ({ status: "ok", devices, message: null, skippedEntries }),
  approve: async (request: FleetServerDeviceRequest) => {
    calls.push(JSON.stringify({ approve: request.deviceId, words: request.words, kind: request.kind }));
    devices = devices.map(device => device.id === request.deviceId ? { ...device, status: "approved" } : device);
    return { status: "ok", device: devices.find(device => device.id === request.deviceId) ?? null, message: null };
  },
  createRecoveryKey: async (request: { confirmWith: string | null }) => {
    // As the server: a person with a way to sign in signs in again with it first.
    if (logins.length > 0 && !request.confirmWith) return { status: "sign_in.confirmation_required", words: null, message: null };
    calls.push(JSON.stringify(request.confirmWith ? { recoveryKey: "made", confirmWith: request.confirmWith } : { recoveryKey: "made" }));
    recoveryKey = true;
    return { status: "ok", words: recoveryWords, message: null };
  },
  telemetry: async () => ({ status: "ok", telemetry, message: null }),
  setTelemetry: async (request: FleetTelemetryRequest) => {
    calls.push(JSON.stringify({ enabled: request.enabled, endpoint: request.endpoint, route: request.route, signals: request.signals, headers: request.headers }));
    telemetry = { ...telemetry, enabled: request.enabled, signals: [...request.signals] };
    return { status: "ok", telemetry, message: null };
  },
  updates: async () => ({ status: "ok", updates, message: null }),
  startUpdate: async (request: FleetUpdateStartRequest) => {
    calls.push(JSON.stringify({ update: { version: request.version, feed: request.feed, notBefore: request.notBefore, timeZone: request.timeZone, machines: request.machines } }));
    updates = { ...updates, campaigns: [campaign(request)] };
    return { status: "ok", campaign: updates.campaigns[0], message: null };
  },
  cancelUpdate: async (request: { campaignId: string }) => {
    calls.push(JSON.stringify({ cancel: request.campaignId }));
    updates = { ...updates, campaigns: updates.campaigns.map(item => ({ ...item, state: "cancelled", serverState: "cancelled",
      machines: item.machines.map(machine => ({ ...machine, state: "cancelled" })) })) };
    return { status: "ok", campaign: updates.campaigns[0], message: null };
  },
  setUpdatePolicy: async (request: FleetUpdatePolicyRequest) => {
    calls.push(JSON.stringify({ policy: { mode: request.mode, pinnedVersion: request.pinnedVersion, window: request.window } }));
    updates = { ...updates, policy: { ...updates.policy, mode: request.mode, pinnedVersion: request.pinnedVersion, window: request.window, timeZone: request.timeZone } };
    return { status: "ok", message: null };
  },
  signInSettings: async () => ({ status: "ok", settings: signIn, logins, message: null, approvals, linkApprovals, offered: null }),
  approveSignInLink: async (request: { approvalId: string; digest: string }) => {
    calls.push(JSON.stringify({ approvedLink: request.approvalId, digest: request.digest }));
    linkApprovals = linkApprovals.filter(approval => approval.id !== request.approvalId);
    return { status: "ok", message: null };
  },
  approveSignInChange: async (request: { approvalId: string; digest: string }) => {
    calls.push(JSON.stringify({ approved: request.approvalId, digest: request.digest }));
    approvals = approvals.filter(approval => approval.id !== request.approvalId);
    return { status: "ok", message: null };
  },
  setSignInSettings: async (request: FleetSignInSettingsRequest) => {
    calls.push(JSON.stringify({ signIn: { version: request.version, enabled: request.enabled, issuer: request.issuer, clientId: request.clientId, secret: request.clientSecret,
      name: request.displayName, requireSso: request.requireSso, domains: request.allowedDomains, newPersonRole: request.newPersonRole, redirectPort: request.redirectPort,
      confirmWith: request.confirmWith } }));
    // As the server: a change of the company sign-in waits for the owner to sign in again.
    if (request.issuer !== signIn.issuer && !request.confirmWith) return { status: "sign_in.confirmation_required", settings: null, logins: [], message: null, approvals: null, linkApprovals: null, offered: null };
    // As the server: the Microsoft account the person picks to confirm is not one linked to them.
    if (request.confirmWith === "microsoft") return { status: "sign_in.not_linked", settings: null, logins: [], message: "This account is not linked to you: confirm with a method linked to you.", approvals: null, linkApprovals: null, offered: null };
    signIn = { ...signIn, version: signIn.version + 1, issuer: request.issuer, clientId: request.clientId, hasClientSecret: !!request.clientSecret, displayName: request.displayName,
      requireSso: request.requireSso, allowedDomains: request.allowedDomains ?? [], newPersonRole: request.newPersonRole,
      redirectPort: request.redirectPort === null ? signIn.redirectPort ?? null : request.redirectPort || null, methods: signIn.methods.map(method => ({ ...method, enabled: request.enabled.includes(method.id),
        name: method.id === "company" ? request.displayName ?? method.name : method.name, available: method.id === "company" ? !!request.issuer : method.available })) };
    return { status: "ok", settings: signIn, logins: [], message: null, approvals: null, linkApprovals: null, offered: null };
  },
  // GitHub gives a code and waits for the person, until Cancel; the others link at once.
  startSignInCode: async (request: FleetSignInCodeRequest) => {
    if (request.confirmWith) calls.push(JSON.stringify({ startCode: request.method, confirmWith: request.confirmWith }));
    return { status: "ok", message: null, code: { handle: "0123456789abcdef0123456789abcdef", userCode: "WDJB-MJHT",
      url: "https://github.com/login/device", expiresAt: "2026-11-04T12:15:00Z" } };
  },
  linkSignIn: async (request: FleetSignInLinkRequest, options?: { signal?: AbortSignal }) => {
    calls.push(JSON.stringify({ linkSignIn: request.method, ...(request.confirmWith ? { confirmWith: request.confirmWith } : {}) }));
    // As the host: the words of the recovery key are checked here, never sent on.
    if (request.confirmWith === "recovery" && request.recoveryWords !== recoveryWords) return { status: "recovery.refused", message: null };
    if (request.method === "github") {
      while (!options?.signal?.aborted) await new Promise(resolve => setTimeout(resolve, 20));
      calls.push(JSON.stringify({ linkCancelled: request.method }));
      return { status: "sign_in.cancelled", message: null };
    }
    logins = [...logins, { method: request.method, name: request.method === "passkey" ? "Passkey on Windows" : "alex@example.com", createdAt: "2026-11-04T08:00:00Z", lastUsedAt: null,
      id: request.method === "passkey" ? "p_windows" : `a_${request.method}` }];
    return { status: "ok", message: null };
  },
  // As the server: the last way in of an owner without a recovery key stays.
  removeSignInLogin: async (request: { loginId: string }) => {
    calls.push(JSON.stringify({ removeLogin: request.loginId }));
    if (logins.filter(login => login.method !== "company").length <= 1 && !recoveryKey) return { status: "sign_in.last_way_in", message: null };
    logins = logins.filter(login => login.id !== request.loginId);
    return { status: "ok", message: null };
  },
  // As the server: the address of a provider is read without saving it; one with "nothing" in it answers nothing there.
  probeSignInProvider: async (request: { issuer: string }) => {
    calls.push(JSON.stringify({ probe: request.issuer }));
    if (request.issuer.includes("slow.example")) await new Promise<void>(resolve => { releaseProbe = resolve; });
    const issuer = request.issuer.replace(/\/\.well-known\/openid-configuration$/u, "");
    if (issuer.includes("nothing")) return { status: "sign_in.invalid_settings", message: "The provider's discovery document could not be read.", issuer: null, kind: null, tenantId: null };
    const entra = issuer.startsWith("https://login.microsoftonline.com/");
    return { status: "ok", message: null, issuer, kind: entra ? (issuer.includes("/organizations/") ? "entra-multi" : "entra") : "own", tenantId: null };
  },
  openSignInPage: async (request: { handle: string }) => { calls.push(JSON.stringify({ openPage: request.handle })); return { status: "ok", message: null }; },
  watch: async (_: unknown, options?: { signal?: AbortSignal }) => (async function* () {
    while (!options?.signal?.aborted) {
      await new Promise<void>(resolve => { announce = resolve; options?.signal?.addEventListener("abort", () => resolve(), { once: true }); });
      if (!options?.signal?.aborted) yield { kind: "changed" };
    }
  })(),
  createToken: async () => { calls.push(JSON.stringify({ token: "home" })); return { status: "ok", token: "JOIN-5678", expiresAt: null, message: null }; },
  create: unavailable, join: unavailable, revoke: unavailable, signInMethods: unavailable, joinWithSignIn: unavailable,
};
Object.assign(window, { fleetFixture: { calls, skip: (count: number) => { skippedEntries = count; },
  releaseProbe: () => releaseProbe?.(), changeSettings: () => { signIn = { ...signIn, version: signIn.version + 1 }; announce?.(); },
  unlink: () => { linked = false; }, slow: (milliseconds: number) => { statusDelay = milliseconds; }, announce: () => announce?.(), reads: () => reads,
  // A person who signs in with the company's account and a Microsoft account (a passkey is linked by the test).
  logins: () => { logins = [
    { method: "company", name: "alex@contoso.example", createdAt: "2026-11-01T08:00:00Z", lastUsedAt: null, id: "a_company" },
    { method: "microsoft", name: "alex@outlook.com", createdAt: "2026-11-02T08:00:00Z", lastUsedAt: null, id: "a_microsoft" }]; },
  // The owner turned on the company's sign-in, Contoso, without linking their own account.
  company: () => { signIn = { ...signIn, issuer: "https://login.contoso.example", clientId: "contoso-client", displayName: "Contoso",
    methods: signIn.methods.map(method => method.id === "company" ? { ...method, name: "Contoso", enabled: true, available: true } : method) }; },
  askLink: () => { linkApprovals = [{ id: "link-1", requestedBy: "Laptop", method: "passkey", digest: "digest-of-the-link-shown", expiresAt: "2026-11-04T12:10:00Z" }]; },
  ask: () => { approvals = [{ id: "approval-1", requestedBy: "Office desktop", issuer: "https://login.contoso.example", clientId: "contoso-client", secretChanges: true,
    allowedDomains: ["contoso.example"], allowedTenants: [], requireSso: true, enabled: ["company", "passkey"], expiresAt: "2026-11-04T12:10:00Z",
    digest: "digest-of-the-change-shown", displayName: "Contoso", groupsClaim: "roles", groupRoles: [{ group: "g-admins", role: "admin" }], secretRemoved: false,
    breakGlassPersonId: null, companyOff: false, newPersonRole: null, everyAccount: false }]; } } });

createRoot(document.getElementById("root")!).render(<StrictMode>
  <ShellLanguageContext.Provider value={{ locale: "en", choice: "en", setLanguage: () => {} }}>
    <div className="ide-shell settings-dialog-content" style={{ padding: 12, height: "100%", boxSizing: "border-box" }}>
      <FleetServerSettings epoch="12345678-1234-1234-1234-123456789abc" api={api} />
    </div>
  </ShellLanguageContext.Provider>
</StrictMode>);