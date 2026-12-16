import { useEffect, useMemo, useState } from "react";
import { Button, Callout, Checkbox, Dialog, DialogBody, DialogFooter, HTMLSelect, InputGroup, NonIdealState, PopoverNext, Switch, Tag, TextArea } from "@blueprintjs/core";
import { fleetServer, type FleetDeviceView, type FleetServerView, type FleetTelemetryView, type FleetUpdateCampaignView, type FleetUpdatesView } from "#neoastra";
import { AppIcon, type IconName } from "../AppIcon";
import { ActivitySpinner } from "../ActivitySpinner";
import { DataTable, type DataColumn } from "./console/DataTable";
import { FilterBar, type FilterFacet } from "./console/FilterBar";
import { facetCounts, filterRows, type Facet, type FacetValues, type TableSort } from "./console/tableRows";
import { SettingsPage, SettingsUnavailable, useSettingsEditor } from "../SettingsPage";
import { FleetHelp } from "./console/FleetHelp";
import { useShellLanguage } from "../shellLanguage";
import type { MessageKey } from "../localization";
import { CreateServerDialog } from "./CreateServerDialog";
import { JoinOrganizationDialog } from "./JoinOrganizationDialog";
import { ServerSignIn } from "./FleetSignInSettings";
import { SignInAgain } from "./SignInAgain";
import { signInProblem } from "./signIn";
import { ServerSpaces } from "./ServerSpaces";
import { campaignProgress, campaignStateIntent, campaignStateLabel, canCancelCampaign, emptyUpdateDraft, joinCommand, keyWords, localTimeZone, machineStateIntent,
  machineStateLabel, orderedDevices, policyDraft, policyDraftProblem, policySummary, recoveryCheckPasses, recoveryCheckPositions, recoveryWordCount, serverAddressOf, serverConnection,
  serverConnectionIntent, serverConnectionLabel, serverProblem, telemetryDraft, telemetryHeaderEdits, telemetryProblem, telemetrySignals, telemetrySummary, updateDraftProblem,
  updateProblem, updateStart, type PolicyDraft, type TelemetryDraft, type TelemetrySignal, type UpdateDraft } from "./fleetServer";
import { formatLocale } from "../localization";

export type FleetServerApi = Pick<typeof fleetServer, "status" | "create" | "join" | "leave" | "createToken" | "devices" | "approve" | "revoke" | "watch" | "telemetry"
  | "setTelemetry" | "updates" | "startUpdate" | "cancelUpdate" | "setUpdatePolicy" | "createRecoveryKey" | "recover" | "signInMethods" | "joinWithSignIn" | "signInSettings"
  | "setSignInSettings" | "linkSignIn" | "startSignInCode" | "openSignInPage" | "approveSignInChange" | "removeSignInLogin" | "approveSignInLink"
  | "probeSignInProvider">;

/** The address a server the person runs on this computer listens on, as `altaserver run` says it. */
export const localServerAddress = "http://127.0.0.1:2586";

/** How often the devices of a server are read again while the page shows them, so that a machine that enrolls appears. */
const devicesPollMilliseconds = 5000;

/**
 * Settings > Fleet > Server: the CodeAlta Server this computer is linked to and how it stands. Without one: create the server the
 * person runs (its address and the code `altaserver setup-code` prints: this computer becomes the owner's), or join one with an
 * enrollment code, or recover with the recovery key when every computer of the person is lost. With one: an enrollment code for
 * a machine, the devices that wait for an approval, and leaving it.
 */
export function FleetServerSettings({ epoch, api = fleetServer }: { epoch: string | null; api?: FleetServerApi }) {
  const { t } = useShellLanguage();
  const { listing, loading, busy, notice, reload, refresh, mutate } = useSettingsEditor(options => api.status({ expectedEpoch: epoch ?? "" }, options), `${epoch}`);
  const [dialog, setDialog] = useState<ServerDialogKind | null>(null);
  // Create my server…: on this computer in one go, or a server that runs already.
  const [creating, setCreating] = useState(false);
  // Join an organization… or Connect to my server…: its server, signing in, the spaces, the approval.
  const [joining, setJoining] = useState<"own" | "organization" | null>(null);
  // The address of a server the person found has no owner yet, taken to It runs already.
  const [setupAddress, setSetupAddress] = useState<string | null>(null);
  // The words of a recovery key just made: shown once, until the person showed they kept them.
  const [recoveryWords, setRecoveryWords] = useState<string | null>(null);
  const [revision, setRevision] = useState(0);
  // The host says when a link or its connection changes: the page reads them again, and the devices of a server with them,
  // quietly: a paired machine that tries to connect says so every few seconds, and the page must not blink each time.
  useEffect(() => {
    if (!epoch) return;
    const abort = new AbortController();
    void (async () => {
      try { for await (const _ of await api.watch({ expectedEpoch: epoch }, { signal: abort.signal })) if (!abort.signal.aborted) { refresh(); setRevision(value => value + 1); } }
      catch { /* The bridge is gone: Reload still reads the page. */ }
    })();
    return () => abort.abort();
  }, [api, epoch, refresh]);
  const servers = listing?.servers ?? [];
  return <SettingsPage className="fleet-server-settings" label={t("Server")} group="Fleet" title="CodeAlta Server"
    description="The server of your organization, and the computers and spaces it serves."
    notice={notice} loading={loading} busy={busy} onReload={reload}
    actions={<>
      <FleetHelp text="A server shows the machines and sessions of all your computers in one place. It never reads their content." page="fleet/server.md" />
      {servers.length === 0 && listing && <>
        <Button icon={<AppIcon name="computer" size={15} />} disabled={!epoch} onClick={() => setJoining("organization")}>{t("Join an organization…")}</Button>
        <Button icon={<AppIcon name="server" size={15} />} disabled={!epoch} onClick={() => setJoining("own")}>{t("Connect to my server…")}</Button>
        <Button intent="primary" icon={<AppIcon name="plus" size={15} />} disabled={!epoch} onClick={() => setCreating(true)}>{t("Create my server…")}</Button>
      </>}
    </>}>
    {!listing ? <SettingsUnavailable loading={loading} icon="server" title="Servers unavailable" />
      : servers.length === 0 ? <div data-setting="fleet_server.links"><NonIdealState className="fleet-server-empty" icon={<AppIcon name="server" size={36} />} title={t("Not linked to a server.")}
        description={t("Create a server for your machines, or join the server of your organization.")} action={<Button variant="minimal" size="small" icon={<AppIcon name="shield" size={14} />} disabled={!epoch} onClick={() => setDialog("recover")}>
          {t("Recover with the recovery key…")}</Button>} /></div>
      : <div className="fleet-server-list" data-setting="fleet_server.links">
        {servers.map(server => <ServerCard key={server.id} server={server} epoch={epoch ?? ""} api={api} busy={busy} revision={revision} words={listing?.words ?? null}
          onRecoveryKey={words => { setRecoveryWords(words); reload(); }}
          onLeave={() => void mutate(() => api.leave({ expectedEpoch: epoch ?? "", linkId: server.id }, { timeoutMilliseconds: 30_000 }), undefined,
            status => status === "left_unreachable" ? { key: "The server did not answer: what this computer published there stays on it.", intent: "warning" } : undefined)} />)}
      </div>}
    {listing?.words && <p className="fleet-server-key muted-text">{t("The key of this computer:")} <code>{listing.words}</code></p>}
    {dialog && epoch && <ServerDialog kind={dialog} epoch={epoch} api={api} initialUrl={dialog === "create" ? setupAddress : null} personName={listing?.personName ?? null} onClose={(linked, words) => { setDialog(null); if (words) setRecoveryWords(words); if (linked) reload(); }} />}
    {joining && epoch && <JoinOrganizationDialog epoch={epoch} kind={joining} onRecover={() => { setJoining(null); setDialog("recover"); }}
      onSetUp={address => { setJoining(null); setSetupAddress(address); setDialog("create"); }}
      onClose={joined => { setJoining(null); if (joined) reload(); }} />}
    {/* A server created here comes with the owner's recovery key: its words are shown next, once. */}
    {creating && epoch && <CreateServerDialog epoch={epoch} onExisting={() => { setCreating(false); setSetupAddress(null); setDialog("create"); }}
      onClose={(created, words) => { setCreating(false); if (words) setRecoveryWords(words); if (created) reload(); }} />}
    {recoveryWords && <RecoveryWordsDialog words={recoveryWords} onClose={() => setRecoveryWords(null)} />}
  </SettingsPage>;
}

