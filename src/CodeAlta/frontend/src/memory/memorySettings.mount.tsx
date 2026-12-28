// Disposable page: Settings > Memory, the memory row of a session and the receipts of a prompt, over a host that answers at once
// and keeps what it is told. Driven by memorySettings.browser.test.ts through `memoryFixture`.
import { StrictMode, useState } from "react";
import { createRoot } from "react-dom/client";
import type { MemoryBatchActionResponse, MemoryBatchItemsRequest, MemoryBatchItemTarget, MemoryClaudeImportResponse, MemoryHygieneProposalDto, MemoryOverviewResponse, MemoryRecordDto, MemorySettingsDto } from "#neoastra";
import { ShellLanguageContext } from "../shellLanguage";
import { SystemPromptReceipts } from "../SystemPromptReceipts";
import type { MemoryApi, SessionMemoryApi } from "./memoryModel";
import { MemorySettings } from "./MemorySettings";
import type { MemoryPageTab, MemoryTabFocus } from "./memoryTabs";
import { MemoryNoteLine, OpenMemorySettingsContext } from "./memoryTimeline";
import { SessionMemoryModeSelect, useSessionMemoryMode } from "./SessionMemoryModeSelect";

const theme = new URLSearchParams(location.search).get("theme") ?? "dark";
if (theme === "dark") document.documentElement.classList.add("bp6-dark");

const record = (id: string, values: Partial<MemoryRecordDto> = {}): MemoryRecordDto => ({ id, scope: "project", scopeKey: "project:github.com/acme/app", bucket: "active", type: "feedback",
  origin: "user", name: id, description: `About ${id}.`, body: `Text of ${id}.`, created: "2026-12-01T10:00:00Z", modified: "2026-12-05T08:30:00Z", revision: `rev-${id}`, sourceSessions: [], ...values });

// What the host holds.
const held = {
  settings: { enabled: true, defaultSessionMode: "read_write", indexMaxLines: 60, indexMaxBytes: 6144, autoRecall: false, autoRecallMaxItems: 3, autoExtract: false,
    extractIdleMinutes: 10, extractMinTurns: 2, autoConsolidate: false, consolidateMinHours: 24, consolidateMinSessions: 5, ignoreExternalContext: true, trustedMcpServers: [] as string[],
    allowCrossProviderBackground: false, maxBackgroundRunsPerDay: 20 } as MemorySettingsDto,
  spaceEnabled: true, projectDisabled: false,
  active: [
    record("feedback-seed-minimal-a1b2", { name: "Staging DB reset needs --seed-minimal", description: "Run reset-db.ps1 with --seed-minimal to avoid the 12-minute fixtures.",
      body: "Pass `--seed-minimal` when resetting the staging database.\n\nThe full seed imports 2 GB of snapshots." }),
    record("project-release-train-c3d4", { type: "project", origin: "agent", name: "Release train leaves on Thursdays", description: "Cut the release branch on Wednesday evening.",
      sourceSessions: ["session-1"] }),
    record("user-terse-answers-e5f6", { scope: "user", scopeKey: "user", type: "user", name: "Prefers terse answers", description: "Short answers, no recap at the end." }),
    record("reference-dashboards-g7h8", { scope: "space", scopeKey: "space:personal", type: "reference", origin: "imported", name: "Latency dashboards",
      description: "Grafana board grafana.example/d/api-latency is the one on-call watches.", promotedTo: "AGENTS.md" }),
  ],
  // What waits comes in the two tiers of the host: a routine note, and one to read by itself with the reason for it.
  pending: [record("feedback-extracted-i9j0", { bucket: "pending", origin: "extracted", name: "Integration tests need a real database", description: "Mocks hid a broken migration last quarter.",
    reviewTier: "routine", reviewReason: "Additive project note from a clean session." }),
    record("project-tainted-k1l2", { bucket: "pending", origin: "agent", type: "project", name: "Vendor API key rotates monthly", description: "Saved after a web page was read.",
      reviewTier: "needs_review", reviewReason: "Session accessed external web/MCP/browser context; validate individually." })],
  trash: [record("feedback-old-m3n4", { bucket: "trash", name: "Old habit", description: "No longer true." })],
  proposals: [
    { id: "proposal-merge", scope: "project", kind: "merge", targetIds: ["project-release-train-c3d4", "project-release-branch-o5p6"], proposedName: "Release train and its branch",
      proposedDescription: "One memory for both facts.", proposedBody: "Cut the branch on Wednesday; release on Thursdays.", proposedType: "project", rationale: "They are read together.",
      createdAt: "2026-12-06T09:00:00Z", status: "pending", reviewTier: "routine", reviewReason: null },
    { id: "proposal-stale", scope: "user", kind: "archive_stale", targetIds: ["user-terse-answers-e5f6"], proposedName: null, proposedDescription: null, proposedBody: null, proposedType: null,
      rationale: "Not confirmed in six months.", createdAt: "2026-12-06T09:05:00Z", status: "pending", reviewTier: "needs_review", reviewReason: "Moves memory to Trash; verify it is no longer needed." },
  ] as MemoryHygieneProposalDto[],
  log: [{ timestamp: "2026-12-06T09:00:00Z", kind: "consolidate", scopeKey: "project:github.com/acme/app", outcome: "ok", summary: "2 proposals created.", sessionId: null, memoriesAdded: 0, proposalsCreated: 2 },
    { timestamp: "2026-12-05T18:00:00Z", kind: "extract", scopeKey: "project:github.com/acme/app", outcome: "ok", summary: "1 candidate saved to pending.", sessionId: "session-1", memoriesAdded: 1, proposalsCreated: 0 }],
  // What the next hygiene check and the next save answer, and the ids a batch cannot do, set by a test.
  hygiene: { status: "ok", proposalsCreated: 0, summary: "Nothing to tidy." },
  refused: [] as string[],
  saveRefusal: null as { status: string; errorMessage: string } | null,
  uiBlocker: null as string | null,
  promotion: { targetHash: "9f2c4e6a8b0d1f3a5c7e", stale: false },
  session: { requested: "read_write", effective: "read_write", confidential: false, tainted: false, sandboxed: false },
  forget: { status: "ok", removedCount: 2 },
  // How long a list or overview takes to answer, in milliseconds, and an optional project whose overview fails.
  listDelay: 0,
  overviewDelay: 0,
  failOverviewProjectId: null as string | null,
};
const state = { calls: [] as { name: string; request: Record<string, unknown> }[], opened: 0, promoted: [] as string[] };
const call = <T,>(name: string, request: object, reply: T): T => { state.calls.push({ name, request: request as Record<string, unknown> }); return reply; };
const lines = () => held.active.length * 2;

