import { useEffect, useId, useRef, useState, type Dispatch, type KeyboardEvent, type ReactNode, type SetStateAction } from "react";
import { AnchorButton, Button, Callout, Checkbox, ControlGroup, FormGroup, HTMLSelect, InputGroup, Section, SectionCard, SegmentedControl, Switch, Tag, type Intent } from "@blueprintjs/core";
import type { plugins, PluginsEntry, PluginsGitCandidate, PluginsGitChange, PluginsGitInfo, PluginsGitRequest, PluginsGitResponse, PluginsGitReview, PluginsGitSelection, PluginsListResponse, PluginsVerification } from "#neoastra";
import { ActivitySpinner } from "../ActivitySpinner";
import { AppIcon, type IconName } from "../AppIcon";
import type { MessageKey } from "../localization";
import { useShellLanguage } from "../shellLanguage";
import type { SettingsScope } from "../settingsEditing";
import { pluginGitCounts, pluginSourceLink, type GitFilter, type PluginFacts, type PluginFilters } from "./pluginView";

const checkLabels: Record<string, MessageKey> = {
  Current: "Current", Available: "Update available", Pinned: "Plugin revision pinned", UnchangedPath: "No package changes",
  ReviewRequired: "Review revision", ApprovalRequired: "Approval required", Modified: "Modified", UpdateConfigured: "Approval required",
  Invalid: "Source conflict", Missing: "Approval required", MissingRef: "Plugin check failed", Incomplete: "Plugin check failed",
  MissingPath: "Plugin check failed", InvalidPackage: "Plugin check failed", Running: "Running", Disabled: "Disabled", NotStarted: "Not started",
  Removed: "Removed.", Forgotten: "Completed", RunningWithDiagnostics: "Running", Unsupported: "Not supported in the desktop application",
  BuildFailed: "Plugin build failed", StartFailed: "The plugin was built and did not start.",
};
const reasons: Record<string, MessageKey> = {
  MovedTag: "Tag moved", DefaultChanged: "Default branch changed", NonFastForward: "Not a fast-forward", Unknown: "History unavailable",
  MissingTag: "Git reference not found", MissingRef: "Git reference not found", RevisionUnavailable: "Git reference not found",
  MissingPath: "Plugin folder not found", InvalidPackage: "Invalid plugin folder", UnsafeDirective: "Invalid plugin folder", UnsafePath: "Invalid plugin folder",
  Authentication: "Git authentication failed", HostKey: "Git connection refused", Certificate: "Git connection refused", Redirect: "Git connection refused",
  Rewrite: "Git connection refused", Offline: "Offline", Timeout: "Git request timed out", Limit: "Git limit exceeded", GitUnavailable: "Unavailable",
  InvalidState: "Failed", Storage: "Failed", AccessDenied: "File access denied", TargetChanged: "Plugin selection changed. Refresh and review again.",
};
const actions: Record<string, MessageKey> = { check: "Check updates", upgrade: "Upgrade", approve: "Review & install", forget: "Forget approval", remove: "Remove source" };
const filters: Record<GitFilter, MessageKey> = { external: "External", updates: "Updates", pending: "Needs approval" };
const failures: Record<string, MessageKey> = { unavailable: "System verification unavailable.", stale: "Plugin selection changed. Refresh and review again.",
  stale_epoch: "Plugin selection changed. Refresh and review again.", exists: "A plugin with this id already exists.", busy: "Plugin review already open.",
  invalid: "Invalid", binary: "This file is binary or too large to display." };
const selectorIcons: Record<string, IconName> = { branch: "branch", tag: "tag", commit: "goto" };

/** Formats a failed or refused Git plugin response, preserving the OS verifier reason when system verification is unavailable. */
export function formatGitFailure(status: string, reason: string | null | undefined, t: ReturnType<typeof useShellLanguage>["t"]): string {
  if (status === "unavailable") {
    const base = t(failures.unavailable);
    return reason ? `${base} ${reason}` : base;
  }
  if (reason) return t(reasons[reason] ?? "Git operation failed");
  return t(failures[status] ?? "Failed");
}

export type GitControls = {
  selected: readonly string[];
  eligible: readonly string[];
  choose: (key: string) => void;
  run: (operation: string, entries: PluginsEntry[]) => void;
};