/** One server: its address, organization and connection, then what this computer may do there. */
function ServerCard({ server, epoch, api, busy, revision, words, onRecoveryKey, onLeave }: {
  server: FleetServerView; epoch: string; api: FleetServerApi; busy: boolean; revision: number; words: string | null; onRecoveryKey: (words: string) => void; onLeave: () => void;
}) {
  const { t } = useShellLanguage();
  const connection = serverConnection(server);
  // The enrollment code being shown: for another computer of the person (the code alone), or for a machine (the command of its node).
  const [token, setToken] = useState<"computer" | "machine" | null>(null);
  return <section className="fleet-server-card" data-connection={connection} aria-label={server.url}>
    <div className="fleet-server-head">
      <span className="fleet-server-icon"><AppIcon name="server" size={18} /></span>
      <div className="fleet-server-main">
        <div className="fleet-server-title"><strong>{server.organization ?? server.url}</strong>
          <Tag minimal round intent={serverConnectionIntent(connection)}>{t(serverConnectionLabel(connection))}</Tag></div>
        <div className="muted-text fleet-server-details">{[server.organization ? server.url : null,
          t(server.controller ? "This computer is the owner's" : "This computer is a member")].filter(Boolean).join(" · ")}</div>
        {server.problem && connection !== "online" && <div className="muted-text fleet-server-problem" title={server.problem}>{server.problem}</div>}
        {connection === "pending" && <div className="muted-text">{t("An owner of the server approves this computer from theirs.")}</div>}
        {connection === "pending" && keyWords(words).length > 0 && <div className="fleet-server-pending-words">
          <span className="muted-text">{t("Your other computer shows these words before it approves this one:")}</span>
          <div className="fleet-device-words">{keyWords(words).map((word, index) => <Tag key={`${index}:${word}`} minimal>{word}</Tag>)}</div>
        </div>}
      </div>
      {server.controller && <Button size="small" icon={<AppIcon name="computer" size={14} />} disabled={busy || connection === "revoked"} title={t("Make a computer join your server")}
        onClick={() => setToken("computer")}>{t("Invite a computer…")}</Button>}
      {server.controller && <Button size="small" icon={<AppIcon name="plus" size={14} />} disabled={busy || connection === "revoked"} onClick={() => setToken("machine")}>
        {t("Add a machine…")}</Button>}
      <PopoverNext placement="left" content={<div className="fleet-server-confirm">
        <p>{t("Leave {name}?", { name: server.organization ?? server.url })}</p>
        <p className="muted-text">{t("The server removes what this computer published there; its spaces are unlinked.")}</p>
        <Button className="bp6-popover-dismiss" intent="danger" disabled={busy} onClick={onLeave}>{t("Leave")}</Button></div>}>
        <Button variant="minimal" size="small" intent="danger" icon={<AppIcon name="trash" size={15} />} disabled={busy} aria-label={`${t("Leave")} ${server.url}`} title={t("Leave")} />
      </PopoverNext>
    </div>
    {/* The spaces whose sessions the server shows: without one, the server shows nothing of this computer, the owner's own sessions included. */}
    {server.link === "approved" && connection !== "revoked" && <ServerSpaces epoch={epoch} linkId={server.id} linked={server.spaces} />}
    {server.controller && connection !== "revoked" && server.recoveryKey !== null && <ServerRecovery server={server} epoch={epoch} api={api} onMade={onRecoveryKey} />}
    {server.controller && connection !== "revoked" && <ServerDevices server={server} epoch={epoch} api={api} revision={revision} />}
    {server.controller && server.link === "approved" && connection !== "revoked" && <ServerSignIn server={server} epoch={epoch} api={api} revision={revision} />}
    {server.controller && connection !== "revoked" && <ServerTelemetry server={server} epoch={epoch} api={api} revision={revision} />}
    {server.controller && connection !== "revoked" && <ServerUpdates server={server} epoch={epoch} api={api} revision={revision} />}
    {token && <TokenDialog server={server} epoch={epoch} api={api} kind={token} onClose={() => setToken(null)} />}
  </section>;
}

/** The devices of the organization: those that wait first, with the words of their key, Approve and Refuse; then the others. */
function ServerDevices({ server, epoch, api, revision }: { server: FleetServerView; epoch: string; api: FleetServerApi; revision: number }) {
  const { t } = useShellLanguage();
  const [devices, setDevices] = useState<readonly FleetDeviceView[] | null>(null);
  // Entries a newer version of CodeAlta wrote in the device list: this one skipped them, so they give no trust here.
  const [skipped, setSkipped] = useState(0);
  const [problem, setProblem] = useState<{ key: MessageKey; detail?: string | null } | null>(null);
  const [acting, setActing] = useState<string | null>(null);
  // A computer that joined with an enrollment code, which the person approves once they signed in again: the server asked.
  const [confirming, setConfirming] = useState<FleetDeviceView | null>(null);
  const [generation, setGeneration] = useState(0);
  useEffect(() => {
    const abort = new AbortController();
    api.devices({ expectedEpoch: epoch, linkId: server.id }, { signal: abort.signal, timeoutMilliseconds: 20_000 }).then(value => {
      if (abort.signal.aborted) return;
      if (value.status === "ok") { setDevices(value.devices); setSkipped(value.skippedEntries ?? 0); setProblem(null); } else setProblem({ key: serverProblem(value.status) ?? "The operation did not complete.", detail: value.message });
    }, () => { if (!abort.signal.aborted) setProblem({ key: "The server does not answer." }); });
    return () => abort.abort();
    // The server announces no enrollment: the list is read again with each read of the page (Reload, a change) and now and then.
  }, [api, epoch, server, revision, generation]);
  useEffect(() => {
    const timer = setInterval(() => setGeneration(value => value + 1), devicesPollMilliseconds);
    return () => clearInterval(timer);
  }, []);
  async function act(device: FleetDeviceView, call: "approve" | "revoke", confirmWith: string | null = null, handle: string | null = null) {
    setActing(device.id);
    try {
      // An approval names the words the person compared: the host signs the key of those words only.
      const approving = call === "approve";
      const result = await api[call]({ expectedEpoch: epoch, linkId: server.id, deviceId: device.id, words: approving ? device.words : null, kind: approving ? device.kind : null,
        confirmWith, handle }, { timeoutMilliseconds: confirmWith ? 11 * 60_000 : 30_000 });
      if (approving && result.status === "sign_in.confirmation_required") { setConfirming(device); setProblem(null); return; }
      if (result.status === "ok" || !approving) setConfirming(null);
      setProblem(result.status === "ok" ? null : result.status === "sign_in.first_way_in_expired"
        ? { key: "Link a way to sign in first: adding a computer or a recovery key needs one to sign in again with." }
        : { key: signInProblem(result.status) ?? serverProblem(result.status) ?? "The operation did not complete.", detail: result.message });
    } catch { setProblem({ key: "The server does not answer." }); }
    finally { setActing(null); setGeneration(value => value + 1); }
  }
  if (!devices && !problem) return <div className="fleet-server-devices"><ActivitySpinner size={14} /></div>;
  const ordered = orderedDevices(devices ?? []);
  const waiting = ordered.filter(device => device.status === "pending").length;
  return <section className="fleet-server-devices" aria-labelledby={`devices-${server.id}`} data-setting="fleet_server.devices">
    <div className="fleet-server-devices-head">
      <AppIcon name="computer" size={14} />
      <h3 id={`devices-${server.id}`}>{t("Devices")}</h3>
      {waiting > 0 && <Tag minimal round intent="warning">{t(waiting === 1 ? "1 waits for you" : "{count} wait for you", { count: waiting })}</Tag>}
    </div>
    {problem && <Callout compact intent="warning" role="alert">{t(problem.key)}{problem.detail && <div className="muted-text">{problem.detail}</div>}</Callout>}
    {confirming && <SignInAgain key={confirming.id} server={server} epoch={epoch} api={api} message="Approving {name} needs you to sign in again with a way you have."
      values={{ name: confirming.name }} run={(method, handle) => act(confirming, "approve", method, handle)} />}
    {skipped > 0 && <Callout compact intent="warning" className="fleet-device-list-skipped">
      {skipped === 1 ? t("An entry of the device list comes from a newer version of CodeAlta and was skipped: update CodeAlta.")
        : t("{count} entries of the device list come from a newer version of CodeAlta and were skipped: update CodeAlta.", { count: skipped })}</Callout>}
    {ordered.length > 0 && <DeviceTable devices={ordered} acting={acting} act={act} />}
  </section>;
}

