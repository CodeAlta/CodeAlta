import { useEffect, useRef, useState, type Dispatch, type SetStateAction } from "react";
import { Button, InputGroup, Tag } from "@blueprintjs/core";
import type { plugins, PluginsEntry, PluginsGitCandidate, PluginsGitChange, PluginsGitInfo, PluginsGitRequest, PluginsGitResponse, PluginsGitReview, PluginsGitSelection, PluginsListResponse } from "#neoastra";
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
  InvalidState: "Failed", Storage: "Failed", TargetChanged: "Plugin selection changed. Refresh and review again.",
};
const actions: Record<string, MessageKey> = { check: "Check updates", upgrade: "Upgrade", approve: "Review & install", forget: "Forget approval", remove: "Remove source" };
const filters: Record<GitFilter, MessageKey> = { external: "External", updates: "Updates", pending: "Needs approval" };
const failures: Record<string, MessageKey> = { unavailable: "System verification unavailable.", stale: "Plugin selection changed. Refresh and review again.",
  stale_epoch: "Plugin selection changed. Refresh and review again.", exists: "A plugin with this id already exists.", busy: "Plugin review already open.",
  invalid: "Invalid", binary: "This file is binary or too large to display." };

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
  return <div className="plugin-git">
    <div className="plugin-git-row">
      {git.actions.includes("check") && <input type="checkbox" aria-label={t("Select {name}", { name: `${entry.id} · ${git.owner}` })} disabled={disabled || !controls?.eligible.includes(git.key)}
        checked={!!controls?.selected.includes(git.key)} onChange={() => controls?.choose(git.key)} />}
      {state && <Tag minimal round intent={state === "Disabled" ? "none" : "warning"}>{t(state)}</Tag>}
      {update && update !== state && <Tag minimal round>{t(update)}</Tag>}
      {age && <small title={git.checkedAt!}>{t("Checked {age}", { age })}</small>}
    </div>
    <details><summary>{[repo, git.path, git.selector, commit?.slice(0, 7)].filter(Boolean).join(" · ") || entry.id}</summary>
      <code>{git.owner}</code>
      {commit && <div className="plugin-git-row"><code>{commit}</code><Button size="small" minimal onClick={() => void navigator.clipboard.writeText(commit)}>{t("Copy")}</Button></div>}
      {git.latest && git.latest !== commit && <code>→ {git.latestTag} {git.latest}</code>}
    </details>
    {git.reason && <small className="plugin-failure">{t(reasons[git.reason] ?? "Git operation failed")}</small>}
    <div className="plugin-git-row">
      {url ? <a className="bp6-button bp6-minimal bp6-small" href={url} target="_blank" rel="noopener noreferrer">{t("View source")}</a>
        : git.actions.includes("source") && <Button minimal size="small" disabled={disabled} onClick={() => run("source")}>{t("View source")}</Button>}
      {git.actions.filter(a => a in actions && (a !== "upgrade" || upgradeCandidate(entry)) && (a !== "approve" || !later)).map(action =>
        <Button key={action} size="small" minimal intent={action === "approve" || action === "upgrade" ? "primary" : "none"}
          disabled={disabled || !controls} onClick={() => run(action)}>{t(actions[action])}</Button>)}
      {git.actions.includes("approve") && !later && <Button minimal size="small" onClick={() => setLater(true)}>{t("Not now")}</Button>}
      {later && <Button minimal size="small" onClick={() => setLater(false)}>{t("Review")}</Button>}
    </div>
  </div>;
}

type GitInput = Partial<PluginsGitRequest> & Pick<PluginsGitRequest, "operation">;
type Run = (input: GitInput) => Promise<PluginsGitResponse | null>;
type Folder = PluginsGitCandidate & { selected: boolean };

