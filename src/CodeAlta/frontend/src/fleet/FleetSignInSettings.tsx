import { useEffect, useRef, useState } from "react";
import { Button, Callout, Dialog, DialogBody, DialogFooter, HTMLSelect, InputGroup, Menu, MenuItem, PopoverNext, Switch, Tag } from "@blueprintjs/core";
import { fleetServer, type FleetServerView, type FleetSignInApprovalView, type FleetSignInLinkApprovalView, type FleetSignInLoginView, type FleetSignInMethodView, type FleetSignInSettingsView } from "#neoastra";
import { AppIcon } from "../AppIcon";
import { ActivitySpinner } from "../ActivitySpinner";
import { useShellLanguage } from "../shellLanguage";
import type { MessageKey } from "../localization";
import { serverProblem } from "./fleetServer";
import { allowedValues, approvalLines, companyLinkMissing, companyTenants, confirmWays, groupRoleChoices, hasCompany, isEntraIssuer, isValidProviderAddress, letsInEveryAccount, linkOffers, newPersonRoleChange, providerKind, refuseNewPerson, removableLogin, requireSsoPasskeyProblem, signInCode, signInDraft, signInDraftProblem, signInProblem, signInSummary, unfilledDraftProblems, companyRedirect, redirectPortOf, redirectPortChange, type SignInCode as Code, type SignInDraft } from "./signIn";
import { ConfirmPopover } from "../ConfirmPopover";
import { SignInCode } from "./SignInCode";
import { SignInMethodIcon } from "./SignInMethodIcon";

/** The calls of the sign-in of a server. */
export type FleetSignInApi = Pick<typeof fleetServer, "signInSettings" | "setSignInSettings" | "linkSignIn" | "startSignInCode" | "openSignInPage" | "approveSignInChange"
  | "removeSignInLogin" | "approveSignInLink" | "probeSignInProvider">;

// How long the window waits after the provider address was typed before the server reads it.
const probeDelayMilliseconds = 600;

// How often an owner's computer reads again whether another computer of theirs asks it to approve a change.
const approvalsPollMilliseconds = 15_000;

const methodNames: Record<string, string> = { microsoft: "Microsoft", google: "Google", github: "GitHub" };

// Names read as a sentence in the language of the page: "a, b or c".
function listOf(locale: string, names: readonly string[]): string {
  try { return new Intl.ListFormat(locale, { style: "long", type: "disjunction" }).format(names); } catch { return names.join(", "); }
}

/**
 * The sign-in of a server, in its card of Settings > Fleet > Server: the methods linked to the person of this computer (the
 * company's account, a passkey, Microsoft, Google or GitHub), with Link… to add one through the browser (GitHub shows a code to enter there); and, for an
 * owner, how people sign in to the organization, with Change… for the methods, the company's OpenID Connect provider and whether it is required.
 */
