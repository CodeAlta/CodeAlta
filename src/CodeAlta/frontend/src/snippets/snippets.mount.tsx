import { StrictMode, useCallback, useRef, useState } from "react";
import { createRoot } from "react-dom/client";
import type { SnippetItem, SnippetMutationResponse, SnippetsListResponse } from "#neoastra";
import { ExpandedPromptEditor } from "../ExpandedPromptEditor";
import { PromptEditor, snippetInsertEvent, type PromptInput } from "../PromptEditor";
import { ShellLanguageContext } from "../shellLanguage";
import type { SettingsFilesApi } from "../settingsFiles";
import { SnippetSettings } from "./SnippetSettings";
import { SnippetsDialog } from "./SnippetsDialog";
import { SnippetsContext, useSnippets, type SnippetsApi, type SnippetsPopupOptions } from "./useSnippets";

const theme = new URLSearchParams(location.search).get("theme") ?? "dark";
if (theme === "dark") document.documentElement.classList.add("bp6-dark");

type Stored = {
  id: string;
  scope: "project" | "space" | "global";
  spaceId: string | null;
  title: string;
  body: string;
  shortcut: number | null;
  revision: number;
};

const held = {
  items: [
    { id: "proj-review", scope: "project", spaceId: null, title: "Project review", body: "Run dotnet test -c Debug.", shortcut: 1, revision: 1 },
    { id: "space-note", scope: "space", spaceId: "work", title: "Space note", body: "Include release checklist.", shortcut: 2, revision: 1 },
    { id: "global-review", scope: "global", spaceId: null, title: "Global review", body: "Generic review.", shortcut: 1, revision: 1 },
    { id: "global-plain", scope: "global", spaceId: null, title: "Plain template", body: "Explain step by step.", shortcut: null, revision: 1 },
  ] as Stored[],
  forceConflict: false,
  failNextSave: null as string | null,
  deferNextSave: false,
  saveCalls: [] as { scope: string; title: string; body: string; shortcut: number | null; replaceShortcut: boolean }[],
  openedSettings: 0,
};

let releaseDeferredSave: (() => void) | null = null;

const watchers = new Set<() => void>();
const notify = () => { for (const fn of watchers) fn(); };

function resolveAll(): SnippetItem[] {
  const rank = (s: string) => s === "project" ? 3 : s === "space" ? 2 : 1;
  const winners = new Map<number, Stored>();
  for (const item of held.items) {
    if (item.shortcut === null) continue;
    const prev = winners.get(item.shortcut);
    if (!prev || rank(item.scope) > rank(prev.scope)) winners.set(item.shortcut, item);
  }
  return held.items.map(item => {
    const winner = item.shortcut !== null ? winners.get(item.shortcut) : undefined;
    return {
      id: item.id,
      inherited: false,
      scope: item.scope,
      spaceId: item.spaceId,
      title: item.title,
      body: item.body,
      shortcut: item.shortcut,
      effectiveShortcut: winner === item ? item.shortcut : null,
      overriddenByScope: winner && winner !== item ? winner.scope : null,
      revision: `rev-${item.revision}`,
      file: `C:\\demo\\snippets\\${item.scope}\\${item.id}.md`,
      updated: "2026-12-19T10:00:00Z",
    };
  });
}

function release(item: Stored, request: { expectedRevision: string; restoreId: string | null; restoreRevision: string | null }) {
  if (request.expectedRevision !== `rev-${item.revision}`) return false;
  if (!request.restoreId) return true;
  const previous = held.items.find(other => other.scope === item.scope && other.id === request.restoreId);
  if (!previous || request.restoreRevision !== `rev-${previous.revision}` || previous.shortcut !== null) return false;
  previous.shortcut = item.shortcut;
  previous.revision++;
  return true;
}

