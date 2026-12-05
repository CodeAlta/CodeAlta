import { useEffect, useRef, useState } from "react";
import { Button, HTMLSelect } from "@blueprintjs/core";
import type { ModelCatalogModel, SessionChoicesRequest, SessionChoicesResponse, SessionSelection } from "#neoastra";
import { AppIcon } from "../AppIcon";
import { inventoryNotice, type InventoryNotice } from "../inventoryNotice";
import { formatLocale } from "../localization";
import { adaptiveLevelLabels, tierLabels } from "../modelTiers";
import { catalogNextSendEffort, type CatalogNextSendTarget, type NextSendResult, type createNextSendSelectionStore } from "../nextSendSelection";
import { ModelIcon } from "../ProviderIcon";
import { maximumProviderModels } from "../providerModels";
import { useShellLanguage } from "../shellLanguage";
import type { ModelRow, ModelUse } from "./modelRows";
import type { ModelsTab } from "./modelsTabs";

// As many agent prompts as the host sends (OwnedSessionCommandService.MaximumPromptChoices).
const maximumAgentPrompts = 1024;

type ChoicesRead = (request: SessionChoicesRequest, options: { signal: AbortSignal; timeoutMilliseconds: number }) => Promise<SessionChoicesResponse>;

/** The selected session a model can be chosen for, and what chooses it for its next Send. */
export type ModelNextSend = Readonly<{
  target: { epoch: string; sessionId: string } | null; readChoices: ChoicesRead;
  selections: ReturnType<typeof createNextSendSelectionStore>; pendingSend: boolean; pendingSelection: SessionSelection | null;
  onApply: (target: CatalogNextSendTarget, signal: AbortSignal) => Promise<NextSendResult>;
}>;

/**
 * The details of the model selected in the list of Settings > Models, beside the list: what its provider and models.dev
 * say of it, the tiers and the levels of Adaptive that use it (each opens its tab), and the choice of the model for the
 * next Send of the selected session.
 */
