import { useEffect, useState } from "react";
import { Button, Checkbox, HTMLSelect } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import type { MessageKey } from "../localization";
import { useShellLanguage } from "../shellLanguage";
import type { ArtifactExportFinding, ArtifactExportFormat, ArtifactExportResult } from "./artifactHost";

/** What an export that wrote no file says to the person; null when nothing is to be said (they chose no file). */
export function exportProblem(status: string): MessageKey | null {
  return status === "cancelled" || status === "ok" || status === "secrets" ? null
    : status === "declined" ? "Nothing left: the secrets stay where they are until you confirm."
    : status === "invalid_name" ? "The name of the file is not one of this format: keep the name and the extension that are proposed."
    : "The artifact could not be exported.";
}

/** Where a secret was found, in a line: the file and its line, and what was recognized. */
export function findingLine(finding: ArtifactExportFinding): string {
  return `${finding.path}:${finding.line} — ${finding.rule}${finding.preview ? ` (${finding.preview})` : ""}`;
}

/**
 * The export of an artifact, between the bar of its tab and its page: the format and whether its comments leave with
 * it; then, when secrets were found in what would leave, where they are, and the choice of the person. Letting them
 * leave is confirmed by the system, which the page of the artifact and the tools that drive the window do not answer.
 */
export function ArtifactExport({ formats, onExport, onClose }: {
  /** The formats; null while they are read. */
  formats: readonly ArtifactExportFormat[] | null;
  /** Exports: without findings to export, with the findings that were shown to let them leave. */
  onExport: (format: string, includeReview: boolean, shown: readonly ArtifactExportFinding[] | null) => Promise<ArtifactExportResult>;
  onClose: () => void;
}) {
  const { t } = useShellLanguage();
  const [format, setFormat] = useState("");
  const [review, setReview] = useState(false);
  const [busy, setBusy] = useState(false);
  const [found, setFound] = useState<readonly ArtifactExportFinding[] | null>(null);
  const [problem, setProblem] = useState<MessageKey | null>(null);
  const [written, setWritten] = useState<string | null>(null);
  const [losses, setLosses] = useState<readonly string[]>([]);
  const chosen = formats?.some(candidate => candidate.id === format) ? format : formats?.[0]?.id ?? "";
  // Another format or another content is another export: what was found is for the one that was asked.
  useEffect(() => { setFound(null); setProblem(null); }, [chosen, review]);
  const run = (shown: readonly ArtifactExportFinding[] | null) => {
    if (!chosen || busy) return;
    setBusy(true); setProblem(null); setWritten(null);
    void onExport(chosen, review, shown).then(result => {
      setBusy(false);
      setLosses(result.losses);
      if (result.status === "ok") { setFound(null); setWritten(result.file ?? ""); return; }
      // What is found now is what is shown: the list of the answer, when there is one.
      if (result.findings.length > 0) setFound(result.findings); else if (result.status !== "declined") setFound(null);
      setProblem(exportProblem(result.status));
    });
  };

  return <section className="artifact-export" aria-label={t("Export the artifact")}>
    <AppIcon name="download" size={18} />
    <div className="artifact-export-body">
      {written !== null ? <p role="status">{t("Exported to {file}", { file: written })}</p>
        : found ? <>
          <p role="alert">{t(found.length === 1 ? "{count} secret was found in what would leave. Nothing was written." : "{count} secrets were found in what would leave. Nothing was written.", { count: found.length })}</p>
          <ul className="artifact-export-findings">{found.slice(0, 50).map(finding => <li key={findingLine(finding)}>{findingLine(finding)}</li>)}</ul>
          <p className="artifact-trust-note">{t(busy ? "Your computer asks you to confirm: nothing leaves until you do." : "Remove them from the artifact, or let them leave: your computer then asks you to confirm.")}</p>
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
      {written !== null ? <Button onClick={onClose}>{t("Close")}</Button> : <>
        <Button variant="minimal" disabled={busy} onClick={onClose}>{t("Cancel")}</Button>
        {found ? <Button intent="warning" variant="outlined" disabled={busy} onClick={() => run(found)}>{t("Let them leave…")}</Button>
          : <Button intent="primary" disabled={busy || !chosen} onClick={() => run(null)}>{t("Export…")}</Button>}
      </>}
    </div>
  </section>;
}
