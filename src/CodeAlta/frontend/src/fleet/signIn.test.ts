import test from "node:test";
import assert from "node:assert/strict";
import type { FleetSignInApprovalView, FleetSignInSettingsView } from "#neoastra";
import { allowedValues, approvalLines, companyLinkMissing, companyTenants, confirmWays, isEntraIssuer, letsInEveryAccount, linkOffers, newPersonRoleChange, orderedSignInMethods, companyRedirect, redirectPortChange, redirectPortOf, providerKind, removableLogin, signInCode, signInDraft, signInDraftProblem, signInProblem, signInSummary } from "./signIn";
const settings = (look: Partial<FleetSignInSettingsView> = {}): FleetSignInSettingsView => ({ methods: [
  { id: "company", name: "Contoso", enabled: true, available: true }, { id: "passkey", name: "Passkey", enabled: true, available: true },
  { id: "microsoft", name: "Microsoft", enabled: true, available: false }, { id: "google", name: "Google", enabled: false, available: true },
  { id: "github", name: "GitHub", enabled: true, available: true }], issuer: "https://login.contoso.example", clientId: "client", hasClientSecret: true, displayName: "Contoso",
  groupsClaim: "groups", groupRoles: [{ group: "g-admins", role: "admin" }], requireSso: false, version: 3, updatedAt: null, allowedDomains: ["contoso.example"], allowedTenants: [],
  everyAccount: false, newPersonRole: null, redirectPort: null, ...look });

test("the groups that give roles name each group once, by its id", () => {
  const draft = signInDraft(settings());
  assert.deepEqual(draft.groupRoles, [{ group: "g-admins", role: "admin" }]);
  assert.equal(signInDraftProblem({ ...draft, groupRoles: [...draft.groupRoles, { group: " ", role: "member" }] }), "Each group needs its id.");
  assert.equal(signInDraftProblem({ ...draft, groupRoles: [...draft.groupRoles, { group: "g-admins ", role: "auditor" }] }), "A group gives one role.");
});

test("Link… offers the company's account where the server offers it, and a passkey always", () => {
  const offered = [{ id: "company", name: "Contoso", breakGlass: false }, { id: "github", name: "GitHub", breakGlass: false }];
  assert.deepEqual(linkOffers(offered, null), ["company", "passkey", "github"], "what the server tells every person");
  assert.deepEqual(linkOffers(null, settings()), ["company", "passkey", "github"], "an owner's settings, from a server that does not say");
  assert.deepEqual(linkOffers(null, null), ["passkey", "microsoft", "google", "github"], "neither: every account but the company's");
});

test("an owner who turned company sign-in on is reminded to link their own account until they did", () => {
  assert.equal(companyLinkMissing(settings(), []), true);
  assert.equal(companyLinkMissing(settings(), [{ method: "company", name: "alex@contoso.example", createdAt: "2026-11-01T08:00:00Z", lastUsedAt: null, id: "a_company" }]), false);
  assert.equal(companyLinkMissing(settings({ methods: settings().methods.map(method => method.id === "company" ? { ...method, enabled: false } : method) }), []), false);
  assert.equal(companyLinkMissing(null, []), false, "a member does not set it up");
});

test("the company's sign-in comes first, then a passkey, then the linked accounts", () => {
  assert.deepEqual(orderedSignInMethods([{ id: "github", name: "GitHub", breakGlass: false }, { id: "passkey", name: "Passkey", breakGlass: true },
    { id: "company", name: "Contoso", breakGlass: false }]).map(method => method.id), ["company", "passkey", "github"]);
});

test("a draft starts from the settings held, without the secret", () => {
  const draft = signInDraft(settings());
  assert.deepEqual([draft.enabled, draft.issuer, draft.clientId, draft.clientSecret, draft.requireSso],
    [["company", "passkey", "microsoft", "github"], "https://login.contoso.example", "client", "", false]);
});

