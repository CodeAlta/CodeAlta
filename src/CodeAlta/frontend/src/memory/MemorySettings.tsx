import { lazy, Suspense, useEffect, useMemo, useRef, useState, type KeyboardEvent } from "react";
import { Button, Callout, HTMLSelect, Tag } from "@blueprintjs/core";
import { memory, type MemoryBatchActionResponse, type MemoryBatchItemsRequest, type MemoryRecordDto, type MemorySettingsDto } from "#neoastra";
import { AppIcon } from "../AppIcon";
import { formatLocale, type MessageKey } from "../localization";
import { SettingsFileLocations } from "../SettingsFileLocation";
import { useSettingsFiles, type SettingsFilesApi } from "../settingsFiles";
import { SettingsPage, SettingsUnavailable, useSettingsEditor, type SettingsProject } from "../SettingsPage";
import type { SettingsNotice } from "../settingsEditing";
import { useShellLanguage } from "../shellLanguage";
import { MemoryControls } from "./MemoryControls";
import { MemoryExplorer } from "./MemoryExplorer";
import { MemoryHygienePanel } from "./MemoryHygienePanel";
import { MemoryImportPanel } from "./MemoryImportPanel";
import { batchFailureDetail, batchItems, memoryDisabledReasons, type MemoryApi, type MemoryTarget } from "./memoryModel";
import { MemoryPendingBanner } from "./MemoryPendingBanner";
import { MemoryPromoteModal } from "./MemoryPromoteModal";
import { memoryPageTabs, memoryPageTabTitles, memoryReviewCount, memoryTabStatus, type MemoryPageTab, type MemoryTabFocus } from "./memoryTabs";

const MemoryEditorModal = lazy(() => import("./MemoryEditorModal").then(module => ({ default: module.MemoryEditorModal })));

type Reply = Readonly<{ status: string; errorMessage?: string | null }>;
// What the page asks of a memory: its form, or its promotion to the instructions of a project.
type Form = Readonly<{ kind: "edit"; item: MemoryRecordDto | null; scope: string; hasProject: boolean } | { kind: "promote"; item: MemoryRecordDto; project: NonNullable<SettingsProject> }>;
// A form keeps the host, the space and the project it was opened for (`key` names them): it writes there, whatever the window shows later.
type Opened = Form & Readonly<{ key: string; target: MemoryTarget }>;
// What the page says of an action on several memories or proposals: done for one, done for more, and not done for the only one.
type BatchWords = Readonly<{ one: MessageKey; many: MessageKey; failed: MessageKey }>;
const batchWords = {
  accepted: { one: "The memory was accepted.", many: "{count} memories were accepted.", failed: "The memory could not be accepted." },
  rejected: { one: "The memory was rejected and deleted.", many: "{count} memories were rejected and deleted.", failed: "The memory could not be rejected." },
  deleted: { one: "Moved to the Trash.", many: "{count} memories were moved to the Trash.", failed: "The memory could not be moved to the Trash." },
  restored: { one: "The memory was restored.", many: "{count} memories were restored.", failed: "The memory could not be restored." },
  applied: { one: "The proposal was applied.", many: "{count} proposals were applied.", failed: "The proposal could not be applied." },
  dismissed: { one: "The proposal was rejected.", many: "{count} proposals were rejected.", failed: "The proposal could not be rejected." },
} as const satisfies Record<string, BatchWords>;
// A batch of hundreds is done one file at a time by the host.
const batchCall = { timeoutMilliseconds: 120_000 };

/**
 * Settings page of Memory: what CodeAlta remembers across the sessions of every provider, in two tabs. Settings, the
 * first, holds `[memory]` of the configuration file. Memories shows what waits for a review, the memories in use by
 * scope (the project selected, the space shown, the user) with the Trash and the memory selected, whole, then the
 * hygiene proposals with what ran in the background and the import of the memories Claude Code keeps for the project.
 * What waits comes in the two tiers of the host, and every list acts on the rows that are checked together, so that
 * hundreds of memories are not gone through one at a time.
 * Every memory shown is a Markdown file under the folders the page names.
 */