export function upgradeCandidate(entry: PluginsEntry, now = Date.now()) {
  const git = entry.git;
  const age = now - Date.parse(git?.checkedAt ?? "");
  return !!git && git.actions.includes("upgrade") && git.admission === "Verified" && git.update === "Available" && !git.reason
    && !!git.latest && !!git.installed && git.latest !== git.installed && entry.scope !== "Inherited" && (!git.commit || !!git.selector)
    && age >= 0 && age <= 86_400_000;
}

const selection = (entry: PluginsEntry): PluginsGitSelection => ({ id: entry.id, key: entry.git!.key, path: null, target: entry.git!.latest });
const copyText = (text: string) => void navigator.clipboard?.writeText(text).catch(() => { /* The text stays shown: it can be selected. */ });

/** What a card says of its external plugin: its state and when it was checked, where it comes from, then what can be done with it. */
export function GitPluginCard({ entry, git, controls, disabled }: { entry: PluginsEntry; git: PluginsGitInfo; controls?: GitControls; disabled: boolean }) {
  const { t, locale } = useShellLanguage();
  const [later, setLater] = useState(false);
  const commit = git.installed ?? git.commit;
  const url = pluginSourceLink(git.repo, git.path, commit);
  const repo = git.repo?.replace(/^(?:https?:\/\/|ssh:\/\/)?(?:git@)?/u, "").replace(/\.git$/u, "");
  const minutes = git.checkedAt ? Math.floor((Date.now() - Date.parse(git.checkedAt)) / 60000) : NaN;
  const age = Number.isFinite(minutes) ? new Intl.RelativeTimeFormat(locale, { numeric: "auto" }).format(
    -Math.floor(minutes / (minutes < 60 ? 1 : minutes < 1440 ? 60 : 1440)), minutes < 60 ? "minute" : minutes < 1440 ? "hour" : "day") : null;
  const state: MessageKey | null = git.admission === "Modified" ? "Modified" : git.admission === "Invalid" ? "Source conflict"
    : git.admission === "DamagedState" ? "Failed" : git.admission !== "Verified" ? "Approval required" : !entry.enabled ? "Disabled"
    : entry.runtime === "previous" || entry.runtime === "running" && !!entry.errors?.length ? "Running previous version"
    : entry.runtime === "failed" ? "Failed" : entry.runtime === "unsupported" ? "Not supported in the desktop application"
    : entry.runtime === "stopped" ? "Not started" : null;
  const update = git.admission === "Verified" && (git.update !== "Current" || minutes >= 0 && minutes < 1440) ? checkLabels[git.update] : null;
  const run = (operation: string) => controls?.run(operation, [entry]);
  const can = (action: string) => git.actions.includes(action);
  const blocked = disabled || !controls;
  const approve = can("approve") && !later, upgrade = can("upgrade") && upgradeCandidate(entry);
  const tool = (action: string, icon: IconName, intent: Intent = "none") => can(action) && <Button variant="minimal" size="small" intent={intent}
    icon={<AppIcon name={icon} size={15} />} aria-label={t(actions[action])} title={t(actions[action])} disabled={blocked} onClick={() => run(action)} />;
  return <div className="plugin-git">
    <div className="plugin-git-status">
      {can("check") && <Checkbox className="plugin-git-select" aria-label={t("Select {name}", { name: `${entry.id} · ${git.owner}` })} disabled={disabled || !controls?.eligible.includes(git.key)}
        checked={!!controls?.selected.includes(git.key)} onChange={() => controls?.choose(git.key)} />}
      {state && <Tag minimal round intent={state === "Disabled" ? "none" : state === "Failed" ? "danger" : "warning"}>{t(state)}</Tag>}
      {update && update !== state && <Tag minimal round intent={git.update === "Available" ? "primary" : "none"}>{t(update)}</Tag>}
      {(age || can("check")) && <span className="plugin-git-checked">
        {age && <small title={git.checkedAt!}>{t("Checked {age}", { age })}</small>}
        {tool("check", "refresh")}
      </span>}
    </div>
    <details className="plugin-git-details">
      <summary><AppIcon name="chevronRight" size={13} className="plugin-git-chevron" /><span>{[repo, git.path, git.selector, commit?.slice(0, 7)].filter(Boolean).join(" · ") || entry.id}</span></summary>
      <dl className="plugin-git-facts">
        <div><dt>{t("Configuration file")}</dt><dd><code>{git.owner}</code></dd></div>
        {commit && <div><dt>{t("Commit SHA")}
          <Button variant="minimal" size="small" icon={<AppIcon name="copy" size={13} />} aria-label={`${t("Copy")}: ${commit}`} title={t("Copy")} onClick={() => copyText(commit)} /></dt>
          <dd><code>{commit}</code></dd></div>}
        {git.latest && git.latest !== commit && <div><dt>{t("Latest")}</dt><dd>{git.latestTag && <span>{git.latestTag}</span>}<code>{git.latest}</code></dd></div>}
      </dl>
    </details>
    {git.reason && <small className="plugin-failure">{t(reasons[git.reason] ?? "Git operation failed")}</small>}
    {(approve || upgrade || later || url || can("source") || can("forget") || can("remove")) && <div className="plugin-git-actions">
      {approve && <Button size="small" variant="outlined" intent="primary" icon={<AppIcon name="shieldCheck" size={14} />} disabled={blocked} onClick={() => run("approve")}>{t(actions.approve)}</Button>}
      {upgrade && <Button size="small" variant="outlined" intent="primary" icon={<AppIcon name="arrowUp" size={14} />} disabled={blocked} onClick={() => run("upgrade")}>{t(actions.upgrade)}</Button>}
      {approve && <Button variant="minimal" size="small" onClick={() => setLater(true)}>{t("Not now")}</Button>}
      {later && <Button variant="minimal" size="small" onClick={() => setLater(false)}>{t("Review")}</Button>}
      <span className="plugin-git-tools">
        {url ? <AnchorButton variant="minimal" size="small" href={url} target="_blank" rel="noopener noreferrer"
            icon={<AppIcon name="openExternal" size={15} />} aria-label={t("View source")} title={t("View source")} />
          : can("source") && <Button variant="minimal" size="small" icon={<AppIcon name="fileCode" size={15} />} aria-label={t("View source")} title={t("View source")}
            disabled={disabled} onClick={() => run("source")} />}
        {tool("forget", "shieldOff")}
        {tool("remove", "trash", "danger")}
      </span>
    </div>}
  </div>;
}