function Install({ destination, project, busy, run, cancel }: { destination: string; project: boolean; busy: boolean; run: Run; cancel: () => void }) {
  const { t } = useShellLanguage();
  const [repo, setRepo] = useState("");
  const [selector, setSelector] = useState("branch");
  const [ref, setRef] = useState("");
  const [pin, setPin] = useState(project);
  const [token, setToken] = useState<string | null>(null);
  const [folders, setFolders] = useState<Folder[]>([]);
  const selected = folders.filter(folder => folder.selected);
  const edit = (index: number, patch: Partial<Folder>) => setFolders(current => current.map((item, i) => i === index ? { ...item, ...patch } : item));
  async function inspect() {
    const result = await run({ operation: "inspect", repo: repo.trim(), [selector]: ref.trim() || null });
    if (!result?.token) return;
    setToken(result.token); setFolders((result.candidates ?? []).map(item => ({ ...item, selected: false })));
  }
  return <div className="plugin-git-panel">
    <strong>{t("Install from Git")}</strong><code>{destination}</code>
    <div className="plugin-git-row">
      <InputGroup placeholder={t("Repository")} aria-label={t("Repository")} value={repo} spellCheck={false} disabled={busy}
        onChange={event => { setRepo(event.target.value); setToken(null); }} />
      <select value={selector} aria-label={t("Review revision")} disabled={busy} onChange={event => { setSelector(event.target.value); setRef(""); setToken(null); }}>
        <option value="branch">{t("Branch")}</option><option value="tag">{t("Tag")}</option><option value="commit">{t("Commit SHA")}</option>
      </select>
      <InputGroup value={ref} aria-label={t("Review revision")} placeholder={selector === "branch" ? "HEAD" : ""} disabled={busy} spellCheck={false}
        onChange={event => { setRef(event.target.value); setToken(null); }} />
      <Button disabled={busy || !repo.trim() || selector !== "branch" && !ref.trim()} onClick={() => void inspect()}>{t("Inspect")}</Button>
    </div>
    {token && <>
      {!folders.length && <small>{t("No plugin folders found.")}</small>}
      {folders.map((folder, index) => <div className="plugin-git-row" key={folder.path}>
        <label><input type="checkbox" disabled={busy} checked={folder.selected} onChange={() => edit(index, { selected: !folder.selected })} />{folder.path || t("Repository root")}</label>
        <InputGroup value={folder.id} aria-label={`${t("Plugin id")} · ${folder.path || t("Repository root")}`} spellCheck={false} disabled={busy}
          onChange={event => edit(index, { id: event.target.value })} /><code>{folder.commit}</code>
      </div>)}
      {selector !== "commit" && <label><input type="checkbox" disabled={busy} checked={pin} onChange={() => setPin(!pin)} /> {t("Pin commit")}</label>}
      {selected.length > 16 && <small>{t("Select up to 16 plugins from one scope.")}</small>}
    </>}
    <div className="plugin-git-row"><Button onClick={cancel}>{t("Cancel")}</Button>
      {token && <Button intent="primary" disabled={busy || !selected.length || selected.length > 16 || selected.some(s => !s.id.trim())}
        onClick={() => void run({ operation: "add", pin, token, selection: selected.map(item => ({ id: item.id.trim(), path: item.path, target: item.commit, key: null })) })}>{t("Review changes")}</Button>}
    </div>
  </div>;
}

function configChange(change: PluginsGitChange) {
  const lines = [`[plugin_sources.${JSON.stringify(change.id)}]`];
  for (const [field, value] of Object.entries({ git: change.repo, path: change.path, branch: change.branch, tag: change.tag, commit: change.pin }))
    if (value) lines.push(`${field} = ${JSON.stringify(value)}`);
  return lines.join("\n");
}

function SourceFiles({ run, request, close }: { run: Run; request: GitInput; close?: () => void }) {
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
  return <div className="plugin-git">
    <div className="plugin-git-row">
      <Button size="small" onClick={() => void open(null, false)}>{t("View files")}</Button>
      {request.previous && <Button size="small" onClick={() => void open(null, true)}>{t("Previous")}</Button>}
      {close && <Button size="small" onClick={close}>{t("Close")}</Button>}
    </div>
    {!!files.length && <div className="plugin-git-files">{files.map(file => <Button minimal key={file} size="small" active={name === file}
      onClick={() => void open(file, previous)}>{file}</Button>)}</div>}
    {text !== null && <><code>{previous ? t("Previous") : t("Source")} · {name}</code><pre>{text}</pre></>}
  </div>;
}

