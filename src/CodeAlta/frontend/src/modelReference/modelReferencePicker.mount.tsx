// Isolated browser fixture for ModelReferencePicker driven by modelReferencePicker.browser.test.ts.
import { StrictMode, useRef, useState } from "react";
import { createRoot } from "react-dom/client";
import { PromptEditor, type PromptInput } from "../PromptEditor";
import { locales, type Locale } from "../localization";
import { ShellLanguageContext } from "../shellLanguage";
import { dismissDialogsOnOutsidePress } from "../modalDialogs";
import { ComposerQueueStrip } from "../ComposerQueueStrip";
import { createComposerQueue } from "../composerQueue";
import { providerListKey } from "../providerListOrder";
import { ModelReferenceContext, type ModelReferenceCatalogApi } from "./modelReferenceCatalog";
import { ModelReferencePicker } from "./ModelReferencePicker";
import { recentModelReferencesKey } from "./recentModelReferences";

document.documentElement.classList.add("bp6-dark");
dismissDialogsOnOutsidePress(document);

// Pre-seed one favorite provider and one recent model combination before mounting.
localStorage.setItem(providerListKey, JSON.stringify({ enabledFirst: true, favorites: ["claude-code"] }));
localStorage.setItem(recentModelReferencesKey, JSON.stringify({
  recent: [{ kind: "model", ref: "claude-code:opus@high", provider: "claude-code", model: "opus", effort: "high", at: 1766102400000 }],
}));

const api: ModelReferenceCatalogApi = {
  providers: async request => ({
    status: "ok",
    epoch: request.expectedEpoch,
    truncated: false,
    providers: [
      { id: "codex", name: "Codex", enabled: true, availability: "Ready", type: "codex", isDefault: false, defaultModel: "gpt-6.1-sol", observedAt: null },
      { id: "claude-code", name: "Claude Code", enabled: true, availability: "Ready", type: "claude-code", isDefault: true, defaultModel: "haiku", observedAt: null },
      { id: "ollama", name: "Ollama", enabled: true, availability: "Failed", type: "openai", isDefault: false, defaultModel: null, observedAt: null, reason: "claude-code-signed-out" },
    ],
  }),
  models: async request => {
    if (request.providerId === "claude-code") {
      return {
        status: "ok", epoch: request.expectedEpoch, providerId: "claude-code", availability: "Ready", truncated: false,
        models: [
          { id: "opus", name: "Claude Opus", description: "Flagship reasoning model", efforts: ["Low", "Medium", "High", "Max"], defaultEffort: "High", contextTokens: 200000, inputTokens: 200000, outputTokens: 32000, reasoning: true, tools: true, structuredOutput: true, imageInput: true },
          { id: "haiku", name: "Claude Haiku", description: "Fast lightweight model", efforts: [], defaultEffort: null, contextTokens: 200000, inputTokens: 200000, outputTokens: 8192, reasoning: false, tools: true, structuredOutput: true, imageInput: true },
        ],
      };
    }
    if (request.providerId === "codex") {
      return {
        status: "ok", epoch: request.expectedEpoch, providerId: "codex", availability: "Ready", truncated: false,
        models: [
          { id: "gpt-6.1-sol", name: "GPT-6.1 Sol", description: "Coding specialist", efforts: ["None", "Low", "Medium", "High", "XHigh"], defaultEffort: "Low", contextTokens: 400000, inputTokens: 400000, outputTokens: 64000, reasoning: true, tools: true, structuredOutput: true, imageInput: true },
          { id: "very-long-enterprise-model-identifier-for-single-line-footer-verification-2026@001", name: "Enterprise Long Identifier Model 2026 Preview", description: "Long identifier model", efforts: ["Low", "Medium", "High", "Persistent"], defaultEffort: "Medium", contextTokens: 400000, inputTokens: 400000, outputTokens: 64000, reasoning: true, tools: true, structuredOutput: true, imageInput: true },
        ],
      };
    }
    return { status: "unavailable", epoch: request.expectedEpoch, providerId: request.providerId, availability: "Failed", models: [], truncated: false, reason: "claude-code-signed-out" };
  },
  prompts: async request => ({
    status: "ok",
    projectId: request.projectId,
    omitted: 0,
    prompts: [
      { id: "default", name: "Default", description: "Implementation mode", kind: "Agent", scope: "BuiltIn", readOnly: true, shadowed: false, shadowedByScope: null, systemPromptId: null, append: false, inherits: [] },
      { id: "plan", name: "Plan", description: "Read-only planning mode. ".repeat(20), kind: "Agent", scope: "BuiltIn", readOnly: true, shadowed: false, shadowedByScope: null, systemPromptId: null, append: false, inherits: [] },
      { id: "reviewer", name: "Reviewer", description: "Code review instructions", kind: "Agent", scope: "Project", readOnly: false, shadowed: false, shadowedByScope: null, systemPromptId: null, append: false, inherits: [] },
    ],
  }),
};

const queue = createComposerQueue();
queue.add("Queue", "epoch-1", "s", "Queued");

function Fixture() {
  const input = useRef<PromptInput>(null);
  const [text, setText] = useState("");
  const [locale, setLocale] = useState<Locale>("en");
  Object.assign(window, { fixture: { input, locale, locales, setLocale, queued: () => queue.list("epoch-1", "s")[0].text } });
  return <ShellLanguageContext value={{ locale, choice: locale, setLanguage: () => {} }}>
    <ModelReferenceContext.Provider value={{ epoch: "epoch-1", projectId: "proj-1" }}>
      <ComposerQueueStrip owner={queue} epoch="epoch-1" sessionId="s" disabled={false} running={false} retry={() => {}} withdraw={() => {}} />
      <PromptEditor id="prompt" ref={input} value={text} onChange={setText} label="Message" showKeys />
      <ModelReferencePicker input={input} api={api} />
    </ModelReferenceContext.Provider>
  </ShellLanguageContext>;
}

createRoot(document.getElementById("root")!).render(<StrictMode><Fixture /></StrictMode>);