const deviceKindLabels: Readonly<Record<string, MessageKey>> = Object.freeze({ controller: "Computer", node: "Machine", recovery: "Recovery key" });
const deviceKindIcons: Readonly<Record<string, IconName>> = Object.freeze({ controller: "computer", node: "remote", recovery: "shield" });

/** What a device is now, as its row says it: waiting for an approval, connected or not, or revoked. */
function deviceState(device: FleetDeviceView): "pending" | "online" | "offline" | "revoked" {
  return device.status === "pending" ? "pending" : device.status === "revoked" ? "revoked" : device.online ? "online" : "offline";
}

const deviceStateLabels: Readonly<Record<ReturnType<typeof deviceState>, MessageKey>> = Object.freeze({ pending: "New device", online: "Online", offline: "Offline", revoked: "Revoked" });
const deviceStateRanks: Readonly<Record<ReturnType<typeof deviceState>, number>> = Object.freeze({ pending: 0, online: 1, offline: 2, revoked: 3 });

/**
 * The devices of the organization as a table: filtered by state and kind and by their name, those that wait first; Approve…
 * and Refuse on the row of a new one, Revoke on a machine's. A row opens what it is, since when, and the words of its key.
 */
function DeviceTable({ devices, acting, act }: {
  devices: readonly FleetDeviceView[]; acting: string | null; act: (device: FleetDeviceView, call: "approve" | "revoke") => Promise<void>;
}) {
  const { t, locale } = useShellLanguage();
  const [query, setQuery] = useState("");
  const [values, setValues] = useState<FacetValues>({});
  const [sort, setSort] = useState<TableSort | null>(null);
  const [selected, setSelected] = useState<string | null>(null);
  const kindLabel = (kind: string) => t(deviceKindLabels[kind] ?? "Device");
  const facets = useMemo<Facet<FleetDeviceView>[]>(() => [
    { id: "state", values: device => [deviceState(device)] },
    { id: "kind", values: device => [device.kind] },
  ], []);
  const shown = useMemo(() => filterRows(devices, facets, values, query, device => [device.name, kindLabel(device.kind), t(deviceStateLabels[deviceState(device)])].join(" ")),
    [devices, facets, values, query, t]);
  const options = (id: string, label: (value: string) => string): FilterFacet["options"] =>
    [...facetCounts(devices, facets.find(facet => facet.id === id)!)].map(([value, count]) => ({ value, label: label(value), count }));
  const filters: FilterFacet[] = [
    { id: "state", label: "Status", icon: "issueOpen", options: options("state", value => t(deviceStateLabels[value as ReturnType<typeof deviceState>])) },
    { id: "kind", label: "Kind", icon: "computer", options: options("kind", kindLabel) },
  ];
  const date = new Intl.DateTimeFormat(formatLocale(locale), { dateStyle: "medium" });
  const columns: DataColumn<FleetDeviceView>[] = [
    { id: "name", label: "Device", sort: device => device.name, cell: device => <span className="fleet-device-title">
      <AppIcon name={deviceKindIcons[device.kind] ?? "computer"} size={14} /><strong title={device.name}>{device.name}</strong></span> },
    { id: "kind", label: "Kind", width: "8rem", secondary: true, sort: device => kindLabel(device.kind), cell: device => kindLabel(device.kind) },
    { id: "state", label: "Status", width: "8.5rem", sort: device => deviceStateRanks[deviceState(device)], cell: device => {
      const state = deviceState(device);
      return <Tag minimal round intent={state === "pending" ? "warning" : state === "online" ? "success" : "none"} className="fleet-device-state">{t(deviceStateLabels[state])}</Tag>;
    } },
    { id: "added", label: "Added", width: "8.5rem", secondary: true, sort: device => device.createdAt, cell: device => <span className="muted-text">{date.format(new Date(device.createdAt))}</span> },
    { id: "actions", label: "Actions", width: "12rem", align: "end", hiddenLabel: true, cell: device => <DeviceActions device={device} acting={acting} act={act} /> },
  ];
  return <div className="fleet-table-section fleet-device-table">
    {devices.length > 4 && <FilterBar label={t("Filter the devices")} query={query} onQuery={setQuery} facets={filters} values={values} onValues={setValues}
      shown={shown.length} total={devices.length} />}
    <DataTable label={t("Devices")} rows={shown} columns={columns} rowKey={device => device.id} sort={sort} onSort={setSort} selected={selected} onSelect={setSelected}
      rowState={device => ({ pending: "connecting", online: "online", offline: undefined, revoked: "ended" })[deviceState(device)]}
      rowProps={device => ({ className: "fleet-device-row", data: { status: device.status, device: device.name } })}
      empty={<span className="muted-text">{t("No device matches these filters.")}</span>}
      details={device => <div className="fleet-device-details">
        <dl>
          <div><dt>{t("Kind")}</dt><dd>{kindLabel(device.kind)}</dd></div>
          <div><dt>{t("Status")}</dt><dd>{t(deviceStateLabels[deviceState(device)])}</dd></div>
          <div><dt>{t("Added")}</dt><dd>{new Date(device.createdAt).toLocaleString(formatLocale(locale), { dateStyle: "medium", timeStyle: "short" })}</dd></div>
          <div><dt>{t("ID")}</dt><dd><code>{device.id}</code></dd></div>
          {/* The words of a new device are compared in its approval only, beside the button that trusts them. */}
          {device.status !== "pending" && keyWords(device.words).length > 0 && <div className="fleet-device-details-words"><dt>{t("The words of its key")}</dt>
            <dd className="fleet-device-words">{keyWords(device.words).map((word, index) => <Tag key={`${index}:${word}`} minimal>{word}</Tag>)}</dd></div>}
        </dl>
      </div>} />
  </div>;
}