export function ServerSignIn({ server, epoch, api = fleetServer, revision }: { server: FleetServerView; epoch: string; api?: FleetSignInApi; revision: number }) {
  const { t } = useShellLanguage();
  const [settings, setSettings] = useState<FleetSignInSettingsView | null>(null);
  // The methods the server offers now, as it tells every person: the ones Link… offers.
  const [offeredMethods, setOfferedMethods] = useState<readonly FleetSignInMethodView[] | null>(null);
  const [logins, setLogins] = useState<readonly FleetSignInLoginView[] | null>(null);
  // Changes of the company sign-in another computer of this person asks this one to approve.
  const [approvals, setApprovals] = useState<readonly FleetSignInApprovalView[]>([]);
  const [approving, setApproving] = useState<string | null>(null);
  const [editing, setEditing] = useState(false);
  const [linking, setLinking] = useState<string | null>(null);
  // The way in whose removal is asked beside its row, and what removing it met.
  const [removing, setRemoving] = useState<{ id: string; busy: boolean; error: string | null } | null>(null);
  const [deviceCode, setDeviceCode] = useState<Code | null>(null);
  // The method to link once the person signed in again with a way in they have, which the server asks for any but the first.
  const [linkConfirm, setLinkConfirm] = useState<string | null>(null);
  // Whether the link under way waits for another computer of the person to approve it.
  const [linkOnDevice, setLinkOnDevice] = useState(false);
  // The words of the recovery key typed to approve a link here, while their field shows; they go to the host only.
  const [recoveryWords, setRecoveryWords] = useState<string | null>(null);
  // Links of ways to sign in another computer of this person asks this one to approve.
  const [linkApprovals, setLinkApprovals] = useState<readonly FleetSignInLinkApprovalView[]>([]);
  const work = useRef<AbortController | null>(null);
  useEffect(() => () => work.current?.abort(), []);
  const [problem, setProblem] = useState<{ key: MessageKey; detail?: string | null; values?: Record<string, string> } | null>(null);
  const [generation, setGeneration] = useState(0);
  useEffect(() => {
    // The draft must keep the version it opened on: a poll must not silently rebase edits onto another owner's change.
    if (editing) return;
    const abort = new AbortController();
    api.signInSettings({ expectedEpoch: epoch, linkId: server.id }, { signal: abort.signal, timeoutMilliseconds: 20_000 }).then(value => {
      if (abort.signal.aborted) return;
      setSettings(value.status === "ok" ? value.settings : null);
      setOfferedMethods(value.status === "ok" ? value.offered ?? null : null);
      setLogins(value.status === "ok" ? value.logins : null);
      setApprovals(value.status === "ok" ? value.approvals ?? [] : []);
      setLinkApprovals(value.status === "ok" ? value.linkApprovals ?? [] : []);
    }, () => { if (!abort.signal.aborted) { setSettings(null); setLogins(null); } });
    return () => abort.abort();
  }, [api, epoch, server.id, revision, generation, editing]);
  // The row reads again now and then: another computer of the person may ask this one to approve a link, or, for an
  // owner, a change of the company sign-in.
  useEffect(() => {
    const timer = setInterval(() => setGeneration(value => value + 1), approvalsPollMilliseconds);
    return () => clearInterval(timer);
  }, []);

  async function approveLink(approval: FleetSignInLinkApprovalView) {
    setApproving(approval.id);
    setProblem(null);
    try {
      // The digest of the link shown: the host signs that link, or nothing.
      const result = await api.approveSignInLink({ expectedEpoch: epoch, linkId: server.id, approvalId: approval.id, digest: approval.digest }, { timeoutMilliseconds: 30_000 });
      if (result.status !== "ok") setProblem({ key: signInProblem(result.status) ?? serverProblem(result.status) ?? "The operation did not complete.", detail: result.message });
    } catch {
      setProblem({ key: "The server does not answer." });
    } finally { setApproving(null); setGeneration(value => value + 1); }
  }

  async function approve(approval: FleetSignInApprovalView) {
    setApproving(approval.id);
    setProblem(null);
    try {
      // The digest of the change shown: the host signs that change, or nothing.
      const result = await api.approveSignInChange({ expectedEpoch: epoch, linkId: server.id, approvalId: approval.id, digest: approval.digest }, { timeoutMilliseconds: 30_000 });
      if (result.status !== "ok") setProblem({ key: signInProblem(result.status) ?? serverProblem(result.status) ?? "The operation did not complete.", detail: result.message });
    } catch {
      setProblem({ key: "The server does not answer." });
    } finally { setApproving(null); setGeneration(value => value + 1); }
  }

  async function remove(id: string) {
    setRemoving({ id, busy: true, error: null });
    try {
      const result = await api.removeSignInLogin({ expectedEpoch: epoch, linkId: server.id, loginId: id }, { timeoutMilliseconds: 30_000 });
      if (result.status === "ok") { setRemoving(null); setGeneration(value => value + 1); return; }
      setRemoving({ id, busy: false, error: t(signInProblem(result.status) ?? serverProblem(result.status) ?? "The operation did not complete.") });
    } catch {
      setRemoving({ id, busy: false, error: t("The server does not answer.") });
    }
  }

  // Links a method: the person's first way in at once, any other once they signed in again with `confirmWith`, one they
  // have, once another computer of theirs approved it (`confirmWith` "device"), or with their recovery key ("recovery").
  async function link(method: string, confirmWith: string | null = null, words: string | null = null) {
    const recovery = confirmWith === "recovery" ? words : null;
    setRecoveryWords(null);
    const abort = new AbortController();
    work.current = abort;
    setLinking(method);
    setLinkOnDevice(confirmWith === "device");
    setLinkConfirm(null);
    setProblem(null);
    const failed = (status: string, message: string | null) => {
      if (status === "sign_in.confirmation_required" || status === "sign_in.first_way_in_expired") { setLinkConfirm(method); return; }
      // The words of the recovery key: one not of its words is said by its position; other words are not this person's key.
      if (status === "recovery.unknown_word") {
        setLinkConfirm(method);
        setProblem({ key: "Word {n} is not a word of a recovery key: check how it is written.", values: { n: message ?? "?" } });
        return;
      }
      if (status === "recovery.refused") setLinkConfirm(method);
      setProblem({ key: signInProblem(status) ?? serverProblem(status) ?? "The operation did not complete.", detail: message });
    };
    try {
      // Signing in again with GitHub: a code to enter at GitHub first, which the host waits for before the link starts.
      let confirmHandle: string | null = null;
      if (confirmWith === "github") {
        const started = await api.startSignInCode({ expectedEpoch: epoch, method: confirmWith, url: null, linkId: server.id, purpose: "confirm", confirmWith: null, confirmHandle: null, recoveryWords: null },
          { signal: abort.signal, timeoutMilliseconds: 30_000 });
        if (abort.signal.aborted) return;
        const code = started.status === "ok" ? signInCode(started.code) : null;
        if (!code) { failed(started.status, started.message); return; }
        setDeviceCode(code);
        confirmHandle = code.handle;
      }
      // GitHub: a code to enter at GitHub first, then the wait for it under its handle.
      let handle: string | null = null;
      if (method === "github") {
        const started = await api.startSignInCode({ expectedEpoch: epoch, method, url: null, linkId: server.id, purpose: null, confirmWith, confirmHandle, recoveryWords: recovery },
          { signal: abort.signal, timeoutMilliseconds: confirmWith ? 11 * 60_000 : 30_000 });
        if (abort.signal.aborted) return;
        const code = started.status === "ok" ? signInCode(started.code) : null;
        if (!code) { failed(started.status, started.message); return; }
        setDeviceCode(code);
        handle = code.handle;
        confirmWith = null;
        confirmHandle = null;
      }
      const result = await api.linkSignIn({ expectedEpoch: epoch, linkId: server.id, method, handle, confirmWith, confirmHandle,
        recoveryWords: confirmWith === "recovery" ? recovery : null },
        { signal: abort.signal, timeoutMilliseconds: 11 * 60_000 });
      if (abort.signal.aborted) return;
      if (result.status === "ok") { setGeneration(value => value + 1); return; }
      failed(result.status, result.message);
    } catch {
      if (!abort.signal.aborted) setProblem({ key: "The server does not answer." });
    } finally {
      if (work.current === abort) { work.current = null; setLinking(null); setDeviceCode(null); setLinkOnDevice(false); }
    }
  }

  function cancelLink() {
    work.current?.abort();
    work.current = null;
    setLinking(null);
    setDeviceCode(null);
    setProblem({ key: "The sign-in was cancelled." });
  }

  // Links a method from Link…: the person's first way in at once, any other once they chose how to confirm it.
  function startLink(method: string) {
    if (logins && logins.length > 0) { setProblem(null); setLinkConfirm(method); } else void link(method);
  }

  if (!logins) return null;
  const offered = linkOffers(offeredMethods, settings);
  const companyName = offeredMethods?.find(method => method.id === "company")?.name ?? settings?.methods.find(method => method.id === "company")?.name ?? t("SSO");
  const nameOf = (method: string) => method === "passkey" ? t("Passkey") : method === "company" ? companyName : methodNames[method] ?? method;
  const summary = settings ? signInSummary(settings) : null;
  return <div className="fleet-server-sign-in" data-setting="fleet_server.sign_in">
    <AppIcon name="shield" size={15} />
    <div className="fleet-sign-in-main">
      <strong>{t("Sign-in")}</strong>
      {summary && <span className="muted-text fleet-sign-in-summary">{t(summary.key, { methods: summary.methods })}</span>}
      <span className="fleet-sign-in-logins" aria-label={t("Your sign-in methods")}>
        {logins.length === 0 ? <span className="muted-text">{t("Your sign-in methods")}: {t("None yet.")}</span>
          : logins.map((login, index) => {
            const label = nameOf(login.method);
            // A company account is the organization's: it has no remove button, and says who removes a person.
            return <span key={`${login.method}:${login.id ?? index}`} className="fleet-sign-in-login">
              <Tag minimal round icon={<SignInMethodIcon method={login.method} size={12} />}
                title={login.method === "company" ? t("Managed by your organization: an admin removes a person in People and access") : login.name}
                endIcon={removableLogin(login) ? <button type="button" className="bp6-tag-remove fleet-sign-in-login-remove" disabled={!!removing}
                  aria-label={t("Remove {method} · {name}", { method: label, name: login.name })} onClick={() => setRemoving({ id: login.id!, busy: false, error: null })}>
                  <AppIcon name="close" size={10} /></button> : undefined}>
                {label} · {login.name}
              </Tag>
              {removing && removing.id === login.id && <ConfirmPopover always intent="danger" placement="bottom-start" busy={removing.busy} error={removing.error}
                title={t("Remove {method} from your ways to sign in?", { method: label })} subject={login.name}
                detail={t("It no longer signs you in to this server. Link… adds it again.")} confirmLabel={t("Remove")}
                onConfirm={() => void remove(login.id!)} onCancel={() => setRemoving(null)} />}
            </span>;
          })}
      </span>
      {linking && (deviceCode ? <SignInCode epoch={epoch} code={deviceCode} api={api} onCancel={cancelLink} />
        : linkOnDevice ? <span className="muted-text">{t("On another of your computers, approve it in Settings > Fleet > Server.")}</span>
        : <span className="muted-text">{t("Finish signing in in your browser…")}</span>)}
      {linkConfirm && !linking && <Callout compact intent="primary" role="status" className="fleet-sign-in-confirm">
        {logins.length > 0 ? t("Adding a way to sign in needs you to sign in again with one you have, or to approve it on another of your computers.")
          : t("Your first way to sign in is added within an hour of a computer joining: approve this one on another of your computers.")}
        <div className="fleet-sign-in-confirm-methods">{[...new Set(logins.map(login => login.method))].map(method => <Button key={method} size="small"
          text={t("Continue with {method}", { method: nameOf(method) })}
          onClick={() => void link(linkConfirm, method)} />)}
          <Button size="small" text={t("Approve on another of my computers")} onClick={() => void link(linkConfirm, "device")} />
          <Button size="small" text={t("Use my recovery key")} onClick={() => setRecoveryWords(value => value ?? "")} />
          <Button size="small" variant="minimal" text={t("Cancel")} onClick={() => { setLinkConfirm(null); setRecoveryWords(null); }} /></div>
        {recoveryWords !== null && <form className="fleet-sign-in-recovery-words" onSubmit={event => { event.preventDefault(); if (recoveryWords.trim()) void link(linkConfirm, "recovery", recoveryWords); }}>
          <InputGroup value={recoveryWords} autoFocus autoComplete="off" spellCheck={false} aria-label={t("The 32 words of your recovery key")}
            placeholder={t("The 32 words of your recovery key")} onChange={event => setRecoveryWords(event.target.value)} />
          <Button size="small" intent="primary" type="submit" disabled={!recoveryWords.trim()} text={t("Approve with my recovery key")} />
          <small className="muted-text">{t("The words stay on this computer: they make the key that approves the link.")}</small>
        </form>}
      </Callout>}
      {linkApprovals.map(approval => <Callout key={approval.id} compact intent="primary" className="fleet-sign-in-link-approval">
        <div>{t("{device} asks to add a way to sign in: {method}.", { device: approval.requestedBy, method: nameOf(approval.method) })}</div>
        <Button size="small" intent="primary" disabled={!!approving} icon={approving === approval.id ? <ActivitySpinner size={12} /> : undefined}
          text={t("Approve")} onClick={() => void approveLink(approval)} />
      </Callout>)}
      {approvals.map(approval => <Callout key={approval.id} compact intent="primary" className="fleet-sign-in-approval">
        <div>{t("{device} asks to change SSO.", { device: approval.requestedBy })}</div>
        <ul className="muted-text">
          {approvalLines(approval, settings).map(line => <li key={line.key + (line.value ?? "")}>{t(line.key)}{line.value !== undefined && <>: {line.value}</>}</li>)}
        </ul>
        <Button size="small" intent="primary" disabled={!!approving} icon={approving === approval.id ? <ActivitySpinner size={12} /> : undefined}
          text={t("Approve")} onClick={() => void approve(approval)} />
      </Callout>)}
      {companyLinkMissing(settings, logins) && !linking && !linkConfirm && <Callout compact intent="primary" className="fleet-sign-in-link-company">
        {t("Link your own {method} account: otherwise, signing in with it on another computer makes a second person.", { method: companyName })}
        <div><Button size="small" text={t("Link {method}", { method: companyName })} onClick={() => startLink("company")} /></div>
      </Callout>}
      {problem && <Callout compact intent="warning" role="alert">{t(problem.key, problem.values)}{problem.detail && <div className="muted-text">{problem.detail}</div>}</Callout>}
    </div>
    <PopoverNext placement="bottom-end" content={<Menu>
      {offered.map(method => <MenuItem key={method} icon={<SignInMethodIcon method={method} />}
        text={method === "passkey" ? t("Add a passkey") : t("Link {method}", { method: nameOf(method) })} onClick={() => startLink(method)} />)}
    </Menu>}>
      <Button size="small" variant="minimal" disabled={!!linking} icon={linking ? <ActivitySpinner size={14} /> : undefined}>{t("Link…")}</Button>
    </PopoverNext>
    {settings && <Button size="small" variant="minimal" onClick={() => setEditing(true)}>{t("Change…")}</Button>}
    {editing && settings && <SignInDialog server={server} epoch={epoch} api={api} view={settings} logins={logins}
      onClose={(changed, notice) => { setEditing(false); if (changed) setGeneration(value => value + 1); if (notice) setProblem({ key: notice }); }} />}
  </div>;
}