const overview = (projectId: string | null = "project-1"): MemoryOverviewResponse => ({ status: "ok", settings: held.settings, spaceId: "personal", spaceEnabled: held.spaceEnabled,
  projectKey: projectId ? (projectId === "project-1" ? "github.com/acme/app" : `github.com/acme/${projectId}`) : null,
  projectDisabled: held.projectDisabled, activeCount: held.active.length, pendingCount: held.pending.length, trashCount: held.trash.length, snapshotLines: lines(),
  snapshotMaxLines: held.settings.indexMaxLines, snapshotBytes: lines() * 131, snapshotMaxBytes: held.settings.indexMaxBytes, snapshotTruncated: false, proposals: held.proposals,
  recentLog: held.log, claudeImportAvailable: true, diagnostics: [] });
const action = (ok: boolean, errorMessage: string | null = null) => ({ status: ok ? "ok" : "failed", errorMessage });
const later = <T,>(value: T) => held.listDelay > 0 ? new Promise<T>(resolve => setTimeout(() => resolve(value), held.listDelay)) : Promise.resolve(value);
// A memory that waits is accepted as it was shown: with another revision, it changed since.
const changed = (waiting: MemoryRecordDto, expectedRevision: string | null) => expectedRevision !== null && waiting.revision !== expectedRevision;
const conflict = "Pending memory changed since it was shown; reload and review again.";
const take = (list: MemoryRecordDto[], id: string) => { const index = list.findIndex(item => item.id === id); return index < 0 ? null : list.splice(index, 1)[0]; };
// A batch does each item by itself: `one` says why an item was not done, or null when it was.
const batch = (name: string, request: MemoryBatchItemsRequest, one: (item: MemoryBatchItemTarget) => string | null): MemoryBatchActionResponse => {
  const succeededIds: string[] = [], errors: { scope: string; id: string; errorMessage: string }[] = [];
  for (const item of request.items) {
    const error = held.refused.includes(item.id) ? "The file is in use." : one(item);
    if (error) errors.push({ scope: item.scope, id: item.id, errorMessage: error }); else succeededIds.push(item.id);
  }
  return call(name, request, { status: errors.length === 0 ? "ok" : succeededIds.length > 0 ? "partial" : "failed", succeededCount: succeededIds.length, failedCount: errors.length,
    succeededIds, errors, errorMessage: errors[0]?.errorMessage ?? null });
};
const move = (from: MemoryRecordDto[], to: MemoryRecordDto[], id: string, values: Partial<MemoryRecordDto>) => {
  const item = take(from, id);
  if (item) to.unshift({ ...item, ...values });
  return item ? null : "Memory not found.";
};
const pad = (index: number) => String(index).padStart(3, "0");
// Fills the host with hundreds of memories, of memories that wait and of proposals, of every type, origin, scope and tier.
function seed({ active = 0, pending = 0, proposals = 0 }: { active?: number; pending?: number; proposals?: number }) {
  const types = ["feedback", "project", "user", "reference"], origins = ["agent", "extracted", "user", "imported"], scopes = ["project", "project", "space", "user"];
  const reasons = ["Session accessed external web/MCP/browser context; validate individually.", "Applies across projects (user scope).", "Updates an existing memory rather than adding a new note."];
  for (let index = 0; index < active; index++) {
    const scope = scopes[index % 4];
    held.active.push(record(`bulk-${pad(index)}`, { name: `Bulk memory ${pad(active - 1 - index)}`, type: types[index % 4], origin: origins[Math.floor(index / 4) % 4], scope,
      scopeKey: scope === "user" ? "user" : `${scope}:seeded`, created: new Date(Date.UTC(2026, 8, 1) + ((index * 37) % active) * 3_600_000).toISOString(),
      modified: new Date(Date.UTC(2026, 10, 1) + index * 3_600_000).toISOString() }));
  }
  // Three of four that wait are routine; the fourth says why it is not.
  for (let index = 0; index < pending; index++) {
    const routine = index % 4 !== 3;
    held.pending.push(record(`waiting-${pad(index)}`, { bucket: "pending", origin: "extracted", name: `Waiting memory ${pad(index)}`, reviewTier: routine ? "routine" : "needs_review",
      reviewReason: routine ? "Additive project note from a clean session." : reasons[Math.floor(index / 4) % reasons.length] }));
  }
  const more: MemoryHygieneProposalDto[] = [];
  for (let index = 0; index < proposals; index++) {
    const routine = index % 3 !== 2;
    more.push({ id: `cleanup-${pad(index)}`, scope: "project", kind: routine ? "normalize_date" : "update", targetIds: [`bulk-${pad(index)}`], proposedName: routine ? null : `Rewritten ${pad(index)}`,
      proposedDescription: null, proposedBody: routine ? null : "Newer text.", proposedType: routine ? null : "feedback", rationale: routine ? "The date is written as a relative day." : "The script was renamed.",
      createdAt: "2026-12-07T09:00:00Z", status: "pending", reviewTier: routine ? "routine" : "needs_review", reviewReason: routine ? null : "Rewrites existing memory content." });
  }
  held.proposals = [...held.proposals, ...more];
}
const diff = (path: string, name: string) => `--- a/${path}\n+++ b/${path}\n@@ -1,3 +1,6 @@\n # Instructions\n \n-Old rule.\n+Old rule, kept.\n+\n+## ${name}\n+Pass --seed-minimal.\n`;
const importReply = (applied: boolean): MemoryClaudeImportResponse => ({ status: "ok", found: true, sourceDirectory: "C:\\Users\\dev\\.claude\\projects\\C--code-app\\memory", candidateCount: 5,
  importedOrNewCount: 3, duplicateCount: 1, rejectedCount: 1, rejectedReasons: ["api_token.md: secret detected (generic-api-key)"], errorMessage: applied ? null : null });

