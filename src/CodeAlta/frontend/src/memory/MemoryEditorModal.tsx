import { useRef, useState } from "react";
import { Button, Callout, Dialog, DialogBody, DialogFooter, FormGroup, HTMLSelect, InputGroup, TextArea } from "@blueprintjs/core";
import type { MemoryRecordDto } from "#neoastra";
import { AppIcon } from "../AppIcon";
import { frontLayer } from "../frontLayer";
import type { MessageKey } from "../localization";
import { useShellLanguage } from "../shellLanguage";
import { memoryScopes, memoryTypes, saveFailure, scopeLabels, typeLabels, type MemoryApi, type MemoryTarget } from "./memoryModel";

/** The most characters of the name and of the description of a memory, as the host checks them. */
export const maximumNameLength = 80, maximumDescriptionLength = 160;

const typeHelp: Readonly<Record<string, MessageKey>> = Object.freeze({
  user: "Who you are and how you like to work, in every project.",
  feedback: "A correction you made or an approach you confirmed, with its reason.",
  project: "A decision, a goal or a constraint the code and its history do not tell.",
  reference: "Where something is: a dashboard, a ticket, a document.",
});

/**
 * The form of a memory: a new one, or one that exists (`item`), whose scope stays what it is. The host checks what is
 * saved and refuses a text that holds a secret; the form then says why and keeps what was typed.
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
  const layer = useRef(frontLayer());
  const [scope, setScope] = useState(item?.scope ?? initialScope);
  const [type, setType] = useState(item?.type ?? "feedback");
  const [name, setName] = useState(item?.name ?? "");
  const [description, setDescription] = useState(item?.description ?? "");
  const [body, setBody] = useState(item?.body ?? "");
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<Readonly<{ key: MessageKey; detail: string | null; secret: boolean }> | null>(null);
  const complete = name.trim().length > 0 && description.trim().length > 0 && body.trim().length > 0;

  async function save() {
    if (!complete || busy) return;
    setBusy(true); setFailure(null);
    try {
      const result = await api.save({ ...target, scope, type, name: name.trim(), description: description.trim(), body, id: item?.id ?? null, expectedRevision: item?.revision ?? null },
        { timeoutMilliseconds: 30_000 });
      if (result.status === "ok" && result.record) { onSaved(result.record); return; }
      setFailure({ key: saveFailure(result.status), detail: result.errorMessage, secret: result.status === "secret_detected" });
    } catch {
      setFailure({ key: "The memory could not be saved.", detail: null, secret: false });
    } finally { setBusy(false); }
  }

  return <Dialog isOpen className="memory-editor" title={t(item ? "Edit memory" : "New memory")} icon={<AppIcon name="memory" size={18} />} portalContainer={layer.current}
    canOutsideClickClose={false} onClose={() => { if (!busy) onClose(); }}>
    <DialogBody>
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
        <InputGroup id="memory-editor-name" value={name} maxLength={maximumNameLength} disabled={busy} autoFocus
          placeholder={t("A few words that say what this is")} onChange={event => setName(event.target.value)} />
      </FormGroup>
      <FormGroup label={t("Description")} labelFor="memory-editor-description" labelInfo={`${description.length}/${maximumDescriptionLength}`}
        helperText={t("One line, shown to every session: it decides whether an agent reads the memory.")}>
        <InputGroup id="memory-editor-description" value={description} maxLength={maximumDescriptionLength} disabled={busy} onChange={event => setDescription(event.target.value)} />
      </FormGroup>
      <FormGroup label={t("Text")} labelFor="memory-editor-body" helperText={t("Markdown. Never a password, a token or a key: a text that holds one is refused.")}>
        <TextArea id="memory-editor-body" className="bp6-monospace-text memory-editor-body" fill rows={9} value={body} disabled={busy} spellCheck={false}
          onChange={event => setBody(event.target.value)} />
      </FormGroup>
    </DialogBody>
    <DialogFooter actions={<>
      <Button disabled={busy} onClick={onClose}>{t("Cancel")}</Button>
      <Button intent="primary" className="memory-editor-save" loading={busy} disabled={!complete} onClick={() => void save()}>{t("Save")}</Button>
    </>} />
  </Dialog>;
}