type GitInput = Partial<PluginsGitRequest> & Pick<PluginsGitRequest, "operation">;
type Run = (input: GitInput) => Promise<PluginsGitResponse | null>;
type Folder = PluginsGitCandidate & { selected: boolean };

/** The head of a panel: where its changes are stored under its title, and the button that closes it. */
function panelHead(t: ReturnType<typeof useShellLanguage>["t"], icon: IconName, owner?: string | null, context?: ReactNode, onClose?: () => void) {
  return {
    compact: true, icon: <span className="plugin-git-panel-icon"><AppIcon name={icon} size={16} /></span>,
    subtitle: owner ? <span className="plugin-git-target"><span>{t("Stored in")}</span><code>{owner}</code></span> : undefined,
    rightElement: context || onClose ? <>
      {context}
      {onClose && <Button variant="minimal" size="small" icon={<AppIcon name="close" size={15} />} aria-label={t("Close")} title={t("Close")} onClick={onClose} />}
    </> : undefined,
  };
}

/** What runs now, beside the buttons it holds back; with `onCancel`, the button that ends it. */
function GitProgress({ label, onCancel }: { label: string; onCancel?: () => void }) {
  const { t } = useShellLanguage();
  return <span className="plugin-git-progress"><span role="status"><ActivitySpinner size={14} />{label}</span>
    {onCancel && <Button size="small" variant="minimal" onClick={onCancel}>{t("Cancel")}</Button>}</span>;
}

