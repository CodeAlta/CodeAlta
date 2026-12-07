import { useState } from "react";
import { Button, Callout, Card } from "@blueprintjs/core";
import type { MemoryClaudeImportResponse } from "#neoastra";
import { AppIcon } from "../AppIcon";
import { useShellLanguage } from "../shellLanguage";
import type { MemoryApi, MemoryTarget } from "./memoryModel";

/**
 * The import of the memories Claude Code keeps for the project: a preview says how many files it found, how many are
 * new, how many are already here and which ones it refuses (a secret, a file it cannot read), and the import copies
 * the new ones to the memories of the project. Importing twice adds nothing.
 */
export function MemoryImportPanel({ api, target, busy, onImported }: {
  api: MemoryApi; target: MemoryTarget; busy: boolean;
  /** Called once memories were imported: the page reads them again. */
  onImported: (count: number) => void;
}) {
  const { t } = useShellLanguage();
  const [working, setWorking] = useState<"preview" | "apply" | null>(null);
  const [preview, setPreview] = useState<MemoryClaudeImportResponse | null>(null);
  const [imported, setImported] = useState<MemoryClaudeImportResponse | null>(null);
  const [failure, setFailure] = useState<string | null>(null);

  async function run(step: "preview" | "apply") {
    if (working) return;
    setWorking(step); setFailure(null);
    try {
      const reply = step === "preview" ? await api.previewClaudeImport(target, { timeoutMilliseconds: 60_000 }) : await api.applyClaudeImport(target, { timeoutMilliseconds: 120_000 });
      if (reply.status !== "ok") { setFailure(reply.errorMessage ?? reply.status); return; }
      if (step === "preview") { setPreview(reply); setImported(null); }
      else { setImported(reply); setPreview(null); onImported(reply.importedOrNewCount); }
    } catch { setFailure(""); } finally { setWorking(null); }
  }
  const shown = imported ?? preview;
  const facts = (reply: MemoryClaudeImportResponse, done: boolean) => <dl className="memory-import-facts">
    <div><dt>{t("Files found")}</dt><dd>{reply.candidateCount}</dd></div>
    <div data-fact="new"><dt>{t(done ? "Imported" : "New")}</dt><dd>{reply.importedOrNewCount}</dd></div>
    <div><dt>{t("Already here")}</dt><dd>{reply.duplicateCount}</dd></div>
    <div data-fact="rejected" data-some={reply.rejectedCount > 0 || undefined}><dt>{t("Refused")}</dt><dd>{reply.rejectedCount}</dd></div>
  </dl>;

  return <Card className="appearance-settings memory-import" aria-labelledby="settings-memory-import-title" data-setting="memory.claude_import">
    <div className="memory-explorer-heading">
      <h2 id="settings-memory-import-title">{t("Import from Claude Code")}</h2>
      <span className="memory-spacer" />
      <Button className="memory-import-preview" icon={<AppIcon name="search" size={14} />} disabled={busy || !!working} loading={working === "preview"} onClick={() => void run("preview")}>{t("Preview import")}</Button>
      {preview && preview.importedOrNewCount > 0 && <Button intent="primary" className="memory-import-apply" icon={<AppIcon name="download" size={14} />} disabled={busy || !!working}
        loading={working === "apply"} onClick={() => void run("apply")}>
        {preview.importedOrNewCount === 1 ? t("Import 1 memory") : t("Import {count} memories", { count: preview.importedOrNewCount })}</Button>}
    </div>
    <p className="settings-field-help">{t("Claude Code keeps memories of its own for this project. Import them once to give them to the sessions of every provider; the files of Claude Code are left as they are.")}</p>
    {failure !== null && <Callout compact intent="danger" role="alert"><strong>{t("The import did not complete.")}</strong>{failure && <div className="config-editor-diagnostic">{failure}</div>}</Callout>}
    {shown && <div className="memory-import-result" data-state={imported ? "imported" : "preview"} role="status">
      {shown.sourceDirectory && <p className="memory-import-source"><AppIcon name="folder" size={13} /><code title={shown.sourceDirectory}><bdi>{shown.sourceDirectory}</bdi></code></p>}
      {facts(shown, !!imported)}
      {!imported && shown.importedOrNewCount === 0 && <p className="memory-empty">{t("Nothing new to import.")}</p>}
      {shown.rejectedReasons.length > 0 && <ul className="memory-import-rejected" aria-label={t("Refused")}>
        {shown.rejectedReasons.map((reason, index) => <li key={index}><AppIcon name="warning" size={13} /><span>{reason}</span></li>)}
      </ul>}
    </div>}
  </Card>;
}
