import { useEffect, useMemo, useRef, useState } from "react";
import { Button, Checkbox, Dialog, DialogBody, DialogFooter, Intent, ProgressBar, Tooltip } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { MenuSelect, type MenuSelectOption } from "../inspector/MenuSelect";
import { formatLocale, type MessageKey } from "../localization";
import { useShellLanguage } from "../shellLanguage";
import type { ArtifactExportFinding, ArtifactExportFormat, ArtifactExportPlace, ArtifactExportPreviewResult, ArtifactExportProgress, ArtifactExportResult, ArtifactLeaving, ArtifactRevision, ArtifactRevisionsResult } from "./artifactHost";

const REVEAL_STORAGE_KEY = "codealta.artifactExport.revealWhenDone";

function readRevealDefault(): boolean {
  try {
    const raw = globalThis.localStorage?.getItem(REVEAL_STORAGE_KEY);
    return raw === "false" ? false : true;
  } catch {
    return true;
  }
}

interface ExportOptionField {
  /** What names the option in the dialog: its name, or `<section>.<name>` for an option of a section. */
  key: string;
  /** The name of the option in the schema, in its section when it has one. */
  name: string;
  label: string;
  description?: string;
  type: "enum" | "boolean";
  options?: readonly string[];
  defaultValue: string | boolean;
  /** The section the option is shown in: an option of the schema that is itself an object of options. */
  section?: ExportOptionSection;
}

interface ExportOptionSection {
  key: string;
  label: string;
  description?: string;
}

/** How a key or a value of an export option reads when its schema gives no title: its words, the first with a capital. */
export function exportOptionWords(id: string): string {
  const words = id.replace(/([a-z0-9])([A-Z])/g, "$1 $2").replace(/[-_]+/g, " ").trim().toLowerCase();
  return words ? words[0]!.toUpperCase() + words.slice(1) : id;
}

type ExportOptionSchema = { type?: string; enum?: unknown[]; default?: unknown; description?: string; title?: string; properties?: Record<string, ExportOptionSchema> };

/** The fields of the options of a format: an option that is an object of options is a section of its own, one level deep, which holds checkboxes. */
export function parseExportOptionsSchema(schemaJson?: string | null): readonly ExportOptionField[] {
  if (!schemaJson) return [];
  try {
    const parsed = JSON.parse(schemaJson) as ExportOptionSchema;
    const fields: ExportOptionField[] = [];
    const add = (props: Record<string, ExportOptionSchema> | undefined, prefix: string, section?: ExportOptionSection) => {
      if (!props || typeof props !== "object") return;
      for (const [name, def] of Object.entries(props)) {
        if (!def || typeof def !== "object") continue;
        const key = prefix + name;
        const label = def.title || exportOptionWords(name);
        if (Array.isArray(def.enum) && def.enum.every(v => typeof v === "string")) {
          const options = def.enum as string[];
          const defaultValue = typeof def.default === "string" && options.includes(def.default) ? def.default : (options[0] ?? "");
          // A section holds checkboxes only: a list of choices in it is neither shown nor sent.
          if (!section) fields.push({ key, name, label, description: def.description, type: "enum", options, defaultValue });
        } else if (def.type === "boolean") {
          fields.push({ key, name, label, description: def.description, type: "boolean", defaultValue: def.default === true, section });
        } else if (def.type === "object" && !section) {
          add(def.properties, `${key}.`, { key, label, description: def.description });
        }
      }
    };
    add(parsed?.properties, "");
    return fields;
  } catch {
    return [];
  }
}

/** The options as the format reads them: the options of a section in an object of their own. */
export function exportOptionsJson(fields: readonly ExportOptionField[], values: Readonly<Record<string, string | boolean>>): string {
  const out: Record<string, unknown> = {};
  for (const field of fields) {
    if (!(field.key in values)) continue;
    const into = field.section ? (out[field.section.key] ??= {}) as Record<string, unknown> : out;
    into[field.name] = values[field.key];
  }
  return JSON.stringify(out);
}

/**
 * What an export that wrote no file, or a push that kept nothing in a store (`pushing`), says to the person; null when
 * nothing is to be said (they chose no file).
 */
