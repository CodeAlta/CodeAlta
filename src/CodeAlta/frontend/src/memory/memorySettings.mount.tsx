// Disposable page: Settings > Memory, the memory row of a session and the receipts of a prompt, over a host that answers at once
// and keeps what it is told. Driven by memorySettings.browser.test.ts through `memoryFixture`.
import { StrictMode, useState } from "react";
import { createRoot } from "react-dom/client";
import type { MemoryClaudeImportResponse, MemoryHygieneProposalDto, MemoryOverviewResponse, MemoryRecordDto, MemorySettingsDto } from "#neoastra";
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
  pending: [record("feedback-extracted-i9j0", { bucket: "pending", origin: "extracted", name: "Integration tests need a real database", description: "Mocks hid a broken migration last quarter." }),
    record("project-tainted-k1l2", { bucket: "pending", origin: "agent", type: "project", name: "Vendor API key rotates monthly", description: "Saved after a web page was read." })],
  trash: [record("feedback-old-m3n4", { bucket: "trash", name: "Old habit", description: "No longer true." })],
  proposals: [
    { id: "proposal-merge", scope: "project", kind: "merge", targetIds: ["feedback-seed-minimal-a1b2", "project-release-train-c3d4"], proposedName: "Staging and release notes",
      proposedDescription: "One memory for both facts.", proposedBody: "Seed minimally; release on Thursdays.", proposedType: "project", rationale: "They are read together.",
      createdAt: "2026-12-06T09:00:00Z", status: "pending" },
    { id: "proposal-stale", scope: "user", kind: "archive_stale", targetIds: ["user-terse-answers-e5f6"], proposedName: null, proposedDescription: null, proposedBody: null, proposedType: null,
      rationale: "Not confirmed in six months.", createdAt: "2026-12-06T09:05:00Z", status: "pending" },
  ] as MemoryHygieneProposalDto[],
  log: [{ timestamp: "2026-12-06T09:00:00Z", kind: "consolidate", scopeKey: "project:github.com/acme/app", outcome: "ok", summary: "2 proposals created.", sessionId: null, memoriesAdded: 0, proposalsCreated: 2 },
    { timestamp: "2026-12-05T18:00:00Z", kind: "extract", scopeKey: "project:github.com/acme/app", outcome: "ok", summary: "1 candidate saved to pending.", sessionId: "session-1", memoriesAdded: 1, proposalsCreated: 0 }],
  // What the next hygiene check and the next save answer, set by a test.
  hygiene: { status: "ok", proposalsCreated: 0, summary: "Nothing to tidy." },
  saveRefusal: null as { status: string; errorMessage: string } | null,
  promotion: { targetHash: "9f2c4e6a8b0d1f3a5c7e", stale: false },
  session: { requested: "read_write", effective: "read_write", confidential: false, tainted: false },
};
const state = { calls: [] as { name: string; request: Record<string, unknown> }[], opened: 0, promoted: [] as string[] };
const call = <T,>(name: string, request: object, reply: T): T => { state.calls.push({ name, request: request as Record<string, unknown> }); return reply; };
const lines = () => held.active.length * 2;

const overview = (): MemoryOverviewResponse => ({ status: "ok", settings: held.settings, spaceId: "personal", spaceEnabled: held.spaceEnabled, projectKey: "github.com/acme/app",
  projectDisabled: held.projectDisabled, activeCount: held.active.length, pendingCount: held.pending.length, trashCount: held.trash.length, snapshotLines: lines(),
  snapshotMaxLines: held.settings.indexMaxLines, snapshotBytes: lines() * 131, snapshotMaxBytes: held.settings.indexMaxBytes, snapshotTruncated: false, proposals: held.proposals,
  recentLog: held.log, claudeImportAvailable: true, diagnostics: [] });
const action = (ok: boolean, errorMessage: string | null = null) => ({ status: ok ? "ok" : "failed", errorMessage });
const take = (list: MemoryRecordDto[], id: string) => { const index = list.findIndex(item => item.id === id); return index < 0 ? null : list.splice(index, 1)[0]; };
const diff = (path: string, name: string) => `--- a/${path}\n+++ b/${path}\n@@ -1,3 +1,6 @@\n # Instructions\n \n-Old rule.\n+Old rule, kept.\n+\n+## ${name}\n+Pass --seed-minimal.\n`;
const importReply = (applied: boolean): MemoryClaudeImportResponse => ({ status: "ok", found: true, sourceDirectory: "C:\\Users\\dev\\.claude\\projects\\C--code-app\\memory", candidateCount: 5,
  importedOrNewCount: 3, duplicateCount: 1, rejectedCount: 1, rejectedReasons: ["api_token.md: secret detected (generic-api-key)"], errorMessage: applied ? null : null });

