import { useEffect, useRef, useState } from "react";
import { Button, Checkbox, HTMLSelect } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import type { MessageKey } from "../localization";
import { useShellLanguage } from "../shellLanguage";
import type { ArtifactExportFinding, ArtifactExportFormat, ArtifactExportResult } from "./artifactHost";

/** What an export that wrote no file says to the person; null when nothing is to be said (they chose no file). */
export function exportProblem(status: string): MessageKey | null {
  return status === "cancelled" || status === "ok" || status === "secrets" ? null
    : status === "declined" ? "Nothing left: the secrets stay where they are until you confirm."
    : status === "too_many" ? "More secrets were found than a person reads: remove them from the artifact, then export it."
    : status === "invalid_name" ? "The name of the file is not one of this format: keep the name and the extension that are proposed."
    : "The artifact could not be exported.";
}

/** Where a secret was found, in a line: the file and its line, and what was recognized. */
export function findingLine(finding: ArtifactExportFinding): string {
  return `${finding.path}:${finding.line} — ${finding.rule}${finding.preview ? ` (${finding.preview})` : ""}`;
}

/**
 * The export of an artifact, between the bar of its tab and its page: the format and whether its comments leave with
 * it; then, when secrets were found in what would leave, where they are, all of them, and the choice of the person.
 * The export waits for that choice with the bytes that were scanned. Letting them leave is confirmed by the system,
 * which the page of the artifact and the tools that drive the window do not answer.
 */
export function ArtifactExport({ formats, onExport, onDecide, onClose }: {
  /** The formats; null while they are read. */
  formats: readonly ArtifactExportFormat[] | null;
  onExport: (format: string, includeReview: boolean) => Promise<ArtifactExportResult>;
  /** The decision of the person for the export that waits. */
  onDecide: (exportId: string, allow: boolean) => Promise<ArtifactExportResult>;
  onClose: () => void;
}) {
  const { t } = useShellLanguage();
  const [format, setFormat] = useState("");
  const [review, setReview] = useState(false);
  const [busy, setBusy] = useState(false);
  // The export that waits for a decision, and what was found in it.
  const [waiting, setWaiting] = useState<Readonly<{ exportId: string; findings: readonly ArtifactExportFinding[] }> | null>(null);
  // What was found in an export that ended: nothing is to be decided, it is said.
  const [refused, setRefused] = useState<readonly ArtifactExportFinding[] | null>(null);
  const [problem, setProblem] = useState<MessageKey | null>(null);
  const [written, setWritten] = useState<string | null>(null);
  const [losses, setLosses] = useState<readonly string[]>([]);
  const chosen = formats?.some(candidate => candidate.id === format) ? format : formats?.[0]?.id ?? "";
  // An export that waits is answered when the strip goes: nothing leaves without the person.
  const unanswered = useRef<string | null>(null);
  const decides = useRef(onDecide); decides.current = onDecide;
  useEffect(() => () => { if (unanswered.current) void decides.current(unanswered.current, false); }, []);
  const took = (result: ArtifactExportResult) => {
    setBusy(false);
    setLosses(result.losses);
    const waits = result.status === "secrets" && result.exportId ? { exportId: result.exportId, findings: result.findings } : null;
    setWaiting(waits); unanswered.current = waits?.exportId ?? null;
    setRefused(result.status === "too_many" || result.status === "declined" ? result.findings : null);
    if (result.status === "ok") setWritten(result.file ?? ""); else setProblem(exportProblem(result.status));
  };
  const run = () => {
    if (!chosen || busy) return;
    setBusy(true); setProblem(null); setWritten(null); setRefused(null);
    void onExport(chosen, review).then(took);
  };
  const decide = (allow: boolean) => {
    if (!waiting || busy) return;
    setBusy(true); setProblem(null); unanswered.current = null;
    void onDecide(waiting.exportId, allow).then(result => { took(result); if (!allow) onClose(); });
  };
  const found = waiting?.findings ?? refused;

  return <section className="artifact-export" aria-label={t("Export the artifact")}>
    <AppIcon name="download" size={18} />
    <div className="artifact-export-body">
      {written !== null ? <p role="status">{t("Exported to {file}", { file: written })}</p>
        : found && found.length > 0 ? <>
          <p role="alert">{t(found.length === 1 ? "{count} secret was found in what would leave. Nothing was written." : "{count} secrets were found in what would leave. Nothing was written.", { count: found.length })}</p>
          <ul className="artifact-export-findings">{found.map((finding, index) => <li key={`${index}:${findingLine(finding)}`}>{findingLine(finding)}</li>)}</ul>
          {waiting && <p className="artifact-trust-note">{t(busy ? "Your computer asks you to confirm: nothing leaves until you do." : "Remove them from the artifact, or let them leave: your computer then asks you to confirm.")}</p>}
        </>
        : <div className="artifact-export-choice">
          <HTMLSelect aria-label={t("Format")} value={chosen} disabled={!formats || busy} onChange={event => setFormat(event.currentTarget.value)}>
            {(formats ?? []).map(candidate => <option key={candidate.id} value={candidate.id}>{candidate.name} ({candidate.extension})</option>)}
          </HTMLSelect>
          <Checkbox inline checked={review} disabled={busy} onChange={event => setReview(event.currentTarget.checked)}>{t("With its comments")}</Checkbox>
        </div>}
      {problem && <p className="artifact-comments-problem" role="alert">{t(problem)}</p>}
      {losses.length > 0 && <ul className="artifact-export-findings" aria-label={t("What this format did not keep")}>{losses.map(loss => <li key={loss}>{loss}</li>)}</ul>}
    </div>
    <div className="artifact-export-actions">
      {written !== null || refused ? <Button onClick={onClose}>{t("Close")}</Button> : <>
        <Button variant="minimal" disabled={busy} onClick={() => waiting ? decide(false) : onClose()}>{t("Cancel")}</Button>
        {waiting ? <Button intent="warning" variant="outlined" disabled={busy} onClick={() => decide(true)}>{t("Let them leave…")}</Button>
          : <Button intent="primary" disabled={busy || !chosen} onClick={run}>{t("Export…")}</Button>}
      </>}
    </div>
  </section>;
}