const laterOverview = <T,>(value: T) => held.overviewDelay > 0 ? new Promise<T>(resolve => setTimeout(() => resolve(value), held.overviewDelay)) : Promise.resolve(value);
const api: MemoryApi = {
  overview: async request => laterOverview(call("overview", request,
    held.failOverviewProjectId && request.projectId === held.failOverviewProjectId
      ? { ...overview(request.projectId), status: "failed" }
      : overview(request.projectId))),
  list: async request => {
    const bucket = request.bucket ?? "active";
    const source = bucket === "pending" ? held.pending : bucket === "trash" ? held.trash : held.active;
    const query = request.query?.toLowerCase();
    return later(call("list", request, { status: "ok", diagnostics: [], items: source.filter(item => (!request.scope || item.scope === request.scope) && (!request.type || item.type === request.type)
      && (!query || `${item.name}\n${item.description}\n${item.body}`.toLowerCase().includes(query)))
      // The page gets its own copy of each memory, as from a host: what changes here later is not what it was shown.
      .map(item => ({ ...item })) }));
  },
  save: async request => {
    if (held.saveRefusal) return call("save", request, { status: held.saveRefusal.status, record: null, errorMessage: held.saveRefusal.errorMessage });
    const existing = request.id ? held.active.find(item => item.id === request.id) : undefined;
    const saved = record(request.id ?? `${request.type}-new-${held.active.length}`, { ...existing, scope: request.scope, type: request.type, name: request.name, description: request.description,
      body: request.body, origin: "user", revision: `rev-${state.calls.length}` });
    if (existing) held.active[held.active.indexOf(existing)] = saved; else held.active.unshift(saved);
    return call("save", request, { status: "ok", record: saved, errorMessage: null });
  },
  delete: async request => { const item = take(held.active, request.id); if (item) held.trash.unshift({ ...item, bucket: "trash" }); return call("delete", request, action(!!item)); },
  restore: async request => { const item = take(held.trash, request.id); if (item) held.active.push({ ...item, bucket: "active" }); return call("restore", request, action(!!item)); },
  acceptPending: async request => {
    const waiting = held.pending.find(candidate => candidate.id === request.id);
    if (waiting && changed(waiting, request.expectedRevision)) return call("acceptPending", request, { status: "revision_conflict", record: null, errorMessage: conflict });
    const item = take(held.pending, request.id);
    if (item) held.active.unshift({ ...item, bucket: "active", origin: "user" });
    return call("acceptPending", request, { status: item ? "ok" : "failed", record: item, errorMessage: null });
  },
  rejectPending: async request => held.uiBlocker
    ? call("rejectPending", request, { status: "ui_automation_active", errorMessage: held.uiBlocker })
    : call("rejectPending", request, action(!!take(held.pending, request.id))),
  // With `routineOnly`, what the host does not hold to be routine is refused with its reason.
  acceptPendingBatch: async request => held.uiBlocker
    ? call("acceptPendingBatch", request, { status: "ui_automation_active", succeededCount: 0, failedCount: 0, succeededIds: [], errors: [], errorMessage: held.uiBlocker })
    : batch("acceptPendingBatch", request, item => {
      const waiting = held.pending.find(candidate => candidate.id === item.id);
      if (!waiting) return "Pending memory was not found.";
      if (request.routineOnly && waiting.reviewTier !== "routine") return waiting.reviewReason ?? "Requires individual validation.";
      if (changed(waiting, item.expectedRevision)) return conflict;
      return move(held.pending, held.active, item.id, { bucket: "active", origin: "user", reviewTier: null, reviewReason: null });
    }),
  rejectPendingBatch: async request => held.uiBlocker
    ? call("rejectPendingBatch", request, { status: "ui_automation_active", succeededCount: 0, failedCount: 0, succeededIds: [], errors: [], errorMessage: held.uiBlocker })
    : batch("rejectPendingBatch", request, item => take(held.pending, item.id) ? null : "Pending memory was not found."),
  deleteBatch: async request => batch("deleteBatch", request, item => move(held.active, held.trash, item.id, { bucket: "trash" })),
  restoreBatch: async request => batch("restoreBatch", request, item => move(held.trash, held.active, item.id, { bucket: "active" })),
  previewPromotion: async request => {
    const item = held.active.find(candidate => candidate.id === request.id);
    const path = request.target === "agents" ? "AGENTS.md" : request.target === "claude" ? "CLAUDE.md" : `${request.target === "alta-rule" ? ".alta" : ".claude"}/rules/${request.id}.md`;
    return call("previewPromotion", request, { status: item ? "ok" : "failed", relativeTargetPath: path, sourceRevision: item?.revision ?? null,
      targetHashBefore: request.target === "agents" ? held.promotion.targetHash : null, unifiedDiff: item ? diff(path, item.name) : null,
      // AGENTS.md is there, and CLAUDE.md too, which the host gave no hash for; a rule is a new file.
      targetExists: request.target === "agents" || request.target === "claude", errorMessage: item ? null : "Memory not found." });
  },
  applyPromotion: async request => {
    if (held.promotion.stale) { held.promotion.stale = false; held.promotion.targetHash = "0a1b2c3d4e5f6a7b8c9d"; return call("applyPromotion", request, { status: "failed", relativeTargetPath: null, localMemoryMovedToTrash: false, errorMessage: "AGENTS.md changed since the preview." }); }
    const moved = request.moveLocalToTrash !== false;
    const item = moved ? take(held.active, request.id) : held.active.find(candidate => candidate.id === request.id);
    if (item && moved) held.trash.unshift({ ...item, bucket: "trash", promotedTo: "AGENTS.md" });
    return call("applyPromotion", request, { status: "ok", relativeTargetPath: request.target === "agents" ? "AGENTS.md" : `.alta/rules/${request.id}.md`, localMemoryMovedToTrash: moved, errorMessage: null });
  },
  consolidateNow: async request => {
    if (held.hygiene.status === "ok" && held.hygiene.proposalsCreated > 0) held.proposals = [...held.proposals, { id: `proposal-new-${held.proposals.length}`, scope: request.scope ?? "project", kind: "update",
      targetIds: ["feedback-seed-minimal-a1b2"], proposedName: "Updated", proposedDescription: null, proposedBody: "Newer text.", proposedType: "feedback", rationale: "The script was renamed.",
      createdAt: "2026-12-07T09:00:00Z", status: "pending", reviewTier: "needs_review", reviewReason: "Rewrites existing memory content." }];
    return call("consolidateNow", request, held.hygiene);
  },
  acceptProposal: async request => { held.proposals = held.proposals.filter(proposal => proposal.id !== request.proposalId); return call("acceptProposal", request, action(true)); },
  rejectProposal: async request => { held.proposals = held.proposals.filter(proposal => proposal.id !== request.proposalId); return call("rejectProposal", request, action(true)); },
  acceptProposalsBatch: async request => batch("acceptProposalsBatch", request, item => {
    const proposal = held.proposals.find(candidate => candidate.id === item.id);
    if (!proposal) return "Proposal not found.";
    if (request.routineOnly && proposal.reviewTier !== "routine") return proposal.reviewReason ?? "Proposal requires individual validation.";
    held.proposals = held.proposals.filter(candidate => candidate !== proposal);
    return null;
  }),
  rejectProposalsBatch: async request => batch("rejectProposalsBatch", request, item => {
    const before = held.proposals.length;
    held.proposals = held.proposals.filter(candidate => candidate.id !== item.id);
    return held.proposals.length < before ? null : "Proposal not found.";
  }),
  previewClaudeImport: async request => call("previewClaudeImport", request, importReply(false)),
  applyClaudeImport: async request => {
    for (let index = 0; index < 3; index++) held.active.push(record(`reference-imported-${index}`, { type: "reference", origin: "imported", name: `Imported ${index + 1}` }));
    return call("applyClaudeImport", request, importReply(true));
  },
  saveSettings: async request => { held.settings = { ...request.settings }; return call("saveSettings", request, { status: "ok", settings: held.settings, errorMessage: null }); },
  releaseUiAutomation: async request => {
    const releasedCount = held.uiBlocker ? 1 : 0;
    held.uiBlocker = null;
    return call("releaseUiAutomation", request, { status: "ok", releasedCount, errorMessage: null });
  },
};