/** Why saving SSO waits on a way in the owner does not have yet, and what to do. */
const noWayInMessage = "Saving SSO asks you to confirm with a way to sign in linked to you, and you have none yet: link a passkey first (Link… > Add a passkey), or approve it on another of your computers.";
// With no way in yet, requiring SSO asks for the passkey the warning above names: both said in one message.
const passkeyFirstMessage = "Requiring SSO needs a passkey of yours first: saving is confirmed with it, and it signs you in if the provider fails. Link one with Link… > Add a passkey.";

/** The names of the roles a company sign-in may give, and of refusing it. */
const roleNames: Record<string, MessageKey> = { admin: "Admin", member: "Member", auditor: "Auditor", guest: "Guest", [refuseNewPerson]: "Cannot sign in" };

/** The roles a new person may get, the default first. */
const newPersonChoices = ["member", "auditor", "guest", "admin"] as const;

/** What the server read at a provider address: reading it, what it found, or why it could not. */
type ProviderProbe = { issuer: string; state: "reading" } | { issuer: string; state: "limited" } | { issuer: string; state: "found"; found: string; kind: string | null; tenantId: string | null }
  | { issuer: string; state: "failed"; detail: string | null };

/** The line under the provider address: what the server read there, before anything is saved. */
function ProbeLine({ probe }: { probe: ProviderProbe }) {
  const { t } = useShellLanguage();
  if (probe.state === "reading") return <small className="fleet-sign-in-probe muted-text" role="status">{t("Reading the provider…")}</small>;
  if (probe.state === "limited") return <small className="fleet-sign-in-probe muted-text" role="status">{t("The server read many addresses just now: it reads this one when you save.")}</small>;
  if (probe.state === "found") return <small className="fleet-sign-in-probe" role="status"><AppIcon name="check" size={12} /> {probe.tenantId
    ? t("Found: {issuer}, tenant {tenant}", { issuer: probe.found, tenant: probe.tenantId }) : t("Found: {issuer}", { issuer: probe.found })}</small>;
  return <Callout compact intent="warning" className="fleet-sign-in-probe">{t("The server cannot read a provider at this address.")}
    {probe.detail && <div className="muted-text">{probe.detail}</div>}</Callout>;
}