test("company sign-in needs an https issuer and a client id, and requiring it needs it on", () => {
  const draft = signInDraft(settings());
  assert.equal(signInDraftProblem(draft), null);
  assert.equal(signInDraftProblem({ ...draft, issuer: "http://idp.example" }), "The issuer is an https:// address.");
  for (const issuer of ["https://user:pass@idp.example", "https://idp.example?", "https://idp.example#", "https://idp.example/" + "a".repeat(2048)])
    assert.equal(signInDraftProblem({ ...draft, issuer }), "The issuer is an https:// address.", issuer);
  assert.equal(signInDraftProblem({ ...draft, issuer: "http://127.0.0.1:5000" }), null, "a provider on this computer, for tests");
  assert.equal(signInDraftProblem({ ...draft, clientId: " " }), "SSO needs its client id.");
  assert.equal(signInDraftProblem({ ...draft, issuer: "", clientId: "" }), "SSO needs its issuer and client id.");
  assert.equal(signInDraftProblem({ ...draft, issuer: "", clientId: "", enabled: ["passkey"], requireSso: true }), "Requiring SSO needs SSO on.");
  assert.equal(signInDraftProblem({ ...draft, enabled: ["passkey"], requireSso: true }), "Requiring SSO needs SSO on.");
  // Requiring it needs a passkey of the owner, their way in when the provider fails: said before saving, not after.
  const required = { ...draft, enabled: ["company", "passkey"], requireSso: true };
  assert.equal(signInDraftProblem(required, undefined, true), null);
  assert.equal(signInDraftProblem(required, undefined, false),
    "Requiring SSO needs a passkey of yours first, to sign in if the provider fails: add one with Link… > Add a passkey.");
  assert.equal(signInDraftProblem({ ...draft, requireSso: false }, undefined, false), null, "only requiring it needs the passkey");
});

test("a provider of the company's own may let in every account, with a warning; Google and Entra ID for several companies name whom they let in", () => {
  const draft = signInDraft(settings());
  assert.equal(draft.allowedDomains, "contoso.example");
  assert.equal(letsInEveryAccount(draft), false);
  assert.equal(signInDraftProblem({ ...draft, allowedDomains: " , " }), null, "no domain is the owner's choice");
  assert.equal(letsInEveryAccount({ ...draft, allowedDomains: " , " }), true, "and the window warns of it");
  assert.equal(signInDraftProblem({ ...draft, issuer: "https://accounts.google.com", allowedDomains: "" }), "Google needs the email domains it lets in: anyone has a Google account.");
  assert.equal(signInDraftProblem({ ...draft, issuer: "https://login.microsoftonline.com/organizations/v2.0", allowedDomains: "" }),
    "Entra ID for several companies needs the tenant ids it lets in.");
  assert.equal(signInDraftProblem({ ...draft, issuer: "https://login.microsoftonline.com/organizations/v2.0", allowedDomains: "", allowedTenants: "tenant-a" }), null);
  const oneTenant = { ...draft, issuer: "https://login.microsoftonline.com/72f988bf-86f1-41af-91ab-2d7cd011db47/v2.0", allowedDomains: "" };
  assert.equal(signInDraftProblem(oneTenant), null, "the tenant is taken from the address");
  assert.equal(letsInEveryAccount(oneTenant), false, "Entra ID with one tenant lets in that tenant only");
  assert.deepEqual(allowedValues(" Contoso.com, fabrikam.com;contoso.com\nexample.org "), ["contoso.com", "fabrikam.com", "example.org"]);
});

test("the kind of a provider is told by its address, the issuer or the discovery URL", () => {
  assert.equal(providerKind(""), null);
  assert.equal(providerKind("https://auth.example.com/application/o/codealta/.well-known/openid-configuration"), "own");
  assert.equal(providerKind("https://accounts.google.com"), "google");
  assert.equal(providerKind("https://accounts.google.com."), "google");
  for (const tenant of ["organizations", "common", "Consumers"]) assert.equal(providerKind(`https://login.microsoftonline.com/${tenant}/v2.0`), "entra-multi", tenant);
  assert.equal(providerKind("https://login.microsoftonline.com./organizations/v2.0"), "entra-multi");
  assert.equal(providerKind("https://login.microsoftonline.com/contoso.onmicrosoft.com/v2.0/.well-known/openid-configuration"), "entra");
});

