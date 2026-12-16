// Disposable browser fixture mounting ExplorerCardFeed (flattened cross-project + Chats cards) under StrictMode.
import { StrictMode, useEffect, useMemo, useState } from "react";
import { keepOrder } from "../calmOrder";
import { useCalmOrder } from "./useCalmOrder";
import { flushSync } from "react-dom";
import { createRoot } from "react-dom/client";
import type { WorkspaceProject, WorkspaceSession } from "#neoastra";
import type { Label } from "../labels/labels";
import { ProviderBrandsContext, type ProviderBrands } from "../ProviderIcon";
import { ExplorerCardFeed } from "./SessionCard";
import type { SessionLiveFlags } from "./sessionCards";

document.documentElement.classList.add("bp6-dark");
const root = createRoot(document.getElementById("root")!);

const now = Date.parse("2026-12-06T12:00:00Z");

const projects: readonly WorkspaceProject[] = [
  { id: "proj-1", name: "CodeAlta", path: "/code/CodeAlta", archived: false },
  { id: "proj-2", name: "markdig", path: "/code/markdig", archived: false },
];

const projLabels: readonly Label[] = [
  { id: "pl-1", name: "CodeAlta", icon: "code", color: "#9881f3", description: null, order: 0, parent: null, space: "default", favorite: false, projectIds: ["proj-1"] },
  { id: "pl-2", name: "Parsers", icon: "braces", color: "#32a467", description: null, order: 1, parent: null, space: "default", favorite: false, projectIds: ["proj-2"] },
];

const sessLabels: readonly Label[] = [
  { id: "feat", name: "feature", icon: "sparkles", color: "#4c90f0", description: null, order: 0, parent: null, space: "default", favorite: false, forSessions: true, projectIds: [] },
  { id: "urgent", name: "urgent", icon: "bug", color: "#e76a6e", description: null, order: 1, parent: null, space: "default", favorite: false, forSessions: true, projectIds: [] },
];

const brands: ProviderBrands = new Map([
  ["claude-code", { key: "claude-code", type: "claude-code", name: "Claude Code" }],
  ["codex", { key: "codex", type: "codex", name: "Codex" }],
  ["gemini", { key: "gemini", type: "google-genai", name: "Gemini" }],
]);

const makeSession = (id: string, projectId: string | null, over: Partial<WorkspaceSession> = {}): WorkspaceSession => ({
  id,
  title: over.title ?? `Session ${id}`,
  fullTitle: over.title ?? `Session ${id}`,
  fullTitleTruncated: false,
  parentSessionId: null,
  scopeKind: projectId === null ? "global" : "project",
  projectId,
  lineageIssue: null,
  createdAt: "2026-12-06T10:00:00Z",
  workspacePath: projectId === null ? "/home" : `/${projectId}`,
  providerKey: "claude-code",
  updatedAt: "2026-12-06T11:45:00Z",
  messageCount: 4,
  automationId: null,
  worktreePath: null,
  worktreeRoot: null,
  worktreeName: null,
  worktreeMissing: false,
  forkedFromSessionId: null,
  forkedFromTitle: null,
  forkKind: null,
  forkTurnCount: 0,
  rewindCount: 0,
  spaceId: "default",
  archived: false,
  archivedAt: null,
  ...over,
});

const sessions: WorkspaceSession[] = [
  // Newest idle chat
  makeSession("chat-1", null, {
    title: "Architecture notes for compact Explorer sidebar cards",
    providerKey: "gemini",
    modelId: "gemini-4-neon",
    reasoningEffort: "high",
    updatedAt: "2026-12-06T11:58:00Z",
    labels: ["feat"],
  }),
  // Active running session in proj-1 (most-recent-first keeps newer chat-1 above while active p-parent stands out crisply)
  makeSession("p-parent", "proj-1", {
    title: "Implement compact card view mode in the Explorer sidebar with smart sub-session status",
    providerKey: "claude-code",
    modelId: "claude-opus-5.5",
    reasoningEffort: "xhigh",
    updatedAt: "2026-12-06T11:40:00Z",
    labels: ["feat", "urgent"],
  }),
  makeSession("p-child-1", "proj-1", {
    title: "Review implementation with codex model",
    parentSessionId: "p-parent",
    providerKey: "codex",
    modelId: "gpt-6.2-astra",
    reasoningEffort: "high",
    updatedAt: "2026-12-06T11:41:00Z",
    labels: ["urgent"],
  }),
  makeSession("p-child-2", "proj-1", {
    title: "Verify light and dark theme visual contrast",
    parentSessionId: "p-parent",
    providerKey: "claude-code",
    modelId: "claude-sonnet-5.5",
    reasoningEffort: "medium",
    updatedAt: "2026-12-06T11:42:00Z",
    labels: ["feat"],
  }),
  // Idle session in proj-2 with project label "Parsers"
  makeSession("p2-idle", "proj-2", {
    title: "Research Markdig inline parser ordering",
    providerKey: "codex",
    modelId: "gpt-6.1-sol",
    reasoningEffort: "low",
    updatedAt: "2026-12-06T11:10:00Z",
  }),
];