/**
 * The redirect to register at the provider, to copy, with what Entra ID needs besides; and the port, fixed for a provider
 * that compares it (Zitadel, Authelia...), which every computer then listens on.
 */
function RedirectBox({ entra, port, working, update }: { entra: boolean; port: string; working: boolean; update: (change: Partial<SignInDraft>) => void }) {
  const { t } = useShellLanguage();
  const [copiedAddress, setCopiedAddress] = useState<string | null>(null);
  const fixed = redirectPortOf({ redirectPort: port });
  const redirect = companyRedirect(fixed);
  const copied = copiedAddress === redirect;
  return <div className="fleet-sign-in-redirect" role="group" aria-label={t("Register this redirect at your provider")}>
    <span>{t("Register this redirect at your provider")}</span>
    <div className="fleet-sign-in-redirect-row"><code>{redirect}</code>
      <Button size="small" variant="minimal" icon={<AppIcon name={copied ? "check" : "copy"} size={14} />} text={t(copied ? "Copied" : "Copy")}
        onClick={() => void navigator.clipboard?.writeText(redirect).then(() => setCopiedAddress(redirect), () => { /* No clipboard: the address stays to read. */ })} /></div>
    <small className="muted-text">{t(fixed && Number.isFinite(fixed) ? "This port must stay free on each computer that signs in." : "Any port: CodeAlta chooses one at each sign-in.")}</small>
    <label className="fleet-sign-in-redirect-port"><span>{t("Fixed port (if your provider requires it)")}</span>
      <InputGroup value={port} disabled={working} inputMode="numeric" placeholder="8765" spellCheck={false} onChange={event => update({ redirectPort: event.target.value })} /></label>
    {entra && <small className="muted-text fleet-sign-in-redirect-entra">{t("On Entra ID: a Web platform redirect, and the optional claim auth_time in Token configuration.")}</small>}
  </div>;
}