test("the role of new people is member unless set, and refusing people in no group needs groups", () => {
  const draft = signInDraft(settings());
  assert.equal(draft.newPersonRole, "member");
  assert.equal(signInDraft(settings({ newPersonRole: "guest" })).newPersonRole, "guest");
  assert.equal(signInDraftProblem({ ...draft, newPersonRole: "refuse" }), null, "groups are named");
  assert.equal(signInDraftProblem({ ...draft, groupRoles: [], newPersonRole: "refuse" }), "Refusing the people in no group needs the groups that give a role.");
  assert.equal(signInDraftProblem({ ...draft, enabled: ["passkey"], issuer: "", clientId: "", groupRoles: [], newPersonRole: "refuse" }), null,
    "removing a provider does not validate its hidden group settings");
  // A change sends the role only when it changes it: one that does not keeps the digest of its approval for computers of the version before.
  assert.equal(newPersonRoleChange(draft, settings()), null);
  assert.equal(newPersonRoleChange({ ...draft, newPersonRole: "guest" }, settings()), "guest");
  assert.equal(newPersonRoleChange({ ...draft, newPersonRole: "member" }, settings({ newPersonRole: "admin" })), "member", "back to member");
  assert.equal(newPersonRoleChange({ ...draft, newPersonRole: "admin" }, settings({ newPersonRole: "admin" })), null);
});

test("a port fixed for a provider that compares it is in the redirect, from 1024, and a change sends it only when it changes it", () => {
  const draft = signInDraft(settings());
  assert.equal(draft.redirectPort, "");
  assert.equal(signInDraft(settings({ redirectPort: 8765 })).redirectPort, "8765");
  assert.equal(redirectPortOf({ redirectPort: " 8765 " }), 8765);
  assert.equal(redirectPortOf({ redirectPort: "" }), null);
  for (const typed of ["80", "65536", "87a5", "-1"]) assert.ok(Number.isNaN(redirectPortOf({ redirectPort: typed })), typed);
  assert.equal(companyRedirect(8765), "http://localhost:8765/callback");
  assert.equal(companyRedirect(null), "http://localhost/callback");
  assert.equal(companyRedirect(Number.NaN), "http://localhost/callback", "a port being typed is not shown");
  assert.equal(signInDraftProblem({ ...draft, redirectPort: "80" }), "The port is a number from 1024 to 65535.");
  assert.equal(signInDraftProblem({ ...draft, redirectPort: "8765" }), null);
  // Null keeps the port held, for a client that does not know it; 0 lets each computer choose one again.
  assert.equal(redirectPortChange(draft, settings()), null);
  assert.equal(redirectPortChange({ redirectPort: "8765" }, settings()), 8765);
  assert.equal(redirectPortChange({ redirectPort: "8765" }, settings({ redirectPort: 8765 })), null);
  assert.equal(redirectPortChange({ redirectPort: "" }, settings({ redirectPort: 8765 })), 0);
});

test("what the server read at the address decides the kind of provider: an Entra ID address of no tenant it can read needs the tenant ids", () => {
  const draft = { ...signInDraft(settings()), issuer: "https://login.microsoftonline.com/72f988bf-86f1-41af-91ab-2d7cd011db47/v2.0", allowedDomains: "", allowedTenants: "" };
  assert.equal(signInDraftProblem(draft), null, "by its address, one tenant");
  assert.equal(signInDraftProblem(draft, "entra-multi"), "Entra ID for several companies needs the tenant ids it lets in.");
  // One tenant only where the server reads it from the address, `<tenant>/v2.0` or its discovery URL: it sends no tenant.
  assert.equal(providerKind("https://login.microsoftonline.com/contoso.onmicrosoft.com/v2.0/.well-known/openid-configuration"), "entra");
  assert.deepEqual(companyTenants({ ...draft, allowedTenants: "0a1b" }, providerKind(draft.issuer)), []);
  // Another Entra ID address of a tenant is read as several: the field shows, and the tenants held are sent.
  const sts = { ...draft, issuer: "https://sts.windows.net/72f988bf-86f1-41af-91ab-2d7cd011db47/", allowedTenants: "0a1b" };
  assert.equal(providerKind(sts.issuer), "entra-multi");
  assert.deepEqual(companyTenants(sts, providerKind(sts.issuer)), ["0a1b"]);
  assert.equal(signInDraftProblem({ ...sts, allowedTenants: "" }), "Entra ID for several companies needs the tenant ids it lets in.");
  assert.equal(letsInEveryAccount({ ...draft, issuer: "https://auth.example.com" }, "own"), true);
  assert.equal(letsInEveryAccount({ ...draft, issuer: "https://auth.example.com" }, "google"), false);
});