/** Approve… and Refuse for a new device, Revoke for a machine of the organization; nothing for a computer of a person or what is revoked. */
function DeviceActions({ device, acting, act }: { device: FleetDeviceView; acting: string | null; act: (device: FleetDeviceView, call: "approve" | "revoke") => Promise<void> }) {
  const { t } = useShellLanguage();
  if (device.status === "pending") return <span className="fleet-device-actions">
    <Button size="small" variant="minimal" disabled={!!acting} onClick={() => void act(device, "revoke")}>{t("Refuse")}</Button>
    {/* It gets a key only once the person saw the same words on both screens. */}
    <PopoverNext placement="left" content={<div className="fleet-server-confirm fleet-device-confirm">
      <p>{t("Does {name} show these words?", { name: device.name })}</p>
      <div className="fleet-device-words">{keyWords(device.words).map((word, index) => <Tag key={`${index}:${word}`} minimal>{word}</Tag>)}</div>
      <Button className="bp6-popover-dismiss" intent="primary" disabled={!!acting || keyWords(device.words).length === 0}
        onClick={() => void act(device, "approve")}>{t("It shows the same words")}</Button></div>}>
      <Button size="small" intent="primary" disabled={!!acting} icon={acting === device.id ? <ActivitySpinner size={12} /> : undefined}
        title={t("Approve when the machine shows the same words.")}>{t("Approve…")}</Button>
    </PopoverNext>
  </span>;
  if (device.status === "approved" && device.kind !== "controller") return <PopoverNext placement="left" content={<div className="fleet-server-confirm">
    <p>{t("Revoke {name}?", { name: device.name })}</p>
    <Button className="bp6-popover-dismiss" intent="danger" disabled={!!acting} onClick={() => void act(device, "revoke")}>{t("Revoke")}</Button></div>}>
    <Button variant="minimal" size="small" intent="danger" icon={<AppIcon name="trash" size={14} />} disabled={!!acting} aria-label={`${t("Revoke")} ${device.name}`} title={t("Revoke")} />
  </PopoverNext>;
  return null;
}

/**
 * The recovery key of this computer's person at a server, for an owner's computer: whether there is one, and Make one (or a new
 * one, which the words kept before stop working for, confirmed beside the row).
 */
function ServerRecovery({ server, epoch, api, onMade }: { server: FleetServerView; epoch: string; api: FleetServerApi; onMade: (words: string) => void }) {
  const { t } = useShellLanguage();
  const [working, setWorking] = useState(false);
  // A person with a way to sign in signs in again with it to make a recovery key: the server asked.
  const [confirming, setConfirming] = useState(false);
  const [problem, setProblem] = useState<{ key: MessageKey; detail?: string | null } | null>(null);
  async function make(confirmWith: string | null = null, handle: string | null = null) {
    setWorking(true);
    setProblem(null);
    try {
      const result = await api.createRecoveryKey({ expectedEpoch: epoch, linkId: server.id, confirmWith, handle },
        { timeoutMilliseconds: confirmWith ? 11 * 60_000 : 30_000 });
      if (result.status === "ok" && result.words) { setConfirming(false); onMade(result.words); }
      else if (result.status === "sign_in.confirmation_required") setConfirming(true);
      else if (result.status === "sign_in.first_way_in_expired") setProblem({ key: "Link a way to sign in first: adding a computer or a recovery key needs one to sign in again with." });
      else setProblem({ key: signInProblem(result.status) ?? serverProblem(result.status) ?? "The operation did not complete.", detail: result.message });
    } catch { setProblem({ key: "The server does not answer." }); }
    finally { setWorking(false); }
  }
  const kept = server.recoveryKey === true;
  return <div className="fleet-server-recovery" data-kept={kept} data-setting="fleet_server.recovery">
    <div className="fleet-server-recovery-row">
      <AppIcon name="shield" size={14} />
      <span>{t("Recovery key")}</span>
      <Tag minimal round intent={kept ? "success" : "warning"}>{t(kept ? "Kept" : "None")}</Tag>
      <span className="fleet-server-recovery-spacer" />
      {kept ? <PopoverNext placement="left" content={<div className="fleet-server-confirm">
        <p>{t("Make a new recovery key?")}</p>
        <p className="muted-text">{t("The words kept now stop working.")}</p>
        <Button className="bp6-popover-dismiss" intent="danger" disabled={working} onClick={() => void make()}>{t("Make a new one")}</Button></div>}>
        <Button size="small" variant="minimal" disabled={working} icon={working ? <ActivitySpinner size={12} /> : undefined}>{t("New recovery key…")}</Button>
      </PopoverNext>
        : <Button size="small" intent="primary" disabled={working} icon={working ? <ActivitySpinner size={12} /> : undefined} onClick={() => void make()}>
          {t("Make a recovery key…")}</Button>}
    </div>
    {confirming && <SignInAgain server={server} epoch={epoch} api={api} message="Making a recovery key needs you to sign in again with a way you have."
      run={(method, handle) => make(method, handle)} />}
    {problem && <Callout compact intent="warning" role="alert">{t(problem.key)}{problem.detail && <div className="muted-text">{problem.detail}</div>}</Callout>}
  </div>;
}

/**
 * The words of a recovery key, shown once: Copy, then two of them typed back to show the person kept them. The dialog closes only
 * then, so that the words are not lost by a click outside it.
 */
function RecoveryWordsDialog({ words, onClose }: { words: string; onClose: () => void }) {
  const { t } = useShellLanguage();
  const list = keyWords(words);
  const [positions] = useState(() => recoveryCheckPositions(list.length));
  const [checking, setChecking] = useState(false);
  const [answers, setAnswers] = useState(["", ""]);
  const [copied, setCopied] = useState(false);
  const passes = recoveryCheckPasses(list, positions, answers);
  return <Dialog isOpen className="fleet-recovery-dialog" title={t("Recovery key")} canOutsideClickClose={false} canEscapeKeyClose={false} isCloseButtonShown={false}>
    <DialogBody>
      {!checking ? <>
        <p>{t("Write these words down: they are shown once.")}</p>
        <ol className="fleet-recovery-words" aria-label={t("Recovery key")}>{list.map((word, index) => <li key={`${index}:${word}`}><Tag minimal>{word}</Tag></li>)}</ol>
        <Button size="small" icon={<AppIcon name={copied ? "check" : "copy"} size={14} />} text={t(copied ? "Copied" : "Copy")}
          onClick={() => void navigator.clipboard?.writeText(words).then(() => setCopied(true), () => setCopied(false))} />
      </> : <form className="fleet-server-form fleet-recovery-check" onSubmit={event => { event.preventDefault(); if (passes) onClose(); }}>
        {positions.map((position, index) => <label key={position}><span>{t("Word {n}", { n: position })}</span>
          <InputGroup autoFocus={index === 0} value={answers[index]} spellCheck={false} autoComplete="off"
            intent={answers[index].trim() && !recoveryCheckPasses(list, [position], [answers[index]]) ? "danger" : undefined}
            onChange={event => { const value = event.target.value; setAnswers(current => current.map((answer, at) => at === index ? value : answer)); }} /></label>)}
        <button type="submit" hidden />
      </form>}
    </DialogBody>
    <DialogFooter actions={!checking ? <Button intent="primary" text={t("I wrote them down")} onClick={() => setChecking(true)} /> : <>
      <Button text={t("Back")} onClick={() => { setChecking(false); setAnswers(["", ""]); }} />
      <Button intent="primary" disabled={!passes} text={t("Done")} onClick={onClose} />
    </>} />
  </Dialog>;
}

const signalLabels: Record<TelemetrySignal, MessageKey> = { traces: "Traces", metrics: "Metrics", logs: "Logs" };

