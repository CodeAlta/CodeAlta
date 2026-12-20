// The section "Appearance" of the page of a space: the scene, the theme and the surfaces its sessions show, each
// inheriting from Global unless set here. Saved as it changes, through the hub of the window.
import { useContext, useEffect, useState, useSyncExternalStore } from "react";
import { Button, Card } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { useShellLanguage } from "../shellLanguage";
import type { SpaceSectionProps } from "../spaces/spaceSection";
import { ScenePickerOpenerContext, ScenesHubContext, ScopedAppearanceForm } from "./ScopedAppearanceForm";
import { emptyScopedAppearance, isEmptyAppearance, toScopedAppearanceDto, type ScopedAppearance } from "./sceneTypes";
import type { SceneContext } from "./scenesHub";

export function SpaceAppearance({ space, canEdit, busy, run }: SpaceSectionProps) {
  const { t } = useShellLanguage();
  const hub = useContext(ScenesHubContext);
  const openPicker = useContext(ScenePickerOpenerContext);
  const context: SceneContext = { spaceId: space.id, projectId: null, sessionId: null };
  useSyncExternalStore(hub?.subscribe ?? never, hub?.getSnapshot ?? nothing, hub?.getSnapshot ?? nothing);
  useEffect(() => hub?.watchContext(context), [hub, space.id]); // eslint-disable-line react-hooks/exhaustive-deps
  useEffect(() => { void hub?.ensureCatalog(space.id, null); }, [hub, space.id]);
  const saved = hub?.layersOf(context).layers.space ?? null;
  // The form edits a copy: a slider moves many times before its value is saved.
  const [draft, setDraft] = useState<ScopedAppearance>(saved ?? emptyScopedAppearance);
  const [savedText, setSavedText] = useState(JSON.stringify(saved));
  const currentText = JSON.stringify(saved);
  if (currentText !== savedText) { setSavedText(currentText); setDraft(saved ?? emptyScopedAppearance); }
  if (!hub) return null;
  const scenes = hub.catalogOf(space.id, null).scenes;
  const id = `space-${space.id}-appearance`;
  const save = (next: ScopedAppearance) => {
    setDraft(next);
    void run(async () => {
      const reply = await hub.setSelection(context, { target: "space", spaceId: space.id, appearance: toScopedAppearanceDto(next) });
      return { ok: reply.status === "ok", status: reply.status, message: reply.message, space: null };
    }, true);
  };
  const available = hub.available();
  return <Card className="appearance-settings space-section" aria-labelledby={`${id}-title`}>
    <h2 id={`${id}-title`}>{t("Appearance")}</h2>
    <p className="settings-field-help">{t("What the sessions of this space show behind and around them. Every value inherits from Global unless it is set here.")}</p>
    <ScopedAppearanceForm id={id} value={draft} scenes={scenes} disabled={!canEdit || busy || !available} onChange={save} inheritsFrom="Global"
      onChoose={openPicker ? () => openPicker({ target: "space", context, spaceName: space.name }) : undefined}>
      <div className="scene-scope-row">
        <span />
        <Button variant="minimal" icon={<AppIcon name="reset" size={14} />} disabled={!canEdit || busy || !available || isEmptyAppearance(draft)} onClick={() => save(emptyScopedAppearance)}>{t("Reset to Global")}</Button>
      </div>
    </ScopedAppearanceForm>
  </Card>;
}

const never = () => () => { /* No hub, nothing to listen to. */ };
const nothing = () => null;
