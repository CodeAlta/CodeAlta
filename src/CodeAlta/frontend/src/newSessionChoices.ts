import { useEffect, useRef, useState } from "react";
import { modelCatalog, workspace, type ConfigurationSnapshot, type ModelCatalogModel, type ModelTierChoiceItem, type SessionPermissionModeChoice, type SessionPromptChoice } from "#neoastra";
import type { createMutationCapability } from "./sessionOperations";
import { chosenNewSessionPreference, newSessionPreferencesKey, newSessionProvider, newSessionSelection, newSessionTier, providersInSpace, newSessionTierProvider, rememberNewSessionPreference,
  restoreNewSessionPreferences, tierNewSessionPreference, type NewSessionChoiceField } from "./newSessionPreferences";
import { adaptiveChoice, adaptiveTier, adaptiveTierOf, tierChoice, tierStore, useTiers } from "./modelTiers";

// Catalogs only. Draft choices are preferences, never send or provider-switch authority.
export function useNewSessionChoices(epoch: string | undefined | null, projectId: string | null, projectPath: string | null,
  inventory: ConfigurationSnapshot | undefined, enabled: boolean,
  capability: ReturnType<typeof createMutationCapability> | undefined,
  /** The space the new session is created in: its providers, its agent prompts and its tiers are those of the space. */
  spaceId: string | null = null,
  providerSpaces: ((key: string) => readonly string[]) | null = null,
  /** The session kind of the draft (e.g. rtifact/page for an artifact project); null for a normal coding session. */
  sessionKind: string | null = null) {
  // A new session is in the space shown: it starts with a provider of that space.
  const providers = inventory?.providerRuntimeAvailable ? providersInSpace(inventory.providers.filter(provider => provider.enabled), spaceId, providerSpaces) : [];
  // What the user chose for the new sessions of this project (or of the chats), kept with the window.
  const scope = JSON.stringify([projectId, projectPath]);
  const [remembered, setRemembered] = useState(() => restoreNewSessionPreferences(() => localStorage.getItem(newSessionPreferencesKey)));
  const saved = remembered.get(scope);
  // The agent prompt chosen in the draft of a project (or of the chats): for the session that draft starts, never
  // remembered for the next ones, which start with the agent prompt of their space.
  const [draftPrompts, setDraftPrompts] = useState<ReadonlyMap<string, string>>(new Map());
  const draftPrompt = draftPrompts.get(scope);
  // With tiers in the settings, a new session the user chose nothing for starts on the standard tier.
  const tiers = useTiers(epoch, spaceId ? { spaceId } : null);
  const standard = tierChoice(tiers, "standard");
  const provider = newSessionTierProvider(saved, providers, standard) ?? newSessionProvider(saved, providers);
  // A new session is in the space shown: its agent prompts, and the one its new sessions start with.
  const key = JSON.stringify([epoch, projectId, projectPath, provider, spaceId, sessionKind]);
  const [revision, setRevision] = useState(0);
  const [prompts, setPrompts] = useState<{ key: string; rows: readonly SessionPromptChoice[]; defaultId: string | null; loading: boolean; failed: boolean }>();
  const [models, setModels] = useState<{ key: string; rows: readonly ModelCatalogModel[]; order?: string | null; loading: boolean; failed: boolean }>();
  useEffect(() => {
    if (!enabled || !epoch || !capability?.canMutate()) return;
    const controller = new AbortController();
    setPrompts({ key, rows: [], defaultId: null, loading: true, failed: false });
    void workspace.draftPrompts({ expectedHostEpoch: epoch, projectId, projectPath, spaceId, sessionKind }, { signal: controller.signal, timeoutMilliseconds: 15000 })
      .then(reply => {
        capability.observe({ status: reply.status, epoch: reply.hostEpoch });
        if (controller.signal.aborted || !capability.canMutate()) return;
        const valid = reply.status === "ok" && reply.hostEpoch === epoch && reply.projectId === projectId && reply.projectPath === projectPath;
        setPrompts({ key, rows: valid ? reply.prompts : [], defaultId: valid ? reply.defaultPromptId : null, loading: false, failed: !valid });
      }).catch(() => { if (!controller.signal.aborted) setPrompts({ key, rows: [], defaultId: null, loading: false, failed: true }); });
    return () => controller.abort();
  }, [epoch, projectId, projectPath, spaceId, sessionKind, key, enabled, capability, revision]);
  // The reads of the models, the first one and those the list asks for again (refreshModels): only the latest may apply
  // its rows or end the turning of the button.
  const modelReads = useRef<{ generation: number; refresh: AbortController | null }>({ generation: 0, refresh: null });
  useEffect(() => {
    if (!enabled || !epoch || !provider || !capability?.canMutate()) return;
    const controller = new AbortController();
    modelReads.current.generation++;
    modelReads.current.refresh?.abort();
    setModels({ key, rows: [], loading: true, failed: false });
    void modelCatalog.models({ expectedEpoch: epoch, providerId: provider }, { signal: controller.signal, timeoutMilliseconds: 15000 })
      .then(reply => {
        capability.observe(reply);
        if (controller.signal.aborted || !capability.canMutate()) return;
        const valid = reply.status === "ok" && reply.epoch === epoch && reply.providerId === provider && reply.availability === "Ready";
        setModels({ key, rows: valid ? reply.models : [], order: valid ? reply.modelsOrder : null, loading: false, failed: !valid });
      }).catch(() => { if (!controller.signal.aborted) setModels({ key, rows: [], loading: false, failed: true }); });
    return () => controller.abort();
  }, [epoch, provider, key, enabled, capability, revision]);
  // The models read again from the list of the composer (refreshModels) or after a provider update (reloadModels):
  // the list keeps what it shows meanwhile.
  const [refreshingModels, setRefreshingModels] = useState(false);
  const providerRef = useRef<string | null>(provider);
  providerRef.current = provider;
  async function applyListedModels(controller: AbortController, generation: number, targetProvider: string) {
    const reads = modelReads.current;
    const current = () => !controller.signal.aborted && reads.generation === generation && capability?.canMutate();
    const listed = await modelCatalog.models({ expectedEpoch: epoch!, providerId: targetProvider }, { signal: controller.signal });
    capability?.observe(listed);
    if (!current() || listed.status !== "ok" || listed.epoch !== epoch || listed.providerId !== targetProvider) return;
    const ready = listed.availability === "Ready";
    const rows = ready ? listed.models : [];
    const order = ready ? listed.modelsOrder : null;
    setModels(shown => shown?.key !== key || !shown.loading && !shown.failed === ready && (shown.order ?? null) === (order ?? null) && JSON.stringify(shown.rows) === JSON.stringify(rows)
      ? shown : { key, rows, order, loading: false, failed: !ready });
    return rows.length;
  }
  async function refreshModels(maxAgeSeconds: number) {
    if (!enabled || !epoch || !provider || !capability?.canMutate()) return;
    const reads = modelReads.current;
    reads.refresh?.abort();
    const controller = new AbortController();
    reads.refresh = controller;
    const generation = reads.generation;
    const current = () => !controller.signal.aborted && reads.generation === generation && capability.canMutate();
    setRefreshingModels(true);
    try {
      const reply = await modelCatalog.revalidate({ expectedEpoch: epoch, providerId: provider, maxAgeSeconds }, { signal: controller.signal });
      capability.observe(reply);
      // The models are read also when the provider was read before: the host reads it after a run failed on its model.
      if (!current() || reply.status !== "ok" || reply.epoch !== epoch) return;
      await applyListedModels(controller, generation, provider);
    } catch {
      // The list stays as it was; its button asks again.
    } finally {
      if (reads.refresh === controller) { reads.refresh = null; setRefreshingModels(false); }
    }
  }
  async function reloadModels(expectedProvider?: string) {
    if (!enabled || !epoch || !provider || !capability?.canMutate()) return;
    if (expectedProvider && providerRef.current?.toLowerCase() !== expectedProvider.toLowerCase()) return;
    const reads = modelReads.current;
    reads.refresh?.abort();
    const controller = new AbortController();
    reads.refresh = controller;
    const generation = reads.generation;
    try {
      const count = await applyListedModels(controller, generation, provider);
      if (count && count > 0) void tierStore.refresh(epoch, spaceId ? { spaceId } : null);
    } catch {
      // The list stays as it was; reopening or refreshing retries.
    } finally {
      if (reads.refresh === controller) reads.refresh = null;
    }
  }
  // The permission modes the session can be started in, as the composer of a session of that provider offers them.
  const [permissions, setPermissions] = useState<{ key: string; modes: readonly SessionPermissionModeChoice[]; defaultMode: string | null }>();
  useEffect(() => {
    if (!enabled || !epoch || !provider || !capability?.canMutate()) return;
    const controller = new AbortController();
    void workspace.draftPermissionModes({ expectedHostEpoch: epoch, providerId: provider }, { signal: controller.signal, timeoutMilliseconds: 15000 })
      .then(reply => {
        capability.observe({ status: reply.status, epoch: reply.hostEpoch });
        if (controller.signal.aborted || !capability.canMutate()) return;
        const valid = reply.status === "ok" && reply.hostEpoch === epoch && reply.providerId === provider;
        setPermissions({ key, modes: valid ? reply.permissionModes : [], defaultMode: valid ? reply.defaultPermissionMode : null });
      }).catch(() => { if (!controller.signal.aborted) setPermissions({ key, modes: [], defaultMode: null }); });
    return () => controller.abort();
  }, [epoch, provider, key, enabled, capability, revision]);
  const permissionModes = permissions?.key === key ? permissions.modes : [];
  // Until the user chooses, the draft names what the terminal would pick: the provider's model and its effort.
  // What was chosen is used while the catalogs still offer it.
  const configured = providers.find(candidate => candidate.id === provider);
  const selection = newSessionSelection(draftPrompt ? { ...saved, agentPromptId: draftPrompt } : saved, provider, prompts?.key === key ? prompts.rows : [], models?.key === key ? models.rows : [], configured, standard,
    prompts?.key === key ? prompts.defaultId : null);
  // The mode chosen while the provider still offers it; none runs the session in the default one, as an existing session.
  const value = { ...selection, permissionMode: permissionModes.find(mode => mode.id === saved?.permissionMode)?.id ?? null };
  // Adaptive is offered as a tier that gives the model of its usual level, and of each level (adaptive:<level>), while it is set up.
  // A map without a prototype: a tier of the user's own may be named as a property of an object (constructor).
  const tierChoices: Readonly<Record<string, ModelTierChoiceItem | null>> | null = tiers ? {
    __proto__: null, ...Object.fromEntries(tiers.tiers.map(entry => [entry.tier, entry.choice])), [adaptiveTier]: adaptiveChoice(tiers),
    ...Object.fromEntries((tiers.adaptive?.levels ?? []).map(level => [adaptiveTierOf(level.level), adaptiveChoice(tiers, level.level)])),
  } : null;
  const tier = newSessionTier(saved, value, tierChoices);
  // The modes are read before a creation, so that a mode chosen earlier is not left out while they load.
  const ready = !!provider && prompts?.key === key && prompts.rows.some(prompt => prompt.id === value.agentPromptId) && permissions?.key === key
    && models?.key === key && !models.loading && !models.failed
    && (value.modelId === null ? models.rows.length === 0 && value.reasoningEffort === null : models.rows.some(model => model.id === value.modelId
      && (value.reasoningEffort === null || model.efforts.includes(value.reasoningEffort))));
  return {
    value, ready, tier,
    prompts: prompts?.key === key ? prompts.rows : [], models: models?.key === key ? models.rows : [],
    /** The order the settings of the provider put its models in; null while they are not read. */
    modelsOrder: models?.key === key ? models.order ?? null : null,
    loadingPrompts: enabled && (!prompts || prompts.key !== key || prompts.loading),
    loadingModels: enabled && !!provider && (!models || models.key !== key || models.loading),
    /** The modes the session can be started in; none where its provider offers none, whose composer hides them. */
    permissionModes,
    /** The mode a session without one runs in; null where the CLI of the provider decides. */
    defaultPermissionMode: permissions?.key === key ? permissions.defaultMode : null,
    failed: prompts?.key === key && prompts.failed || models?.key === key && models.failed,
    // Only a choice of the user is remembered: a default that is shown stays the default of the settings.
    change(field: NewSessionChoiceField | "agentPromptId", next: string) {
      if (field === "agentPromptId") {
        setDraftPrompts(current => { const map = new Map(current); if (next) map.set(scope, next); else map.delete(scope); return map; });
        return;
      }
      setRemembered(rememberNewSessionPreference(remembered, scope, chosenNewSessionPreference(saved, provider, field, next),
        stored => localStorage.setItem(newSessionPreferencesKey, stored)));
    },
    /** The tiers of the settings, with the model each gives now; null until they are read. */
    tiers,
    /** Takes the model a tier gives now, and the tier with it; false when the tier gives none. */
    chooseTier(name: string) {
      const choice = tierChoices && Object.hasOwn(tierChoices, name) ? tierChoices[name] : null;
      if (!choice) return false;
      setRemembered(rememberNewSessionPreference(remembered, scope, tierNewSessionPreference(saved, name, choice, provider),
        stored => localStorage.setItem(newSessionPreferencesKey, stored)));
      return true;
    },
    /** Forgets the agent prompt chosen in the draft of a project (or of the chats), once the session it was for is created. */
    forgetDraftPrompt(project: string | null, path: string | null) {
      const created = JSON.stringify([project, path]);
      setDraftPrompts(current => { if (!current.has(created)) return current; const map = new Map(current); map.delete(created); return map; });
    },
    refresh: () => setRevision(previous => previous + 1),
    /** Reads the models of the provider again when older than `maxAgeSeconds`, keeping the list shown meanwhile. */
    refreshModels,
    /** Reads the models of the provider directly after an external probe, keeping the list shown meanwhile. */
    reloadModels,
    /** Whether the models are being read again. */
    refreshingModels,
  };
}
