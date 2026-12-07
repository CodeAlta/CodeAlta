import { useEffect, useRef, useState, type KeyboardEvent } from "react";
import { Button, Callout, Tag } from "@blueprintjs/core";
import { memory, type MemoryRecordDto, type MemorySettingsDto } from "#neoastra";
import { AppIcon } from "../AppIcon";
import { SettingsFileLocations } from "../SettingsFileLocation";
import { useSettingsFiles, type SettingsFilesApi } from "../settingsFiles";
import { SettingsPage, SettingsUnavailable, useSettingsEditor, type SettingsProject } from "../SettingsPage";
import type { SettingsNotice } from "../settingsEditing";
import { useShellLanguage } from "../shellLanguage";
import { MemoryControls } from "./MemoryControls";
import { MemoryEditorModal } from "./MemoryEditorModal";
import { MemoryExplorer } from "./MemoryExplorer";
import { MemoryHygienePanel } from "./MemoryHygienePanel";
import { MemoryImportPanel } from "./MemoryImportPanel";
import { memoryDisabledReasons, type MemoryApi, type MemoryTarget } from "./memoryModel";
import { MemoryPendingBanner } from "./MemoryPendingBanner";
import { MemoryPromoteModal } from "./MemoryPromoteModal";
import { memoryPageTabs, memoryPageTabTitles, memoryReviewCount, memoryTabStatus, type MemoryPageTab, type MemoryTabFocus } from "./memoryTabs";

type Reply = Readonly<{ status: string; errorMessage?: string | null }>;
// What the page asks of a memory: its form, or its promotion.
type Opened = Readonly<{ kind: "edit"; item: MemoryRecordDto | null; scope: string } | { kind: "promote"; item: MemoryRecordDto }>;

/**
 * Settings page of Memory: what CodeAlta remembers across the sessions of every provider, in two tabs. Settings, the
 * first, holds `[memory]` of the configuration file. Memories shows what waits for a review, the memories in use by
 * scope (the project selected, the space shown, the user) with the Trash and the memory selected, whole, then the
 * hygiene proposals with what ran in the background and the import of the memories Claude Code keeps for the project.
 * Every memory shown is a Markdown file under the folders the page names.
 */
