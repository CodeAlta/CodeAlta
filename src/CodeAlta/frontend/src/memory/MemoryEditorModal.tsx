import { useRef, useState } from "react";
import { Button, Callout, FormGroup, HTMLSelect, InputGroup, SegmentedControl } from "@blueprintjs/core";
import type { MemoryRecordDto } from "#neoastra";
import { AppIcon } from "../AppIcon";
import { AppWindow } from "../AppWindow";
import type { MessageKey } from "../localization";
import { MarkdownLinksContext } from "../MarkdownContent";
import { MarkdownEditor, type MarkdownEditorHandle } from "../markdownEditor/MarkdownEditor";
import { CodeEditor, type CodeEditorHandle } from "../monaco/CodeEditor";
import { SessionLinksContext } from "../SessionReference";
import { useShellLanguage } from "../shellLanguage";
import { memoryScopes, memoryTypes, saveFailure, scopeLabels, typeLabels, type MemoryApi, type MemoryTarget } from "./memoryModel";

/** The most characters of the name and of the description of a memory, as the host checks them. */
export const maximumNameLength = 80, maximumDescriptionLength = 160;

type EditorMode = "markdown" | "code";

const typeHelp: Readonly<Record<string, MessageKey>> = Object.freeze({
  user: "Who you are and how you like to work, in every project.",
  feedback: "A correction you made or an approach you confirmed, with its reason.",
  project: "A decision, a goal or a constraint the code and its history do not tell.",
  reference: "Where something is: a dashboard, a ticket, a document.",
});

// Links inside a memory open nothing: a memory may hold text written by an agent.
const ignoreMemoryLink = () => { };

/**
 * The form of a memory: a new one, or one that exists (`item`), whose scope stays what it is. Hosted in a movable,
 * resizable window with the rich Markdown editor by default and the Monaco code editor as an alternate view. The host
 * checks what is saved and refuses a text that holds a secret; the form then says why and keeps what was typed.
 */
