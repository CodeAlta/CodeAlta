import { useEffect, useId, useLayoutEffect, useMemo, useRef, useState } from "react";
import { Button, Callout, FormGroup, HTMLSelect, InputGroup, NonIdealState, SegmentedControl, Tag, TextArea } from "@blueprintjs/core";
import type { SnippetItem } from "#neoastra";
import { AppIcon } from "../AppIcon";
import { AppWindow } from "../AppWindow";
import { useShellLanguage } from "../shellLanguage";
import {
  deriveSnippetTitle,
  findEffectiveSnippet,
  parseSnippetDigit,
  rankSnippets,
  scopeLabelKey,
  shortcutSlotStatus,
  snippetBodyPreview,
  type SnippetScope,
} from "./snippetModel";
import type { SnippetsController, SnippetsPopupOptions } from "./useSnippets";

const scopeIcon = (scope: string) => scope === "project" ? "folder" : scope === "space" ? "space" : "globe";

/**
 * Session popup dialog for fast keyboard-first searching, previewing, inserting, and quick-adding prompt snippets,
 * with a direct link to Settings -> Snippets for full management.
 */
export function SnippetsDialog({
  open,
  options,
  controller,
  onInsert,
  onClose,
}: {
  open: boolean;
  options: SnippetsPopupOptions | null;
  controller: SnippetsController;
  onInsert: (body: string) => void;
  onClose: () => void;
}) {
  const { t } = useShellLanguage();
  const titleId = useId();
  const listId = useId();
  const searchRef = useRef<HTMLInputElement>(null);
  const titleInputRef = useRef<HTMLInputElement>(null);
  const listRef = useRef<HTMLDivElement>(null);

  const defaultScope: SnippetScope = controller.projectId ? "project" : "global";
  const [mode, setMode] = useState<"browse" | "add">("browse");
  const [query, setQuery] = useState("");
  const [selectedIndex, setSelectedIndex] = useState(0);

  // Add form state
  const [addScope, setAddScope] = useState<SnippetScope>(defaultScope);
  const [addTitle, setAddTitle] = useState("");
  const [addBody, setAddBody] = useState("");
  const [addShortcut, setAddShortcut] = useState<number | null>(null);
  const [saving, setSaving] = useState(false);
  const saveId = useRef(0);
  const [error, setError] = useState<string | null>(null);

  useLayoutEffect(() => {
    if (!open) return;
    setSaving(false);
    const initialMode = options?.mode ?? "browse";
    setMode(initialMode);
    setQuery("");
    setSelectedIndex(0);
    setError(null);
    setAddScope(options?.presetScope ?? (controller.projectId ? "project" : "global"));
    const body = options?.presetBody ?? "";
    setAddBody(body);
    setAddTitle(options?.presetTitle ?? (body.trim() ? deriveSnippetTitle(body) : ""));
    setAddShortcut(options?.presetShortcut ?? null);
    controller.refresh();
    return () => { saveId.current++; };
  }, [open, options, controller.projectId, controller.spaceId, controller.epoch, controller.refresh]);

  useEffect(() => {
    if (!open) return;
    const target = mode === "add" ? titleInputRef.current : searchRef.current;
    target?.focus();
  }, [open, mode]);

  const ranked = useMemo(() => rankSnippets(controller.items, query), [controller.items, query]);
  const clampedIndex = ranked.length > 0 ? Math.max(0, Math.min(selectedIndex, ranked.length - 1)) : -1;
  const activeItem: SnippetItem | null = clampedIndex >= 0 ? ranked[clampedIndex] : null;

  useLayoutEffect(() => {
    listRef.current?.querySelector('[aria-selected="true"]')?.scrollIntoView({ block: "nearest" });
  }, [clampedIndex, ranked]);

  if (!open) return null;

  const shortcutItems = query.trim() === "" ? ranked.filter(item => item.shortcut !== null) : [];
  const otherItems = query.trim() === "" ? ranked.filter(item => item.shortcut === null) : [];
  const showSections = query.trim() === "" && shortcutItems.length > 0 && otherItems.length > 0;

  function choose(item: SnippetItem) {
    onInsert(item.body);
    onClose();
  }

  function startAdd() {
    setMode("add");
    setError(null);
    setAddScope(controller.projectId ? "project" : "global");
    setAddTitle("");
    setAddBody("");
    setAddShortcut(null);
  }

  async function submitAdd(insertAfter: boolean) {
    const trimmedTitle = addTitle.trim();
    if (!trimmedTitle) { setError(t("Enter a title for the snippet.")); return; }
    if (!addBody.trim()) { setError(t("Enter the snippet text.")); return; }
    if (addScope === "project" && !controller.projectId) { setError(t("Project snippets require an open project.")); return; }
    const request = ++saveId.current;
    setSaving(true);
    setError(null);
    try {
      const reply = await controller.save({
        scope: addScope,
        title: trimmedTitle,
        body: addBody,
        shortcut: addShortcut,
        replaceShortcut: true,
      });
      if (request !== saveId.current) return;
      if (reply.status !== "ok" || !reply.snippet) {
        setError(reply.message || t("Could not save the snippet."));
        return;
      }
      if (insertAfter) {
        onInsert(reply.snippet.body);
        onClose();
      } else {
        setMode("browse");
        setQuery("");
        setSelectedIndex(0);
      }
    } finally {
      if (request === saveId.current) setSaving(false);
    }
  }

  const slotStatus = addShortcut ? shortcutSlotStatus(controller.items, addScope, addShortcut, null) : null;

  const renderRow = (item: SnippetItem, index: number) => {
    const isOverridden = item.shortcut !== null && item.effectiveShortcut === null;
    const overrideTip = isOverridden && item.overriddenByScope
      ? t("Overridden by {scope}", { scope: t(scopeLabelKey(item.overriddenByScope)) })
      : undefined;
    const preview = snippetBodyPreview(item.body);
    return <div
      key={`${item.scope}:${item.spaceId ?? ""}:${item.id}`}
      id={`${listId}-${index}`}
      role="option"
      aria-selected={index === clampedIndex}
      className={`snippets-dialog-row${item.effectiveShortcut !== null ? " has-effective-shortcut" : ""}${isOverridden ? " is-overridden" : ""}`}
      onMouseMove={() => { if (index !== clampedIndex) setSelectedIndex(index); }}
      onClick={() => choose(item)}>
      <div className="snippets-dialog-row-head">
        <span className="snippets-dialog-row-title">{item.title}</span>
        <span className="snippets-dialog-row-badges">
          {item.shortcut !== null && (
            <Tag
              minimal
              intent={isOverridden ? "none" : "primary"}
              className={`snippet-key-tag${isOverridden ? " snippet-key-overridden" : ""}`}
              title={overrideTip}>
              Ctrl+{item.shortcut}
            </Tag>
          )}
          <Tag minimal className="snippet-scope-tag" icon={<AppIcon name={scopeIcon(item.scope)} size={11} />}>
            {t(scopeLabelKey(item.scope))}
          </Tag>
        </span>
      </div>
      {preview !== item.title && <div className="snippets-dialog-row-preview">{preview}</div>}
    </div>;
  };

  return <AppWindow
    storageKey="codealta.desktop.window.snippets.v1"
    className="snippets-dialog"
    titleId={titleId}
    title={<><AppIcon name="snippet" size={14} /> {t("Snippets")}</>}
    preferredSize={viewport => ({ width: Math.min(820, viewport.width - 40), height: Math.min(540, viewport.height - 40) })}
    minimumSize={{ width: 460, height: 320 }}
    onClose={onClose}
    keepOnOutsidePress={saving}
    closeLabel={t("Close")}
    onOpened={() => (mode === "add" ? titleInputRef.current : searchRef.current)?.focus()}
    headerActions={mode === "browse"
      ? <Button small intent="primary" icon={<AppIcon name="plus" size={13} />} onClick={startAdd}>{t("Add snippet")}</Button>
      : <Button small variant="minimal" icon={<AppIcon name="arrowLeft" size={13} />} disabled={saving} onClick={() => setMode("browse")}>{t("Back to list")}</Button>}
    onCancel={event => {
      event.preventDefault();
      if (saving) return;
      if (mode === "add") setMode("browse");
      else onClose();
    }}
    onKeyDown={event => {
      event.stopPropagation();
      if (event.defaultPrevented || event.nativeEvent.isComposing || event.nativeEvent.keyCode === 229) return;
      if ((event.repeat || saving) && (event.key === "Escape" || event.key === "Enter" || event.ctrlKey && parseSnippetDigit(event.code, event.key))) {
        event.preventDefault();
        return;
      }
      if (mode === "add") {
        if (event.key === "Escape") { event.preventDefault(); setMode("browse"); }
        else if ((event.ctrlKey || event.metaKey) && event.key === "Enter" && !saving) {
          event.preventDefault();
          void submitAdd(true);
        }
        return;
      }

      // Ctrl+1..9 inserts the effective slot right from the dialog.
      if (event.ctrlKey && !event.altKey && !event.shiftKey && !event.metaKey) {
        const digit = parseSnippetDigit(event.code, event.key);
        if (digit !== null) {
          const hit = findEffectiveSnippet(controller.items, digit);
          if (hit) { event.preventDefault(); choose(hit); }
          return;
        }
      }

      if (event.ctrlKey || event.altKey || event.metaKey) return;
      if (event.key === "Escape") { event.preventDefault(); onClose(); return; }
      if (event.target instanceof HTMLButtonElement) return;
      if (event.key === "ArrowDown") { event.preventDefault(); setSelectedIndex(i => Math.min(ranked.length - 1, i + 1)); }
      else if (event.key === "ArrowUp") { event.preventDefault(); setSelectedIndex(i => Math.max(0, i - 1)); }
      else if (event.key === "Enter" && activeItem) { event.preventDefault(); choose(activeItem); }
      else if (query.length === 0 && event.target !== searchRef.current) {
        const digit = parseSnippetDigit(event.code, event.key);
        if (digit !== null) {
          const hit = findEffectiveSnippet(controller.items, digit);
          if (hit) { event.preventDefault(); choose(hit); }
        }
      }
    }}>
    {mode === "browse" ? <>
      <div className="snippets-dialog-search-bar">
        <InputGroup
          inputRef={searchRef}
          type="search"
          fill
          value={query}
          spellCheck={false}
          maxLength={128}
          leftIcon={<AppIcon name="search" size={15} className="bp6-icon" />}
          placeholder={t("Search snippets…")}
          role="combobox"
          aria-expanded="true"
          aria-controls={listId}
          aria-label={t("Search snippets…")}
          aria-activedescendant={activeItem ? `${listId}-${clampedIndex}` : undefined}
          onChange={event => { setQuery(event.target.value); setSelectedIndex(0); }}
        />
      </div>
      <div className="snippets-dialog-body">
        <div id={listId} ref={listRef} role="listbox" aria-label={t("Snippets")} className="snippets-dialog-list">
          {ranked.length === 0 ? (
            <NonIdealState
              className="snippets-dialog-empty"
              icon={<AppIcon name="snippet" size={28} />}
              title={t(controller.items.length === 0 ? "No snippets yet" : "No snippets match.")}
              description={controller.items.length === 0 ? t("Create reusable prompt text or select text in the prompt and press Ctrl+Shift+1–9.") : undefined}
              action={controller.items.length === 0 ? <Button intent="primary" icon={<AppIcon name="plus" size={14} />} onClick={startAdd}>{t("Add snippet")}</Button> : undefined}
            />
          ) : showSections ? <>
            <div className="snippets-dialog-section-label">{t("Shortcuts")}</div>
            {shortcutItems.map((item, idx) => renderRow(item, idx))}
            <div className="snippets-dialog-section-label">{t("Other snippets")}</div>
            {otherItems.map((item, idx) => renderRow(item, shortcutItems.length + idx))}
          </> : ranked.map((item, idx) => renderRow(item, idx))}
        </div>
        <div className="snippets-dialog-preview" aria-label={t("Preview")}>
          {activeItem ? <>
            <div className="snippets-dialog-preview-header">
              <strong>{activeItem.title}</strong>
              <div className="snippets-dialog-preview-meta">
                <Tag minimal icon={<AppIcon name={scopeIcon(activeItem.scope)} size={11} />}>
                  {activeItem.scope === "project" && controller.projectName
                    ? `${t("Project")} · ${controller.projectName}`
                    : activeItem.scope === "space" && controller.spaceName
                      ? `${t("Space")} · ${controller.spaceName}`
                      : t(scopeLabelKey(activeItem.scope))}
                </Tag>
                {activeItem.shortcut !== null && (
                  <Tag
                    minimal
                    intent={activeItem.effectiveShortcut !== null ? "primary" : "none"}
                    className={activeItem.effectiveShortcut === null ? "snippet-key-overridden" : undefined}>
                    Ctrl+{activeItem.shortcut}
                  </Tag>
                )}
                {activeItem.shortcut !== null && activeItem.effectiveShortcut === null && activeItem.overriddenByScope && (
                  <Tag minimal intent="warning">
                    {t("Overridden by {scope}", { scope: t(scopeLabelKey(activeItem.overriddenByScope)) })}
                  </Tag>
                )}
              </div>
            </div>
            <pre className="snippets-dialog-preview-body">{activeItem.body}</pre>
            <div className="snippets-dialog-preview-actions">
              <Button intent="primary" icon={<AppIcon name="snippet" size={14} />} onClick={() => choose(activeItem)}>
                {t("Insert")}
              </Button>
            </div>
          </> : <div className="snippets-dialog-preview-empty">{t("Select a snippet to preview")}</div>}
        </div>
      </div>
    </> : (
      <div className="snippets-dialog-add">
        {error && <Callout intent="danger" compact role="alert">{error}</Callout>}
        <div className="snippets-dialog-add-row">
          <FormGroup label={t("Scope")} className="snippets-dialog-add-scope">
            <SegmentedControl
              small
              value={addScope}
              disabled={saving}
              onValueChange={value => setAddScope(value as SnippetScope)}
              options={[
                { label: t("Project"), value: "project", disabled: !controller.projectId },
                { label: t("Space"), value: "space", disabled: !controller.spaceId },
                { label: t("Global"), value: "global" },
              ]}
            />
          </FormGroup>
          <FormGroup label={t("Shortcut")} labelFor={`${titleId}-shortcut`} className="snippets-dialog-add-shortcut">
            <HTMLSelect
              id={`${titleId}-shortcut`}
              fill
              value={addShortcut === null ? "" : String(addShortcut)}
              disabled={saving}
              onChange={event => setAddShortcut(event.target.value ? Number(event.target.value) : null)}>
              <option value="">{t("No shortcut")}</option>
              {[1, 2, 3, 4, 5, 6, 7, 8, 9].map(slot => {
                const status = shortcutSlotStatus(controller.items, addScope, slot, null);
                const suffix = status.sameScopeHolder
                  ? ` — ${t("Held by {title}", { title: status.sameScopeHolder.title })}`
                  : status.higherScopeHolder
                    ? ` — ${t("Overridden by {scope}", { scope: t(scopeLabelKey(status.higherScopeHolder.scope)) })}`
                    : "";
                return <option key={slot} value={slot}>Ctrl+{slot}{suffix}</option>;
              })}
            </HTMLSelect>
          </FormGroup>
        </div>
        {slotStatus?.sameScopeHolder && (
          <Callout intent="warning" compact icon={<AppIcon name="warning" size={14} className="bp6-icon" />}>
            {t("This shortcut is already used in this scope. Saving will reassign it.")}
          </Callout>
        )}
        <FormGroup label={t("Snippet title")} labelFor={`${titleId}-name`}>
          <InputGroup
            id={`${titleId}-name`}
            inputRef={titleInputRef}
            value={addTitle}
            maxLength={80}
            disabled={saving}
            placeholder={t("Snippet title")}
            onChange={event => setAddTitle(event.target.value)}
          />
        </FormGroup>
        <FormGroup label={t("Snippet text")} labelFor={`${titleId}-body`} className="snippets-dialog-add-body-group">
          <TextArea
            id={`${titleId}-body`}
            fill
            className="snippets-dialog-add-textarea"
            value={addBody}
            disabled={saving}
            placeholder={t("Enter the snippet text.")}
            onChange={event => setAddBody(event.target.value)}
          />
        </FormGroup>
        <div className="snippets-dialog-add-actions">
          <Button intent="primary" disabled={saving || !addTitle.trim() || !addBody.trim()} onClick={() => void submitAdd(true)}>
            {t("Insert snippet")}
          </Button>
          <Button disabled={saving || !addTitle.trim() || !addBody.trim()} onClick={() => void submitAdd(false)}>
            {t("Save")}
          </Button>
          <Button variant="minimal" disabled={saving} onClick={() => setMode("browse")}>
            {t("Cancel")}
          </Button>
        </div>
      </div>
    )}
    <footer className="snippets-dialog-footer">
      <span className="snippets-dialog-hints">
        {mode === "add" ? <>
          <span><kbd>Ctrl+Enter</kbd> {t("insert")}</span>
          <span><kbd>Esc</kbd> {t("back")}</span>
        </> : <>
          <span><kbd>↑</kbd><kbd>↓</kbd> {t("move")}</span>
          <span><kbd>Enter</kbd> {t("insert")}</span>
          <span><kbd>Ctrl+1–9</kbd> {t("digit insert")}</span>
          <span><kbd>Esc</kbd> {t("close")}</span>
        </>}
      </span>
      <Button
        small
        variant="minimal"
        icon={<AppIcon name="settings" size={13} />}
        disabled={saving}
        onClick={() => { onClose(); controller.openSettings(); }}>
        {t("Manage in Settings")}
      </Button>
    </footer>
  </AppWindow>;
}
