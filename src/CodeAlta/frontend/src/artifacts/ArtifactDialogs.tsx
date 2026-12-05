import { useEffect, useId, useRef, useState } from "react";
import { Button, Checkbox, FormGroup, InputGroup, TextArea } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { AppWindow } from "../AppWindow";
import { useShellLanguage } from "../shellLanguage";

/** Clean modal dialog to rename an artifact (and optionally update its description). */
export function RenameArtifactDialog({ initialTitle, initialDescription = "", onSave, onClose }: {
  initialTitle: string;
  initialDescription?: string | null;
  onSave: (title: string, description: string | null) => Promise<{ ok: boolean; error?: string | null }>;
  onClose: () => void;
}) {
  const { t } = useShellLanguage();
  const id = useId();
  const titleInput = useRef<HTMLInputElement>(null);
  const [title, setTitle] = useState(initialTitle);
  const [description, setDescription] = useState(initialDescription ?? "");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    const timer = setTimeout(() => { titleInput.current?.focus(); titleInput.current?.select(); });
    return () => clearTimeout(timer);
  }, []);

  const trimmed = title.trim();
  const canSubmit = !busy && trimmed.length > 0 && trimmed.length <= 120;

  const submit = async () => {
    if (!canSubmit) return;
    setBusy(true);
    setError(null);
    try {
      const nextDescription = description.trim() !== (initialDescription ?? "").trim() ? description.trim() : null;
      const result = await onSave(trimmed, nextDescription);
      if (result.ok) onClose();
      else setError(result.error || t("The artifact could not be renamed."));
    } catch {
      setError(t("The artifact could not be renamed."));
    } finally {
      setBusy(false);
    }
  };

  return <AppWindow className="artifact-app-dialog" titleId={`${id}-heading`} keepOnOutsidePress storageKey="codealta.desktop.window.artifactRename.v1" title={<><AppIcon name="edit" size={14} /> {t("Rename artifact")}</>}
    preferredSize={() => ({ width: 460, height: 350 })} minimumSize={{ width: 360, height: 300 }}
    closeLabel={t("Close")} onClose={() => { if (!busy) onClose(); }}
    onCancel={event => { event.preventDefault(); if (!busy) onClose(); }}
    onKeyDown={event => { event.stopPropagation(); if (event.key === "Escape" && !event.nativeEvent.isComposing) { event.preventDefault(); if (!busy) onClose(); } }}>
    <form className="artifact-modal-form" onSubmit={event => { event.preventDefault(); void submit(); }}>
      <div className="artifact-modal-body">
        <FormGroup label={t("Title")} labelFor={`${id}-title`}>
          <InputGroup id={`${id}-title`} inputRef={titleInput} value={title} maxLength={120} disabled={busy}
            placeholder={t("Artifact title")} onValueChange={setTitle} />
        </FormGroup>
        <FormGroup label={t("Description (optional)")} labelFor={`${id}-desc`}>
          <TextArea id={`${id}-desc`} fill rows={3} value={description} maxLength={500} disabled={busy}
            placeholder={t("What this artifact shows, in a sentence")} onChange={event => setDescription(event.currentTarget.value)} />
        </FormGroup>
        {error && <p className="artifact-modal-error" role="alert">{error}</p>}
      </div>
      <footer className="artifact-modal-footer">
        <Button variant="minimal" disabled={busy} onClick={onClose}>{t("Cancel")}</Button>
        <Button type="submit" intent="primary" loading={busy} disabled={!canSubmit}>{t("Save")}</Button>
      </footer>
    </form>
  </AppWindow>;
}

/** Clean confirmation dialog to delete an artifact from its project map, with optional file deletion. */
export function DeleteArtifactDialog({ title, folder, fromOutside = false, onConfirm, onClose }: {
  title: string;
  folder: string;
  fromOutside?: boolean;
  onConfirm: (deleteFiles: boolean) => Promise<{ ok: boolean; error?: string | null }>;
  onClose: () => void;
}) {
  const { t } = useShellLanguage();
  const id = useId();
  const [deleteFiles, setDeleteFiles] = useState(fromOutside);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const confirm = async () => {
    if (busy) return;
    setBusy(true);
    setError(null);
    try {
      const result = await onConfirm(fromOutside ? true : deleteFiles);
      if (result.ok) onClose();
      else setError(result.error || t("The artifact could not be deleted."));
    } catch {
      setError(t("The artifact could not be deleted."));
    } finally {
      setBusy(false);
    }
  };

  return <AppWindow className="artifact-app-dialog" titleId={`${id}-heading`} storageKey="codealta.desktop.window.artifactDelete.v1" title={<><AppIcon name="trash" size={14} /> {t("Delete artifact")}</>}
    preferredSize={() => ({ width: 480, height: 340 })} minimumSize={{ width: 360, height: 290 }}
    closeLabel={t("Close")} onClose={() => { if (!busy) onClose(); }}
    onCancel={event => { event.preventDefault(); if (!busy) onClose(); }}
    onKeyDown={event => { event.stopPropagation(); if (event.key === "Escape" && !event.nativeEvent.isComposing) { event.preventDefault(); if (!busy) onClose(); } }}>
    <div className="artifact-modal-form">
      <div className="artifact-modal-body">
        <p className="artifact-modal-lead">
          {fromOutside
            ? t("Remove the installed artifact “{title}”?", { title })
            : t("Remove “{title}” from the project’s artifacts?", { title })}
        </p>
        <code className="artifact-modal-path" title={folder}>{folder}</code>
        {!fromOutside && <Checkbox checked={deleteFiles} disabled={busy} onChange={event => setDeleteFiles(event.currentTarget.checked)}
          label={t("Also delete its folder and files from disk")} />}
        <p className="artifact-modal-hint">
          {fromOutside
            ? t("The installed copy will be deleted from disk.")
            : deleteFiles
              ? t("The folder and all files inside it will be removed. In a Git repository, committed files remain in Git history.")
              : t("Only its entry in .alta/projects.toml is removed; the folder stays on disk.")}
        </p>
        {error && <p className="artifact-modal-error" role="alert">{error}</p>}
      </div>
      <footer className="artifact-modal-footer">
        <Button variant="minimal" disabled={busy} onClick={onClose}>{t("Cancel")}</Button>
        <Button intent="danger" loading={busy} onClick={() => void confirm()}>{deleteFiles || fromOutside ? t("Delete artifact and files") : t("Remove artifact")}</Button>
      </footer>
    </div>
  </AppWindow>;
}