test("Entra ID is told by its issuer's host, whatever the tenant or the path", () => {
  for (const issuer of ["https://login.microsoftonline.com/organizations/v2.0", " https://LOGIN.microsoftonline.com/0a1b/v2.0 ", "https://sts.windows.net/0a1b/",
    "https://login.microsoft.com/0a1b/v2.0"]) assert.equal(isEntraIssuer(issuer), true, issuer);
  for (const issuer of ["", "not a url", "https://login.contoso.example/v2.0", "https://accounts.google.com", "https://evil.example/login.microsoftonline.com"]) assert.equal(isEntraIssuer(issuer), false, issuer);
});

test("a confirmation with an account that is not theirs names the ways that are: the accounts of that method first, then each other method once", () => {
  const login = (method: string, name: string) => ({ method, name });
  const name = (method: string) => ({ passkey: "Passkey", microsoft: "Microsoft", google: "Google", github: "GitHub" })[method] ?? method;
  assert.deepEqual(confirmWays("microsoft", [login("google", "a@gmail.com"), login("passkey", "Passkey on Windows"), login("microsoft", "alex@contoso.example"), login("github", "alex"),
    login("microsoft", "alex@live.com"), login("passkey", "Passkey on Mac")], name), ["alex@contoso.example", "alex@live.com", "Google", "Passkey", "GitHub"]);
  assert.deepEqual(confirmWays("github", [login("microsoft", "alex@contoso.example")], name), ["Microsoft"], "none of that method linked: only the others");
  assert.deepEqual(confirmWays("passkey", [login("passkey", "Passkey on Windows"), login("google", "a@gmail.com")], name), ["Passkey", "Google"], "a passkey is named, not its device");
  assert.deepEqual(confirmWays("microsoft", [], name), []);
});

test("the row says the methods people may use now, or that company sign-in is required", () => {
  assert.deepEqual(signInSummary(settings()), { key: "Sign in with {methods}", methods: "Contoso, Passkey, GitHub" }, "Microsoft is not registered, Google is off");
  assert.equal(signInSummary(settings({ requireSso: true })).key, "SSO required");
  assert.equal(signInSummary(settings({ methods: [] })).key, "No sign-in: enrollment codes only");
});

test("the refusals of sign-in say what to do, and the other statuses are left to the server's", () => {
  assert.equal(signInProblem("sign_in.sso_required"), "Your organization requires SSO.");
  assert.equal(signInProblem("sign_in.wrong_nonce"), "The sign-in did not verify: start it again.");
  assert.equal(signInProblem("sign_in.cancelled"), "The sign-in was cancelled.");
  assert.equal(signInProblem("sign_in.denied"), "The sign-in was refused at the provider.");
  assert.equal(signInProblem("sign_in.expired"), "The code expired before it was entered: start the sign-in again.");
  assert.equal(signInProblem("unreachable"), null);
  assert.equal(signInProblem("sign_in.last_way_in"), "This is your last way to sign in, and you have no recovery key: make your recovery key first, or link another way.");
  assert.equal(signInProblem("sign_in.managed_by_organization"), "Managed by your organization: an admin removes a person in People and access");
  assert.equal(signInProblem("sign_in.login_not_found"), "This way to sign in was removed already.");
});

test("a linked account or a passkey is removed from the row; a company account is the organization's, and an older server gives no id", () => {
  const login = (method: string, id: string | null = "a_1") => ({ method, name: "alex@example.com", createdAt: "2026-11-04T08:00:00Z", lastUsedAt: null, id });
  for (const method of ["passkey", "microsoft", "google", "github"]) assert.equal(removableLogin(login(method)), true, method);
  assert.equal(removableLogin(login("company")), false);
  assert.equal(removableLogin(login("microsoft", null)), false);
});