export function ModelDetails({ epoch, row, nextSend: { target, readChoices, selections, pendingSend, pendingSelection, onApply }, onClose, onOpenTab }: {
  epoch: string; row: ModelRow; nextSend: ModelNextSend; onClose: () => void; onOpenTab: (tab: ModelsTab) => void;
}) {
  const { t, locale } = useShellLanguage();
  const selected = row.model, providerId = row.provider.id;
  const [choices, setChoices] = useState<SessionChoicesResponse>();
  const [choicesError, setChoicesError] = useState<InventoryNotice>("");
  const [effort, setEffort] = useState("");
  const [applyError, setApplyError] = useState<InventoryNotice>("");
  const [applying, setApplying] = useState(false);
  const actionRef = useRef(0);
  const applyingRef = useRef(false);
  const applyController = useRef<AbortController | null>(null);
  useEffect(() => {
    actionRef.current++; applyController.current?.abort(); applyingRef.current = false; setApplying(false);
    return () => applyController.current?.abort();
  }, [epoch, target?.sessionId, providerId, selected.id]);
  useEffect(() => {
    setChoices(undefined); setChoicesError(""); setEffort(""); setApplyError("");
    if (!target || target.epoch !== epoch) return;
    const controller = new AbortController();
    void readChoices({ expectedEpoch: target.epoch, sessionId: target.sessionId },
      { signal: controller.signal, timeoutMilliseconds: 15000 }).then(value => {
      if (controller.signal.aborted) return;
      if (value.epoch !== target.epoch || value.status !== "ok" || value.sessionId !== target.sessionId || !value.current) {
        setChoicesError(value.status === "stale_epoch" || value.epoch !== target.epoch ? "Host identity changed. Reload required."
          : { key: "Session choices unavailable ({status}).", status: value.status }); return;
      }
      if (typeof value.current.providerKey !== "string" || typeof value.current.agentPromptId !== "string"
        || !Array.isArray(value.prompts) || value.prompts.length > maximumAgentPrompts || !Array.isArray(value.models) || value.models.length > maximumProviderModels
        || value.models.some(model => typeof model.id !== "string" || model.id.length > 256 || !Array.isArray(model.efforts)
          || model.efforts.length > 8 || model.efforts.some((effort: unknown) => typeof effort !== "string"))) {
        setChoicesError("Invalid session choices. No selection was applied."); return;
      }
      setChoices(value);
    }).catch(() => { if (!controller.signal.aborted) setChoicesError("Session choices could not be read."); });
    return () => controller.abort();
  }, [epoch, target?.epoch, target?.sessionId, selected.id, readChoices]);
  const activeChoices = choices?.epoch === target?.epoch && choices?.sessionId === target?.sessionId && choices?.status === "ok" ? choices : undefined;
  const nextSend = activeChoices && target ? selections.get(target.epoch, target.sessionId, activeChoices) ?? activeChoices.current : null;
  const modelChoice = activeChoices?.models.find(value => value.id === selected.id);
  const sameProvider = !!(activeChoices?.current && providerId === activeChoices.current.providerKey);
  // The effort the select shows is the one that is applied, also when it was not touched.
  const shownEffort = modelChoice ? catalogNextSendEffort(modelChoice, effort) : null;
  async function applySelection() {
    if (!target || !sameProvider || !modelChoice || applyingRef.current || pendingSend) return;
    applyingRef.current = true; setApplying(true); setApplyError("");
    const action = ++actionRef.current;
    const controller = new AbortController();
    applyController.current = controller;
    try {
      const outcome = await onApply({ epoch: target.epoch, sessionId: target.sessionId, providerKey: providerId, modelId: selected.id, reasoningEffort: shownEffort }, controller.signal);
      if (action !== actionRef.current) return;
      if (outcome !== "applied") setApplyError(outcome === "pending" ? "An exact Send request is retained; its selection cannot be replaced."
        : outcome === "selection_changed" ? "Selected session changed. Choose a model for the current session instead."
        : outcome === "different_provider" ? "This model belongs to a different provider than the session."
        : outcome === "stale_epoch" ? "Host identity changed. Reload required."
        : "Model, effort or session prompt is unavailable for the next Send. Reopen the catalog to refresh choices.");
    } catch {
      if (action === actionRef.current) setApplyError("Next Send selection could not be validated. No change was applied.");
    } finally { if (action === actionRef.current) { applyController.current = null; applyingRef.current = false; setApplying(false); } }
  }
  const present = (value: number | string | null) => value == null ? t("Unknown") : String(value);
  const flag = (value: boolean | null) => t(value == null ? "Unknown" : value ? "Yes" : "No");
  // A price per million tokens, in US dollars as models.dev gives it.
  const dollars = (value: number | null | undefined) => value == null ? "" : value.toLocaleString(formatLocale(locale), { style: "currency", currency: "USD", minimumFractionDigits: 0, maximumFractionDigits: 4 });
  const price = (model: ModelCatalogModel) => {
    const value = model.price;
    if (!value) return t("Unknown");
    const parts = [
      value.input != null && t("Input {price}", { price: dollars(value.input) }),
      value.output != null && t("Output {price}", { price: dollars(value.output) }),
      value.cacheRead != null && t("Cache read {price}", { price: dollars(value.cacheRead) }),
      value.cacheWrite != null && t("Cache write {price}", { price: dollars(value.cacheWrite) }),
    ].filter(Boolean).join(" · ");
    return `${t("{prices} per million tokens", { prices: parts })}${value.source ? ` (${t("price of {provider}", { provider: value.source })})` : ""}`;
  };
  const useLabel = (use: ModelUse) => use.kind === "tier" ? t("{tier} tier", { tier: t(tierLabels[use.tier]) })
    : t(use.critic ? "Critic of Adaptive {level}" : "Adaptive {level}", { level: t(adaptiveLevelLabels[use.level]) });
  return <article className="model-details" aria-label={t("Details for {name}", { name: selected.name })}>
    <header className="model-details-header">
      <h3 className="with-logo"><ModelIcon modelId={selected.id} providerKey={providerId} size={18} />{selected.name}</h3>
      <Button variant="minimal" size="small" icon={<AppIcon name="close" size={14} />} aria-label={t("Close details")} title={t("Close details")} onClick={onClose} />
    </header>
    <p><code>{providerId} / {selected.id}</code></p>
    <p>{selected.description ?? t("No description reported.")}</p>
    {selected.deprecated && <p role="status">{selected.retiresAt
      ? t("Deprecated, retires on {date}", { date: new Date(selected.retiresAt).toLocaleDateString(formatLocale(locale)) })
      : t("Deprecated")}</p>}
    {row.uses.length > 0 && <p className="model-details-uses"><span className="muted-text">{t("Used by")}</span>
      {row.uses.map(use => <Button key={`${use.kind}:${use.kind === "tier" ? use.tier : `${use.level}:${use.critic}`}`} size="small" variant="outlined"
        data-model-use={use.kind === "tier" ? "tiers" : "adaptive"} onClick={() => onOpenTab(use.kind === "tier" ? "tiers" : "adaptive")}>{useLabel(use)}</Button>)}</p>}
    <dl>
      <dt>{t("Context tokens")}</dt><dd>{present(selected.contextTokens)}</dd>
      <dt>{t("Input tokens")}</dt><dd>{present(selected.inputTokens)}</dd>
      <dt>{t("Output tokens")}</dt><dd>{present(selected.outputTokens)}</dd>
      <dt>{t("Reasoning")}</dt><dd>{flag(selected.reasoning)}</dd>
      <dt>{t("Tools")}</dt><dd>{flag(selected.tools)}</dd>
      <dt>{t("Structured output")}</dt><dd>{flag(selected.structuredOutput)}</dd>
      <dt>{t("Image input")}</dt><dd>{flag(selected.imageInput)}</dd>
      <dt>{t("Supported efforts")}</dt><dd>{selected.efforts.length ? selected.efforts.join(", ") : t("Unknown")}</dd>
      <dt>{t("Default effort")}</dt><dd>{present(selected.defaultEffort)}</dd>
      <dt>{t("Pricing")}</dt><dd>{price(selected)}</dd>
      <dt>{t("Input types")}</dt><dd>{selected.inputModalities?.length ? selected.inputModalities.join(", ") : t("Unknown")}</dd>
      <dt>{t("Knowledge cutoff")}</dt><dd>{present(selected.knowledge ?? null)}</dd>
      <dt>{t("Release date")}</dt><dd>{present(selected.releaseDate ?? null)}</dd>
      <dt>{t("Open weights")}</dt><dd>{flag(selected.openWeights ?? null)}</dd>
      <dt>{t("Described by")}</dt><dd>{selected.source ? t("models.dev, {provider}", { provider: selected.source }) : t("Its provider only")}</dd>
    </dl>
    <section className="model-details-next" aria-label={t("Next Send model selection")}><h4>{t("Next Send for selected session")}</h4>
      {!target ? <p>{t("Unavailable without an exact selected owned session.")}</p> : <>
        <p>{t("Session:")} <code>{target.sessionId}</code>. {t("Model changes affect its next Send only, not a running or queued turn.")}</p>
        {!activeChoices && !choicesError && <p role="status">{t("Loading session choices…")}</p>}
        {choicesError && <p role="alert" className="error-text">{inventoryNotice(locale, choicesError)}</p>}
        {activeChoices && <>
          <p>{t("Session-recorded model: {model} · provider: {provider}.", { model: activeChoices.current?.modelId ?? t("Unknown"), provider: activeChoices.current?.providerKey ?? t("Unknown") })}</p>
          <p>{t("Next Send:")} {pendingSend ? t("Retained exact request ({selection})", { selection: pendingSelection?.modelId ?? t("host-selected model") })
            : t("{model} · effort {effort} · prompt {prompt}", { model: nextSend?.modelId ?? t("Unknown"), effort: nextSend?.reasoningEffort ?? t("None"), prompt: nextSend?.agentPromptId ?? t("Unknown") })}.</p>
          {!sameProvider && <p role="status">{t("This provider is not the selected session's provider. Changing provider is not supported here.")}</p>}
          {sameProvider && !modelChoice && <p role="status">{t("This model is unavailable for this session's next Send.")}</p>}
          {modelChoice && modelChoice.efforts.length > 0 && <label>{t("Reasoning effort for next Send")}<HTMLSelect value={shownEffort ?? ""} onChange={event => setEffort(event.target.value)}>
            {modelChoice.efforts.map(value => <option key={value} value={value}>{value}</option>)}
          </HTMLSelect></label>}
          {pendingSend && <p role="status">{t("Finish or reconcile the exact pending Send before changing its next selection.")}</p>}
          <Button disabled={!sameProvider || !modelChoice || pendingSend || applying || !nextSend} onClick={() => void applySelection()}>{t(applying ? "Validating next Send…" : "Use model for next Send")}</Button>
        </>}
        {applyError && <p role="alert" className="error-text">{inventoryNotice(locale, applyError)}</p>}
      </>}
    </section>
  </article>;
}