/**
 * The telemetry of the fleet, for an owner's computer: off, or what the machines send and where. A computer that may not read it
 * (a member's) shows nothing.
 */
function ServerTelemetry({ server, epoch, api, revision }: { server: FleetServerView; epoch: string; api: FleetServerApi; revision: number }) {
  const { t } = useShellLanguage();
  const [view, setView] = useState<FleetTelemetryView | null>(null);
  const [editing, setEditing] = useState(false);
  const [generation, setGeneration] = useState(0);
  useEffect(() => {
    const abort = new AbortController();
    api.telemetry({ expectedEpoch: epoch, linkId: server.id }, { signal: abort.signal, timeoutMilliseconds: 20_000 }).then(value => {
      if (!abort.signal.aborted) setView(value.status === "ok" ? value.telemetry : null);
    }, () => { if (!abort.signal.aborted) setView(null); });
    return () => abort.abort();
  }, [api, epoch, server.id, revision, generation]);
  if (!view) return null;
  const summary = telemetrySummary(view);
  return <div className="fleet-server-telemetry" data-setting="fleet_server.telemetry">
    <AppIcon name="usage" size={15} />
    <div className="fleet-telemetry-main">
      <strong>{t("Telemetry")}</strong>
      <span className="muted-text fleet-telemetry-summary" title={summary.detail ?? undefined}>{t(summary.key)}{summary.detail ? ` · ${summary.detail}` : ""}</span>
    </div>
    <Button size="small" variant="minimal" onClick={() => setEditing(true)}>{t("Change…")}</Button>
    {editing && <TelemetryDialog server={server} epoch={epoch} api={api} view={view} onClose={changed => { setEditing(false); if (changed) setGeneration(value => value + 1); }} />}
  </div>;
}

/** The form of the telemetry of the fleet: the collector, how the machines reach it, the signals, its headers (masked when held) and the environment. */
function TelemetryDialog({ server, epoch, api, view, onClose }: {
  server: FleetServerView; epoch: string; api: Pick<FleetServerApi, "setTelemetry">; view: FleetTelemetryView; onClose: (changed: boolean) => void;
}) {
  const { t } = useShellLanguage();
  const [draft, setDraft] = useState<TelemetryDraft>(() => telemetryDraft(view));
  const [working, setWorking] = useState(false);
  const [problem, setProblem] = useState<{ key: MessageKey; detail?: string | null } | null>(null);
  const invalid = telemetryProblem(draft);
  const update = (change: Partial<TelemetryDraft>) => setDraft(value => ({ ...value, ...change }));
  const updateHeader = (index: number, change: Partial<TelemetryDraft["headers"][number]>) =>
    setDraft(value => ({ ...value, headers: value.headers.map((header, at) => at === index ? { ...header, ...change } : header) }));
  async function save() {
    if (invalid) return;
    setWorking(true);
    setProblem(null);
    try {
      const result = await api.setTelemetry({ expectedEpoch: epoch, linkId: server.id, enabled: draft.enabled, endpoint: serverAddressOf(draft.endpoint) || null,
        protocol: draft.protocol, route: draft.route, signals: [...draft.signals], headers: telemetryHeaderEdits(draft), environment: draft.environment.trim() || null },
        { timeoutMilliseconds: 60_000 });
      if (result.status === "ok") { onClose(true); return; }
      setProblem({ key: serverProblem(result.status) ?? "The operation did not complete.", detail: result.message });
    } catch {
      setProblem({ key: "The server does not answer." });
    } finally { setWorking(false); }
  }
  return <Dialog isOpen className="fleet-telemetry-dialog" title={t("Telemetry of the fleet")} canOutsideClickClose={false} onClose={() => { if (!working) onClose(false); }}>
    <DialogBody>
      <form className="fleet-server-form" onSubmit={event => { event.preventDefault(); void save(); }}>
        <Switch checked={draft.enabled} disabled={working} label={t("Send to a collector")} onChange={event => update({ enabled: event.currentTarget.checked })} />
        <label><span>{t("Collector")}</span>
          <InputGroup value={draft.endpoint} disabled={working} placeholder="https://otlp.example:4318" spellCheck={false}
            intent={draft.endpoint.trim() && !serverAddressOf(draft.endpoint) ? "danger" : undefined} onChange={event => update({ endpoint: event.target.value })} /></label>
        <div className="fleet-telemetry-choices">
          <label><span>{t("Protocol")}</span>
            <HTMLSelect value={draft.protocol} disabled={working} options={[{ value: "http/protobuf", label: "OTLP/HTTP" }, { value: "grpc", label: "OTLP/gRPC" }]}
              onChange={event => update({ protocol: event.currentTarget.value === "grpc" ? "grpc" : "http/protobuf" })} /></label>
          <label><span>{t("Route")}</span>
            <HTMLSelect value={draft.route} disabled={working} options={[{ value: "direct", label: t("Each machine sends to the collector") },
              { value: "server", label: t("Machines send through this server") }]}
              onChange={event => update({ route: event.currentTarget.value === "server" ? "server" : "direct" })} /></label>
        </div>
        <div className="fleet-telemetry-signals" role="group" aria-label={t("Signals")}><span>{t("Signals")}</span>
          {telemetrySignals.map(signal => <Checkbox key={signal} inline disabled={working} label={t(signalLabels[signal])} checked={draft.signals.includes(signal)}
            onChange={event => update({ signals: telemetrySignals.filter(item => item === signal ? event.currentTarget.checked : draft.signals.includes(item)) })} />)}
        </div>
        <div className="fleet-telemetry-headers" role="group" aria-label={t("Headers")}><span>{t("Headers")}</span>
          {draft.headers.map((header, index) => <div className="fleet-telemetry-header" key={index}>
            <InputGroup aria-label={t("Name")} placeholder={t("Name")} value={header.name} disabled={working} spellCheck={false}
              onChange={event => updateHeader(index, { name: event.target.value })} />
            <InputGroup aria-label={t("Value")} type="password" autoComplete="off" placeholder={header.masked ?? t("Value")} value={header.value} disabled={working}
              onChange={event => updateHeader(index, { value: event.target.value })} />
            <Button variant="minimal" icon={<AppIcon name="trash" size={14} />} aria-label={t("Remove")} title={t("Remove")} disabled={working}
              onClick={() => update({ headers: draft.headers.filter((_, at) => at !== index) })} />
          </div>)}
          <Button size="small" variant="minimal" icon={<AppIcon name="plus" size={14} />} disabled={working || draft.headers.length >= 16}
            onClick={() => update({ headers: [...draft.headers, { name: "", value: "", masked: null }] })}>{t("Add a header")}</Button>
        </div>
        <label><span>{t("Environment")}</span>
          <InputGroup value={draft.environment} disabled={working} placeholder="production" spellCheck={false} onChange={event => update({ environment: event.target.value })} /></label>
        <button type="submit" hidden />
      </form>
      {(problem ?? (invalid ? { key: invalid } : null)) && <Callout compact intent="warning" role="alert">{t((problem ?? { key: invalid! }).key)}
        {problem?.detail && <div className="muted-text">{problem.detail}</div>}</Callout>}
    </DialogBody>
    <DialogFooter actions={<>
      <Button disabled={working} text={t("Cancel")} onClick={() => onClose(false)} />
      <Button intent="primary" disabled={!!invalid || working} icon={working ? <ActivitySpinner size={14} /> : undefined} text={t("Save")} onClick={() => void save()} />
    </>} />
  </Dialog>;
}

