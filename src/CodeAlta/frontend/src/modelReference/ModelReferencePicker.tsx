import { Fragment, useContext, useId, useLayoutEffect, useMemo, useRef, useState, type RefObject } from "react";
import { Button, HTMLSelect, InputGroup } from "@blueprintjs/core";
import { ActivitySpinner } from "../ActivitySpinner";
import { AppIcon } from "../AppIcon";
import { AppWindowSurface } from "../AppWindow";
import { BrandIcon } from "../BrandIcon";
import { claudePromptScope } from "../ClaudeTag";
import { copilotPromptScope } from "../CopilotTag";
import type { MessageKey } from "../localization";
import type { PromptInput } from "../PromptEditor";
import { isModelReferenceKey } from "../promptKeys";
import { usePromptPicker } from "../promptPicker";
import { scopeLabel } from "../PromptTags";
import { ModelIcon, ProviderIcon } from "../ProviderIcon";
import { providerListKey, restoreProviderListPreferences, type ProviderListPreferences } from "../providerListOrder";
import { useShellLanguage } from "../shellLanguage";
import { ModelReferenceContext, useModelReferenceCatalog, type ModelReferenceCatalogApi, type ModelReferenceCatalogCache, type ProviderModelProblem } from "./modelReferenceCatalog";
import {
  agentReferenceToken,
  buildModelReferenceSections,
  cycledModelKinds,
  defaultModelReferenceKinds,
  formatAgentReference,
  formatModelReference,
  insertModelReference,
  matchEffortPrefix,
  modelIdContainsAt,
  modelReferenceKinds,
  modelReferenceToken,
  nextEffort,
  toggledModelKinds,
  type ModelReferenceKind,
  type ModelReferenceRow,
} from "./modelReferences";
import { useRecentModelReferences, visibleRecentModelReferences } from "./recentModelReferences";
import "./modelReference.css";

const pageStep = 8;
const isMac = typeof navigator !== "undefined" && /Mac/u.test(navigator.platform);
const control = isMac ? "⌘" : "Ctrl";

const kindLabels: Readonly<Record<ModelReferenceKind, MessageKey>> = {
  model: "Models",
  agent: "Agent prompts",
};
const kindIcons = { model: "model", agent: "assistant" } as const;

function readProviderFavorites(): ProviderListPreferences {
  return restoreProviderListPreferences(() => typeof localStorage === "undefined" ? null : localStorage.getItem(providerListKey));
}

function problemMessage(problem: ProviderModelProblem): MessageKey {
  if (problem === "signed_out") return "Signed out — models not listed";
  if (problem === "unavailable") return "Models unavailable";
  return "Models could not be read";
}

/**
 * The `Ctrl+M` picker of a prompt editor: a fast keyboard-driven modal listing recently inserted model/prompt
 * combinations at the top (pre-selected), all enabled providers with favorites first and their searchable models
 * below (with inline Tab/Shift+Tab reasoning effort switching), and concrete agent prompts.
 * Enter inserts `` `provider:model@reasoning` `` (or `` `provider:model` `` / `` `agent:<id>` ``) at the caret
 * without modifying the current session's active model, effort, or agent prompt.
 */