/** Why a provider with no domain named lets in every account, and when that is right. */
function EveryAccountWarning() {
  const { t } = useShellLanguage();
  return <Callout compact intent="warning" className="fleet-sign-in-every-account"><strong>{t("Anyone with an account at this provider can ask to join.")}</strong>{" "}
    {t("Leave the domains empty only if you decide who has an account there, as with your own Authentik or Keycloak. On a provider where anyone can make an account, name your domains. Each new computer still waits for your approval, and with groups in More options, people in none can be refused.")}</Callout>;
}

/** The groups of the company's provider that give a role at each sign-in: the widest of a person's groups applies; owners keep theirs. */
function GroupRoles({ draft, working, update }: { draft: SignInDraft; working: boolean; update: (change: Partial<SignInDraft>) => void }) {
  const { t } = useShellLanguage();
  const set = (index: number, change: Partial<{ group: string; role: string }>) =>
    update({ groupRoles: draft.groupRoles.map((role, at) => at === index ? { ...role, ...change } : role) });
  return <div className="fleet-sign-in-groups" role="group" aria-label={t("Roles from groups")}>
    <span>{t("Roles from groups")}</span>
    {draft.groupRoles.map((role, index) => <div key={index} className="fleet-sign-in-group">
      <InputGroup value={role.group} disabled={working} spellCheck={false} placeholder={t("Group id")} aria-label={t("Group id")}
        onChange={event => set(index, { group: event.target.value })} />
      <HTMLSelect value={role.role} disabled={working} aria-label={t("Role")} onChange={event => set(index, { role: event.target.value })}
        options={groupRoleChoices.map(choice => ({ value: choice, label: t(roleNames[choice]) }))} />
      <Button size="small" variant="minimal" icon={<AppIcon name="trash" size={14} />} disabled={working}
        aria-label={t("Remove the group {name}", { name: role.group || t("Group id") })} onClick={() => update({ groupRoles: draft.groupRoles.filter((_role, at) => at !== index) })} />
    </div>)}
    <Button size="small" variant="minimal" icon={<AppIcon name="plus" size={14} />} disabled={working} text={t("Add a group")}
      onClick={() => update({ groupRoles: [...draft.groupRoles, { group: "", role: "member" }] })} />
    {draft.groupRoles.length > 0 && <small className="muted-text">{t(draft.newPersonRole === refuseNewPerson
      ? "At each SSO sign-in, a person gets the widest role of their groups, and one in none cannot sign in. Owners keep their role and always sign in."
      : "At each SSO sign-in, a person gets the widest role of their groups, or the role of people in no group. Owners keep their role.")}</small>}
  </div>;
}

/**
 * How people sign in to the organization: the methods, the company's OpenID Connect provider and whether it is required.
 * A change of the company sign-in asks the owner to sign in again first, with a method linked to them.
 */