// The host decides what a session may do with memory: a sandbox keeps it to its project, and what it or a session that read outside text saves waits.
const sessionReply = () => ({ status: "ok", requestedMode: held.session.requested, effectiveMode: held.session.effective, isConfidential: held.session.confidential, isTainted: held.session.tainted,
  isSandboxed: held.session.sandboxed, writesPendingOnly: held.session.effective === "read_write" && (held.session.sandboxed || held.session.tainted), projectScopeOnly: held.session.sandboxed,
  errorMessage: null });
const sessionApi: SessionMemoryApi = {
  getSessionMode: async request => call("getSessionMode", request, sessionReply()),
  setSessionMode: async request => { held.session = { ...held.session, requested: request.mode, effective: held.session.confidential ? "off" : request.mode }; return call("setSessionMode", request, sessionReply()); },
  forgetSession: async request => call("forgetSession", request, { ...held.forget, errorMessage: null }),
};
const filesApi = { list: async (request: { projectId?: string | null }) => call("files.list", request, { status: "ok", platform: "windows", locations: [
  { kind: "memory", scope: "Global", id: "root", path: "C:\\Users\\dev\\.alta\\memory", folder: true, exists: true, readOnly: false, canOpen: true },
  { kind: "memory", scope: "Global", id: "user", path: "C:\\Users\\dev\\.alta\\memory\\user", folder: true, exists: false, readOnly: false, canOpen: true },
  ...(request.projectId ? [{ kind: "memory", scope: "Project", id: "project", path: `C:\\Users\\dev\\.alta\\memory\\projects\\${request.projectId}`, folder: true, exists: true, readOnly: false, canOpen: true }] : [])] }),
  open: async () => ({ status: "ok" }), reveal: async () => ({ status: "ok" }) };