export function ModelReferencePicker({ input, api, cache, readFavorites = readProviderFavorites }: {
  input: RefObject<PromptInput | null>;
  /** Injectable RPC surface for isolated tests. */
  api?: ModelReferenceCatalogApi;
  /** Injectable catalog cache for isolated tests. */
  cache?: ModelReferenceCatalogCache;
  /** Injectable favorite-provider reader for isolated tests. */
  readFavorites?: () => ProviderListPreferences;
}) {
  const { t } = useShellLanguage();
  const scope = useContext(ModelReferenceContext);
  const [recent, remember] = useRecentModelReferences();
  const search = useRef<HTMLInputElement>(null);
  const list = useRef<HTMLDivElement>(null);
  const listId = useId();
  const [tooLong, setTooLong] = useState<string | null>(null);
  const [query, setQuery] = useState("");
  const [kinds, setKinds] = useState<ReadonlySet<ModelReferenceKind>>(defaultModelReferenceKinds);
  const [selected, setSelected] = useState(0);
  const [favorites, setFavorites] = useState<ProviderListPreferences>(readFavorites);
  // Manual Tab/click effort adjustments keyed by `${row.key}\n${effortPrefix}` so typing a new @effort prefix takes priority.
  const [effortOverrides, setEffortOverrides] = useState<ReadonlyMap<string, string | null>>(new Map());
  // Keeps selection anchored to the row the user moved to while a background refresh arrives.
  const kept = useRef<string | null>(null);

  const { trigger, dialog, close } = usePromptPicker({
    input,
    // A range edit preserves attachment markers elsewhere in the draft and is one Monaco undo step.
    edit: (text, span) => {
      const suffixLength = span.text.length - span.end;
      input.current?.replaceRange(span.start, span.end, text.slice(span.start, text.length - suffixLength));
    },
    enabled: !!scope,
    openOn: "model",
    focus: search,
    onOpen: () => {
      setTooLong(null);
      setQuery("");
      setKinds(defaultModelReferenceKinds);
      setSelected(0);
      setEffortOverrides(new Map());
      setFavorites(readFavorites());
      kept.current = null;
    },
  });
  const open = !!trigger;
  useLayoutEffect(() => { if (!scope && trigger) close(); }, [scope, trigger]);

  const catalog = useModelReferenceCatalog(scope, open, { api, cache });
  const problemsText = useMemo(() => {
    const map = new Map<string, string>();
    if (!catalog.snapshot) return map;
    for (const [providerId, code] of catalog.snapshot.problems) {
      map.set(providerId, t(problemMessage(code)));
    }
    return map;
  }, [catalog.snapshot, t]);

  const view = useMemo(() => buildModelReferenceSections({
    providers: catalog.snapshot?.providers ?? [],
    models: catalog.snapshot?.models ?? new Map(),
    modelsOrder: catalog.snapshot?.modelsOrder,
    problems: problemsText,
    prompts: catalog.snapshot?.prompts ?? [],
    recent,
    providerPreferences: favorites,
    kinds,
    query,
    recentLimit: visibleRecentModelReferences,
  }), [catalog.snapshot, problemsText, recent, favorites, kinds, query]);

  const rows = view.rows;
  const count = rows.length;

  // Preserve user-selected row across background catalog refreshes.
  useLayoutEffect(() => {
    const at = kept.current ? rows.findIndex(row => row.key === kept.current) : -1;
    if (at >= 0 && at !== selected) setSelected(at);
  }, [rows]);

  const index = Math.max(0, Math.min(selected, count - 1));
  const activeRow = rows[index] ?? null;

  useLayoutEffect(() => {
    list.current?.querySelector('[aria-selected="true"]')?.scrollIntoView({ block: "nearest" });
  }, [index, activeRow?.key]);

  const select = (at: number) => {
    kept.current = rows[at]?.key ?? null;
    setSelected(at);
  };
  // Back to the top of a list that changed (another text, other kinds), its first group header included.
  const first = () => {
    kept.current = null;
    setSelected(0);
    if (list.current) list.current.scrollTop = 0;
  };
  const move = (delta: number) => {
    if (count === 0) return;
    select(Math.max(0, Math.min(count - 1, index + delta)));
  };

  const overrideKey = (rowKey: string) => `${rowKey}\n${view.parsed.effortPrefix ?? ""}`;

  function effectiveEffort(row: Extract<ModelReferenceRow, { kind: "model" }>): string | null {
    if (row.efforts.length === 0) return null;
    const key = overrideKey(row.key);
    const override = effortOverrides.get(key);
    if (override === null && !modelIdContainsAt(row.model.id)) return null;
    if (override && row.efforts.includes(override)) return override;
    if (view.parsed.effortPrefix) {
      const matched = matchEffortPrefix(row.efforts, view.parsed.effortPrefix);
      if (matched) return matched;
    }
    return row.initialEffort;
  }

  function setRowEffort(row: Extract<ModelReferenceRow, { kind: "model" }>, effort: string | null) {
    const key = overrideKey(row.key);
    const safe = effort === null && modelIdContainsAt(row.model.id) ? row.efforts[0] ?? null : effort;
    kept.current = row.key;
    setEffortOverrides(current => new Map(current).set(key, safe));
  }

  function stepEffort(delta: 1 | -1) {
    if (!activeRow || activeRow.kind !== "model" || activeRow.efforts.length === 0) return;
    const current = effectiveEffort(activeRow);
    const allowNone = !modelIdContainsAt(activeRow.model.id);
    setRowEffort(activeRow, nextEffort(activeRow.efforts, current, delta, allowNone));
  }

  function toggleKind(kind: ModelReferenceKind, alone: boolean) {
    setKinds(current => toggledModelKinds(current, kind, alone));
    first();
  }

  function formattedForRow(row: ModelReferenceRow): string {
    if (row.kind === "agent") return formatAgentReference(row.prompt.id);
    return formatModelReference(row.provider.id, row.model.id, effectiveEffort(row));
  }

  function choose(at: number) {
    const row = rows[at];
    const element = input.current;
    if (!row || !trigger) return;
    if (!scope || !element || element.disabled || element.value !== trigger.text) { close(); return; }
    const formatted = formattedForRow(row);
    const next = insertModelReference(trigger.text, trigger.start, trigger.end, formatted);
    if (!next) { setTooLong(formatted); return; }
    const now = Date.now();
    if (row.kind === "model") {
      const effort = effectiveEffort(row);
      remember({
        kind: "model",
        ref: modelReferenceToken(row.provider.id, row.model.id, effort),
        provider: row.provider.id,
        model: row.model.id,
        effort,
        at: now,
      });
    } else {
      remember({
        kind: "agent",
        ref: agentReferenceToken(row.prompt.id),
        id: row.prompt.id,
        at: now,
      });
    }
    close(next);
  }

  const modelCountLabel = view.counts.model === 1 ? t("1 model") : t("{count} models", { count: view.counts.model });
  const promptCountLabel = view.counts.agent === 1 ? t("1 prompt") : t("{count} prompts", { count: view.counts.agent });
  const status = catalog.loading && !catalog.snapshot
    ? t("Loading models…")
    : `${modelCountLabel} · ${promptCountLabel}`;

  const modelsFailed = catalog.snapshot?.failed && kinds.has("model");
  const promptsFailed = catalog.snapshot?.promptsFailed && kinds.has("agent");
  const previewRef = activeRow ? formattedForRow(activeRow) : null;
  const activeCanCycleEffort = activeRow?.kind === "model" && activeRow.efforts.length > 0;

  // Track flat index while rendering sections so aria-activedescendant and clicks align with `rows`.
  let rowCursor = 0;

  return <>
    {/* Presence marker so commandAvailable("insertModel") knows the front composer accepts Ctrl+M. */}
    <span hidden data-model-picker="" data-disabled={!scope || undefined} />
    {trigger && scope && <dialog ref={dialog} className="app-dialog reference-palette model-reference-palette" aria-modal="true" aria-labelledby={`${listId}-title`}
      onCancel={event => { event.preventDefault(); close(); }}
      onKeyDown={event => {
        event.stopPropagation();
        if (event.nativeEvent.isComposing || event.nativeEvent.keyCode === 229) return;
        // A dismissed native menu can leave its closed select focused. Only an open menu owns its keys.
        const dropdown = event.target instanceof HTMLSelectElement ? event.target : null;
        if (dropdown && CSS.supports("selector(:open)") && dropdown.matches(":open")) return;
        const primary = isMac ? event.metaKey && !event.ctrlKey : event.ctrlKey && !event.metaKey;
        const digit = event.key === "1" || event.key === "2" ? event.key : /^Digit[12]$/u.test(event.code) && event.key.length === 1 ? event.code.slice(-1) : null;
        if (primary && !event.altKey && digit) {
          event.preventDefault();
          if (!event.repeat) toggleKind(digit === "1" ? "model" : "agent", event.shiftKey);
          if (dropdown) search.current?.focus();
          return;
        }
        // Physical Ctrl+M inside the dialog cycles All -> Models -> Agent prompts -> All.
        if (isModelReferenceKey(event.nativeEvent)) {
          event.preventDefault();
          if (event.repeat) return;
          setKinds(current => cycledModelKinds(current));
          first();
          if (dropdown) search.current?.focus();
          return;
        }
        if (event.metaKey || event.ctrlKey || event.altKey) return;
        if (event.target instanceof HTMLButtonElement && event.key !== "Escape") return;
        if (dropdown && query && (event.key === "ArrowLeft" || event.key === "ArrowRight")) {
          event.preventDefault();
          search.current?.focus();
          return;
        }
        const canArrowCycleEffort = activeCanCycleEffort && query.length === 0;
        const handled = event.key === "ArrowDown" ? (move(1), true)
          : event.key === "ArrowUp" ? (move(-1), true)
          : event.key === "PageDown" ? (move(pageStep), true)
          : event.key === "PageUp" ? (move(-pageStep), true)
          : event.key === "Home" && event.target !== search.current ? (count > 0 && select(0), true)
          : event.key === "End" && event.target !== search.current ? (count > 0 && select(count - 1), true)
          : event.key === "Tab" ? (stepEffort(event.shiftKey ? -1 : 1), true)
          : event.key === "ArrowRight" && canArrowCycleEffort ? (stepEffort(1), true)
          : event.key === "ArrowLeft" && canArrowCycleEffort ? (stepEffort(-1), true)
          : event.key === "Enter" ? (choose(index), true)
          : event.key === "Escape" ? (close(), true)
          : false;
        if (handled) {
          event.preventDefault();
          if (dropdown && event.key !== "Enter" && event.key !== "Escape") search.current?.focus();
        }
      }}>
      <AppWindowSurface storageKey="codealta.desktop.window.model-reference.v1" titleId={`${listId}-title`}
        title={<><AppIcon name="model" size={14} /> {t("Insert a model or an agent prompt")}</>}
        preferredSize={viewport => ({ width: Math.min(880, viewport.width - 40), height: Math.min(580, viewport.height - 40) })}
        minimumSize={{ width: 460, height: 300 }} onClose={() => close()} closeLabel={t("Close")}
        headerActions={<span className="reference-status" role="status">
          {(catalog.loading || catalog.refreshing) && <ActivitySpinner size={12} />}
          {status}
        </span>}>
        <div className="model-reference-search-row">
          <InputGroup inputRef={search} className="reference-search" type="search" maxLength={256} value={query} spellCheck={false}
            leftIcon={<AppIcon name="search" size={15} className="bp6-icon" />}
            rightElement={<Button variant="minimal" size="small" className="model-reference-refresh" tabIndex={-1}
              icon={<AppIcon name="refresh" size={13} />} loading={catalog.refreshing} disabled={catalog.loading || catalog.refreshing}
              aria-label={t("Refresh models and prompts")} title={t("Refresh models and prompts")}
              onClick={() => { catalog.refresh(); search.current?.focus(); }} />}
            placeholder={t("Search models and agent prompts…")}
            role="combobox" aria-expanded="true" aria-controls={listId} aria-label={t("Search models and agent prompts…")}
            aria-activedescendant={activeRow ? `${listId}-${index}` : undefined}
            onChange={event => { setQuery(event.target.value); first(); }} />
        </div>
        <div className="model-reference-toolbar">
          <div className="reference-kinds" role="group" aria-label={t("Show")}>
            {modelReferenceKinds.map((kind, at) => {
              const on = kinds.has(kind);
              const kindCount = kind === "model" ? view.counts.model : view.counts.agent;
              const tip = t("{kind}: {key} shows or hides them; with Shift, or Alt+click, them alone",
                { kind: t(kindLabels[kind]), key: `${control}+${at + 1}` });
              return <button key={kind} type="button" className="reference-kind" data-kind={kind} aria-pressed={on} title={tip} tabIndex={-1}
                onClick={event => { toggleKind(kind, event.altKey || event.shiftKey); search.current?.focus(); }}>
                <AppIcon name={kindIcons[kind]} size={13} />
                <span>{t(kindLabels[kind])}</span>
                {on && kindCount > 0 && <span className="reference-kind-count">{kindCount}</span>}
                <kbd>{isMac ? `⌘${at + 1}` : `Ctrl+${at + 1}`}</kbd>
              </button>;
            })}
          </div>
          {(view.parsed.providerFilter || view.parsed.effortPrefix) && <div className="model-reference-chips" aria-live="polite">
            {view.parsed.providerFilter && <span className="model-reference-chip" title={t("Provider filter: {value}", { value: view.parsed.providerFilter })}>
              {view.parsed.providerFilter}:
            </span>}
            {view.parsed.effortPrefix && <span className="model-reference-chip" title={t("Effort filter: {value}", { value: view.parsed.effortPrefix })}>
              @{view.parsed.effortPrefix}
            </span>}
          </div>}
        </div>
        {catalog.loading && <div className="reference-remote" role="status">
          <AppIcon name="model" size={13} />
          <span>{t("Loading models…")}</span>
          <ActivitySpinner size={12} />
        </div>}
        <div id={listId} ref={list} role="listbox" aria-label={t("Insert a model or an agent prompt")} className="reference-list model-reference-list">
          {view.sections.map(section => <Fragment key={section.key}>
            {section.kind === "recent" && <div className="model-reference-group" role="presentation" data-section="recent">
              <AppIcon name="history" size={12} />
              <span className="model-reference-group-name">{t("Recent")}</span>
              <span className="model-reference-group-count">{section.rows.length}</span>
            </div>}
            {section.kind === "provider" && <div className="model-reference-group" role="presentation" data-section="provider" data-provider={section.provider.id}>
              <ProviderIcon providerKey={section.provider.id} known={{ type: section.provider.type, name: section.provider.name }} size={13} />
              <span className="model-reference-group-name">{section.provider.name}</span>
              {section.provider.name.toLowerCase() !== section.provider.id.toLowerCase() && <span className="model-reference-group-id">{section.provider.id}</span>}
              {section.favorite && <span className="model-reference-group-star" title={t("Favorite provider")}><AppIcon name="star" size={11} fill="currentColor" /></span>}
              {section.rows.length > 0 && <span className="model-reference-group-count">{section.rows.length}</span>}
              {section.problem && <span className="model-reference-group-note">{section.problem}</span>}
            </div>}
            {section.kind === "agents" && <div className="model-reference-group" role="presentation" data-section="agents">
              <AppIcon name="assistant" size={12} />
              <span className="model-reference-group-name">{t("Agent prompts")}</span>
              <span className="model-reference-group-count">{section.rows.length}</span>
            </div>}
            {section.rows.map(row => {
              const at = rowCursor++;
              const isSelected = at === index;
              if (row.kind === "model") {
                const chosenEffort = effectiveEffort(row);
                const allowNone = !modelIdContainsAt(row.model.id);
                return <div key={row.key} role="option" id={`${listId}-${at}`} aria-selected={isSelected}
                  className="model-reference-row" data-kind="model" data-recent={row.recent || undefined}
                  data-provider={row.provider.id} data-model={row.model.id} data-deprecated={row.model.deprecated || undefined}
                  title={modelReferenceToken(row.provider.id, row.model.id, chosenEffort)}
                  onClick={() => choose(at)}>
                  <span className="model-reference-icon">
                    {row.recent
                      ? <ProviderIcon providerKey={row.provider.id} known={{ type: row.provider.type, name: row.provider.name }} size={15} />
                      : <ModelIcon modelId={row.model.id} providerKey={row.provider.id} size={15} />}
                  </span>
                  <span className="model-reference-main">
                    {row.recent && <span className="model-reference-provider-prefix">{row.provider.id}</span>}
                    <span className="model-reference-name">{row.model.name}</span>
                    {row.model.name !== row.model.id && <span className="model-reference-id">{row.model.id}</span>}
                  </span>
                  <span className="model-reference-tags">
                    {row.recent && row.favoriteProvider && <span className="model-reference-star" title={t("Favorite provider")}><AppIcon name="star" size={11} fill="currentColor" /></span>}
                    {row.isDefaultModel && <span className="model-reference-tag" data-tone="default">{t("Default")}</span>}
                    {row.model.deprecated && <span className="model-reference-tag">{t("Deprecated")}</span>}
                  </span>
                  {row.efforts.length > 0 && <span className="model-reference-effort-cell" onClick={event => event.stopPropagation()}>
                    <HTMLSelect
                      minimal
                      className="model-reference-effort-select"
                      data-empty={chosenEffort === null || undefined}
                      aria-label={t("Reasoning effort")}
                      title={chosenEffort ? `@${chosenEffort}` : t("No suffix")}
                      value={chosenEffort ?? ""}
                      tabIndex={-1}
                      onFocus={() => { if (at !== index) select(at); }}
                      onChange={event => {
                        event.stopPropagation();
                        select(at);
                        setRowEffort(row, event.currentTarget.value || null);
                        search.current?.focus();
                      }}>
                      {allowNone && <option value="">{t("No suffix")}</option>}
                      {row.efforts.map(effort => <option key={effort} value={effort}>{effort}</option>)}
                    </HTMLSelect>
                  </span>}
                </div>;
              }
              const copilot = copilotPromptScope(row.prompt.scope);
              const claude = claudePromptScope(row.prompt.scope);
              const displayName = row.prompt.name || row.prompt.id;
              return <div key={row.key} role="option" id={`${listId}-${at}`} aria-selected={isSelected}
                className="model-reference-row" data-kind="agent" data-recent={row.recent || undefined} data-agent={row.prompt.id}
                title={`${agentReferenceToken(row.prompt.id)}${row.prompt.description ? `\n${row.prompt.description}` : ""}`}
                onClick={() => choose(at)}>
                <span className="model-reference-icon">
                  {claude ? <BrandIcon name="claudecode" size={14} /> : copilot ? <BrandIcon name="githubcopilot" size={14} /> : <AppIcon name="assistant" size={15} />}
                </span>
                <span className="model-reference-main">
                  {row.recent && <span className="model-reference-provider-prefix">agent</span>}
                  <span className="model-reference-name">{displayName}</span>
                  {displayName.toLowerCase() !== row.prompt.id.toLowerCase() && <span className="model-reference-id">{row.prompt.id}</span>}
                  {row.prompt.description && <span className="model-reference-desc">{row.prompt.description}</span>}
                </span>
                <span className="model-reference-tags">
                  <span className="model-reference-tag">{t(scopeLabel(row.prompt.scope))}</span>
                </span>
              </div>;
            })}
          </Fragment>)}
          {modelsFailed && <p className="reference-empty" role="status">{t("Models could not be read")}</p>}
          {promptsFailed && <p className="reference-empty" role="status">{t("Agent prompts could not be read")}</p>}
          {!count && !catalog.loading && !modelsFailed && !promptsFailed && <p className="reference-empty">
            {query.trim() ? t("No models or agent prompts match.")
              : t("No models or agent prompts available.")}
          </p>}
        </div>
        {tooLong && tooLong === previewRef && <div role="alert" className="reference-remote">{t("The prompt is too long.")}</div>}
        <footer className="reference-hint">
          <span><kbd>↑</kbd><kbd>↓</kbd> {t("move")}</span>
          {activeCanCycleEffort && <span><kbd>Tab</kbd> {t("effort")}</span>}
          <span><kbd>Enter</kbd> {t("insert")}</span>
          <span data-hint="secondary"><kbd>{control}</kbd><kbd>1</kbd>–<kbd>2</kbd> {t("kinds")}</span>
          <span data-hint="secondary"><kbd>Ctrl</kbd><kbd>M</kbd> {t("switch")}</span>
          <span data-hint="secondary"><kbd>Esc</kbd> {t("close")}</span>
          {previewRef && <span className="model-reference-preview">
            <button type="button" className="model-reference-preview-button" tabIndex={-1}
              title={t("Insert {ref}", { ref: previewRef })} onClick={() => choose(index)}>
              <span>{previewRef}</span>
            </button>
          </span>}
        </footer>
      </AppWindowSurface>
    </dialog>}
  </>;
}