function Install({ destination, project, busy, checking, verification, run, abort, close, progress }: {
  destination: string; project: boolean; busy: boolean; checking: boolean; verification: PluginsVerification | null; run: Run;
  /** Ends what runs and keeps the form; `close` ends it and closes the panel. */
  abort: () => void; close: () => void; progress: ReactNode;
}) {
  const { t } = useShellLanguage();
  const id = useId();
  const [repo, setRepo] = useState("");
  const [selector, setSelector] = useState("branch");
  const [ref, setRef] = useState("");
  const [pin, setPin] = useState(project);
  const [token, setToken] = useState<string | null>(null);
  const [folders, setFolders] = useState<Folder[]>([]);
  const selected = folders.filter(folder => folder.selected);
  const edit = (index: number, patch: Partial<Folder>) => setFolders(current => current.map((item, i) => i === index ? { ...item, ...patch } : item));
  const verificationBlocked = verification !== null && !verification.available;
  const ready = !busy && !checking && !verificationBlocked && !!repo.trim() && (selector === "branch" || !!ref.trim());
  async function inspect() {
    const result = await run({ operation: "inspect", repo: repo.trim(), [selector]: ref.trim() || null });
    if (!result?.token) return;
    setToken(result.token); setFolders((result.candidates ?? []).map(item => ({ ...item, selected: false })));
  }
  const onEnter = (event: KeyboardEvent) => { if (event.key === "Enter" && ready) void inspect(); };
  return <Section className="plugin-git-panel" role="region" aria-label={t("Install from Git")} title={t("Install from Git")} {...panelHead(t, "branch", destination, undefined, close)}>
    {verificationBlocked && <SectionCard className="plugin-git-warnings">
      <Callout compact intent="warning" role="alert" icon={<AppIcon name="warning" size={16} className="bp6-icon" />}>
        {formatGitFailure("unavailable", verification.reason, t)}
      </Callout>
    </SectionCard>}
    <SectionCard className="plugin-git-form">
      <FormGroup className="plugin-git-repo" label={t("Repository")} labelFor={`${id}repo`}>
        <InputGroup id={`${id}repo`} placeholder="https://github.com/owner/repository" aria-label={t("Repository")} value={repo} spellCheck={false} disabled={busy}
          leftElement={<span className="plugin-git-input-icon"><AppIcon name="globe" size={14} /></span>}
          onChange={event => { setRepo(event.target.value); setToken(null); }} onKeyDown={onEnter} />
      </FormGroup>
      <FormGroup className="plugin-git-ref" label={t("Revision")} labelFor={`${id}ref`}>
        <ControlGroup fill>
          <HTMLSelect className="bp6-fixed" value={selector} aria-label={t("Review revision")} disabled={busy} onChange={event => { setSelector(event.target.value); setRef(""); setToken(null); }}>
            <option value="branch">{t("Branch")}</option><option value="tag">{t("Tag")}</option><option value="commit">{t("Commit SHA")}</option>
          </HTMLSelect>
          <InputGroup id={`${id}ref`} value={ref} aria-label={t("Review revision")} placeholder={selector === "branch" ? "HEAD" : ""} disabled={busy} spellCheck={false}
            leftElement={<span className="plugin-git-input-icon"><AppIcon name={selectorIcons[selector]} size={14} /></span>}
            onChange={event => { setRef(event.target.value); setToken(null); }} onKeyDown={onEnter} />
        </ControlGroup>
      </FormGroup>
    </SectionCard>
    {token && <SectionCard className="plugin-git-found">
      {!folders.length && <span className="plugin-git-none"><AppIcon name="folderSearch" size={15} />{t("No plugin folders found.")}</span>}
      {!!folders.length && <div className="plugin-git-candidates" role="group" aria-label={t("Plugins")}>
        {folders.map((folder, index) => <div className="plugin-git-candidate" key={folder.path} data-selected={folder.selected ? "" : undefined}>
          <Checkbox disabled={busy} checked={folder.selected} onChange={() => edit(index, { selected: !folder.selected })}>
            {folder.path ? <code>{folder.path}</code> : <Tag minimal round icon={<AppIcon name="folder" size={12} />}>{t("Repository root")}</Tag>}</Checkbox>
          <span className="plugin-git-id"><span aria-hidden="true">{t("Plugin id")}</span>
            <InputGroup size="small" value={folder.id} aria-label={`${t("Plugin id")} · ${folder.path || t("Repository root")}`} spellCheck={false} disabled={busy}
              onChange={event => edit(index, { id: event.target.value })} /></span>
          <code className="plugin-git-sha" title={folder.commit}>{folder.commit.slice(0, 7)}</code>
        </div>)}
      </div>}
      {(selector !== "commit" || selected.length > 16) && <div className="plugin-git-options">
        {selector !== "commit" && <Switch disabled={busy} checked={pin} label={t("Pin commit")} onChange={() => setPin(!pin)} />}
        {selected.length > 16 && <small className="plugin-failure">{t("Select up to 16 plugins from one scope.")}</small>}
      </div>}
    </SectionCard>}
    <SectionCard className="plugin-git-foot">
      {progress}
      <Button onClick={busy ? abort : close}>{t("Cancel")}</Button>
      {token && <Button icon={<AppIcon name="refresh" size={15} />} disabled={!ready} onClick={() => void inspect()}>{t("Inspect")}</Button>}
      {token ? <Button intent="primary" endIcon={<AppIcon name="arrowRight" size={15} />} disabled={busy || checking || verificationBlocked || !selected.length || selected.length > 16 || selected.some(s => !s.id.trim())}
          onClick={() => void run({ operation: "add", pin, token, selection: selected.map(item => ({ id: item.id.trim(), path: item.path, target: item.commit, key: null })) })}>{t("Review changes")}</Button>
        : <Button intent="primary" icon={<AppIcon name="search" size={15} />} disabled={!ready} onClick={() => void inspect()}>{t("Inspect")}</Button>}
    </SectionCard>
  </Section>;
}