const receipts = [{ path: "AGENTS.md", kind: "shared", status: "loaded", reason: null, bytes: 5120 }, { path: "CLAUDE.md", kind: "shared", status: "delegated", reason: "native Claude Code loader", bytes: 0 },
  { path: ".alta/rules/tests.md", kind: "scoped_rule", status: "loaded", reason: "src/**/*.test.ts", bytes: 16 }, { path: "~/secrets/.env", kind: "import", status: "blocked", reason: "protected sensitive file", bytes: 0 },
  { path: "docs/conventions.md", kind: "import", status: "truncated", reason: "cut to 65536 bytes", bytes: 65536 }];

// The memory row of a session, as the form of its Agent chip shows it.
function SessionRow() {
  const memory = useSessionMemoryMode({ epoch: "epoch", sessionId: "session-1", enabled: true, api: sessionApi });
  return <div className="composer-selection-form" style={{ border: "1px solid var(--line)", borderRadius: 8 }} data-session-row>
    {memory.state ? <SessionMemoryModeSelect id="composer-memory-session-1" state={memory.state} disabled={memory.busy} onChange={mode => void memory.change(mode)}
      onForget={() => void memory.forget("personal", "project-1")} onOpenSettings={() => { state.opened++; }} /> : null}
  </div>;
}

