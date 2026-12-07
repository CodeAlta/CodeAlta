import { useEffect, useRef, useState } from "react";
import { Button, Callout, Dialog, DialogBody, DialogFooter, FormGroup, HTMLSelect, InputGroup, Switch } from "@blueprintjs/core";
import type { MemoryPromotePreviewResponse, MemoryRecordDto } from "#neoastra";
import { ActivitySpinner } from "../ActivitySpinner";
import { AppIcon } from "../AppIcon";
import { DiffPreview } from "../changes/DiffPreview";
import { frontLayer } from "../frontLayer";
import { useShellLanguage } from "../shellLanguage";
import { promotionTargets, rulePathsOf, shortRevision, type MemoryApi, type MemoryTarget, type PromotionTarget } from "./memoryModel";

type Preview = Readonly<{ key: string; reply: MemoryPromotePreviewResponse | null }>;

/**
 * Promotes a memory to the instructions of the project: a file every agent of every person who works on the project
 * reads. The target is chosen, the host shows the change it would make, and Apply writes it in the folder of the
 * project, where it is reviewed and committed like any other change. Apply names the memory and the file as they were
 * previewed: the host refuses when either changed since. It waits for the preview of what the form says now: paths
 * that are being typed, or another host, space or project, leave nothing to apply.
 */
export function MemoryPromoteModal({ api, target, item, projectName, onApplied, onClose }: {
  api: MemoryApi; target: MemoryTarget; item: MemoryRecordDto; projectName: string;
  /** Called once the file was written, with its path in the project and whether the memory went to the Trash. */
  onApplied: (path: string, movedToTrash: boolean) => void;
  onClose: () => void;
}) {
  const { t } = useShellLanguage();
  const layer = useRef(frontLayer());
  const [to, setTo] = useState<PromotionTarget>("agents");
  const [paths, setPaths] = useState("");
  const [settledPaths, setSettledPaths] = useState<string | null>(null);
  const [moveToTrash, setMoveToTrash] = useState(true);
  const [preview, setPreview] = useState<Preview | null>(null);
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string | null>(null);
  // A refused Apply reads the preview again: the file or the memory changed since.
  const [attempt, setAttempt] = useState(0);
  const rule = promotionTargets.find(candidate => candidate.value === to)!.rule;
  // The paths of a rule are previewed once the typing rests; until then, the preview shown is of other paths.
  const typedPaths = rulePathsOf(paths);
  useEffect(() => {
    const timer = setTimeout(() => setSettledPaths(typedPaths), 300);
    return () => clearTimeout(timer);
  }, [typedPaths]);
  const rulePaths = rule ? settledPaths : null;
  const key = JSON.stringify([target.expectedEpoch, target.spaceId, target.projectId, item.id, item.scope, item.revision, to, rulePaths, attempt]);
  useEffect(() => {
    const controller = new AbortController();
    void api.previewPromotion({ ...target, scope: item.scope, id: item.id, target: to, rulePaths }, { signal: controller.signal, timeoutMilliseconds: 30_000 }).then(reply => {
      if (!controller.signal.aborted) setPreview({ key, reply });
    }, () => { if (!controller.signal.aborted) setPreview({ key, reply: null }); });
    return () => controller.abort();
  }, [api, key]);
  // The preview of what the form says now: of this key, and of the paths as they are typed.
  const current = preview?.key === key && (!rule || typedPaths === settledPaths) ? preview : null;
  const ready = current?.reply?.status === "ok" ? current.reply : null;

  async function apply() {
    if (!ready || busy) return;
    setBusy(true); setFailure(null);
    try {
      const result = await api.applyPromotion({ ...target, scope: item.scope, id: item.id, target: to, rulePaths, moveLocalToTrash: moveToTrash,
        expectedSourceRevision: ready.sourceRevision ?? "", expectedTargetHashBefore: ready.targetHashBefore ?? "" }, { timeoutMilliseconds: 30_000 });
      if (result.status === "ok") { onApplied(result.relativeTargetPath ?? ready.relativeTargetPath ?? "", result.localMemoryMovedToTrash); return; }
      setFailure(result.errorMessage ?? result.status);
      setAttempt(value => value + 1);
    } catch { setFailure(""); } finally { setBusy(false); }
  }

  return <Dialog isOpen className="memory-promote" title={t("Promote to the instructions of the project")} icon={<AppIcon name="arrowUp" size={18} />}
    portalContainer={layer.current} canOutsideClickClose={false} onClose={() => { if (!busy) onClose(); }}>
    <DialogBody>
      <p className="memory-promote-lead">{t("“{name}” becomes part of a file of {project} that every agent reads, for everyone who works on the project. Nothing is committed: review the change as any other.",
        { name: item.name, project: projectName })}</p>
      {failure !== null && <Callout compact intent="danger" role="alert" className="memory-promote-failure">
        <strong>{t("The promotion was not applied.")}</strong>{failure && <div className="config-editor-diagnostic">{failure}</div>}</Callout>}
      <div className="memory-editor-row">
        <FormGroup label={t("Target")} labelFor="memory-promote-target">
          <HTMLSelect id="memory-promote-target" fill value={to} disabled={busy} onChange={event => setTo(event.target.value as PromotionTarget)}>
            {promotionTargets.map(candidate => <option key={candidate.value} value={candidate.value}>{candidate.file.replace("<id>", item.id)}</option>)}
          </HTMLSelect>
        </FormGroup>
        {rule && <FormGroup label={t("Applies to")} labelFor="memory-promote-paths" helperText={t("Path patterns, separated by commas (src/**/*.ts). Empty, the rule applies everywhere.")}>
          <InputGroup id="memory-promote-paths" value={paths} disabled={busy} spellCheck={false} placeholder="src/**/*.ts" onChange={event => setPaths(event.target.value)} />
        </FormGroup>}
      </div>
      <div className="memory-promote-preview" aria-live="polite" data-state={!current ? "loading" : ready ? "ready" : "failed"}>
        {!current ? <p className="memory-empty" role="status"><ActivitySpinner size={13} /> {t("Preparing the preview…")}</p>
          : !ready ? <Callout compact intent="warning" role="alert">{current.reply?.errorMessage ?? t("The preview could not be prepared.")}</Callout>
          : <>
            <p className="memory-promote-file"><AppIcon name="file" size={14} /><code><bdi>{ready.relativeTargetPath}</bdi></code>
              {!ready.targetExists ? <span className="memory-promote-hash">{t("New file")}</span>
                : ready.targetHashBefore && <span className="memory-promote-hash" title={ready.targetHashBefore}>{shortRevision(ready.targetHashBefore)}</span>}</p>
            {ready.unifiedDiff?.trim() ? <DiffPreview text={ready.unifiedDiff} path={ready.relativeTargetPath ?? undefined} />
              : <p className="memory-empty">{t("The file already says this: nothing would change.")}</p>}
          </>}
      </div>
      <Switch className="memory-promote-trash" checked={moveToTrash} disabled={busy} label={t("Move the memory to the Trash once it is promoted")}
        onChange={event => setMoveToTrash(event.currentTarget.checked)} />
    </DialogBody>
    <DialogFooter actions={<>
      <Button disabled={busy} onClick={onClose}>{t("Cancel")}</Button>
      <Button intent="primary" className="memory-promote-apply" loading={busy} disabled={!ready} onClick={() => void apply()}>{t("Apply promotion")}</Button>
    </>} />
  </Dialog>;
}