const api: SnippetsApi = {
  list: async (): Promise<SnippetsListResponse> => ({ status: "ok", items: resolveAll(), orphanSpaceIds: [] }),
  save: async (request): Promise<SnippetMutationResponse> => {
    held.saveCalls.push({
      scope: request.scope,
      title: request.title,
      body: request.body,
      shortcut: request.shortcut,
      replaceShortcut: request.replaceShortcut,
    });
    if (held.deferNextSave) {
      held.deferNextSave = false;
      await new Promise<void>(resolve => { releaseDeferredSave = resolve; });
      releaseDeferredSave = null;
    }
    if (held.failNextSave) {
      const message = held.failNextSave;
      held.failNextSave = null;
      return { status: "write_failed", snippet: null, displaced: null, message };
    }
    const scope = request.scope as Stored["scope"];
    const existing = request.id ? held.items.find(i => i.scope === scope && i.id === request.id) ?? null : null;
    if (request.expectedRevision) {
      if (!existing) return { status: "not_found", snippet: null, displaced: null, message: "Not found" };
      if (held.forceConflict || `rev-${existing.revision}` !== request.expectedRevision) {
        held.forceConflict = false;
        return { status: "conflict", snippet: null, displaced: null, message: "Conflict" };
      }
    }
    let displacedItem: SnippetItem | null = null;
    if (request.shortcut) {
      const holder = held.items.find(i => i.scope === scope && i.shortcut === request.shortcut && i !== existing);
      if (holder) {
        if (!request.replaceShortcut) {
          return { status: "shortcut_taken", snippet: null, displaced: resolveAll().find(x => x.id === holder.id && x.scope === holder.scope) ?? null, message: "Shortcut taken" };
        }
        holder.shortcut = null;
        holder.revision++;
        displacedItem = resolveAll().find(x => x.id === holder.id && x.scope === holder.scope) ?? null;
      }
    }
    let saved: Stored;
    if (existing) {
      existing.title = request.title;
      existing.body = request.body;
      existing.shortcut = request.shortcut;
      existing.revision++;
      saved = existing;
    } else {
      const id = request.id || request.title.toLowerCase().replace(/[^a-z0-9]+/g, "-").replace(/^-|-$/g, "") || `s-${held.items.length + 1}`;
      saved = { id, scope, spaceId: scope === "space" ? (request.spaceId ?? "work") : null, title: request.title, body: request.body, shortcut: request.shortcut, revision: 1 };
      held.items.push(saved);
    }
    notify();
    const resolved = resolveAll().find(x => x.id === saved.id && x.scope === saved.scope)!;
    return { status: "ok", snippet: resolved, displaced: displacedItem, message: null };
  },
  delete: async (request): Promise<SnippetMutationResponse> => {
    const index = held.items.findIndex(i => i.scope === request.scope && i.id === request.id);
    if (index < 0) return { status: "not_found", snippet: null, displaced: null, message: null };
    const item = held.items[index];
    if (!release(item, request)) return { status: "conflict", snippet: null, displaced: null, message: null };
    const [removed] = held.items.splice(index, 1);
    notify();
    return {
      status: "ok",
      snippet: { inherited: false, id: removed.id, scope: removed.scope, spaceId: removed.spaceId, title: removed.title, body: removed.body, shortcut: removed.shortcut, effectiveShortcut: null, overriddenByScope: null, revision: `rev-${removed.revision}`, file: "", updated: "" },
      displaced: null,
      message: null,
    };
  },
  move: async (request): Promise<SnippetMutationResponse> => {
    const item = held.items.find(i => i.scope === request.sourceScope && i.id === request.id);
    if (!item) return { status: "not_found", snippet: null, displaced: null, message: null };
    if (!release(item, request)) return { status: "conflict", snippet: null, displaced: null, message: null };
    if (request.edits) Object.assign(item, request.edits);
    const targetScope = request.targetScope as Stored["scope"];
    let displacedItem: SnippetItem | null = null;
    if (item.shortcut) {
      const holder = held.items.find(i => i.scope === targetScope && i.shortcut === item.shortcut);
      if (holder) {
        if (!request.replaceShortcut) return { status: "shortcut_taken", snippet: null, displaced: null, message: "Shortcut taken" };
        holder.shortcut = null;
        holder.revision++;
        displacedItem = resolveAll().find(x => x.id === holder.id && x.scope === holder.scope) ?? null;
      }
    }
    item.scope = targetScope;
    item.spaceId = targetScope === "space" ? (request.targetSpaceId ?? "work") : null;
    item.revision++;
    notify();
    const resolved = resolveAll().find(x => x.id === item.id && x.scope === item.scope)!;
    return { status: "ok", snippet: resolved, displaced: displacedItem, message: null };
  },
  watch: async (_request, options) => {
    let wake = () => { };
    const listener = () => wake();
    watchers.add(listener);
    options?.signal?.addEventListener("abort", () => { watchers.delete(listener); wake(); }, { once: true });
    return (async function* () {
      let rev = 0;
      yield { revision: rev, scope: null, id: null };
      while (!options?.signal?.aborted) {
        await new Promise<void>(resolve => { wake = resolve; });
        if (options?.signal?.aborted) break;
        yield { revision: ++rev, scope: null, id: null };
      }
    })();
  },
};