function SignInDialog({ server, epoch, api, view, logins, onClose }: {
  server: FleetServerView; epoch: string; api: Pick<FleetSignInApi, "setSignInSettings" | "startSignInCode" | "openSignInPage" | "probeSignInProvider">; view: FleetSignInSettingsView;
  logins: readonly FleetSignInLoginView[]; onClose: (changed: boolean, notice?: MessageKey | null) => void;
}) {
  const { t, locale } = useShellLanguage();
  const [draft, setDraft] = useState<SignInDraft>(() => signInDraft(view));
  const [working, setWorking] = useState(false);
  const [confirming, setConfirming] = useState(false);
  const [confirmCode, setConfirmCode] = useState<Code | null>(null);
  // The way the change waits to be confirmed: a method to sign in again with, or "device" for another computer's approval.
  const [waitingOn, setWaitingOn] = useState<string | null>(null);
  // What the dialog says went wrong: a message, with the server's words under it; or, when the dialog composed the words itself, those.
  const [problem, setProblem] = useState<{ key: MessageKey; detail?: string | null; text?: string } | null>(null);
  // Whether the owner tried to save: a field not filled yet is said from then on, not while they fill the others.
  const [tried, setTried] = useState(false);
  // Under More options: the name shown, the groups and their roles, and whether company sign-in is required; open when one is set.
  const [more, setMore] = useState(() => view.requireSso || (view.groupRoles ?? []).length > 0 || !!view.groupsClaim && view.groupsClaim !== "groups");
  // What the server read at the provider address typed, for that address.
  const [probe, setProbe] = useState<ProviderProbe | null>(null);
  const issuer = draft.issuer.trim();
  const replacingProvider = view.hasClientSecret && issuer !== view.issuer;
  useEffect(() => {
    // The address held was read when it was saved; another one is read once the owner stops typing.
    if (!issuer || issuer === (view.issuer ?? "") || !isValidProviderAddress(issuer)) { setProbe(null); return; }
    const abort = new AbortController();
    setProbe({ issuer, state: "reading" });
    const timer = setTimeout(() => {
      api.probeSignInProvider({ expectedEpoch: epoch, linkId: server.id, issuer }, { signal: abort.signal, timeoutMilliseconds: 30_000 }).then(result => {
        if (abort.signal.aborted) return;
        if (result.status === "ok" && result.issuer) setProbe({ issuer, state: "found", found: result.issuer, kind: result.kind, tenantId: result.tenantId });
        else if (result.status === "sign_in.invalid_settings" || result.status === "sign_in.provider_unavailable") setProbe({ issuer, state: "failed", detail: result.message });
        else if (result.status === "request.rate_limited") setProbe({ issuer, state: "limited" });
        // A server before this reading says nothing of the address: it is read when saved, as before.
        else setProbe(null);
      }, () => { if (!abort.signal.aborted) setProbe(null); });
    }, probeDelayMilliseconds);
    return () => { clearTimeout(timer); abort.abort(); };
  }, [api, epoch, server.id, issuer, view.issuer]);
  // The methods the owner may confirm with: the ones linked to them, once each.
  const confirmWith = [...new Set(logins.map(login => login.method))];
  // Saving SSO is confirmed with a way in linked to the owner: with none, they are told before they fill the fields.
  const noWayIn = confirmWith.length === 0;
  // Said once, under the switch while SSO is on; the confirmation says it only when SSO is being turned off.
  const noWayInShown = noWayIn && draft.enabled.includes("company");
  const wayName = (way: string) => way === "passkey" ? t("Passkey")
    : way === "company" ? view.methods.find(method => method.id === "company")?.name ?? t("SSO") : methodNames[way] ?? way;
  // The kind of provider, as the server found it at the address when it read it, else as the address tells it.
  const kind = probe?.issuer === issuer && probe.state === "found" && probe.kind ? probe.kind : providerKind(draft.issuer);
  const everyAccount = letsInEveryAccount(draft, kind);
  // A role other than member, with groups named, is given at each sign-in to the people in none, those already here too.
  const noGroupRole = draft.groupRoles.length > 0 && draft.newPersonRole !== "member" && draft.newPersonRole !== refuseNewPerson;
  const invalid = signInDraftProblem(draft, kind, confirmWith.includes("passkey"));
  const passkeyFirst = noWayInShown && invalid === requireSsoPasskeyProblem;
  const shownInvalid = invalid && !passkeyFirst && (tried || !unfilledDraftProblems.has(invalid)) ? invalid : null;
  const update = (change: Partial<SignInDraft>) => {
    setProblem(null);
    setConfirming(false);
    setDraft(value => ({ ...value, ...change }));
  };
  const toggle = (method: string, on: boolean) => update({ enabled: on ? [...draft.enabled.filter(item => item !== method), method] : draft.enabled.filter(item => item !== method) });
  async function save(method: string | null = null) {
    if (working) return;
    if (invalid) { setTried(true); return; }
    setWorking(true);
    setWaitingOn(method);
    setProblem(null);
    try {
      // GitHub confirms with a code to enter at GitHub, shown here while the host waits for it.
      let handle: string | null = null;
      if (method === "github") {
        const started = await api.startSignInCode({ expectedEpoch: epoch, method, url: null, linkId: server.id, purpose: "confirm", confirmWith: null, confirmHandle: null, recoveryWords: null }, { timeoutMilliseconds: 30_000 });
        const code = started.status === "ok" ? signInCode(started.code) : null;
        if (!code) { setProblem({ key: signInProblem(started.status) ?? serverProblem(started.status) ?? "The operation did not complete.", detail: started.message }); return; }
        setConfirmCode(code);
        handle = code.handle;
      }
      const company = hasCompany(draft);
      const sentRole = company ? newPersonRoleChange(draft, view) : null;
      const sentPort = company ? redirectPortChange(draft, view) : null;
      const result = await api.setSignInSettings({ expectedEpoch: epoch, linkId: server.id, version: view.version, enabled: draft.enabled,
        issuer: company ? issuer : null, clientId: company ? draft.clientId.trim() : null,
        clientSecret: company && (draft.clientSecret || replacingProvider) ? draft.clientSecret : null,
        displayName: company ? draft.displayName.trim() || null : null, groupsClaim: company ? draft.groupsClaim.trim() || null : null, requireSso: draft.requireSso,
        groupRoles: company ? draft.groupRoles.map(role => ({ group: role.group.trim(), role: role.role })) : null,
        allowedDomains: company ? allowedValues(draft.allowedDomains) : null, allowedTenants: company ? companyTenants(draft, kind) : null,
        newPersonRole: sentRole, redirectPort: sentPort, confirmWith: method, handle },
        { timeoutMilliseconds: method ? 11 * 60_000 : 60_000 });
      if (result.status === "ok") {
        // A server before the role of new people saves the rest without it: say so rather than show it chosen.
        const ignored = sentRole !== null && (result.settings?.newPersonRole || "member") !== sentRole;
        const portIgnored = sentPort !== null && (result.settings?.redirectPort ?? 0) !== sentPort;
        onClose(true, ignored ? "This server keeps no role of new people: update it to choose one. The other settings were saved."
          : portIgnored ? "This server keeps no fixed port: update it to fix one. The other settings were saved." : null);
        return;
      }
      if (result.status === "sign_in.confirmation_required") { setConfirming(true); return; }
      // An account that is not one of theirs cannot confirm: say which of their linked ways in can, not that no one linked it.
      const ways = method && method !== "device" && result.status === "sign_in.not_linked" ? confirmWays(method, logins, wayName) : [];
      if (ways.length > 0) {
        setProblem({ key: "This {method} account is not one of yours here: use {ways}.",
          text: t("This {method} account is not one of yours here: use {ways}.", { method: wayName(method!), ways: listOf(locale, ways) }) });
        return;
      }
      setProblem({ key: signInProblem(result.status) ?? serverProblem(result.status) ?? "The operation did not complete.", detail: result.message });
    } catch {
      setProblem({ key: "The server does not answer." });
    } finally { setWorking(false); setConfirmCode(null); setWaitingOn(null); }
  }
  const company = view.methods.find(method => method.id === "company");
  return <Dialog isOpen className="fleet-sign-in-dialog" title={t("How people sign in")} canOutsideClickClose={false} onClose={() => { if (!working) onClose(false); }}>
    <DialogBody>
      <form className="fleet-server-form" onSubmit={event => { event.preventDefault(); void save(); }}>
        <div className="fleet-sign-in-methods" role="group" aria-label={t("Sign in with")}>
          {view.methods.filter(method => method.id !== "company").map(method => <Switch key={method.id} disabled={working || !method.available && !draft.enabled.includes(method.id)}
            checked={draft.enabled.includes(method.id)} onChange={event => toggle(method.id, event.currentTarget.checked)}
            labelElement={<span className="fleet-sign-in-method-label"><SignInMethodIcon method={method.id} />{method.id === "passkey" ? t("Passkey") : method.name}{!method.available && <span className="muted-text"> · {t("Not registered yet")}</span>}</span>} />)}
        </div>
        <div className="fleet-sign-in-sso">
          <Switch checked={draft.enabled.includes("company")} disabled={working} labelElement={<span className="fleet-sign-in-method-label"><SignInMethodIcon method="company" />{t("Single sign-on (SSO)")}</span>} onChange={event => toggle("company", event.currentTarget.checked)} />
          <small className="muted-text">{t("OpenID Connect: Authentik, Keycloak, Entra ID, Okta…")}</small>
        </div>
        {noWayInShown && <Callout compact intent="warning" className="fleet-sign-in-no-way-in">{t(passkeyFirst ? passkeyFirstMessage : noWayInMessage)}</Callout>}
        {(draft.enabled.includes("company") || hasCompany(draft) || draft.requireSso) && <div className="fleet-sign-in-company">
          <label><span>{t("Provider address")}</span>
            <InputGroup value={draft.issuer} disabled={working} placeholder="https://auth.example.com/application/o/codealta/" spellCheck={false}
              onChange={event => update({ issuer: event.target.value, clientSecret: "" })} /></label>
          {probe?.issuer === issuer && <ProbeLine probe={probe} />}
          <div className="fleet-telemetry-choices">
            <label><span>{t("Client id")}</span>
              <InputGroup value={draft.clientId} disabled={working} spellCheck={false} onChange={event => update({ clientId: event.target.value })} /></label>
            <label><span>{t("Client secret")}</span>
              <InputGroup type="password" autoComplete="off" value={draft.clientSecret} disabled={working} placeholder={view.hasClientSecret && !replacingProvider ? "••••" : undefined}
                title={view.hasClientSecret && !replacingProvider ? t("A secret is set: leave empty to keep it.") : undefined} onChange={event => update({ clientSecret: event.target.value })} />
              {replacingProvider && !draft.clientSecret && <small className="muted-text">{t("Client secret removed")}</small>}</label>
          </div>
          <RedirectBox entra={isEntraIssuer(draft.issuer)} port={draft.redirectPort} working={working} update={update} />
          <label><span>{t("Email domains (optional)")}</span>
            <InputGroup value={draft.allowedDomains} disabled={working} placeholder="contoso.com, partner.com" spellCheck={false}
              onChange={event => update({ allowedDomains: event.target.value })} /></label>
          {isEntraIssuer(draft.issuer) && <Callout compact intent="warning" className="fleet-sign-in-entra">
            {t("Entra ID does not confirm emails, so an email domain would refuse all its accounts: they are let in by tenant id.")}</Callout>}
          {/* Only Entra ID for several companies needs its tenants named; one company's tenant is taken from its address. */}
          {(kind === "entra-multi" || kind !== "entra" && allowedValues(draft.allowedTenants).length > 0) &&
            <label><span>{t("Tenant ids let in")}</span>
              <InputGroup value={draft.allowedTenants} disabled={working} spellCheck={false} onChange={event => update({ allowedTenants: event.target.value })} /></label>}
          {everyAccount && <EveryAccountWarning />}
          <label><span>{t(draft.groupRoles.length > 0 ? "People in no group" : "Role of new people")}</span>
            <HTMLSelect className="fleet-sign-in-new-role" value={draft.newPersonRole} disabled={working} onChange={event => update({ newPersonRole: event.target.value })}
              options={[...newPersonChoices, ...(draft.groupRoles.length > 0 || draft.newPersonRole === refuseNewPerson ? [refuseNewPerson] : [])]
                .map(choice => ({ value: choice, label: t(roleNames[choice]) }))} /></label>
          {noGroupRole && <Callout compact intent="warning" className="fleet-sign-in-no-group-role">
            {t("People in none of these groups get this role at their next SSO sign-in, people already here included.")}</Callout>}
          {draft.newPersonRole === "admin" && <Callout compact intent="warning" className="fleet-sign-in-admin">
            {t(everyAccount ? "Anyone with an account at this provider becomes an admin once you approve their computer."
              : "Each new person becomes an admin once you approve their computer.")}</Callout>}
          <Button className="fleet-sign-in-more" size="small" variant="minimal" icon={<AppIcon name={more ? "chevronDown" : "chevronRight"} size={14} />}
            text={t("More options: name shown, groups and roles, require SSO")} aria-expanded={more} onClick={() => setMore(value => !value)} />
          {more && <div className="fleet-sign-in-more-fields">
            <div className="fleet-telemetry-choices">
              <label><span>{t("Name shown")}</span>
                <InputGroup value={draft.displayName} disabled={working} placeholder={company?.name ?? "Contoso"} onChange={event => update({ displayName: event.target.value })} /></label>
              <label><span>{t("Groups claim")}</span>
                <InputGroup value={draft.groupsClaim} disabled={working} spellCheck={false} onChange={event => update({ groupsClaim: event.target.value })} /></label>
            </div>
            <GroupRoles draft={draft} working={working} update={update} />
            <Switch checked={draft.requireSso} disabled={working} label={t("Require SSO")} onChange={event => update({ requireSso: event.currentTarget.checked })} />
            {draft.requireSso && <small className="muted-text">{t("Only SSO lets a new computer in; your passkey stays as the owner's way in.")}</small>}
          </div>}
        </div>}
        <button type="submit" hidden />
      </form>
      {confirming && <Callout compact intent="primary" role="status" className="fleet-sign-in-confirm">
        {!noWayInShown && t(noWayIn ? noWayInMessage : "Changing SSO needs you to sign in again, or to approve it on another of your computers.")}
        {everyAccount && <div className="fleet-sign-in-confirm-every-account"><strong>{t("Anyone with an account at this provider can ask to join.")}</strong></div>}
        {noGroupRole && <div className="fleet-sign-in-confirm-no-group-role"><strong>{t("People in none of these groups get this role at their next SSO sign-in, people already here included.")}</strong></div>}
        <div className="fleet-sign-in-confirm-methods">{confirmWith.map(method => <Button key={method} size="small" disabled={working}
          text={t("Continue with {method}", { method: wayName(method) })} onClick={() => void save(method)} />)}
          <Button size="small" disabled={working} text={t("Approve on another of my computers")} onClick={() => void save("device")} /></div>
        {working && confirmCode && <SignInCode epoch={epoch} code={confirmCode} api={api} />}
        {working && waitingOn === "device" && <div className="muted-text">{t("On another of your computers, approve the change in Settings > Fleet > Server.")}</div>}
        {working && !confirmCode && waitingOn && waitingOn !== "device" && <div className="muted-text">{t("Finish signing in in your browser…")}</div>}
      </Callout>}
      {(problem ?? (shownInvalid ? { key: shownInvalid } : null)) && <Callout compact intent="warning" role="alert">{problem?.text ?? t((problem ?? { key: shownInvalid! }).key)}
        {problem?.detail && <div className="muted-text">{problem.detail}</div>}</Callout>}
    </DialogBody>
    <DialogFooter actions={<>
      <Button disabled={working} text={t("Cancel")} onClick={() => onClose(false)} />
      <Button intent="primary" disabled={!!shownInvalid || passkeyFirst || working} icon={working ? <ActivitySpinner size={14} /> : undefined} text={t("Save")} onClick={() => void save()} />
    </>} />
  </Dialog>;
}