/**
 * The updates of the fleet, for an owner's computer: the version of the server and of each machine, the policy, Update the fleet…
 * and the last campaign with each machine's state. Nodes update first, then the server; the host says when it moves on.
 */
function ServerUpdates({ server, epoch, api, revision }: { server: FleetServerView; epoch: string; api: FleetServerApi; revision: number }) {
  const { t } = useShellLanguage();
  const [view, setView] = useState<FleetUpdatesView | null>(null);
  const [dialog, setDialog] = useState<"update" | "policy" | null>(null);
  const [generation, setGeneration] = useState(0);
  const [cancelling, setCancelling] = useState(false);
  const [problem, setProblem] = useState<{ key: MessageKey; detail?: string | null } | null>(null);
  useEffect(() => {
    const abort = new AbortController();
    api.updates({ expectedEpoch: epoch, linkId: server.id }, { signal: abort.signal, timeoutMilliseconds: 20_000 }).then(value => {
      if (!abort.signal.aborted) setView(value.status === "ok" ? value.updates : null);
    }, () => { if (!abort.signal.aborted) setView(null); });
    return () => abort.abort();
  }, [api, epoch, server.id, revision, generation]);
  if (!view) return null;
  const campaign = view.campaigns[0] ?? null;
  const policy = policySummary(view.policy);
  async function cancel(target: FleetUpdateCampaignView) {
    setCancelling(true);
    setProblem(null);
    try {
      const result = await api.cancelUpdate({ expectedEpoch: epoch, linkId: server.id, campaignId: target.id }, { timeoutMilliseconds: 30_000 });
      if (result.status !== "ok") setProblem({ key: updateProblem(result.status) ?? "The operation did not complete.", detail: result.message });
      setGeneration(value => value + 1);
    } catch {
      setProblem({ key: "The server does not answer." });
    } finally { setCancelling(false); }
  }
  return <div className="fleet-server-updates" data-setting="fleet_server.updates">
    <div className="fleet-updates-head">
      <AppIcon name="download" size={15} />
      <div className="fleet-telemetry-main">
        <strong>{t("Updates")}</strong>
        <span className="muted-text fleet-updates-summary">{t("Server {version}", { version: view.serverVersion })}
          {view.serverPending ? ` → ${view.serverPending}` : ""} · {t(policy.key)}{policy.detail ? ` · ${policy.detail}` : ""}</span>
      </div>
      <Button size="small" variant="minimal" onClick={() => setDialog("policy")}>{t("Policy…")}</Button>
      <Button size="small" icon={<AppIcon name="download" size={14} />} disabled={!!campaign && canCancelCampaign(campaign)} onClick={() => setDialog("update")}>
        {t("Update the fleet…")}</Button>
    </div>
    {campaign && <CampaignProgress campaign={campaign} cancelling={cancelling} onCancel={() => void cancel(campaign)} />}
    {problem && <Callout compact intent="warning" role="alert">{t(problem.key)}{problem.detail && <div className="muted-text">{problem.detail}</div>}</Callout>}
    {dialog === "update" && <UpdateDialog server={server} epoch={epoch} api={api} view={view}
      onClose={changed => { setDialog(null); if (changed) setGeneration(value => value + 1); }} />}
    {dialog === "policy" && <PolicyDialog server={server} epoch={epoch} api={api} view={view}
      onClose={changed => { setDialog(null); if (changed) setGeneration(value => value + 1); }} />}
  </div>;
}

/** The last campaign: its version, its state, when it starts, and each machine with its state; Cancel before the server's step. */
function CampaignProgress({ campaign, cancelling, onCancel }: { campaign: FleetUpdateCampaignView; cancelling: boolean; onCancel: () => void }) {
  const { t } = useShellLanguage();
  const progress = campaignProgress(campaign);
  const start = campaign.notBefore ? new Date(campaign.notBefore) : null;
  return <div className="fleet-campaign" data-state={campaign.state}>
    <div className="fleet-campaign-head">
      <span>{t("CodeAlta {version}", { version: campaign.targetVersion })}</span>
      <Tag minimal round intent={campaignStateIntent(campaign.state)}>{t(campaignStateLabel(campaign.state))}</Tag>
      <span className="muted-text">{t("{updated} of {total} machines", { updated: String(progress.updated), total: String(progress.total) })}</span>
      {start && campaign.state === "scheduled" && <span className="muted-text fleet-campaign-start">
        {t("At {time}", { time: start.toLocaleString() })}{campaign.timeZone ? ` (${campaign.timeZone})` : ""}</span>}
      {canCancelCampaign(campaign) && <Button size="small" variant="minimal" intent="danger" disabled={cancelling} onClick={onCancel}>{t("Cancel")}</Button>}
    </div>
    <ul className="fleet-campaign-machines">
      <li key="server"><span>{t("This server")}</span><Tag minimal intent={machineStateIntent(campaign.serverState)}>{t(machineStateLabel(campaign.serverState))}</Tag>
        {campaign.serverMessage && <span className="muted-text" title={campaign.serverMessage}>{campaign.serverMessage}</span>}</li>
      {campaign.machines.map(machine => <li key={machine.id} data-machine={machine.id}>
        <span>{machine.name}</span>
        <Tag minimal intent={machineStateIntent(machine.state)}>{t(machineStateLabel(machine.state))}</Tag>
        {!machine.online && machine.state !== "updated" && <span className="muted-text">{t("Offline")}</span>}
        {machine.running && <span className="muted-text">{machine.running}</span>}
        {machine.message && <span className="muted-text fleet-campaign-message" title={machine.message}>{machine.message}</span>}
      </li>)}
    </ul>
  </div>;
}