const filesApi: SettingsFilesApi = {
  list: async () => ({
    status: "ok",
    platform: "windows",
    locations: [
      { kind: "snippets", scope: "Global", id: "global", path: "C:\\demo\\.alta\\snippets\\global", folder: true, exists: true, canOpen: true, readOnly: false },
      { kind: "snippets", scope: "Project", id: "project", path: "C:\\demo\\app\\.alta\\snippets", folder: true, exists: true, canOpen: true, readOnly: false },
    ],
  }),
  open: async () => ({ status: "ok" }),
  reveal: async () => ({ status: "ok" }),
};

function Harness() {
  const [text, setText] = useState("Draft before selection");
  const [popup, setPopup] = useState<{ open: boolean; options: SnippetsPopupOptions | null }>({ open: false, options: null });
  const [view, setView] = useState<"prompt" | "settings">("prompt");
  const [expanded, setExpandedState] = useState<{ open: boolean; allowCreate: boolean }>({ open: false, allowCreate: false });
  const setExpanded = useCallback((open: boolean, allowCreate = false) => setExpandedState({ open, allowCreate }), []);
  const [projectId, setProjectId] = useState<string | null>("project-1");
  const [spaceId, setSpaceId] = useState<string | null>("work");
  const [epoch, setEpoch] = useState<string | null>("epoch-1");
  const [covered, setCovered] = useState(false);
  const promptRef = useRef<PromptInput>(null);
  const expandedRef = useRef<PromptInput>(null);

  const openPopup = useCallback((options?: SnippetsPopupOptions) => setPopup({ open: true, options: options ?? null }), []);
  const openSettings = useCallback(() => { held.openedSettings++; setView("settings"); }, []);

  const controller = useSnippets({
    epoch,
    projectId,
    projectName: "CodeAlta",
    spaceId,
    spaceName: "Work",
    openSettings,
    openPopup,
    api,
  });

  Object.assign(window, {
    snippetsFixture: {
      held,
      notify,
      watcherCount: () => watchers.size,
      setExpanded,
      setProjectId,
      setSpaceId,
      setEpoch,
      setCovered,
      setView,
      openPopup,
      setText,
      resolveDeferredSave: () => { releaseDeferredSave?.(); },
      selectRange: (start: number, end: number) => {
        promptRef.current?.focus();
        promptRef.current?.setSelectionRange(start, end);
      },
      selectExpandedRange: (start: number, end: number) => {
        expandedRef.current?.focus();
        expandedRef.current?.setSelectionRange(start, end);
      },
      getText: () => (expandedRef.current ?? promptRef.current)?.value ?? "",
    },
  });

  return <ShellLanguageContext.Provider value={{ locale: "en", choice: "en", setLanguage: () => { } }}>
    <SnippetsContext.Provider value={controller}>
      <div style={{ padding: 16 }}>
        {view === "prompt" ? (
          <div className="session-workspace" data-active="true">
            <div className="composer-region">
              <section className="owned-session prompt-surface">
                <PromptEditor ref={promptRef} id="session-prompt" label="Message" disabled={expanded.open} covered={covered} value={text} onChange={setText} />
              </section>
            </div>
            {expanded.open && <ExpandedPromptEditor input={expandedRef} text={text} onChange={setText} onClose={() => setExpanded(false)} allowSnippetCreate={expanded.allowCreate} />}
            <SnippetsDialog
              open={popup.open}
              options={popup.options}
              controller={controller}
              onInsert={body => {
                document.querySelector<HTMLElement>(expanded.open ? ".expanded-prompt-dialog .prompt-editor" : "#session-prompt")?.dispatchEvent(new CustomEvent(snippetInsertEvent, { detail: body, cancelable: true }));
              }}
              onClose={() => setPopup({ open: false, options: null })}
            />
          </div>
        ) : (
          <SnippetSettings
            epoch="epoch-1"
            spaceId="work"
            spaceName="Work"
            project={{ id: "project-1", name: "CodeAlta" }}
            projects={[{ id: "project-1", name: "CodeAlta" }]}
            api={api}
            filesApi={filesApi}
          />
        )}
      </div>
    </SnippetsContext.Provider>
  </ShellLanguageContext.Provider>;
}

createRoot(document.getElementById("root")!).render(<StrictMode><Harness /></StrictMode>);