function configChange(change: PluginsGitChange) {
  const lines = [`[plugin_sources.${JSON.stringify(change.id)}]`];
  for (const [field, value] of Object.entries({ git: change.repo, path: change.path, branch: change.branch, tag: change.tag, commit: change.pin }))
    if (value) lines.push(`${field} = ${JSON.stringify(value)}`);
  return lines.join("\n");
}

/** The files of a plugin, read only: their names, then the text of the one that is chosen. */
function SourceFiles({ run, request }: { run: Run; request: GitInput }) {
  const { t } = useShellLanguage();
  const [files, setFiles] = useState<readonly string[]>([]);
  const [text, setText] = useState<string | null>(null);
  const [name, setName] = useState("");
  const [previous, setPrevious] = useState(false);
  async function open(file: string | null, old: boolean) {
    setText(null);
    const result = await run({ ...request, file, previous: old });
    if (!result) return;
    setPrevious(old); setName(file ?? "");
    if (result.files) setFiles(result.files);
    setText(result.text);
  }
  return <div className="plugin-git-source">
    <div className="plugin-git-source-bar">
      <Button size="small" icon={<AppIcon name="files" size={14} />} active={!!files.length && !previous} onClick={() => void open(null, false)}>{t("View files")}</Button>
      {request.previous && <Button size="small" icon={<AppIcon name="history" size={14} />} active={!!files.length && previous} onClick={() => void open(null, true)}>{t("Previous")}</Button>}
    </div>
    {!!files.length && <div className="plugin-git-files" role="group" aria-label={t("Files")}>{files.map(file => <Button variant="minimal" key={file} size="small" active={name === file}
      onClick={() => void open(file, previous)}>{file}</Button>)}</div>}
    {text !== null && <figure className="plugin-git-code">
      <figcaption><Tag minimal round>{previous ? t("Previous") : t("Source")}</Tag><code>{name}</code></figcaption><pre>{text}</pre></figure>}
  </div>;
}

/** One side of the change of a revision: its tag or its branch, then its commit. */
function Revision({ name, commit, tone }: { name?: string | null; commit?: string | null; tone?: "new" | "danger" }) {
  return <span className="plugin-git-revision" data-tone={tone}>{name && <span>{name}</span>}{commit && <code>{commit}</code>}</span>;
}