/** Update the fleet: a version (the latest by default), its feed, now or at a time of this computer, and the machines (all by default). */
function UpdateDialog({ server, epoch, api, view, onClose }: {
  server: FleetServerView; epoch: string; api: Pick<FleetServerApi, "startUpdate">; view: FleetUpdatesView; onClose: (changed: boolean) => void;
}) {
  const { t } = useShellLanguage();
  const [draft, setDraft] = useState<UpdateDraft>(() => ({ ...emptyUpdateDraft, feed: view.policy.feed ?? "" }));
  const [working, setWorking] = useState(false);
  const [problem, setProblem] = useState<{ key: MessageKey; detail?: string | null } | null>(null);
  const invalid = updateDraftProblem(draft);
  const update = (change: Partial<UpdateDraft>) => setDraft(value => ({ ...value, ...change }));
  const zone = localTimeZone();
  const chosen = (id: string) => draft.machines === null || draft.machines.includes(id);
  async function start() {
    if (invalid) return;
    setWorking(true);
    setProblem(null);
    try {
      const result = await api.startUpdate({ expectedEpoch: epoch, linkId: server.id, version: draft.version.trim() || null, feed: draft.feed.trim() || null,
        notBefore: updateStart(draft), timeZone: draft.when === "at" ? zone : null, machines: draft.machines ? [...draft.machines] : null, rollback: false },
        { timeoutMilliseconds: 180_000 });
      if (result.status === "ok") { onClose(true); return; }
      setProblem({ key: updateProblem(result.status) ?? "The operation did not complete.", detail: result.message });
    } catch {
      setProblem({ key: "The server does not answer." });
    } finally { setWorking(false); }
  }
  return <Dialog isOpen className="fleet-update-dialog" title={t("Update the fleet")} canOutsideClickClose={false} onClose={() => { if (!working) onClose(false); }}>
    <DialogBody>
      <p className="muted-text">{t("The machines update first, a few at a time, then the server. This computer signs what they install.")}</p>
      <form className="fleet-server-form" onSubmit={event => { event.preventDefault(); void start(); }}>
        <label><span>{t("Version")}</span>
          <InputGroup value={draft.version} disabled={working} placeholder={t("The latest")} spellCheck={false} onChange={event => update({ version: event.target.value })} /></label>
        <label><span>{t("Feed")}</span>
          <InputGroup value={draft.feed} disabled={working} placeholder="nuget.org" spellCheck={false} onChange={event => update({ feed: event.target.value })} /></label>
        <div className="fleet-telemetry-choices">
          <label><span>{t("When")}</span>
            <HTMLSelect value={draft.when} disabled={working} options={[{ value: "now", label: t("Now") }, { value: "at", label: t("At a time") }]}
              onChange={event => update({ when: event.currentTarget.value === "at" ? "at" : "now" })} /></label>
          {draft.when === "at" && <label><span>{t("Time ({zone})", { zone })}</span>
            <input className="bp6-input" type="datetime-local" value={draft.at} disabled={working} onChange={event => update({ at: event.target.value })} /></label>}
        </div>
        <div className="fleet-update-machines" role="group" aria-label={t("Machines")}><span>{t("Machines")}</span>
          {view.machines.map(machine => <Checkbox key={machine.id} disabled={working} checked={chosen(machine.id)}
            labelElement={<span>{machine.name} <span className="muted-text">{machine.version ?? "?"}{machine.online ? "" : ` · ${t("Offline")}`}</span></span>}
            onChange={event => {
              const next = view.machines.filter(item => item.id === machine.id ? event.currentTarget.checked : chosen(item.id)).map(item => item.id);
              update({ machines: next.length === view.machines.length ? null : next });
            }} />)}
          {view.machines.length === 0 && <span className="muted-text">{t("No machine yet: the server updates itself.")}</span>}
        </div>
        <button type="submit" hidden />
      </form>
      {(problem ?? (invalid ? { key: invalid } : null)) && <Callout compact intent="warning" role="alert">{t((problem ?? { key: invalid! }).key)}
        {problem?.detail && <div className="muted-text">{problem.detail}</div>}</Callout>}
    </DialogBody>
    <DialogFooter actions={<>
      <Button disabled={working} text={t("Cancel")} onClick={() => onClose(false)} />
      <Button intent="primary" disabled={!!invalid || working} icon={working ? <ActivitySpinner size={14} /> : undefined} text={t("Update")} onClick={() => void start()} />
    </>} />
  </Dialog>;
}

/** The update policy of the fleet: manual (campaigns only), pinned to a version, or automatic at a daily maintenance window. */
function PolicyDialog({ server, epoch, api, view, onClose }: {
  server: FleetServerView; epoch: string; api: Pick<FleetServerApi, "setUpdatePolicy">; view: FleetUpdatesView; onClose: (changed: boolean) => void;
}) {
  const { t } = useShellLanguage();
  const [draft, setDraft] = useState<PolicyDraft>(() => policyDraft(view.policy));
  const [working, setWorking] = useState(false);
  const [problem, setProblem] = useState<{ key: MessageKey; detail?: string | null } | null>(null);
  const invalid = policyDraftProblem(draft);
  const update = (change: Partial<PolicyDraft>) => setDraft(value => ({ ...value, ...change }));
  async function save() {
    if (invalid) return;
    setWorking(true);
    setProblem(null);
    try {
      const result = await api.setUpdatePolicy({ expectedEpoch: epoch, linkId: server.id, mode: draft.mode, pinnedVersion: draft.pinnedVersion.trim() || null,
        feed: draft.feed.trim() || null, window: draft.window || null, timeZone: draft.timeZone || null }, { timeoutMilliseconds: 60_000 });
      if (result.status === "ok") { onClose(true); return; }
      setProblem({ key: updateProblem(result.status) ?? "The operation did not complete.", detail: result.message });
    } catch {
      setProblem({ key: "The server does not answer." });
    } finally { setWorking(false); }
  }
  return <Dialog isOpen className="fleet-policy-dialog" title={t("Update policy")} canOutsideClickClose={false} onClose={() => { if (!working) onClose(false); }}>
    <DialogBody>
      <form className="fleet-server-form" onSubmit={event => { event.preventDefault(); void save(); }}>
        <label><span>{t("Policy")}</span>
          <HTMLSelect value={draft.mode} disabled={working} options={[{ value: "manual", label: t("Manual: when I update the fleet") },
            { value: "pinned", label: t("Pinned: stay on one version") }, { value: "automatic", label: t("Automatic: the latest stable version") }]}
            onChange={event => update({ mode: event.currentTarget.value === "pinned" ? "pinned" : event.currentTarget.value === "automatic" ? "automatic" : "manual" })} /></label>
        {draft.mode === "pinned" && <label><span>{t("Version")}</span>
          <InputGroup value={draft.pinnedVersion} disabled={working} placeholder={view.serverVersion} spellCheck={false}
            onChange={event => update({ pinnedVersion: event.target.value })} /></label>}
        {draft.mode === "automatic" && <>
          <label><span>{t("Feed")}</span>
            <InputGroup value={draft.feed} disabled={working} placeholder="nuget.org" spellCheck={false} onChange={event => update({ feed: event.target.value })} /></label>
          <label><span>{t("Maintenance window ({zone})", { zone: draft.timeZone })}</span>
            <input className="bp6-input" type="time" value={draft.window} disabled={working} onChange={event => update({ window: event.target.value })} /></label>
          <p className="muted-text">{t("The server reads the feed each day and updates the fleet at this time. Machines check the feed's hash of what they install.")}</p>
        </>}
        <button type="submit" hidden />
      </form>
      {(problem ?? (invalid ? { key: invalid } : null)) && <Callout compact intent="warning" role="alert">{t((problem ?? { key: invalid! }).key)}
        {problem?.detail && <div className="muted-text">{problem.detail}</div>}</Callout>}
    </DialogBody>
    <DialogFooter actions={<>
      <Button disabled={working} text={t("Cancel")} onClick={() => onClose(false)} />
      <Button intent="primary" disabled={!!invalid || working} icon={working ? <ActivitySpinner size={14} /> : undefined} text={t("Save")} onClick={() => void save()} />
    </>} />
  </Dialog>;
}

/**
 * An enrollment code, made when asked and shown once: for another computer of the person, the code alone beside the address of
 * the server, each with Copy (that computer joins from Settings > Fleet > Server, Connect to my server…); for a machine, the
 * command its node runs.
 */