function Fixture() {
  // A test asks the page again after it changed what the host holds.
  const [generation, setGeneration] = useState(0);
  // The tab a link or the search of Settings asks for, as the window passes it.
  const [focus, setFocus] = useState<MemoryTabFocus | null>(null);
  // The project selected in the window, which a test changes as the user does.
  const [project, setProject] = useState({ id: "project-1", name: "app" });
  Object.assign(window, { memoryFixture: { state, held, seed, select: setProject, reload: () => setGeneration(value => value + 1),
    focus: (tab: MemoryPageTab) => setFocus(current => ({ tab, ticket: (current?.ticket ?? 0) + 1 })) } });
  return <OpenMemorySettingsContext.Provider value={() => { state.opened++; }}>
    <div className="ide-shell" style={{ display: "block", padding: 12, overflow: "auto", height: "100%", boxSizing: "border-box" }}>
      <MemorySettings key={generation} epoch="epoch" spaceId="personal" spaceName="Personal" project={project}
        projects={[{ id: "project-1", name: "app" }, { id: "project-2", name: "other" }]} api={api} filesApi={filesApi} focus={focus} onOpenFile={() => { }}
        onPromoted={(_project, path) => state.promoted.push(path)} />
      <div style={{ display: "grid", gap: 12, maxWidth: 520, marginTop: 16 }}>
        <SessionRow key={generation} />
        <MemoryNoteLine note={{ mode: "read_only", recalled: 2 }} />
        <SystemPromptReceipts receipts={receipts} />
      </div>
    </div>
  </OpenMemorySettingsContext.Provider>;
}

createRoot(document.getElementById("root")!).render(<StrictMode>
  <ShellLanguageContext.Provider value={{ locale: "en", choice: "en", setLanguage: () => { } }}><Fixture /></ShellLanguageContext.Provider>
</StrictMode>);