export function GitReview({ review, run, busy, progress, verification = null }: { review: PluginsGitReview; run: Run; busy: boolean; progress?: ReactNode; verification?: PluginsVerification | null }) {
  const { t } = useShellLanguage();
  const request = { token: review.token, projectId: review.projectId };
  const revoke = review.operation === "remove" || review.operation === "forget";
  const operation = t(actions[review.operation] ?? "Install");
  const verificationBlocked = verification !== null && !verification.available;
  return <Section className="plugin-git-panel plugin-git-review" role="region" aria-label={t("Review changes")} title={t("Review changes")}
    {...panelHead(t, "shieldCheck", review.owner, <Tag minimal round intent={revoke ? "danger" : "primary"}>{operation}</Tag>)}>
    <SectionCard className="plugin-git-changes">
      {review.changes.map(change => <article key={change.id} className="plugin-git-change">
        <header><strong>{change.id}</strong><small>{change.repo} · {change.path || t("Repository root")}</small></header>
        <div className="plugin-git-revisions">
          {(change.previous || change.previousTag) && <><Revision name={change.previousTag} commit={change.previous} /><AppIcon name="arrowRight" size={14} /></>}
          <Revision name={change.tag ?? change.branch} commit={change.commit ?? operation} tone={revoke ? "danger" : "new"} />
        </div>
        {change.editsConfig && <figure className="plugin-git-code" data-tone={review.operation === "remove" ? "danger" : "new"}>
          <figcaption><AppIcon name="config" size={13} /><code>{review.owner.split(/[\\/]/u).pop()}</code></figcaption>
          <pre>{review.operation === "remove" ? "− " : ""}{configChange(change)}</pre></figure>}
        {!revoke && <>
          {change.baselineUnavailable && <Tag className="plugin-git-baseline" minimal intent="warning" icon={<AppIcon name="warning" size={12} />}>{t("Previous files unavailable")}</Tag>}
          <details open className="plugin-git-details">
            <summary><AppIcon name="chevronRight" size={13} className="plugin-git-chevron" /><span>{t("Changes")}</span>
              <span className="plugin-git-diff"><b data-kind="added">+{change.added}</b><b data-kind="removed">−{change.removed}</b><b data-kind="changed">~{change.changed}</b></span></summary>
            <pre>{[...change.files, ...change.directives].join("\n")}</pre></details>
          <SourceFiles run={run} request={{ ...request, operation: "file", selection: [{ id: change.id, key: null, path: null, target: change.commit }], previous: !!change.previous && !change.baselineUnavailable }} />
        </>}
      </article>)}
    </SectionCard>
    {(review.sessions > 0 || !revoke || verificationBlocked) && <SectionCard className="plugin-git-warnings">
      {verificationBlocked && <Callout compact intent="warning" role="alert" icon={<AppIcon name="warning" size={16} className="bp6-icon" />}>
        {formatGitFailure("unavailable", verification.reason, t)}
      </Callout>}
      {review.sessions > 0 && <Callout compact intent="warning" icon={<AppIcon name="chat" size={16} className="bp6-icon" />}>
        {review.sessions === 1 ? t("A session runs with its agents: its turn is stopped. It can go on later.")
          : t("{count} sessions run with its agents: their turns are stopped. They can go on later.", { count: review.sessions })}</Callout>}
      {!revoke && <Callout compact intent="warning" icon={<AppIcon name="warning" size={16} className="bp6-icon" />}>{t("External plugin: builds and runs with your permissions, outside the sandbox.")}</Callout>}
    </SectionCard>}
    <SectionCard className="plugin-git-foot">
      {progress}
      <Button disabled={busy} onClick={() => void run({ ...request, operation: "cancel" })}>{t("Not now")}</Button>
      <Button disabled={busy || verificationBlocked} intent={revoke ? "danger" : "primary"} icon={<AppIcon name={revoke ? "trash" : "shieldCheck"} size={15} />}
        onClick={() => void run({ ...request, operation: "apply" })}>{operation}</Button>
    </SectionCard>
  </Section>;
}