const idle: SessionLiveFlags = { waiting: false, running: false, failed: false, background: 0, unread: false };
const liveMap: Record<string, SessionLiveFlags> = {
  "p-parent": { ...idle, running: true },
  "p-child-1": { ...idle, running: true },
  "p-child-2": { ...idle, waiting: true },
  "chat-1": { ...idle, unread: true },
};

const state = {
  actions: [] as { id: string; scope: string | null; action: string }[],
  filter: "",
};

function FixtureApp({ width, initialFilter }: { width: number; initialFilter: string }) {
  const [selectedId, setSelectedId] = useState<string | null>("p-parent");
  const [expanded, setExpanded] = useState<ReadonlySet<string>>(() => new Set());
  const [filterFolded, setFilterFolded] = useState<ReadonlySet<string>>(() => new Set());
  const [filter, setFilter] = useState(initialFilter);
  const words = filter.trim().split(/\s+/).filter(Boolean);

  return (
    <ProviderBrandsContext.Provider value={brands}>
      <div className="ide-shell" style={{ width, height: 600, display: "flex" }}>
        <aside id="project-rail" className="project-rail" data-view-mode="cards" style={{ width: "100%" }}>
          <input
            id="fixture-filter"
            value={filter}
            onChange={e => {
              setFilter(e.target.value);
              if (!e.target.value.trim()) setFilterFolded(new Set());
            }}
          />
          <aside className="session-rail session-cards-rail">
            <ExplorerCardFeed
              sessions={sessions}
              lineageSessions={sessions}
              projects={projects}
              projectLabelsAll={projLabels}
              sessionLabelsAll={sessLabels}
              selectedSessionId={selectedId}
              flagsOf={s => liveMap[s.id] ?? idle}
              collapsed={id => (words.length > 0 ? filterFolded.has(id) : !expanded.has(id))}
              toggleSubSessions={(s, nextCollapsed) => {
                if (words.length > 0) {
                  setFilterFolded(prev => {
                    const next = new Set(prev);
                    if (nextCollapsed) next.add(s.id); else next.delete(s.id);
                    return next;
                  });
                } else {
                  setExpanded(prev => {
                    const next = new Set(prev);
                    if (nextCollapsed) next.delete(s.id); else next.add(s.id);
                    return next;
                  });
                }
              }}
              extraSub={() => 0}
              moreSub={() => {}}
              fewerSub={() => {}}
              limit={20}
              subLimit={6}
              omittedTotal={0}
              unreachable={false}
              extended={false}
              onMore={() => {}}
              onFewer={() => {}}
              filterWords={words}
              now={now}
              access={() => ({ rename: true, delete: true, fork: true, archive: true, move: true })}
              onAction={(s, scope, action) => {
                state.actions.push({ id: s.id, scope, action });
                if (action === "open") setSelectedId(s.id);
              }}
            />
          </aside>
        </aside>
      </div>
    </ProviderBrandsContext.Provider>
  );
}

// The rail projections memoize by snapshot and calm tick, not by the filter applied afterwards.
function CalmRail({ filter, bumped }: { filter: string; bumped: boolean }) {
  const calm = useCalmOrder(filter);
  const latest = useMemo(() => bumped ? ["b", "a"] : ["a", "b"], [bumped]);
  const shown = useMemo(() => keepOrder(latest, calm.held), [latest, calm.tick]);
  useEffect(() => calm.shown(shown, latest), [shown, latest, calm.shown]);
  return <div id="rail" {...calm.handlers}>{shown.join("")}</div>;
}

const fixture = {
  state,
  rail(filter: string, bumped: boolean) {
    flushSync(() => root.render(<StrictMode><CalmRail filter={filter} bumped={bumped} /></StrictMode>));
    return document.getElementById("rail")!.textContent;
  },
  render(width = 240, theme: "dark" | "light" = "dark", filter = "") {
    state.actions.length = 0;
    state.filter = filter;
    document.documentElement.classList.toggle("bp6-dark", theme === "dark");
    document.documentElement.dataset.theme = theme;
    flushSync(() => root.render(<StrictMode><FixtureApp key={`${width}:${theme}:${filter}`} width={width} initialFilter={filter} /></StrictMode>));
  },
  clear() { flushSync(() => root.render(null)); },
};

Object.assign(window, { cardsFixture: fixture });