export function exportProblem(status: string, pushing = false): MessageKey | null {
  return status === "cancelled" || status === "ok" || status === "secrets" ? null
    : status === "declined" ? "Nothing left: the secrets stay where they are until you confirm."
    : status === "too_many" ? "More secrets were found than a person reads: remove them from the artifact, then export it."
    : status === "invalid_name" ? "The name of the file is not one of this format: keep the name and the extension that are proposed."
    : status === "conflict" ? "Somebody saved a newer revision in the store: nothing was written. Pull it, bring the changes together, then push again."
    : status === "refused" ? "The store refuses it: check that you are signed in to it and that the place is still connected."
    : status === "changed" ? "The store or the artifact was no longer what you chose once you answered: nothing left. Choose again."
    : pushing ? "The artifact could not be kept in the store."
    : "The artifact could not be exported.";
}

/**
 * What names a place among those of a list, whatever their order: its store and its id, or that it is where the
 * artifact is kept. A list read again keeps what was chosen by it; what a push gives the host is the `choice` of the
 * place as the list that is shown has it.
 */
export function placeKey(place: ArtifactExportPlace): string {
  return `place:${JSON.stringify([place.store, place.location ?? null])}`;
}

/**
 * What a place of a store is called in the list: the store, who it is signed in as when the store says, and the place;
 * and that a new revision goes there when the artifact is kept there.
 */
export function placeLabel(place: Omit<ArtifactExportPlace, "choice">, newRevision: (store: string) => string): string {
  const store = place.account ? `${place.storeName} (${place.account})` : place.storeName;
  const where = place.name ? `${store} — ${place.name}` : store;
  return place.kept ? newRevision(where) : where;
}

/** A revision in a line: when it was written and by whom, when the store says, and its id. */
export function revisionLine(revision: ArtifactRevision, format: (date: Date) => string): string {
  const when = revision.modifiedAt ? new Date(revision.modifiedAt) : null;
  // (The id of a commit is shown as git shortens it.)
  const id = /^[0-9a-f]{40}([0-9a-f]{24})?$/.test(revision.id) ? revision.id.slice(0, 10) : revision.id;
  return [when && !Number.isNaN(when.getTime()) ? format(when) : null, revision.author || null, revision.summary || null, id].filter(part => part).join(" — ");
}

/** A format in the list: its name and its extension, said once when the name already ends with it. */
export function exportFormatLabel(name: string, extension: string): string {
  const shown = name.trim();
  return !extension || shown.toLowerCase().includes(extension.toLowerCase()) ? shown : `${shown} (${extension})`;
}

/** Where a secret was found, in a line: the file and its line, and what was recognized. */
export function findingLine(finding: ArtifactExportFinding): string {
  return `${finding.path}:${finding.line} — ${finding.rule}${finding.preview ? ` (${finding.preview})` : ""}`;
}

/**
 * The export of an artifact, between the bar of its tab and its page: where it goes (a file in a format, or a place of
 * a store the person connected) and whether its comments leave with it; then, when secrets were found in what would
 * leave, where they are, all of them, and the choice of the person. What leaves waits for that choice with the bytes
 * that were scanned. Letting them leave is confirmed by the system, which the page of the artifact and the tools that
 * drive the window do not answer. For an artifact a store keeps, the revisions of that store are listed on demand;
 * for an artifact of a project that is in none, the commits of git that changed its folder.
 */
const OPENABLE_EXPORT_EXT = /\.(?:pptx|pdf|html?|docx|png|jpe?g|webp|gif|svg|md|txt|csv|json|ya?ml|zip)$/i;

/** Returns whether an exported file path has a supported safe document/media extension for OS default-app open. */
export function isOpenableExportPath(path: string | null | undefined): boolean {
  return typeof path === "string" && OPENABLE_EXPORT_EXT.test(path.trim());
}

