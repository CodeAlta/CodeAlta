import { useEffect, useState } from "react";
import { Card, HTMLSelect } from "@blueprintjs/core";
import { globalConfig, type SpaceAttributionResponse } from "#neoastra";
import { AttributionFields, type AttributionChange } from "../AttributionFields";
import { namesCodeAlta } from "../attributionText";
import { useAttributionConfirmation } from "../AttributionWhy";
import { SettingsField as Field } from "../SettingsField";
import { useShellLanguage } from "../shellLanguage";
import type { SpaceSectionProps } from "./spaceSection";

/** Customize copies the current global choices. Returning to global removes the whole override. */
export function SpaceAttribution({ spaceId, epoch, disabled, run, api = globalConfig }: {
  spaceId: string; epoch: string; disabled: boolean; run: SpaceSectionProps["run"];
  api?: Pick<typeof globalConfig, "spaceAttribution" | "saveSpaceAttribution">;
}) {
  const { t } = useShellLanguage();
  const [settings, setSettings] = useState<SpaceAttributionResponse | null>(null);
  const confirmation = useAttributionConfirmation();
  useEffect(() => {
    const controller = new AbortController();
    void api.spaceAttribution({ expectedEpoch: epoch, spaceId }, { signal: controller.signal, timeoutMilliseconds: 30_000 }).then(reply => {
      if (!controller.signal.aborted && reply.status === "ok") setSettings(reply);
    }).catch(() => { /* No card where the host cannot read the space. */ });
    return () => controller.abort();
  }, [api, epoch, spaceId]);

  function save(change: AttributionChange, useGlobal = false) {
    void run(async () => {
      try {
        const reply = await api.saveSpaceAttribution({ expectedEpoch: epoch, spaceId, useGlobal, coAuthor: null, coAuthorTrailer: null,
          externalWriting: null, externalWritingInstruction: null, ...change }, { timeoutMilliseconds: 30_000 });
        if (reply.status === "ok") setSettings(reply);
        return { ok: reply.status === "ok", status: reply.status, message: reply.message, space: null };
      } catch {
        return { ok: false, status: "write_failed", message: null, space: null };
      }
    });
  }

  if (!settings?.global) return null;
  const global = settings.global;
  const custom = settings.custom;
  function choose() {
    if (!custom) return save({});
    const inherit = () => save({}, true);
    if (custom.coAuthor && !global.coAuthor) confirmation.confirm("co-author", inherit);
    else if (custom.externalWriting && !global.externalWriting) confirmation.confirm("external-writing", inherit);
    else if ((custom.coAuthor && namesCodeAlta(custom.coAuthorTrailer) && !namesCodeAlta(global.coAuthorTrailer))
      || (custom.externalWriting && namesCodeAlta(custom.externalWritingInstruction) && !namesCodeAlta(global.externalWritingInstruction))) {
      confirmation.confirm("text", inherit);
    } else inherit();
  }

  const id = `space-${spaceId}-attribution`;
  return <Card className="appearance-settings space-section" aria-labelledby={`${id}-title`} data-setting="spaces.attribution">
    <h2 id={`${id}-title`}>{t("Attribution")}</h2>
    <Field label={t("Source")} htmlFor={id}>
      <HTMLSelect id={id} value={custom ? "space" : "global"} disabled={disabled} onChange={choose}>
        <option value="global">{t("Use the global settings")}</option>
        <option value="space">{t("Customize")}</option>
      </HTMLSelect>
    </Field>
    {custom && <AttributionFields space attribution={custom} busy={disabled} saveAttribution={save} />}
    {confirmation.dialog}
  </Card>;
}