export function GitReview({ review, run, busy }: { review: PluginsGitReview; run: Run; busy: boolean }) {
  const { t } = useShellLanguage();
  const request = { token: review.token, projectId: review.projectId };
  const revoke = review.operation === "remove" || review.operation === "forget";
  return <section className="plugin-git-panel" aria-label={t("Review changes")}>
    <strong>{t("Review changes")}</strong><code>{review.owner}</code>
    {review.changes.map(change => <div key={change.id} className="plugin-git">
      <strong>{change.id}</strong><code>{change.repo} · {change.path || t("Repository root")}</code>
      <code>{change.previousTag} {change.previous} → {change.tag ?? change.branch} {change.commit ?? t(actions[review.operation])}</code>
      {change.editsConfig && <pre>{review.operation === "remove" ? "− " : ""}{configChange(change)}</pre>}
      {!revoke && <>
        {change.baselineUnavailable && <strong>{t("Previous files unavailable")}</strong>}
        <details open><summary>{t("Changes")} · +{change.added} −{change.removed} ~{change.changed}</summary>
          <pre>{[...change.files, ...change.directives].join("\n")}</pre></details>
        <SourceFiles run={run} request={{ ...request, operation: "file", selection: [{ id: change.id, key: null, path: null, target: change.commit }], previous: !!change.previous && !change.baselineUnavailable }} />
      </>}
    </div>)}
    {review.sessions > 0 && <strong>{review.sessions === 1 ? t("A session runs with its agents: its turn is stopped. It can go on later.")
      : t("{count} sessions run with its agents: their turns are stopped. They can go on later.", { count: review.sessions })}</strong>}
    {!revoke && <strong>{t("External plugin: builds and runs with your permissions, outside the sandbox.")}</strong>}
    <div className="plugin-git-row">
      <Button disabled={busy} onClick={() => void run({ ...request, operation: "cancel" })}>{t("Not now")}</Button>
      <Button disabled={busy} intent={revoke ? "danger" : "primary"} onClick={() => void run({ ...request, operation: "apply" })}>{t(actions[review.operation] ?? "Install")}</Button>
    </div>
  </section>;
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
  const [notice, setNotice] = useState<string | null>(null);
  const [checked, setChecked] = useState<string[]>([]);
  const [upgrades, setUpgrades] = useState(false);
  const destination = scope === "Global" ? listing?.globalConfig : listing?.projectConfig;
  const active = useRef<AbortController | null>(null);
  const pending = useRef<PluginsGitReview | null>(null);
  const defaults: PluginsGitRequest = { expectedEpoch: epoch, projectId, scope, operation: "", selection: null, token: null,
    repo: null, branch: null, tag: null, commit: null, pin: null, file: null, previous: false };
  useEffect(() => {
    setInstalling(false); setPreview(null); setSource(null); setNotice(null); setProgress(null);
    return () => {
      active.current?.abort();
      const old = pending.current; pending.current = null;
      if (old) void api.git({ ...defaults, operation: "cancel", token: old.token }).catch(() => {});
    };
  }, [epoch, projectId, scope]);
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
      if (reply.outcomes?.length) setNotice(reply.outcomes.map(item => {
        const owner = item.owner && reply.outcomes!.some(other => other.id === item.id && other.owner !== item.owner) ? item.owner : null;
        const reason = input.operation === "check" && item.reason ? t(reasons[item.reason] ?? "Git operation failed") : item.reason;
        return [owner, `${item.id}: ${t(checkLabels[item.status] ?? "Failed")}`, item.runningPrevious && t("Running previous version"), reason].filter(Boolean).join(" · ");
      }).join(" · "));
      else if (!["ok", "applied", "declined"].includes(reply.status)) setNotice(t(reply.reason ? reasons[reply.reason] ?? "Git operation failed" : failures[reply.status] ?? "Failed"));
      if (input.operation === "check" || reply.status === "stale") reload();
      return reply;
    } catch { if (!controller.signal.aborted) setNotice(t("Failed")); return null; }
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
  return {
    busy: busy || !!review, controls,
    install: destination && <Button disabled={blocked} onClick={() => { setInstalling(!installing); setSource(null); }}>{t("Install from Git")}</Button>,
    panel: <>
      {installing && destination && !review && <Install key={destination} destination={destination} project={scope === "Project"} busy={busy} run={run} cancel={() => { abort(); setInstalling(false); }} />}
      {source && !review && <div className="plugin-git-panel"><strong>{source.id}</strong><SourceFiles key={source.git!.key} run={run} request={{ operation: "source", selection: [selection(source)] }} close={() => setSource(null)} /></div>}
      {review && <GitReview key={review.token} review={review} run={run} busy={busy} />}
      {busy && <div className="plugin-git-row" role="status"><progress /> {t(progress === "check" ? "Checking for updates…" : "Checking…")}<Button size="small" minimal onClick={abort}>{t("Cancel")}</Button></div>}
      {notice && <div className="plugin-git" role="status">{notice}</div>}
    </>,
    filters: (!!view.git || facts.some(f => f.external)) && <div className="plugin-git-row">
      {(Object.keys(filters) as GitFilter[]).map(key => <Button size="small" key={key} active={view.git === key} aria-pressed={view.git === key}
        onClick={() => setFilters(current => ({ ...current, git: current.git === key ? undefined : key }))}>{t(filters[key])} {counts[key]}</Button>)}
    </div>,
    selection: shown.some(entry => entry.git!.actions.includes("check")) && <div className="plugin-git-row">
      <label><input type="checkbox" checked={upgrades} disabled={blocked} onChange={() => setUpgrades(!upgrades)} />{t("Updates")} · {t(scope === "Project" ? "Project" : "User")}</label>
      <label><input type="checkbox" checked={!!eligible.length && selected.length === eligible.length} disabled={blocked || !eligible.length}
        onChange={event => setChecked(event.target.checked ? eligible.map(entry => entry.git!.key) : [])} />{t("Select visible")}</label>
      <Button disabled={blocked || !selected.length} onClick={() => controls.run("check", selected)}>{t("Check updates")} ({selected.length})</Button>
      <Button disabled={blocked || !candidates.length || !valid} onClick={() => controls.run("upgrade", candidates)}>{t("Upgrade selected ({count})", { count: candidates.length })}</Button>
      {!valid && <small>{t("Select up to 16 plugins from one scope.")}</small>}
    </div>,
  };
}