const api: MemoryApi = {
  overview: async request => call("overview", request, overview()),
  list: async request => {
    const bucket = request.bucket ?? "active";
    const source = bucket === "pending" ? held.pending : bucket === "trash" ? held.trash : held.active;
    const query = request.query?.toLowerCase();
    return call("list", request, { status: "ok", diagnostics: [], items: source.filter(item => (!request.scope || item.scope === request.scope) && (!request.type || item.type === request.type)
      && (!query || `${item.name}\n${item.description}\n${item.body}`.toLowerCase().includes(query))) });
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
    const item = take(held.pending, request.id);
    if (item) held.active.unshift({ ...item, bucket: "active", origin: "user" });
    return call("acceptPending", request, { status: item ? "ok" : "failed", record: item, errorMessage: null });
  },
  rejectPending: async request => call("rejectPending", request, action(!!take(held.pending, request.id))),
  previewPromotion: async request => {
    const item = held.active.find(candidate => candidate.id === request.id);
    const path = request.target === "agents" ? "AGENTS.md" : request.target === "claude" ? "CLAUDE.md" : `${request.target === "alta-rule" ? ".alta" : ".claude"}/rules/${request.id}.md`;
    return call("previewPromotion", request, { status: item ? "ok" : "failed", relativeTargetPath: path, sourceRevision: item?.revision ?? null,
      targetHashBefore: request.target === "agents" ? held.promotion.targetHash : null, unifiedDiff: item ? diff(path, item.name) : null, errorMessage: item ? null : "Memory not found." });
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
      createdAt: "2026-12-07T09:00:00Z", status: "pending" }];
    return call("consolidateNow", request, held.hygiene);
  },
  acceptProposal: async request => { held.proposals = held.proposals.filter(proposal => proposal.id !== request.proposalId); return call("acceptProposal", request, action(true)); },
  rejectProposal: async request => { held.proposals = held.proposals.filter(proposal => proposal.id !== request.proposalId); return call("rejectProposal", request, action(true)); },
  previewClaudeImport: async request => call("previewClaudeImport", request, importReply(false)),
  applyClaudeImport: async request => {
    for (let index = 0; index < 3; index++) held.active.push(record(`reference-imported-${index}`, { type: "reference", origin: "imported", name: `Imported ${index + 1}` }));
    return call("applyClaudeImport", request, importReply(true));
  },
  saveSettings: async request => { held.settings = { ...request.settings }; return call("saveSettings", request, { status: "ok", settings: held.settings, errorMessage: null }); },
};

const sessionReply = () => ({ status: "ok", requestedMode: held.session.requested, effectiveMode: held.session.effective, isConfidential: held.session.confidential, isTainted: held.session.tainted, errorMessage: null });
const sessionApi: SessionMemoryApi = {
  getSessionMode: async request => call("getSessionMode", request, sessionReply()),
  setSessionMode: async request => { held.session = { ...held.session, requested: request.mode, effective: held.session.confidential ? "off" : request.mode }; return call("setSessionMode", request, sessionReply()); },
  forgetSession: async request => call("forgetSession", request, { status: "ok", removedCount: 2, errorMessage: null }),
};
const filesApi = { list: async () => ({ status: "ok", platform: "windows", locations: [
  { kind: "memory", scope: "Global", id: "root", path: "C:\\Users\\dev\\.alta\\memory", folder: true, exists: true, readOnly: false, canOpen: true },
  { kind: "memory", scope: "Global", id: "user", path: "C:\\Users\\dev\\.alta\\memory\\user", folder: true, exists: false, readOnly: false, canOpen: true }] }),
  open: async () => ({ status: "ok" }), reveal: async () => ({ status: "ok" }) };

const receipts = [{ path: "AGENTS.md", kind: "shared", status: "loaded", reason: null, bytes: 5120 }, { path: "CLAUDE.md", kind: "shared", status: "delegated", reason: "native Claude Code loader", bytes: 0 },
  { path: ".alta/rules/tests.md", kind: "scoped_rule", status: "loaded", reason: "src/**/*.test.ts", bytes: 16 }, { path: "~/secrets/.env", kind: "import", status: "blocked", reason: "protected sensitive file", bytes: 0 }];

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
  Object.assign(window, { memoryFixture: { state, held, reload: () => setGeneration(value => value + 1),
    focus: (tab: MemoryPageTab) => setFocus(current => ({ tab, ticket: (current?.ticket ?? 0) + 1 })) } });
  return <OpenMemorySettingsContext.Provider value={() => { state.opened++; }}>
    <div className="ide-shell" style={{ display: "block", padding: 12, overflow: "auto", height: "100%", boxSizing: "border-box" }}>
      <MemorySettings key={generation} epoch="epoch" spaceId="personal" project={{ id: "project-1", name: "app" }} api={api} filesApi={filesApi} focus={focus} onOpenFile={() => { }}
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
