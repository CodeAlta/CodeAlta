import { StrictMode, useState } from "react";
import { createRoot } from "react-dom/client";
import { flushSync } from "react-dom";
import type { modelCatalog, providerUsage, ProviderUsageResponse } from "#neoastra";
import { ProviderUsageQuickView } from "./ProviderUsageQuickView";
import { useProviderUsage } from "../UsageLimits";
import { ContextRing } from "../promptSurface/PromptSurfaceParts";
import { updateProviderListPreferences } from "../providerListOrder";

type Call = { key: string; refresh: boolean; signal?: AbortSignal };
const calls: Call[] = [];
const delayed: Array<() => void> = [];
let percent = 20, failed = false, foreign = false, catalogFailed = false, crowd = 0;
const day = 24 * 60, blank = { name: null, usedPercent: null, resetsAt: null, windowMinutes: null, used: null, total: null, unit: null, unlimited: false, remaining: null, currency: null };
const after = (minutes: number) => new Date(Date.now() + minutes * 60_000).toISOString();
const week = { ...blank, id: "seven_day", usedPercent: 51, resetsAt: after(5 * day), windowMinutes: 7 * day };
const hours = { ...blank, id: "five_hour", usedPercent: 12, resetsAt: after(200), windowMinutes: 300 };
/** What accounts of several kinds report, 13 limits for the first five: windows, windows of a model, balances, quotas and unlimited ones. */
const crowdLimits: ProviderUsageResponse["limits"][] = [
  [week, { ...week, id: "seven_day_model", name: "Large model", usedPercent: 84 }],
  [week, { ...blank, id: "credits", remaining: 12_345 }],
  [{ ...week, usedPercent: 97 }, { ...blank, id: "credits", remaining: 250 }],
  [{ ...blank, id: "premium_interactions", usedPercent: 40, resetsAt: after(8 * day), windowMinutes: 30 * day, used: 8_000, total: 20_000, unit: "credits" },
    { ...blank, id: "chat", unlimited: true }, { ...blank, id: "completions", unlimited: true }],
  [{ ...hours, name: "First models" }, { ...week, name: "First models" }, { ...hours, id: "five_hour_other", name: "Second models" }, { ...week, id: "seven_day_other", name: "Second models" }],
];
const crowdNames = ["First subscription", "Second subscription", "Second subscription CLI", "Metered subscription", "Shared subscription"];
const reading = (key: string): ProviderUsageResponse => ({
  key: foreign ? "someone-else" : key, supported: key !== "api", status: key === "signed-out" ? "signed_out" : "ok", plan: "pro",
  observedAt: new Date().toISOString(), tool: null, sourceProviderKey: null,
  limits: key.startsWith("crowd-") ? crowdLimits[Number(key.slice(6)) % crowdLimits.length] : key === "api" || key === "signed-out" ? [] : [
    { id: "five_hour", name: null, usedPercent: percent, resetsAt: new Date(Date.now() + 120 * 60_000).toISOString(),
      windowMinutes: 300, used: null, total: null, unit: null, unlimited: false, remaining: null, currency: null },
    { id: "seven_day", name: null, usedPercent: 70, resetsAt: new Date(Date.now() + 3 * 24 * 60 * 60_000).toISOString(),
      windowMinutes: 10080, used: null, total: null, unit: null, unlimited: false, remaining: null, currency: null },
  ],
});
const api: Pick<typeof providerUsage, "read"> = { read: async (request, options) => {
  const key = request.key ?? "";
  calls.push({ key, refresh: request.refresh, signal: options?.signal });
  if (key === "slow") await new Promise<void>(resolve => delayed.push(resolve));
  if (failed) throw new Error("fixture unavailable");
  return reading(key);
} };
const catalog: Pick<typeof modelCatalog, "providers"> = { providers: async request => {
  if (catalogFailed) throw new Error("fixture list unavailable");
  return { status: "ok", epoch: request.expectedEpoch, truncated: false, providers: (crowd ? Array.from({ length: crowd }, (_, index) => ({ id: `crowd-${index}`, name: crowdNames[index % crowdNames.length], enabled: true })) : [
    { id: "codex", name: "Codex", enabled: true }, { id: "claude", name: "Claude", enabled: true },
    { id: "signed-out", name: "Signed out", enabled: true }, { id: "api", name: "API", enabled: true },
    { id: "disabled", name: "Disabled", enabled: false },
  ]).map(provider => ({ ...provider, availability: "Ready", type: "codex", isDefault: false, defaultModel: null,
    defaultReasoningEffort: null, observedAt: null, reason: null, capabilities: null })) };
} };
updateProviderListPreferences(value => ({ ...value, favorites: ["codex"] }));
let select: (key: string) => void, enable: (active: boolean) => void;
function Fixture() {
  const [provider, setProvider] = useState("codex"), [active, setActive] = useState(true);
  select = key => flushSync(() => setProvider(key));
  enable = value => flushSync(() => setActive(value));
  const selected = useProviderUsage("epoch", provider, active, api, "meter");
  return <div className="ide-shell" style={{ height: "100%", display: "flex", alignItems: "flex-end", padding: 8 }}>
    <div className="prompt-surface" style={{ width: "100%" }}>
      <textarea aria-label="Draft" defaultValue="Keep my draft" />
      <output id="usage-status" hidden>{selected.response?.status ?? "pending"}</output>
      <div className="composer-toolbar">
        <button>Agent</button>
        <div className="prompt-surface-end">
          <div className="prompt-surface-meters">
            <ProviderUsageQuickView epoch="epoch" provider={provider} selected={selected}
              limits={selected.response?.status === "ok" ? selected.response.limits : []} disabled={!active} api={api} catalog={catalog} />
            <button className="context-usage bp6-button"><ContextRing percent={40} /><span className="context-usage-tokens">40k/100k</span></button>
          </div>
          <button>Send</button>
        </div>
      </div>
    </div>
  </div>;
}
createRoot(document.getElementById("root")!).render(<StrictMode><Fixture /></StrictMode>);
Object.assign(window, { usageFixture: {
  calls, select: (key: string) => select(key), enable: (active: boolean) => enable(active),
  clear: () => { calls.length = 0; }, percent: (value: number) => { percent = value; },
  fail: (value: boolean) => { failed = value; }, foreign: (value: boolean) => { foreign = value; },
  catalogFail: (value: boolean) => { catalogFailed = value; },
  /** Replaces the providers by this many, none a favorite. */
  crowd: (count: number) => { crowd = count; updateProviderListPreferences(value => ({ ...value, favorites: [] })); },
  finish: () => { delayed.splice(0).forEach(resolve => resolve()); },
} });