function TokenDialog({ server, epoch, api, kind, onClose }: { server: FleetServerView; epoch: string; api: FleetServerApi; kind: "computer" | "machine"; onClose: () => void }) {
  const { t } = useShellLanguage();
  const [made, setMade] = useState<{ token: string; expiresAt: string | null } | null>(null);
  const [problem, setProblem] = useState<{ key: MessageKey; detail?: string | null } | null>(null);
  const [copied, setCopied] = useState<string | null>(null);
  useEffect(() => {
    const abort = new AbortController();
    api.createToken({ expectedEpoch: epoch, linkId: server.id, hours: 1, label: null }, { signal: abort.signal, timeoutMilliseconds: 30_000 }).then(value => {
      if (abort.signal.aborted) return;
      if (value.status === "ok" && value.token) setMade({ token: value.token, expiresAt: value.expiresAt });
      else setProblem({ key: serverProblem(value.status) ?? "The operation did not complete.", detail: value.message });
    }, () => { if (!abort.signal.aborted) setProblem({ key: "The server does not answer." }); });
    return () => abort.abort();
  }, [api, epoch, server.id]);
  const command = made ? joinCommand(server.shareUrl ?? server.url, made.token) : "";
  // A field to copy from: the text, selected on focus, and Copy beside it.
  const copyable = (label: MessageKey, value: string, className?: string) => <label className={className ? `fleet-token-field ${className}` : "fleet-token-field"}>
    <span>{t(label)}</span>
    <InputGroup readOnly fill value={value} aria-label={t(label)} onFocus={event => event.currentTarget.select()}
      rightElement={<Button variant="minimal" icon={<AppIcon name={copied === value ? "check" : "copy"} size={14} />} aria-label={`${t("Copy")} ${t(label)}`} title={t("Copy")}
        onClick={() => void navigator.clipboard?.writeText(value).then(() => setCopied(value), () => setCopied(null))} />} />
  </label>;
  return <Dialog isOpen className={`fleet-token-dialog fleet-token-${kind}`} title={t(kind === "computer" ? "Invite a computer" : "Add a machine")} onClose={onClose}>
    <DialogBody>
      {!made && !problem && <ActivitySpinner size={16} />}
      {made && kind === "computer" && <>
        <p>{t("On your other computer, in Settings > Fleet > Server, choose Connect to my server…, then give this address and this code. You approve it here when it shows the same words.")}</p>
        {copyable("Address", server.url)}
        {copyable("Enrollment code", made.token, "fleet-token-code")}
        <p className="muted-text">{t("The code works once, for an hour, and is not shown again.")}</p>
      </>}
      {made && kind === "machine" && <>
        <p>{t("Run this on the machine; it then waits for your approval here:")}</p>
        {copyable("Command", command)}
        <p className="muted-text">{t("The code works once, for an hour, and is not shown again.")}</p>
      </>}
      {problem && <Callout compact intent="warning" role="alert">{t(problem.key)}{problem.detail && <div className="muted-text">{problem.detail}</div>}</Callout>}
    </DialogBody>
    <DialogFooter actions={<Button intent="primary" text={t("Done")} onClick={onClose} />} />
  </Dialog>;
}

/** What a word of a recovery key that is no word of such keys says: its position only. */
export const recoveryWordProblem: MessageKey = "Word {n} is not a word of a recovery key: check how it is written.";

/** What the server dialog does: create a server that runs already, join one with an enrollment code, or recover with the recovery key. */
type ServerDialogKind = "create" | "join" | "recover";

/**
 * Create my server (address, setup code, the owner's name), Join a server (address, enrollment code), or Recover with the
 * recovery key (address, its 32 words): this computer becomes one of the person's, with their keys, when every other is lost.
 */
function ServerDialog({ kind, epoch, api, personName = null, initialUrl = null, onClose }: {
  kind: ServerDialogKind; epoch: string; api: Pick<FleetServerApi, "create" | "join" | "recover">; personName?: string | null;
  /** The address the form starts with, when the person gave it already. */
  initialUrl?: string | null; onClose: (linked: boolean, recoveryWords?: string | null) => void;
}) {
  const { t } = useShellLanguage();
  const [url, setUrl] = useState(initialUrl ?? (kind === "create" ? localServerAddress : ""));
  const [code, setCode] = useState("");
  // The full name of the person signed in to this computer, as the system knows it: the owner's name until changed.
  const [owner, setOwner] = useState(kind === "create" ? personName ?? "" : "");
  const [organization, setOrganization] = useState("");
  const [working, setWorking] = useState(false);
  const [problem, setProblem] = useState<{ key: MessageKey; detail?: string | null; values?: Record<string, string> } | null>(null);
  const address = serverAddressOf(url);
  const typedWords = keyWords(code).length;
  const ready = !!address && !!code.trim() && (kind === "join" || kind === "create" && !!owner.trim() || kind === "recover" && typedWords === recoveryWordCount);
  async function submit() {
    if (!ready) return;
    setWorking(true);
    setProblem(null);
    try {
      const result = kind === "create"
        ? await api.create({ expectedEpoch: epoch, url: address, code: code.trim(), ownerName: owner.trim(), organizationName: organization.trim() || null }, { timeoutMilliseconds: 60_000 })
        : kind === "recover" ? await api.recover({ expectedEpoch: epoch, url: address, words: keyWords(code).join(" ") }, { timeoutMilliseconds: 60_000 })
        : await api.join({ expectedEpoch: epoch, url: address, token: code.trim() }, { timeoutMilliseconds: 60_000 });
      // A word of the recovery key that is no word of such keys is said by its position, never with the words.
      if (result.status === "recovery.unknown_word") { setProblem({ key: recoveryWordProblem, values: { n: result.message ?? "?" } }); return; }
      const failed = serverProblem(result.status);
      // A new server comes with the owner's recovery key, whose words the page shows next, once.
      if (!failed) { onClose(true, result.recoveryWords); return; }
      setProblem({ key: failed, detail: result.message });
    } catch {
      setProblem({ key: "The server does not answer." });
    } finally { setWorking(false); }
  }
  return <Dialog isOpen className="fleet-server-dialog" data-kind={kind}
    title={t(kind === "create" ? "Create my server" : kind === "recover" ? "Recover with the recovery key" : "Join a server")} canOutsideClickClose={false}
    onClose={() => { if (!working) onClose(false); }}>
    <DialogBody>
      {kind === "recover" && <p className="muted-text">{t("When every computer that held your keys is lost, the 32 words of your recovery key make this computer one of yours again, with your keys.")}</p>}
      <form className="fleet-server-form" onSubmit={event => { event.preventDefault(); void submit(); }}>
        <label><span>{t("Address")}</span>
          <InputGroup autoFocus={kind !== "create"} value={url} disabled={working} placeholder="https://fleet.example" spellCheck={false}
            intent={url.trim() && !address ? "danger" : undefined} onChange={event => setUrl(event.target.value)} /></label>
        {kind === "recover" ? <label><span>{t("Recovery key")}</span>
          <TextArea fill value={code} disabled={working} rows={4} spellCheck={false} autoComplete="off" aria-label={t("Recovery key")}
            intent={typedWords > recoveryWordCount ? "danger" : undefined} onChange={event => setCode(event.target.value)} />
          <small className="muted-text">{t("{count} of {total} words", { count: typedWords, total: recoveryWordCount })}</small></label>
        : <label><span>{t(kind === "create" ? "Setup code" : "Enrollment code")}</span>
          <InputGroup autoFocus={kind === "create"} value={code} disabled={working} spellCheck={false} autoComplete="off" onChange={event => setCode(event.target.value)} />
          <small className="muted-text">{t(kind === "create" ? "altaserver setup-code prints it on the computer the server runs on."
            : "An owner of the server makes it; this computer then waits for their approval.")}</small></label>}
        {kind === "create" && <>
          <label><span>{t("Your name")}</span>
            <InputGroup value={owner} disabled={working} onChange={event => setOwner(event.target.value)} /></label>
          <label><span>{t("Organization")}</span>
            <InputGroup value={organization} disabled={working} placeholder={owner.trim() || undefined} onChange={event => setOrganization(event.target.value)} /></label>
        </>}
        <button type="submit" hidden />
      </form>
      {problem && <Callout compact intent="warning" role="alert">{t(problem.key, problem.values)}{problem.detail && <div className="muted-text">{problem.detail}</div>}</Callout>}
    </DialogBody>
    <DialogFooter actions={<>
      <Button disabled={working} text={t("Cancel")} onClick={() => onClose(false)} />
      <Button intent="primary" disabled={!ready || working} icon={working ? <ActivitySpinner size={14} /> : undefined}
        text={t(kind === "create" ? "Create" : kind === "recover" ? "Recover" : "Join")} onClick={() => void submit()} />
    </>} />
  </Dialog>;
}