export function MemorySettings({ epoch, spaceId, spaceName = null, project, projects, api = memory, filesApi, focus = null, onOpenFile, onPromoted }: {
  epoch: string | null;
  /** The space the window shows, whose memories the page lists. */
  spaceId: string | null;
  /** Display name of the active space when known. */
  spaceName?: string | null;
  /** The project selected in the workspace; used as the initial project scope. */
  project: SettingsProject;
  /** All non-archived projects available to inspect in Settings > Memory; defaults to the active workspace project. */
  projects?: readonly NonNullable<SettingsProject>[];
  api?: MemoryApi;
  /** Says where the folders of the memories are and opens them; the host by default. */
  filesApi?: SettingsFilesApi;
  /** The tab a link, the search of Settings or `alta settings open` asks for; without one, the page opens on its settings. */
  focus?: MemoryTabFocus | null;
  /** Called once the code editor was asked to show a folder: the window leaves Settings. */
  onOpenFile?: () => void;
  /** Called once a memory was promoted to a file of the project: the window may show its changes. */
  onPromoted?: (projectId: string, path: string) => void;
}) {
  const { t, locale } = useShellLanguage();
  const projectChoices = useMemo(() => {
    const map = new Map<string, NonNullable<SettingsProject>>();
    for (const item of projects ?? []) map.set(item.id, item);
    if (project && !map.has(project.id)) map.set(project.id, project);
    const collator = new Intl.Collator(formatLocale(locale), { numeric: true, sensitivity: "base" });
    return [...map.values()].sort((a, b) => collator.compare(a.name, b.name));
  }, [projects, project, locale]);
  const workspaceProjectId = project?.id ?? null;
  const [projectOverride, setProjectOverride] = useState<{ forWorkspaceId: string | null; selectedId: string | null } | null>(null);
  // Reset any in-page override when the workspace switches to a different project, while deriving immediately on render.
  useEffect(() => { setProjectOverride(null); }, [workspaceProjectId]);
  const selectedProjectId = projectOverride && projectOverride.forWorkspaceId === workspaceProjectId
    ? projectOverride.selectedId
    : workspaceProjectId;
  const selectProjectId = (nextId: string | null) =>
    setProjectOverride(nextId === workspaceProjectId ? null : { forWorkspaceId: workspaceProjectId, selectedId: nextId });
  const inspectedProject: SettingsProject = selectedProjectId === null ? null
    : projectChoices.find(item => item.id === selectedProjectId) ?? (project?.id === selectedProjectId ? project : null);

  const target: MemoryTarget = { expectedEpoch: epoch ?? "", spaceId, projectId: inspectedProject?.id ?? null };
  const targetKey = `${epoch}:${spaceId}:${inspectedProject?.id ?? ""}`;
  // Tag every overview response with the exact targetKey it was requested for so switching projects never
  // renders or acts on stale overview data against a newly selected project.
  const { listing: keyedListing, loading, busy, notice, setNotice, reload, refresh, mutate } = useSettingsEditor(async options => {
    const data = await api.overview(target, options);
    return { status: data.status, key: targetKey, data };
  }, targetKey);
  const listing = keyedListing?.key === targetKey ? keyedListing.data : null;
  const files = useSettingsFiles({ page: "memory", epoch, projectId: inspectedProject?.id ?? null, revision: listing, onOpened: onOpenFile, setNotice, api: filesApi });
  const [opened, setOpened] = useState<Opened | null>(null);
  const open = (form: Form) => setOpened({ ...form, key: targetKey, target });
  // A form opened for another host, space or project is closed, not pointed at this one: what was typed in it was for the other.
  const form = opened?.key === targetKey ? opened : null;
  useEffect(() => setOpened(current => current?.key === targetKey ? current : null), [targetKey]);
  const [tab, setTab] = useState<MemoryPageTab>(() => focus?.tab ?? memoryPageTabs[0]);
  const tabs = useRef<HTMLDivElement>(null);
  useEffect(() => { if (focus) setTab(focus.tab); }, [focus?.tab, focus?.ticket]);
  // Left and Right move between the tabs, as in a list of tabs.
  function moveTab(event: KeyboardEvent<HTMLDivElement>) {
    const at = memoryPageTabs.indexOf(tab);
    const next = event.key === "ArrowRight" ? at + 1 : event.key === "ArrowLeft" ? at - 1 : event.key === "Home" ? 0 : event.key === "End" ? memoryPageTabs.length - 1 : null;
    if (next === null) return;
    event.preventDefault();
    const target = memoryPageTabs[(next + memoryPageTabs.length) % memoryPageTabs.length];
    setTab(target);
    tabs.current?.querySelector<HTMLElement>(`[data-memory-page-tab="${target}"]`)?.focus();
  }
  const [keyedPending, setKeyedPending] = useState<Readonly<{ key: string; items: readonly MemoryRecordDto[] }> | null>(null);
  const pending = keyedPending?.key === targetKey ? keyedPending.items : null;
  const settings = listing?.settings ?? null;
  const pendingCount = listing?.pendingCount ?? 0;

  // The memories that wait are read when some do, and again whenever the page read its overview again.
  useEffect(() => {
    if (!listing || pendingCount === 0) { setKeyedPending(null); return; }
    const requestKey = targetKey;
    const controller = new AbortController();
    void api.list({ ...target, scope: null, type: null, bucket: "pending", query: null }, { signal: controller.signal, timeoutMilliseconds: 20_000 }).then(value => {
      if (!controller.signal.aborted) setKeyedPending({ key: requestKey, items: value.status === "ok" ? value.items : [] });
    }, () => { if (!controller.signal.aborted) setKeyedPending({ key: requestKey, items: [] }); });
    return () => controller.abort();
  }, [api, listing, targetKey]);

  const [releasingUi, setReleasingUi] = useState(false);
  async function releaseUiAutomation() {
    if (releasingUi) return;
    setReleasingUi(true);
    try {
      const reply = await api.releaseUiAutomation({ expectedEpoch: target.expectedEpoch }, { timeoutMilliseconds: 15_000 });
      if (reply.status === "ok") {
        setNotice({ key: "UI tools were released. Try the action again.", intent: "success" });
      } else {
        setNotice({ key: "UI tools could not be released.", intent: "danger", detail: reply.errorMessage ?? null });
      }
    } catch {
      setNotice({ key: "UI tools could not be released.", intent: "danger" });
    } finally {
      setReleasingUi(false);
    }
  }

  // A refusal of the host comes with its own words, shown under the notice.
  const failed = (key: SettingsNotice["key"]) => (status: string, message?: string | null): SettingsNotice =>
    status === "revision_conflict" ? { key: "This memory changed since it was shown. It was read again: review it before you accept it.", intent: "warning" }
    : status === "ui_automation_active" ? {
      key: "An agent is driving this window: make this change once it has stopped.",
      intent: "warning",
      detail: message ?? null,
      action: { label: "Release UI tools", onClick: () => void releaseUiAutomation() },
    }
    : { key, intent: "danger", detail: message ?? null };
  const act = (call: () => Promise<Reply>, success: SettingsNotice["key"], failure: SettingsNotice["key"]) =>
    mutate(async () => { const reply = await call(); return { status: reply.status, message: reply.errorMessage ?? null }; }, success,
      (status, message) => status === "stale_epoch" || status === "unavailable" ? null : failed(failure)(status, message));
  // `bound` names the revision the memory was shown with, which the host checks: a memory that changed since is not accepted unread.
  const id = (item: MemoryRecordDto, bound = false) => ({ ...target, scope: item.scope, id: item.id, expectedRevision: bound ? item.revision : null });
  /**
   * Runs one action on several memories or proposals. The host does each by itself: what it could not do is listed under
   * the notice with its reason (a memory that changed since it was shown, among others), and the page is read again for
   * what it did and for what changed. `bound` names the revision each memory was shown with.
   */
  async function actBatch(items: readonly Readonly<{ scope: string; id: string; revision?: string }>[], call: (request: MemoryBatchItemsRequest) => Promise<MemoryBatchActionResponse>,
    words: BatchWords, { routineOnly = false, bound = false } = {}) {
    if (items.length === 0) return;
    const got: { reply?: MemoryBatchActionResponse } = {};
    const done = await mutate(async () => {
      const reply = got.reply = await call({ ...target, items: batchItems(items, bound), routineOnly: routineOnly || null });
      return { status: reply.status, message: reply.errorMessage };
    }, undefined, (status, message) => status === "stale_epoch" || status === "unavailable" ? null
      : got.reply && items.length > 1 && (status === "partial" || status === "failed") ? { key: "{succeeded} done, {failed} not done.", intent: status === "partial" ? "warning" : "danger",
        values: { succeeded: got.reply.succeededCount, failed: got.reply.failedCount }, detail: batchFailureDetail(got.reply.errors, t("…and {count} more.", { count: got.reply.errors.length - 5 })) }
      : failed(words.failed)(status, message));
    if (done) setNotice(got.reply?.succeededCount === 1 ? { key: words.one, intent: "success" } : { key: words.many, intent: "success", values: { count: got.reply?.succeededCount ?? items.length } });
    // What was done of a batch that was not done whole is shown too, and what changed since it was shown; the notice stays.
    else refresh();
  }
  const saveSettings = (change: Partial<MemorySettingsDto>) => {
    if (!settings) return;
    void act(() => api.saveSettings({ expectedEpoch: target.expectedEpoch, settings: { ...settings, ...change } }, { timeoutMilliseconds: 30_000 }), "Saved.", "The change could not be written.");
  };
  async function runHygiene(scope: string) {
    let found = 0;
    const ran = await mutate(async () => {
      const reply = await api.consolidateNow({ ...target, scope }, { timeoutMilliseconds: 180_000 });
      found = reply.proposalsCreated;
      return { status: reply.status, message: reply.summary };
    }, undefined, (status, message) => status === "stale_epoch" ? null
      : status === "ui_automation_active" ? failed("The hygiene check did not run.")(status, message)
      : { key: "The hygiene check did not run.", intent: "warning", detail: message ?? null });
    if (ran) setNotice(found === 0 ? { key: "The hygiene check found nothing to tidy.", intent: "success" }
      : found === 1 ? { key: "The hygiene check made 1 proposal.", intent: "success" } : { key: "The hygiene check made {count} proposals.", intent: "success", values: { count: found } });
  }
  const disabled = listing ? memoryDisabledReasons(listing) : [];

  const isLoadingCurrent = loading || (keyedListing !== null && keyedListing.key !== targetKey);

  return <SettingsPage className="memory-settings" label={t("Memory")} group="Agent & models" title="Memory"
    description="What CodeAlta remembers for you across sessions and providers, in files you can read and edit." notice={notice} loading={isLoadingCurrent} busy={busy || releasingUi} onReload={reload}>
    <div className="memory-scope-bar" data-project-id={inspectedProject?.id ?? ""}>
      <label className="memory-scope-picker" htmlFor="settings-memory-project">
        <span className="memory-scope-label">{t("Project")}</span>
        <HTMLSelect id="settings-memory-project" className="memory-project-select" value={inspectedProject?.id ?? ""} disabled={busy}
          onChange={event => selectProjectId(event.target.value || null)}>
          <option value="">{t("No project (Space & User only)")}</option>
          {projectChoices.map(item => <option key={item.id} value={item.id}>
            {project && item.id === project.id ? t("{project} (current)", { project: item.name }) : item.name}
          </option>)}
        </HTMLSelect>
      </label>
      {spaceName && <Tag minimal className="memory-scope-space" icon={<AppIcon name="space" size={12} />}>{spaceName}</Tag>}
      <span className="memory-scope-summary">
        {inspectedProject
          ? t("Settings apply globally. Project memories and index usage below are for {project}.", { project: inspectedProject.name })
          : t("Settings apply globally. Choose a project to view its project memories.")}
      </span>
    </div>
    {!listing || !settings ? <SettingsUnavailable loading={isLoadingCurrent} icon="memory" title="Memory settings unavailable" /> : <>
      <SettingsFileLocations files={files} disabled={busy} icon={location => <AppIcon name={location.id === "user" ? "user" : location.id === "project" ? "folder" : "memory"} size={11} />} />
      {disabled.length > 0 && <Callout className="memory-disabled" intent="warning" compact icon={<AppIcon name="warning" size={16} className="bp6-icon" />} role="note" data-reasons={disabled.join(" ")}>
        {disabled.includes("global") ? t("Memory is off: sessions neither read nor save memories. What is kept below stays on this computer.")
          : disabled.includes("space") && disabled.includes("project") ? t("Memory is off in this space and in the selected project: their sessions neither read nor save memories.")
          : disabled.includes("space") ? t("Memory is off in this space: its sessions neither read nor save memories. Turn it on in the settings of the space.")
          : t("Memory is off in {project}: its configuration file turns it off, and its sessions neither read nor save memories.", { project: inspectedProject?.name ?? "" })}
      </Callout>}
      <div className="memory-tabs-frame">
        <div className="space-section-nav memory-page-tabs" role="tablist" aria-label={t("Memory")} ref={tabs} onKeyDown={moveTab}>
          {memoryPageTabs.map(item => {
            const status = memoryTabStatus(item, listing, t);
            const review = item === "memories" ? memoryReviewCount(listing) : 0;
            return <Button key={item} variant="minimal" className="space-section-tab" role="tab" id={`memory-tab-${item}`} data-memory-page-tab={item}
              aria-selected={item === tab} aria-controls="memory-panel" tabIndex={item === tab ? 0 : -1} active={item === tab}
              title={status ? `${t(memoryPageTabTitles[item])}: ${status}` : undefined} onClick={() => setTab(item)}>
              <span className="space-section-tab-title">{t(memoryPageTabTitles[item])}
                {review > 0 && <Tag round minimal intent="warning" className="memory-review-count">{review}</Tag>}</span>
              {status && <span className="space-section-tab-status">{status}</span>}
            </Button>;
          })}
        </div>
      </div>
      {tab === "settings" ? <div className="settings-grid memory-grid memory-panel" role="tabpanel" id="memory-panel" aria-labelledby="memory-tab-settings" data-memory-panel="settings">
        <MemoryControls overview={listing} settings={settings} projectName={inspectedProject?.name ?? null} busy={busy} onSave={saveSettings} />
      </div> : <div className="memory-panel" role="tabpanel" id="memory-panel" aria-labelledby="memory-tab-memories" data-memory-panel="memories">
        <MemoryPendingBanner count={pendingCount} items={pending} busy={busy}
          onAccept={item => void act(() => api.acceptPending(id(item, true), { timeoutMilliseconds: 30_000 }), "The memory was accepted.", "The memory could not be accepted.")
            // A memory that was not accepted is read again: it may have changed since it was shown.
            .then(accepted => { if (!accepted) refresh(); })}
          onReject={item => void act(() => api.rejectPending(id(item), { timeoutMilliseconds: 30_000 }), "The memory was rejected and deleted.", "The memory could not be rejected.")}
          onAcceptBatch={(items, routineOnly) => void actBatch(items, request => api.acceptPendingBatch(request, batchCall), batchWords.accepted, { routineOnly, bound: true })}
          onRejectBatch={items => void actBatch(items, request => api.rejectPendingBatch(request, batchCall), batchWords.rejected)} />
        <MemoryExplorer api={api} target={target} overview={listing} revision={listing} projectName={inspectedProject?.name ?? null} busy={busy} canPromote={!!inspectedProject}
          onNew={scope => open({ kind: "edit", item: null, scope, hasProject: !!listing.projectKey })}
          onEdit={item => open({ kind: "edit", item, scope: item.scope, hasProject: !!listing.projectKey })}
          onPromote={item => { if (inspectedProject) open({ kind: "promote", item, project: inspectedProject }); }}
          onDelete={item => void act(() => api.delete(id(item), { timeoutMilliseconds: 30_000 }), "Moved to the Trash.", "The memory could not be moved to the Trash.")}
          onRestore={item => void act(() => api.restore(id(item), { timeoutMilliseconds: 30_000 }), "The memory was restored.", "The memory could not be restored.")}
          onDeleteBatch={items => void actBatch(items, request => api.deleteBatch(request, batchCall), batchWords.deleted)}
          onRestoreBatch={items => void actBatch(items, request => api.restoreBatch(request, batchCall), batchWords.restored)} />
        <div className="memory-maintenance" data-import={listing.claudeImportAvailable || undefined}>
        <MemoryHygienePanel proposals={listing.proposals} log={listing.recentLog} busy={busy} available={disabled.length === 0} hasProject={!!listing.projectKey}
          onRun={scope => void runHygiene(scope)}
          onAccept={proposal => void act(() => api.acceptProposal({ ...target, scope: proposal.scope, proposalId: proposal.id }, { timeoutMilliseconds: 30_000 }),
            "The proposal was applied.", "The proposal could not be applied.")}
          onReject={proposal => void act(() => api.rejectProposal({ ...target, scope: proposal.scope, proposalId: proposal.id }, { timeoutMilliseconds: 30_000 }),
            "The proposal was rejected.", "The proposal could not be rejected.")}
          onAcceptBatch={(proposals, routineOnly) => void actBatch(proposals, request => api.acceptProposalsBatch(request, batchCall), batchWords.applied, { routineOnly })}
          onRejectBatch={proposals => void actBatch(proposals, request => api.rejectProposalsBatch(request, batchCall), batchWords.dismissed)} />
        {listing.claudeImportAvailable && <MemoryImportPanel api={api} target={target} busy={busy} onImported={count => {
          setNotice(count === 0 ? null : count === 1 ? { key: "1 memory was imported.", intent: "success" } : { key: "{count} memories were imported.", intent: "success", values: { count } });
          reload();
        }} />}
        </div>
      </div>}
    </>}
    {form?.kind === "edit" && <Suspense fallback={null}><MemoryEditorModal api={api} target={form.target} item={form.item} scope={form.scope} hasProject={form.hasProject}
      onClose={() => setOpened(null)} onSaved={() => { setOpened(null); setNotice({ key: "Saved.", intent: "success" }); reload(); }} /></Suspense>}
    {form?.kind === "promote" && <MemoryPromoteModal api={api} target={form.target} item={form.item} projectName={form.project.name}
      onClose={() => setOpened(null)} onApplied={(path, moved) => {
        setOpened(null);
        setNotice({ key: moved ? "Promoted to {path}. The memory is in the Trash; review the change before you commit it." : "Promoted to {path}. Review the change before you commit it.",
          intent: "success", values: { path } });
        reload(); onPromoted?.(form.project.id, path);
      }} />}
  </SettingsPage>;
}
