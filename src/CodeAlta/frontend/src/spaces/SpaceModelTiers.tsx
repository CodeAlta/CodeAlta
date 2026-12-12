import { useEffect, useMemo, useRef, useState, useSyncExternalStore } from "react";
import { HTMLSelect } from "@blueprintjs/core";
import { globalConfig } from "#neoastra";
import { AdaptiveSettings } from "../AdaptiveSettings";
import { composerTierEntries, readTierState, tierLists, tierStore, useTierReading, type TierStore } from "../modelTiers";
import { ModelTierSettings, TiersNotRead, TiersProblem, type TierProviderSpaces } from "../ModelTierSettings";
import { useProviderModels } from "../providerModels";
import { SettingsField as Field } from "../SettingsField";
import { useShellLanguage } from "../shellLanguage";
import type { SpaceSectionProps } from "./spaceSection";
import { inSpace, resourceSpaces } from "./spaces";

type Save = Pick<typeof globalConfig, "saveModelTiers" | "saveAdaptive">;

/**
 * The model tiers and the fallback of the new sessions of a space: the global ones of Settings > Models, or tiers and a
 * fallback of its own, which replace them in the space. Customizing starts from a copy of the global tiers; the fallback
 * stays the global one until it is changed here. Adaptive has its own source. Both offer the providers of the space.
 */
export function SpaceModelTiers({ space, hub, canEdit, busy, api = globalConfig, store = tierStore }: SpaceSectionProps & { api?: Save; store?: TierStore }) {
  const { t } = useShellLanguage();
  const epoch = hub.hostEpoch();
  const scope = { spaceId: space.id };
  const reading = useTierReading(epoch, scope, store);
  const tiers = reading.tiers;
  const { providers, models } = useProviderModels(epoch);
  const state = useSyncExternalStore(hub.subscribe, hub.getSnapshot, hub.getSnapshot);
  const spaces = useMemo<TierProviderSpaces>(() => ({
    of: key => resourceSpaces(state.assignments, "provider", key),
    name: id => state.spaces.find(item => item.id === id)?.name ?? id,
  }), [state.assignments, state.spaces]);
  const [notice, setNotice] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);
  const own = tiers?.source === "space";
  // While the settings file writes the tiers wrong, the host answers none for the space too, whatever it holds: nothing
  // is chosen over that, which would replace the tiers of the space by none.
  const invalid = !!tiers && tiers.problem !== null;
  // An answer that comes once another space is shown is kept for its space, and said nowhere.
  const shownSpace = useRef(space.id);
  shownSpace.current = space.id;
  useEffect(() => { setNotice(null); }, [space.id]);

  async function choose(value: string) {
    if (!epoch || !tiers || invalid || (value === "space") === own) return;
    const here = () => shownSpace.current === space.id;
    setSaving(true); setNotice(null);
    const ticket = store.begin(epoch, scope);
    try {
      // Customizing copies what the global tiers hold; going back removes the tiers of the space.
      const reply = await api.saveModelTiers({ expectedEpoch: epoch, tiers: value === "space" ? tierLists(tiers) : [], fallback: tiers.fallback,
        spaceId: space.id, useGlobal: value !== "space" }, { timeoutMilliseconds: 30_000 });
      const saved = reply.status === "ok" ? readTierState(reply) : null;
      if (saved) store.set(epoch, saved, scope, ticket);
      else if (here()) setNotice(reply.message ?? t("The model tiers were not saved ({status}).", { status: reply.status }));
    } catch {
      if (here()) setNotice(t("The model tiers were not saved ({status}).", { status: "no_answer" }));
    } finally { setSaving(false); }
  }

  const gives = composerTierEntries(tiers, t);
  return <div className="space-model-tiers">
    <Field setting="spaces.model_tiers" label={t("Model tiers")} htmlFor={`space-tiers-${space.id}`}
      notice={!own && !invalid && gives ? <p className="settings-field-help">{gives.map(entry => `${entry.label}: ${entry.detail ?? t("No model ready")}`).join(" · ")}</p> : undefined}>
      <HTMLSelect id={`space-tiers-${space.id}`} value={own ? "space" : "global"} disabled={!canEdit || busy || saving || !tiers || invalid || !epoch}
        onChange={event => void choose(event.target.value)}>
        <option value="global">{t("Use global")}</option>
        <option value="space">{t("Customize")}</option>
      </HTMLSelect>
    </Field>
    {notice && <p role="alert" className="error-text">{notice}</p>}
    {/* Until the tiers of the space are read, the choice above says nothing of them: this says that they load, or why not. */}
    {epoch && !tiers && <TiersNotRead reading={reading} />}
    {tiers && invalid && <TiersProblem tiers={tiers} here={false} />}
    {/* While the choice is being saved, the tiers it leaves are not offered: a change of them would be saved after it, and bring them back. */}
    {own && epoch && !saving && <ModelTierSettings epoch={epoch} spaceId={space.id} spaces={spaces} providers={providers} models={models} api={api} store={store} />}
    {epoch && tiers && !invalid && <AdaptiveSettings key={`${epoch}:${space.id}`} epoch={epoch} spaceId={space.id} state={tiers}
      disabled={!canEdit || busy} providers={providers.filter(provider => inSpace(spaces.of(provider.id), space.id))}
      models={models} api={api} store={store} onSourceChange={() => void hub.refresh()} />}
  </div>;
}
