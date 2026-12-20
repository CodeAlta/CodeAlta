// The appearance of a project, in a popover beside its row of the Explorer: the personal override kept in the user's
// catalog, what the repository above sets, and what the repository itself declares in `.alta/config.toml`, which applies
// only once the user approved it. A choice is saved as it is made; Escape or a click elsewhere closes the popover.
import { Fragment, useContext, useEffect, useRef, useState, useSyncExternalStore } from "react";
import { Button, PopoverNext, Switch } from "@blueprintjs/core";
import type { WorkspaceProject } from "#neoastra";
import { AppIcon } from "../AppIcon";
import { showToast } from "../appToaster";
import { settingsFailure } from "../settingsEditing";
import { useShellLanguage } from "../shellLanguage";
import { describeAppearance, ScenePickerOpenerContext, ScopedAppearanceForm } from "./ScopedAppearanceForm";
import { emptyScopedAppearance, isEmptyAppearance, toScopedAppearanceDto, type ScopedAppearance } from "./sceneTypes";
import type { SceneContext, ScenesHub } from "./scenesHub";

export function ProjectAppearancePopover({ hub, project, spaceId, onClose }: { hub: ScenesHub; project: WorkspaceProject; spaceId: string | null; onClose: () => void }) {
  const { t } = useShellLanguage();
  const openPicker = useContext(ScenePickerOpenerContext);
  const context: SceneContext = { spaceId, projectId: project.id, sessionId: null };
  useSyncExternalStore(hub.subscribe, hub.getSnapshot, hub.getSnapshot);
  useEffect(() => { hub.wake(); return hub.watchContext(context); }, [hub, spaceId, project.id]); // eslint-disable-line react-hooks/exhaustive-deps
  useEffect(() => hub.watchCatalog(spaceId, project.id), [hub, spaceId, project.id]);
  const state = hub.layersOf(context);
  const { layers } = state;
  const [team, setTeam] = useState(false);
  const saved = team ? layers.projectRepo : layers.projectUser;
  const [draft, setDraft] = useState<ScopedAppearance>(saved ?? emptyScopedAppearance);
  const [savedText, setSavedText] = useState(JSON.stringify([team, saved]));
  const currentText = JSON.stringify([team, saved]);
  if (currentText !== savedText) { setSavedText(currentText); setDraft(saved ?? emptyScopedAppearance); }
  const [busy, setBusy] = useState(false);
  const form = useRef<HTMLDivElement>(null);
  useEffect(() => {
    const timer = setTimeout(() => form.current?.querySelector<HTMLElement>("select, button")?.focus());
    return () => clearTimeout(timer);
  }, []);
  const fail = (status: string, message: string | null) => {
    const failure = settingsFailure(status, message);
    if (failure) showToast({ message: `${t(failure.key)}${failure.detail ? ` ${failure.detail}` : ""}`, intent: failure.intent, icon: "warning-sign", timeout: 6000 });
    return !failure;
  };
  const save = (next: ScopedAppearance) => {
    setDraft(next);
    setBusy(true);
    void hub.setSelection(context, { target: team ? "project-repo" : "project-user", appearance: toScopedAppearanceDto(next) }).then(reply => { setBusy(false); fail(reply.status, reply.message); });
  };
  const approve = () => {
    if (!layers.projectRepoDigest) return;
    setBusy(true);
    void hub.approve({ kind: "repo-appearance", projectId: project.id, expectedSha256: layers.projectRepoDigest, sceneRef: null, spaceId }).then(reply => { setBusy(false); fail(reply.status, reply.message); });
  };
  const scenes = hub.catalogOf(spaceId, project.id).scenes;
  const id = `project-${project.id}-appearance`;
  const content = <div ref={form} className="scene-project-form" onKeyDown={event => { if (event.key === "Escape") { event.preventDefault(); event.stopPropagation(); onClose(); } }}>
    <h4>{t("Appearance of {name}", { name: project.name })}</h4>
    <ScopedAppearanceForm id={id} value={draft} scenes={scenes} disabled={busy || state.status !== "ok" || !hub.available() || hub.getSnapshot().scenesDisabled} onChange={save} withOpacity={false}
      inheritsFrom={layers.projectInherited ? "Repository above" : layers.projectRepo && layers.projectRepoApproved ? "Repository" : "Space"}
      onChoose={openPicker ? () => { onClose(); openPicker({ target: team ? "project-repo" : "project-user", context, projectName: project.name }); } : undefined} />
    {layers.projectInherited && <p className="settings-field-help">{t("The repository above sets: {values}.", { values: describeAppearance(layers.projectInherited, t).map(part => `${part.label} ${part.value}`).join(" · ") })}</p>}
    {!project.archived && <Switch className="settings-checkbox" checked={team} disabled={busy} label={t("Save in .alta/config.toml for everyone who clones the repository")} onChange={event => setTeam(event.currentTarget.checked)} />}
    {layers.projectRepo && <div className="scene-repo-review" role={layers.projectRepoApproved ? undefined : "status"}>
      <strong>{t(layers.projectRepoApproved ? "Repository appearance, approved" : "The repository declares an appearance")}</strong>
      <dl>{describeAppearance(layers.projectRepo, t).map(part => <Fragment key={part.label}><dt>{part.label}</dt><dd>{part.value}</dd></Fragment>)}</dl>
      {layers.projectRepoDigest && <code className="scene-shader-digest">SHA-256 {layers.projectRepoDigest}</code>}
      {!layers.projectRepoApproved && <div className="scene-project-actions">
        <Button intent="primary" icon={<AppIcon name="shieldCheck" size={14} />} disabled={busy} onClick={approve}>{t("Approve repository appearance")}</Button>
      </div>}
    </div>}
    <div className="scene-project-actions">
      <Button variant="minimal" icon={<AppIcon name="reset" size={14} />} disabled={busy || isEmptyAppearance(draft)} onClick={() => save(emptyScopedAppearance)}>{t(team ? "Remove from the repository" : "Reset to inherited")}</Button>
      <Button onClick={onClose}>{t("Close")}</Button>
    </div>
  </div>;
  return <PopoverNext isOpen content={content} placement="right-start" popoverClassName="rename-popover scene-project-popover" className="rename-anchor" targetTagName="span"
    autoFocus={false} enforceFocus={false} shouldReturnFocusOnClose={false} canEscapeKeyClose={!busy} onInteraction={next => { if (!next && !busy) onClose(); }}>
    <span aria-hidden="true" />
  </PopoverNext>;
}