export function MemoryEditorModal({ api, target, item, scope: initialScope, hasProject, onSaved, onClose }: {
  api: MemoryApi; target: MemoryTarget;
  /** The memory edited; null for a new one. */
  item: MemoryRecordDto | null;
  /** The scope a new memory starts in. */
  scope: string;
  /** Whether a project is selected: without one, a memory cannot be of a project. */
  hasProject: boolean;
  onSaved: (saved: MemoryRecordDto) => void;
  onClose: () => void;
}) {
  const { t } = useShellLanguage();
  const [scope, setScope] = useState(item?.scope ?? initialScope);
  const [type, setType] = useState(item?.type ?? "feedback");
  const [name, setName] = useState(item?.name ?? "");
  const [description, setDescription] = useState(item?.description ?? "");
  const [body, setBody] = useState(item?.body ?? "");
  const [editorMode, setEditorMode] = useState<EditorMode>("markdown");
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<Readonly<{ key: MessageKey; detail: string | null; secret: boolean }> | null>(null);
  const markdownRef = useRef<MarkdownEditorHandle | null>(null);
  const codeRef = useRef<CodeEditorHandle | null>(null);
  const complete = name.trim().length > 0 && description.trim().length > 0 && body.trim().length > 0;

  function readLatestBody(): string {
    if (editorMode === "markdown" && markdownRef.current) {
      markdownRef.current.flush();
      const latest = markdownRef.current.getValue();
      if (latest !== body) setBody(latest);
      return latest;
    }
    return body;
  }

  function switchEditorMode(next: EditorMode) {
    if (next === editorMode || busy) return;
    readLatestBody();
    setEditorMode(next);
  }

  async function save() {
    const currentBody = readLatestBody();
    if (name.trim().length === 0 || description.trim().length === 0 || currentBody.trim().length === 0 || busy) return;
    setBusy(true); setFailure(null);
    try {
      const result = await api.save({ ...target, scope, type, name: name.trim(), description: description.trim(), body: currentBody, id: item?.id ?? null, expectedRevision: item?.revision ?? null },
        { timeoutMilliseconds: 30_000 });
      if (result.status === "ok" && result.record) { onSaved(result.record); return; }
      setFailure({ key: saveFailure(result.status), detail: result.errorMessage, secret: result.status === "secret_detected" });
    } catch {
      setFailure({ key: "The memory could not be saved.", detail: null, secret: false });
    } finally { setBusy(false); }
  }

  function close() {
    if (!busy) onClose();
  }

  return <AppWindow
    storageKey="codealta.desktop.window.memory-editor.v1"
    className="memory-editor"
    titleId="memory-editor-title"
    title={<span className="memory-editor-title"><AppIcon name="memory" size={16} />{t(item ? "Edit memory" : "New memory")}</span>}
    preferredSize={viewport => ({ width: Math.min(820, viewport.width - 40), height: Math.min(720, viewport.height - 40) })}
    minimumSize={{ width: 520, height: 440 }}
    keepOnOutsidePress
    onClose={close}
    closeLabel={t("Close")}
    onCancel={event => {
      if (event.target !== event.currentTarget) return;
      event.preventDefault();
      close();
    }}
    onKeyDown={event => {
      event.stopPropagation();
      const targetDialog = event.target instanceof Element ? event.target.closest("dialog") : null;
      if (targetDialog && targetDialog !== event.currentTarget) return;
      if (!event.defaultPrevented && event.key === "Escape" && !event.nativeEvent.isComposing) {
        event.preventDefault();
        close();
      }
    }}
    onOpened={() => {
      if (!item) document.getElementById("memory-editor-name")?.focus();
    }}>
    <div className="memory-editor-meta">
      {failure && <Callout compact intent="danger" className="memory-editor-failure" role="alert" data-secret={failure.secret || undefined}
        icon={<AppIcon name={failure.secret ? "secret" : "error"} size={16} className="bp6-icon" />}>
        <strong>{t(failure.key)}</strong>{failure.detail && <div className="config-editor-diagnostic">{failure.detail}</div>}</Callout>}
      <div className="memory-editor-row">
        <FormGroup label={t("Scope")} labelFor="memory-editor-scope" helperText={item ? t("A memory stays in its scope.") : undefined}>
          <HTMLSelect id="memory-editor-scope" fill value={scope} disabled={busy || !!item} onChange={event => setScope(event.target.value)}>
            {memoryScopes.filter(value => value !== "project" || hasProject || scope === "project").map(value => <option key={value} value={value}>{t(scopeLabels[value])}</option>)}
          </HTMLSelect>
        </FormGroup>
        <FormGroup label={t("Type")} labelFor="memory-editor-type">
          <HTMLSelect id="memory-editor-type" fill value={type} disabled={busy} onChange={event => setType(event.target.value)}>
            {memoryTypes.map(value => <option key={value} value={value}>{t(typeLabels[value])}</option>)}
            {!(memoryTypes as readonly string[]).includes(type) && <option value={type}>{type}</option>}
          </HTMLSelect>
        </FormGroup>
      </div>
      {typeHelp[type] && <p className="memory-editor-type-help">{t(typeHelp[type])}</p>}
      <FormGroup label={t("Name")} labelFor="memory-editor-name" labelInfo={`${name.length}/${maximumNameLength}`}>
        <InputGroup id="memory-editor-name" value={name} maxLength={maximumNameLength} disabled={busy}
          placeholder={t("A few words that say what this is")} onChange={event => setName(event.target.value)} />
      </FormGroup>
      <FormGroup label={t("Description")} labelFor="memory-editor-description" labelInfo={`${description.length}/${maximumDescriptionLength}`}
        helperText={t("One line, shown to every session: it decides whether an agent reads the memory.")}>
        <InputGroup id="memory-editor-description" value={description} maxLength={maximumDescriptionLength} disabled={busy} onChange={event => setDescription(event.target.value)} />
      </FormGroup>
    </div>
    <div className="memory-editor-body-field">
      <div className="memory-editor-body-header">
        <span className="memory-editor-body-label">{t("Text")}</span>
        <SegmentedControl
          size="small"
          className="memory-editor-mode"
          aria-label={t("Editor")}
          value={editorMode}
          disabled={busy}
          onValueChange={value => switchEditorMode(value === "code" ? "code" : "markdown")}
          options={[
            { value: "markdown", label: t("Markdown") },
            { value: "code", label: t("Code") },
          ]}
        />
      </div>
      <div className="memory-editor-surface" data-editor-mode={editorMode}>
        {editorMode === "markdown" ? (
          <MarkdownLinksContext.Provider value={null}>
            <SessionLinksContext.Provider value={null}>
              <MarkdownEditor
                value={body}
                onChange={setBody}
                onSave={() => void save()}
                readOnly={busy}
                toolbar="visible"
                toc="hidden"
                autoFocus={!!item}
                placeholder={t("Write the memory in Markdown…")}
                ariaLabel={t("Text")}
                onOpenLink={ignoreMemoryLink}
                handleRef={markdownRef}
              />
            </SessionLinksContext.Provider>
          </MarkdownLinksContext.Provider>
        ) : (
          <CodeEditor
            language="markdown"
            wrap
            label={t("Text")}
            value={body}
            readOnly={busy}
            onChange={setBody}
            onSave={() => void save()}
            handle={codeRef}
          />
        )}
      </div>
      <p className="memory-editor-body-help">{t("Markdown. Never a password, a token or a key: a text that holds one is refused.")}</p>
    </div>
    <footer className="memory-editor-footer">
      <Button disabled={busy} onClick={close}>{t("Cancel")}</Button>
      <Button intent="primary" className="memory-editor-save" loading={busy} disabled={!complete} onClick={() => void save()}>{t("Save")}</Button>
    </footer>
  </AppWindow>;
}