export function MemorySettings({ epoch, spaceId, project, api = memory, filesApi, focus = null, onOpenFile, onPromoted }: {
  epoch: string | null;
  /** The space the window shows, whose memories the page lists. */
  spaceId: string | null;
  /** The project selected, whose memories the page lists and whose instructions a memory is promoted to. */
  project: SettingsProject;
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
  const { t } = useShellLanguage();
  const target: MemoryTarget = { expectedEpoch: epoch ?? "", spaceId, projectId: project?.id ?? null };
  const { listing, loading, busy, notice, setNotice, reload, mutate } = useSettingsEditor(
    options => api.overview(target, options), `${epoch}:${spaceId}:${project?.id ?? ""}`);
  const files = useSettingsFiles({ page: "memory", epoch, projectId: null, revision: listing, onOpened: onOpenFile, setNotice, api: filesApi });
  const [opened, setOpened] = useState<Opened | null>(null);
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
  const [pending, setPending] = useState<readonly MemoryRecordDto[] | null>(null);
  const settings = listing?.settings ?? null;
  const pendingCount = listing?.pendingCount ?? 0;

  // The memories that wait are read when some do, and again whenever the page read its overview again.
  useEffect(() => {
    if (!listing || pendingCount === 0) { setPending(null); return; }
    const controller = new AbortController();
    void api.list({ ...target, scope: null, type: null, bucket: "pending", query: null }, { signal: controller.signal, timeoutMilliseconds: 20_000 }).then(value => {
      if (!controller.signal.aborted) setPending(value.status === "ok" ? value.items : []);
    }, () => { if (!controller.signal.aborted) setPending([]); });
    return () => controller.abort();
  }, [api, listing]);

  // A refusal of the host comes with its own words, shown under the notice.
  const failed = (key: SettingsNotice["key"]) => (_status: string, message?: string | null): SettingsNotice => ({ key, intent: "danger", detail: message ?? null });
  const act = (call: () => Promise<Reply>, success: SettingsNotice["key"], failure: SettingsNotice["key"]) =>
    mutate(async () => { const reply = await call(); return { status: reply.status, message: reply.errorMessage ?? null }; }, success,
      (status, message) => status === "stale_epoch" || status === "unavailable" ? null : failed(failure)(status, message));
  const id = (item: MemoryRecordDto) => ({ ...target, scope: item.scope, id: item.id });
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
    }, undefined, (status, message) => status === "stale_epoch" ? null : { key: "The hygiene check did not run.", intent: "warning", detail: message ?? null });
    if (ran) setNotice(found === 0 ? { key: "The hygiene check found nothing to tidy.", intent: "success" }
      : found === 1 ? { key: "The hygiene check made 1 proposal.", intent: "success" } : { key: "The hygiene check made {count} proposals.", intent: "success", values: { count: found } });
  }
  const disabled = listing ? memoryDisabledReasons(listing) : [];

  return <SettingsPage className="memory-settings" label={t("Memory")} group="Agent & models" title="Memory"
    description="What CodeAlta remembers for you across sessions and providers, in files you can read and edit." notice={notice} loading={loading} busy={busy} onReload={reload}>
    {!listing || !settings ? <SettingsUnavailable loading={loading} icon="memory" title="Memory settings unavailable" /> : <>
      <SettingsFileLocations files={files} disabled={busy} icon={location => <AppIcon name={location.id === "user" ? "user" : "memory"} size={11} />} />
      {disabled.length > 0 && <Callout className="memory-disabled" intent="warning" compact icon={<AppIcon name="warning" size={16} className="bp6-icon" />} role="note" data-reasons={disabled.join(" ")}>
        {disabled.includes("global") ? t("Memory is off: sessions neither read nor save memories. What is kept below stays on this computer.")
          : disabled.includes("space") && disabled.includes("project") ? t("Memory is off in this space and in the selected project: their sessions neither read nor save memories.")
          : disabled.includes("space") ? t("Memory is off in this space: its sessions neither read nor save memories. Turn it on in the settings of the space.")
          : t("Memory is off in {project}: its configuration file turns it off, and its sessions neither read nor save memories.", { project: project?.name ?? "" })}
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
        <MemoryControls overview={listing} settings={settings} busy={busy} onSave={saveSettings} />
      </div> : <div className="memory-panel" role="tabpanel" id="memory-panel" aria-labelledby="memory-tab-memories" data-memory-panel="memories">
        <MemoryPendingBanner count={pendingCount} items={pending} busy={busy}
          onAccept={item => void act(() => api.acceptPending(id(item), { timeoutMilliseconds: 30_000 }), "The memory was accepted.", "The memory could not be accepted.")}
          onReject={item => void act(() => api.rejectPending(id(item), { timeoutMilliseconds: 30_000 }), "The memory was rejected and deleted.", "The memory could not be rejected.")} />
        <MemoryExplorer api={api} target={target} overview={listing} revision={listing} busy={busy} canPromote={!!project}
          onNew={scope => setOpened({ kind: "edit", item: null, scope })} onEdit={item => setOpened({ kind: "edit", item, scope: item.scope })}
          onPromote={item => setOpened({ kind: "promote", item })}
          onDelete={item => void act(() => api.delete(id(item), { timeoutMilliseconds: 30_000 }), "Moved to the Trash.", "The memory could not be moved to the Trash.")}
          onRestore={item => void act(() => api.restore(id(item), { timeoutMilliseconds: 30_000 }), "The memory was restored.", "The memory could not be restored.")} />
        <div className="memory-maintenance" data-import={listing.claudeImportAvailable || undefined}>
        <MemoryHygienePanel proposals={listing.proposals} log={listing.recentLog} busy={busy} available={disabled.length === 0} hasProject={!!listing.projectKey}
          onRun={scope => void runHygiene(scope)}
          onAccept={proposal => void act(() => api.acceptProposal({ ...target, scope: proposal.scope, proposalId: proposal.id }, { timeoutMilliseconds: 30_000 }),
            "The proposal was applied.", "The proposal could not be applied.")}
          onReject={proposal => void act(() => api.rejectProposal({ ...target, scope: proposal.scope, proposalId: proposal.id }, { timeoutMilliseconds: 30_000 }),
            "The proposal was rejected.", "The proposal could not be rejected.")} />
        {listing.claudeImportAvailable && <MemoryImportPanel api={api} target={target} busy={busy} onImported={count => {
          setNotice(count === 0 ? null : count === 1 ? { key: "1 memory was imported.", intent: "success" } : { key: "{count} memories were imported.", intent: "success", values: { count } });
          reload();
        }} />}
        </div>
      </div>}
    </>}
    {opened?.kind === "edit" && <MemoryEditorModal api={api} target={target} item={opened.item} scope={opened.scope} hasProject={!!listing?.projectKey}
      onClose={() => setOpened(null)} onSaved={() => { setOpened(null); setNotice({ key: "Saved.", intent: "success" }); reload(); }} />}
    {opened?.kind === "promote" && project && <MemoryPromoteModal api={api} target={target} item={opened.item} projectName={project.name}
      onClose={() => setOpened(null)} onApplied={(path, moved) => {
        setOpened(null);
        setNotice({ key: moved ? "Promoted to {path}. The memory is in the Trash; review the change before you commit it." : "Promoted to {path}. Review the change before you commit it.",
          intent: "success", values: { path } });
        reload(); onPromoted?.(project.id, path);
      }} />}
  </SettingsPage>;
}