test("a GitHub code is shown only when it is a short printable code with an https:// page", () => {
  const handle = "0123456789abcdef0123456789abcdef";
  const code = (userCode: string, url: string, id = handle) => signInCode({ handle: id, userCode, url, expiresAt: "2026-11-04T12:15:00Z" });
  assert.deepEqual(code("WDJB-MJHT", "https://github.com/login/device"), { handle, userCode: "WDJB-MJHT", url: "https://github.com/login/device" });
  assert.deepEqual(code("WDJB-MJHT", "http://127.0.0.1:5000/login/device"), { handle, userCode: "WDJB-MJHT", url: "http://127.0.0.1:5000/login/device" }, "a fake GitHub of a test");
  assert.equal(code("WDJB-MJHT", "https://github.com/login/device", "not a handle"), null);
  assert.equal(code("WDJB-MJHT", "http://github.example/login/device"), null);
  assert.equal(code("WDJB-MJHT", "javascript:alert(1)"), null);
  assert.equal(code("two words", "https://github.com/login/device"), null);
  assert.equal(code("", "https://github.com/login/device"), null);
  assert.equal(signInCode(null), null);
});

test("a change to approve shows every field that decides who signs in, and what it turns off", () => {
  const approval = (look: Partial<FleetSignInApprovalView> = {}): FleetSignInApprovalView => ({ id: "a", requestedBy: "Office", issuer: "https://login.contoso.example",
    clientId: "client", secretChanges: false, allowedDomains: ["contoso.example"], allowedTenants: [], requireSso: false, enabled: ["company", "passkey"],
    expiresAt: "2026-11-04T12:10:00Z", digest: "d", displayName: null, groupsClaim: null, groupRoles: null, secretRemoved: false, breakGlassPersonId: null, companyOff: false,
    newPersonRole: null, everyAccount: false, ...look });
  const text = (lines: ReturnType<typeof approvalLines>) => lines.map(line => line.value === undefined ? line.key : `${line.key}: ${line.value}`);
  assert.deepEqual(text(approvalLines(approval({ groupRoles: [{ group: "g-admins", role: "admin" }], groupsClaim: "roles", requireSso: true, breakGlassPersonId: "p-2",
    secretChanges: true }), null)), ["Issuer: https://login.contoso.example · client", "Groups claim: roles", "Email domains let in: contoso.example",
    "Roles from groups: g-admins → admin", "Sign in with: company, passkey", "Require SSO", "Break-glass owner: p-2", "A new client secret"]);
  // Required company sign-in turned off, the roles of the groups removed, the secret removed: each is said.
  assert.deepEqual(text(approvalLines(approval({ groupRoles: [], secretChanges: true, secretRemoved: true }), settings({ requireSso: true }))).slice(-4),
    ["Roles from groups removed", "Sign in with: company, passkey", "SSO no longer required", "Client secret removed"]);
  assert.deepEqual(text(approvalLines(approval({ companyOff: true, enabled: ["passkey"] }), null)).slice(0, 3),
    ["Issuer: https://login.contoso.example · client", "Groups claim: groups", "SSO turned off"]);
  assert.equal(text(approvalLines(approval({ issuer: null, clientId: null, allowedDomains: [], companyOff: true, enabled: ["passkey"] }), null))[0], "SSO removed");
  // Every account of the provider, the role of new people, and the people in no group refused: each is said.
  assert.deepEqual(text(approvalLines(approval({ allowedDomains: [], everyAccount: true, newPersonRole: "guest" }), null)).slice(2, 4),
    ["Anyone with an account at this provider can ask to join.", "Role of new people: guest"]);
  assert.ok(!text(approvalLines(approval({ issuer: "https://login.microsoftonline.com/contoso.onmicrosoft.com/v2.0", allowedDomains: [] }), null))
    .includes("Anyone with an account at this provider can ask to join."), "Entra ID with one tenant lets in that tenant: the change says it lets in no other account");
  assert.ok(text(approvalLines(approval({ groupRoles: [{ group: "g-admins", role: "admin" }], newPersonRole: "refuse" }), null)).includes("People in no group cannot sign in"));
  assert.ok(text(approvalLines(approval({ newPersonRole: " ADMIN " }), settings())).includes("People in no group: admin"));
});