export function usePluginGit({ api, epoch, projectId, listing, scope, filters: view, setFilters, facts, shown, reload, disabled }: {
  api: typeof plugins; epoch: string | null; projectId: string | null; listing: PluginsListResponse | null; scope: SettingsScope;
  filters: PluginFilters; setFilters: Dispatch<SetStateAction<PluginFilters>>; facts: readonly PluginFacts[]; shown: PluginsEntry[]; reload: () => void; disabled: boolean;
}) {
  const { t } = useShellLanguage();
  const [installing, setInstalling] = useState(false);
  const [preview, setPreview] = useState<PluginsGitReview | null>(null);
  const [source, setSource] = useState<PluginsEntry | null>(null);
  const [progress, setProgress] = useState<string | null>(null);
  const [notice, setNotice] = useState<Readonly<{ text: string; intent: Intent }> | null>(null);
  const [checking, setChecking] = useState(false);
  const [checkedVerification, setCheckedVerification] = useState<PluginsVerification | null>(null);
  const [checked, setChecked] = useState<string[]>([]);
  const [upgrades, setUpgrades] = useState(false);
  const destination = scope === "Global" ? listing?.globalConfig : listing?.projectConfig;
  const active = useRef<AbortController | null>(null);
  const pending = useRef<PluginsGitReview | null>(null);
  const defaults: PluginsGitRequest = { expectedEpoch: epoch, projectId, scope, operation: "", selection: null, token: null,
    repo: null, branch: null, tag: null, commit: null, pin: null, file: null, previous: false };
  useEffect(() => {
    setInstalling(false); setPreview(null); setSource(null); setNotice(null); setProgress(null); setCheckedVerification(null);
    return () => {
      active.current?.abort();
      const old = pending.current; pending.current = null;
      if (old) void api.git({ ...defaults, operation: "cancel", token: old.token }).catch(() => {});
    };
  }, [epoch, projectId, scope]);
  useEffect(() => setCheckedVerification(null), [listing]);
  const fingerprint = JSON.stringify(shown.map(entry => [entry.git!.key, entry.git!.latest, entry.git!.checkedAt, entry.git!.actions]));
  useEffect(() => setChecked([]), [epoch, projectId, scope, view, upgrades, fingerprint]);
  const eligible = shown.filter(entry => upgrades ? entry.scope === scope && upgradeCandidate(entry) : entry.git!.actions.includes("check"));
  const selected = eligible.filter(entry => checked.includes(entry.git!.key));
  const candidates = selected.filter(entry => upgradeCandidate(entry));
  const valid = candidates.length <= 16 && new Set(candidates.map(entry => entry.git?.owner)).size <= 1;
  const counts = pluginGitCounts(facts, view);
  const review = preview ?? listing?.review;
  const busy = progress !== null;
  const blocked = busy || disabled || !!review;
  const verification = checkedVerification ?? listing?.verification ?? null;
  const verificationUnavailable = verification !== null && !verification.available;
  const install = installing && !!destination && !review;
  useEffect(() => {
    if (!install || !epoch) { setChecking(false); return; }
    const controller = new AbortController();
    setChecking(true);
    void api.git({ ...defaults, operation: "availability" }, { signal: controller.signal })
      .then(reply => {
        if (controller.signal.aborted) return;
        if (reply.status === "ok") setCheckedVerification({ available: true, reason: null });
        else if (reply.status === "unavailable") setCheckedVerification({ available: false, reason: reply.reason ?? null });
      }, () => { /* The host still checks before contacting Git. */ })
      .finally(() => { if (!controller.signal.aborted) setChecking(false); });
    return () => controller.abort();
  }, [api, install, epoch, projectId, scope, listing]);
  const run: Run = async input => {
    const controller = new AbortController();
    active.current?.abort(); active.current = controller;
    setProgress(input.operation); setNotice(null);
    try {
      const reply = await api.git({ ...defaults, ...input }, { signal: controller.signal, timeoutMilliseconds: 600_000 });
      if (controller.signal.aborted) {
        if (reply.review) void api.git({ ...defaults, operation: "cancel", token: reply.review.token }).catch(() => {});
        return null;
      }
      if (input.operation === "apply" || input.operation === "cancel") { pending.current = null; setPreview(null); reload(); }
      if (reply.review) { pending.current = reply.review; setPreview(reply.review); setInstalling(false); setSource(null); }
      if (reply.outcomes?.length) setNotice({ intent: "primary", text: reply.outcomes.map(item => {
        const owner = item.owner && reply.outcomes!.some(other => other.id === item.id && other.owner !== item.owner) ? item.owner : null;
        const reason = input.operation === "check" && item.reason ? t(reasons[item.reason] ?? "Git operation failed") : item.reason;
        return [owner, `${item.id}: ${t(checkLabels[item.status] ?? "Failed")}`, item.runningPrevious && t("Running previous version"), reason].filter(Boolean).join(" · ");
      }).join(" · ") });
      else if (!["ok", "applied", "declined"].includes(reply.status)) {
        // A missing file, unavailable host or failed challenge is not an availability probe. Do not lock
        // the panel on a transient error or overwrite a more specific verification reason with it.
        if (reply.status === "unavailable" && reply.reason && install && (input.operation === "inspect" || input.operation === "add")) {
          setCheckedVerification({ available: false, reason: reply.reason });
        } else setNotice({ intent: "warning", text: formatGitFailure(reply.status, reply.reason, t) });
      }
      if (input.operation === "check" || reply.status === "stale") reload();
      return reply;
    } catch { if (!controller.signal.aborted) setNotice({ intent: "danger", text: t("Failed") }); return null; }
    finally { if (!controller.signal.aborted) setProgress(null); }
  };
  const abort = () => { active.current?.abort(); active.current = null; setProgress(null); };
  const controls: GitControls = {
    selected: selected.map(entry => entry.git!.key), eligible: eligible.map(entry => entry.git!.key),
    choose: key => setChecked(current => current.includes(key) ? current.filter(k => k !== key) : [...current, key]),
    run: (operation, entries) => {
      if (operation === "source") { setSource(entries[0]); setInstalling(false); return; }
      void run({ operation, selection: entries.map(selection) });
    },
  };
  // What runs is said in the panel that started it, beside its buttons; without a panel, on a line of its own.
  const working = (cancel: boolean) => busy && <GitProgress label={t(progress === "check" ? "Checking for updates…" : "Checking…")} onCancel={cancel ? abort : undefined} />;
  return {
    busy: busy || !!review, controls,
    install: destination && <Button icon={<AppIcon name="branch" size={15} />} active={install} disabled={blocked} onClick={() => { setInstalling(!installing); setSource(null); setNotice(null); }}>{t("Install from Git")}</Button>,
    panel: <>
      {install && <Install key={destination} destination={destination} project={scope === "Project"} busy={busy} checking={checking} verification={verification} run={run} abort={abort} close={() => { abort(); setInstalling(false); }} progress={checking && !busy ? <GitProgress label={t("Checking…")} /> : working(false)} />}
      {source && !review && <Section className="plugin-git-panel" role="region" aria-label={t("View source")} title={source.id}
        {...panelHead(t, "fileCode", null, <Tag minimal round>{t("Source")}</Tag>, () => setSource(null))}>
        <SectionCard><SourceFiles key={source.git!.key} run={run} request={{ operation: "source", selection: [selection(source)] }} /></SectionCard></Section>}
      {review && <GitReview key={review.token} review={review} run={run} busy={busy} verification={verification} progress={working(true)} />}
      {busy && !install && !review && <div className="plugin-git-working">{working(true)}</div>}
      {!install && !review && !notice && verificationUnavailable && (facts.some(f => f.external) || !!view.git)
        && <Callout compact className="plugin-git-notice" intent="warning" role="status">{formatGitFailure("unavailable", verification.reason, t)}</Callout>}
      {notice && <Callout compact className="plugin-git-notice" intent={notice.intent} role="status">{notice.text}</Callout>}
    </>,
    filters: (!!view.git || facts.some(f => f.external)) && <SegmentedControl size="small" role="group" aria-label={t("External")} value={view.git ?? ""}
      onValueChange={value => setFilters(current => ({ ...current, git: current.git === value ? undefined : value as GitFilter }))}
      options={(Object.keys(filters) as GitFilter[]).map(key => ({ label: `${t(filters[key])} ${counts[key]}`, value: key }))} />,
    selection: shown.some(entry => entry.git!.actions.includes("check")) && <div className="plugin-git-bulk" role="group" aria-label={t("Updates")}>
      <Checkbox checked={!!eligible.length && selected.length === eligible.length} indeterminate={!!selected.length && selected.length < eligible.length} disabled={blocked || !eligible.length}
        onChange={event => setChecked(event.currentTarget.checked ? eligible.map(entry => entry.git!.key) : [])}>{t("Select visible")}</Checkbox>
      <Checkbox checked={upgrades} disabled={blocked} onChange={() => setUpgrades(!upgrades)}>{t("Updates")} · {t(scope === "Project" ? "Project" : "User")}</Checkbox>
      <span className="plugin-git-bulk-actions">
        {!valid && <small className="plugin-failure">{t("Select up to 16 plugins from one scope.")}</small>}
        <Button size="small" icon={<AppIcon name="refresh" size={14} />} disabled={blocked || !selected.length} onClick={() => controls.run("check", selected)}>{t("Check updates")} ({selected.length})</Button>
        <Button size="small" intent="primary" icon={<AppIcon name="arrowUp" size={14} />} disabled={blocked || !candidates.length || !valid} onClick={() => controls.run("upgrade", candidates)}>{t("Upgrade selected ({count})", { count: candidates.length })}</Button>
      </span>
    </div>,
  };
}