export function ArtifactExport({ leaving, inProject, onExport, onPreviewExport, onExportProgress, onCancelExport, onRevealExport, onOpenExport, onPush, onDecide, onRevisions, onChanged, onClose }: {
  /** Where the artifact can go; null while it is read. */
  leaving: ArtifactLeaving | null;
  /** Whether the artifact is of a project: its history is then the one git keeps of its folder, while no store keeps it. */
  inProject?: boolean;
  onExport: (format: string, includeReview: boolean, options?: string | null, expectedRevision?: string | null, attemptId?: string | null) => Promise<ArtifactExportResult>;
  /** Optional revision-bound preflight loss preview for formats with options. */
  onPreviewExport?: (format: string, includeReview: boolean, options?: string | null) => Promise<ArtifactExportPreviewResult>;
  /** Optional progress reader polled while an export runs. */
  onExportProgress?: () => Promise<ArtifactExportProgress | null>;
  /** Optional handler to abort an in-flight export attempt. */
  onCancelExport?: (attemptId?: string | null) => Promise<boolean>;
  /** Optional handler to reveal the exported file in the OS file manager. */
  onRevealExport?: (path: string) => Promise<boolean>;
  /** Optional handler to open the exported file externally. */
  onOpenExport?: (path: string) => Promise<boolean>;
  /** Keeps the artifact in a place of a store. */
  onPush: (place: ArtifactExportPlace, includeReview: boolean, attemptId?: string | null) => Promise<ArtifactExportResult>;
  /** The decision of the person for what waits to leave. */
  onDecide: (exportId: string, allow: boolean) => Promise<ArtifactExportResult>;
  /** The revisions the store of the artifact keeps, or the commits of git that changed its folder. */
  onRevisions: () => Promise<ArtifactRevisionsResult>;
  /** What was chosen is no longer what the list showed (another account, another place of the artifact): the list is read again. */
  onChanged?: () => void;
  onClose: () => void;
}) {
  const { t, locale } = useShellLanguage();
  const formats = leaving?.formats ?? null, places = leaving?.places ?? [];
  // What is chosen: `format:<id>`, or a place by what names it (`placeKey`), which a list read again in another order does not change.
  const [choice, setChoice] = useState("");
  const [review, setReview] = useState(false);
  const [revealWhenDone, setRevealWhenDone] = useState<boolean>(readRevealDefault);
  const [optionValuesByFormat, setOptionValuesByFormat] = useState<Record<string, Record<string, string | boolean>>>({});
  const [previewState, setPreviewState] = useState<Readonly<{ key: string; status: "loading" | "ready" | "unavailable" | "failed"; result: ArtifactExportPreviewResult | null }> | null>(null);
  const [busy, setBusy] = useState(false);
  const [cancelling, setCancelling] = useState(false);
  const [progress, setProgress] = useState<ArtifactExportProgress | null>(null);
  const [copiedPath, setCopiedPath] = useState(false);
  // The export that waits for a decision, and what was found in it.
  const [waiting, setWaiting] = useState<Readonly<{ exportId: string; findings: readonly ArtifactExportFinding[] }> | null>(null);
  // What was found in an export that ended: nothing is to be decided, it is said.
  const [refused, setRefused] = useState<readonly ArtifactExportFinding[] | null>(null);
  const [problem, setProblem] = useState<MessageKey | null>(null);
  const [written, setWritten] = useState<string | null>(null);
  // What a store said of what it wrote: that somebody else saved at the same time, and that it keeps both revisions.
  const [stored, setStored] = useState<ArtifactExportResult["stored"] | null>(null);
  const [losses, setLosses] = useState<readonly string[]>([]);
  const [totalLossCount, setTotalLossCount] = useState<number>(0);
  // The revisions of the store that keeps the artifact: read when the person asks; "loading" meanwhile.
  const [revisions, setRevisions] = useState<ArtifactRevisionsResult | "loading" | null>(null);
  const choices = [...(formats ?? []).map(candidate => `format:${candidate.id}`), ...places.map(placeKey)];
  const chosen = choices.includes(choice) ? choice : choices[0] ?? "";
  const place = chosen.startsWith("place:") ? places.find(candidate => placeKey(candidate) === chosen) ?? null : null;
  const selectedFormat: ArtifactExportFormat | null = chosen.startsWith("format:")
    ? (formats ?? []).find(candidate => `format:${candidate.id}` === chosen) ?? null
    : null;
  const optionFields = useMemo(() => parseExportOptionsSchema(selectedFormat?.optionsSchema), [selectedFormat?.optionsSchema]);
  const currentOptions = useMemo(() => {
    if (!selectedFormat || optionFields.length === 0) return null;
    const saved = optionValuesByFormat[selectedFormat.id] ?? {};
    const out: Record<string, string | boolean> = {};
    for (const f of optionFields) {
      out[f.key] = saved[f.key] ?? f.defaultValue;
    }
    return out;
  }, [selectedFormat, optionFields, optionValuesByFormat]);
  const currentOptionsJson = useMemo(() => currentOptions ? exportOptionsJson(optionFields, currentOptions) : null, [optionFields, currentOptions]);
  const optionSections = useMemo(() => {
    const sections: ExportOptionSection[] = [];
    for (const field of optionFields) {
      if (field.section && !sections.some(section => section.key === field.section!.key)) sections.push(field.section);
    }
    return sections;
  }, [optionFields]);
  const previewRequired = Boolean(onPreviewExport && selectedFormat && optionFields.length > 0);
  const previewTupleKey = selectedFormat ? `${selectedFormat.id}|${review ? 1 : 0}|${currentOptionsJson ?? ""}` : "";
  // The host gives a new function at each of its renders: the check runs again only when the format, its options or the comments change.
  const previewExportRef = useRef(onPreviewExport); previewExportRef.current = onPreviewExport;

  useEffect(() => {
    const previewExport = previewExportRef.current;
    if (!previewRequired || !selectedFormat || !previewExport) {
      setPreviewState(null);
      return;
    }
    let cancelled = false;
    const key = previewTupleKey;
    // Immediately invalidate any previous receipt for an earlier option/review/format tuple!
    setPreviewState({ key, status: "loading", result: null });
    void previewExport(selectedFormat.id, review, currentOptionsJson).then(res => {
      if (cancelled) return;
      if (res.status === "ok") {
        setPreviewState({ key, status: "ready", result: res });
      } else if (res.status === "unavailable") {
        setPreviewState({ key, status: "unavailable", result: res });
      } else {
        setPreviewState({ key, status: "failed", result: res });
      }
    });
    return () => { cancelled = true; };
  }, [previewRequired, selectedFormat?.id, review, currentOptionsJson, previewTupleKey]);

  const activePreview = previewState && previewState.key === previewTupleKey ? previewState : null;
  const preview = activePreview?.status === "ready" ? activePreview.result : null;
  const previewBlocksExport = !place && previewRequired && (
    !activePreview
    || activePreview.status === "loading"
    || activePreview.status === "failed"
    || (currentOptions?.profile === "strict" && (preview?.totalLossCount ?? 0) > 0)
  );
  // Whether what last ran was a push: its failures are those of a store.
  const pushed = useRef(false);
  const attemptIdRef = useRef<string | null>(null);
  const busyRef = useRef(false);
  busyRef.current = busy;
  // An export that waits is answered when the strip goes: nothing leaves without the person. One that says it waits
  // after the strip went (it was still being prepared) is answered then.
  const unanswered = useRef<string | null>(null);
  const gone = useRef(false);
  const decides = useRef(onDecide); decides.current = onDecide;
  const revealRef = useRef(revealWhenDone); revealRef.current = revealWhenDone;
  const onRevealRef = useRef(onRevealExport); onRevealRef.current = onRevealExport;
  const onCancelRef = useRef(onCancelExport); onCancelRef.current = onCancelExport;
  useEffect(() => {
    gone.current = false;
    return () => { gone.current = true; if (unanswered.current) void decides.current(unanswered.current, false); unanswered.current = null; };
  }, []);

  // Poll live export progress strictly while an export is actively running.
  useEffect(() => {
    if (!busy || waiting || !onExportProgress) {
      setProgress(null);
      return;
    }
    let alive = true;
    const poll = () => {
      void onExportProgress().then(snap => {
        if (alive && snap?.active) setProgress(snap);
      });
    };
    poll();
    const timer = window.setInterval(poll, 350);
    return () => { alive = false; window.clearInterval(timer); };
  }, [busy, waiting, onExportProgress]);

  const took = (result: ArtifactExportResult) => {
    if (gone.current) {
      if (result.status === "secrets" && result.exportId) void decides.current(result.exportId, false);
      return;
    }

    if (result.status === "changed") onChanged?.();
    setBusy(false);
    setCancelling(false);
    setProgress(null);
    setLosses(result.losses);
    setTotalLossCount(result.totalLossCount ?? result.losses.length);
    const waits = result.status === "secrets" && result.exportId ? { exportId: result.exportId, findings: result.findings } : null;
    setWaiting(waits); unanswered.current = waits?.exportId ?? null;
    setRefused(result.status === "too_many" || result.status === "declined" ? result.findings : null);
    if (result.status === "ok") {
      setWritten(result.file ?? "");
      setStored(result.stored ?? null);
      if (!result.stored && result.file && revealRef.current) {
        void onRevealRef.current?.(result.file);
      }
    } else {
      setProblem(exportProblem(result.status, pushed.current));
    }
  };
  const run = () => {
    if (!chosen || busy) return;
    const attemptId = globalThis.crypto?.randomUUID?.() ?? `exp-${Date.now()}-${Math.random().toString(36).slice(2, 10)}`;
    attemptIdRef.current = attemptId;
    setBusy(true); setCancelling(false); setProgress(null); setCopiedPath(false); setProblem(null); setWritten(null); setStored(null); setRefused(null);
    pushed.current = !!place;
    const expectedRev = preview?.status === "ok" && preview.revision ? preview.revision : undefined;
    void (place
      ? onPush(place, review, attemptId)
      : onExport(chosen.slice(7), review, currentOptionsJson ?? undefined, expectedRev, attemptId)).then(result => {
        if (attemptIdRef.current === attemptId) attemptIdRef.current = null;
        took(result);
      });
  };
  const cancelActive = () => {
    if (waiting) { decide(false); return; }
    if (busy) {
      if (!cancelling && onCancelRef.current) {
        const targetAttempt = attemptIdRef.current;
        setCancelling(true);
        void onCancelRef.current(targetAttempt).then(ok => {
          if (!ok && !gone.current && busyRef.current && attemptIdRef.current === targetAttempt) {
            setCancelling(false);
          }
        }, () => {
          if (!gone.current && busyRef.current && attemptIdRef.current === targetAttempt) {
            setCancelling(false);
          }
        });
      }
      return;
    }
    onClose();
  };
  const copyWrittenPath = () => {
    if (!written) return;
    void navigator.clipboard?.writeText(written).then(() => {
      setCopiedPath(true);
      window.setTimeout(() => { if (!gone.current) setCopiedPath(false); }, 1800);
    }, () => undefined);
  };
  const listRevisions = () => {
    if (revisions === "loading") return;
    if (revisions) { setRevisions(null); return; }
    setRevisions("loading");
    void onRevisions().then(setRevisions);
  };
  const dated = new Intl.DateTimeFormat(formatLocale(locale), { dateStyle: "medium", timeStyle: "short" });
  const decide = (allow: boolean) => {
    if (!waiting || busy) return;
    setBusy(true); setProblem(null); unanswered.current = null;
    void onDecide(waiting.exportId, allow).then(result => { took(result); if (!allow) onClose(); });
  };
  const found = waiting?.findings ?? refused;

  // What can be chosen: the formats of a file, then the places of the stores the person connected.
  const choiceOptions: MenuSelectOption[] = [
    ...(formats ?? []).map(candidate => ({ value: `format:${candidate.id}`, label: exportFormatLabel(candidate.name, candidate.extension), group: places.length > 0 ? t("A file") : undefined })),
    ...places.map(candidate => ({ value: placeKey(candidate), label: placeLabel(candidate, store => t("New revision in {store}", { store })), group: t("A store") })),
  ];
  const done = written !== null || !!refused;
  const canCancelBusy = busy && !waiting && Boolean(onCancelExport);
  const close = () => { if (waiting) decide(false); else if (busy) cancelActive(); else onClose(); };
  const progressRatio = progress && typeof progress.completed === "number" && typeof progress.total === "number" && progress.total > 0
    ? Math.max(0, Math.min(1, progress.completed / progress.total))
    : undefined;

  // The dialog carries the class of the export: what is in it (its lists, its buttons, what it says) is found under it.
  // A checkbox of a boolean option, in the section of the option or among the checkboxes of the dialog.
  const optionCheckbox = (field: ExportOptionField) => (
    <Checkbox
      key={field.key}
      disabled={busy}
      checked={currentOptions?.[field.key] === true}
      title={field.description}
      onChange={e => {
        if (!selectedFormat) return;
        const nextChecked = e.currentTarget.checked;
        const fmtId = selectedFormat.id;
        const fieldKey = field.key;
        setOptionValuesByFormat(prev => ({ ...prev, [fmtId]: { ...(prev[fmtId] ?? {}), [fieldKey]: nextChecked } }));
      }}
    >{field.label}</Checkbox>
  );

  return <Dialog isOpen className="artifact-export" title={t("Export the artifact")} icon={<AppIcon name="download" size={18} />}
    canOutsideClickClose={!busy && !waiting} canEscapeKeyClose={!busy || canCancelBusy} isCloseButtonShown={!busy || canCancelBusy} onClose={close}>
    <DialogBody className="artifact-export-body">
      {written !== null ? (
        stored ? (
          <p role="status">{t(stored.conflict ? "Kept in {place}. Somebody else saved there at the same time: the store keeps what both wrote." : "Kept in {place}", { place: written })}</p>
        ) : (
          <div className="artifact-export-done">
            <p role="status">{t("Exported to {file}", { file: written })}</p>
            {written && (
              <div className="artifact-export-path-row">
                {onOpenExport && isOpenableExportPath(written) ? (
                  <button
                    type="button"
                    className="artifact-export-path-link"
                    title="Open exported file"
                    onClick={() => void onOpenExport(written)}
                  >
                    <code>{written}</code>
                  </button>
                ) : (
                  <code className="artifact-export-path-text">{written}</code>
                )}
                <div className="artifact-export-path-actions">
                  <Tooltip content={copiedPath ? "Copied" : "Copy file path"}>
                    <Button size="small" minimal icon={<AppIcon name={copiedPath ? "check" : "copy"} size={13} />} text={copiedPath ? "Copied" : "Copy"} onClick={copyWrittenPath} />
                  </Tooltip>
                  {onOpenExport && isOpenableExportPath(written) && (
                    <Tooltip content="Open file with default app">
                      <Button size="small" minimal icon={<AppIcon name="openExternal" size={13} />} text="Open" onClick={() => void onOpenExport(written)} />
                    </Tooltip>
                  )}
                  {onRevealExport && (
                    <Tooltip content="Show in file explorer">
                      <Button size="small" minimal icon={<AppIcon name="folder" size={13} />} text="Show in folder" onClick={() => void onRevealExport(written)} />
                    </Tooltip>
                  )}
                </div>
              </div>
            )}
          </div>
        )
      )
        : found && found.length > 0 ? <>
          <p role="alert">{t(found.length === 1 ? "{count} secret was found in what would leave. Nothing was written." : "{count} secrets were found in what would leave. Nothing was written.", { count: found.length })}</p>
          <ul className="artifact-export-findings">{found.map((finding, index) => <li key={`${index}:${findingLine(finding)}`}>{findingLine(finding)}</li>)}</ul>
          {waiting && <p className="artifact-trust-note">{t(busy ? "Your computer asks you to confirm: nothing leaves until you do." : "Remove them from the artifact, or let them leave: your computer then asks you to confirm.")}</p>}
        </>
        : <>
          <div className="artifact-export-row">
            <span className="artifact-export-label">{t(places.length > 0 ? "Format or place" : "Format")}</span>
            <MenuSelect className="artifact-export-format" ariaLabel={t(places.length > 0 ? "Format or place" : "Format")} value={chosen} options={choiceOptions}
              disabled={!formats || busy} onChange={setChoice} />
          </div>
          {selectedFormat && optionFields.length > 0 && currentOptions && optionFields.filter(field => field.type === "enum").map(field => (
            <div key={field.key} className="artifact-export-row" title={field.description}>
              <span className="artifact-export-label">{field.label}</span>
              <MenuSelect
                ariaLabel={field.label}
                disabled={busy}
                value={String(currentOptions[field.key] ?? field.defaultValue)}
                options={(field.options ?? []).map(option => ({ value: option, label: exportOptionWords(option) }))}
                onChange={next => {
                  const fmtId = selectedFormat.id;
                  const fieldKey = field.key;
                  setOptionValuesByFormat(prev => ({ ...prev, [fmtId]: { ...(prev[fmtId] ?? {}), [fieldKey]: next } }));
                }}
              />
            </div>
          ))}
          {selectedFormat && currentOptions && optionSections.map(section => (
            <div key={section.key} className="artifact-export-row artifact-export-section" role="group" aria-label={section.label} title={section.description}>
              <span className="artifact-export-label">{section.label}</span>
              <div className="artifact-export-checks">
                {optionFields.filter(field => field.section?.key === section.key).map(field => optionCheckbox(field))}
              </div>
            </div>
          ))}
          <div className="artifact-export-checks">
            {selectedFormat && currentOptions && optionFields.filter(field => field.type === "boolean" && !field.section).map(field => optionCheckbox(field))}
            <Checkbox checked={review} disabled={busy} onChange={event => setReview(event.currentTarget.checked)}>{t("With its comments")}</Checkbox>
            {!place && onRevealExport && (
              <Checkbox
                checked={revealWhenDone}
                disabled={busy}
                onChange={event => {
                  const next = event.currentTarget.checked;
                  setRevealWhenDone(next);
                  try { globalThis.localStorage?.setItem(REVEAL_STORAGE_KEY, String(next)); } catch { /* ignore */ }
                }}
              >
                Show in folder when done
              </Checkbox>
            )}
          </div>
          {busy && (
            <div className="artifact-export-progress" role="status" aria-live="polite">
              <div className="artifact-export-progress-head">
                <span>{cancelling ? "Cancelling export…" : (progress?.message || "Exporting…")}</span>
                {progressRatio !== undefined && (
                  <span className="artifact-export-progress-pct">{Math.round(progressRatio * 100)}%</span>
                )}
              </div>
              <ProgressBar
                intent={cancelling ? Intent.WARNING : Intent.PRIMARY}
                value={progressRatio}
                stripes={progressRatio === undefined || progressRatio < 1}
                animate={progressRatio === undefined || progressRatio < 1}
              />
            </div>
          )}
        </>}
      {!done && !found && activePreview?.status === "loading" && (
        <p className="artifact-trust-note" role="status">Checking what this format keeps…</p>
      )}
      {!done && !found && activePreview?.status === "failed" && (
        <p className="artifact-comments-problem" role="alert">What this format keeps could not be checked: change an option, or reload the artifact, then export.</p>
      )}
      {!done && !found && preview && preview.status === "ok" && preview.totalLossCount > 0 && (
        <div className="artifact-export-preview">
          <p className="artifact-trust-note" role="status">
            {currentOptions?.profile === "strict"
              ? `The strict profile refuses this export: ${preview.totalLossCount} ${preview.totalLossCount === 1 ? "item" : "items"} would not stay editable. Choose Editable or Visual copy, or change what is listed:`
              : `${preview.totalLossCount} ${preview.totalLossCount === 1 ? "item" : "items"} will not be kept as written${preview.totalLossCount > Math.min(12, preview.losses.length) ? ` (the first ${Math.min(12, preview.losses.length)} shown)` : ""}:`}
          </p>
          <ul className="artifact-export-findings" aria-label={t("What this format did not keep")}>
            {preview.losses.slice(0, 12).map((loss, idx) => <li key={`${idx}:${loss}`}>{loss}</li>)}
          </ul>
        </div>
      )}
      {revisions === "loading" ? <p role="status">{t("Loading…")}</p>
        : revisions && (revisions.status === "not_kept" ? <p role="status">{t("Git has no commit that changed this folder.")}</p>
          : revisions.status !== "ok" ? <p className="artifact-comments-problem" role="alert">{t("The revisions could not be listed.")}</p>
          : revisions.revisions.length === 0 ? <p role="status">{t("The store lists no revision.")}</p>
          : <ul className="artifact-export-findings" aria-label={t("Revisions")}>{revisions.revisions.map(revision => <li key={revision.id} data-current={revision.current || undefined}>
            {revisionLine(revision, date => dated.format(date))}{revision.current && <> · <strong>{t("the one on this computer")}</strong></>}
          </li>)}</ul>)}
      {problem && <p className="artifact-comments-problem" role="alert">{t(problem)}</p>}
      {losses.length > 0 && <>
        {totalLossCount > losses.length && <p className="artifact-trust-note">Showing {losses.length} of {totalLossCount} fidelity notes.</p>}
        <ul className="artifact-export-findings" aria-label={t("What this format did not keep")}>{losses.map((loss, idx) => <li key={`${idx}:${loss}`}>{loss}</li>)}</ul>
      </>}
    </DialogBody>
    <DialogFooter actions={done ? <Button intent="primary" onClick={onClose}>{t("Close")}</Button> : <>
      <Button disabled={(busy && !canCancelBusy) || cancelling} onClick={close}>{cancelling ? "Cancelling…" : t("Cancel")}</Button>
      {waiting ? <Button intent="warning" variant="outlined" disabled={busy} onClick={() => decide(true)}>{t("Let them leave…")}</Button>
        : <Button intent="primary" disabled={busy || !chosen || previewBlocksExport} onClick={run}>{t(place ? "Keep in the store" : "Export…")}</Button>}
    </>}>
      {!done && !found && (leaving?.kept ? <Button variant="minimal" size="small" active={!!revisions} onClick={listRevisions}>{t("Revisions in {store}", { store: leaving.kept.storeName })}</Button>
        : leaving && inProject && <Button variant="minimal" size="small" active={!!revisions} onClick={listRevisions}>{t("History in git")}</Button>)}
    </DialogFooter>
  </Dialog>;
}
