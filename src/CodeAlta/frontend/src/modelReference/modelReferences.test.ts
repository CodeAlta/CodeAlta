import assert from "node:assert/strict";
import test from "node:test";
import type { AgentPromptEntry, ModelCatalogModel, ModelCatalogProvider } from "#neoastra";
import {
  buildModelReferenceSections,
  cycledModelKinds,
  defaultModelReferenceKinds,
  formatAgentReference,
  formatModelReference,
  insertModelReference,
  matchEffortPrefix,
  nextEffort,
  parseReferenceQuery,
  selectableAgentPrompts,
  startingEffort,
  toggledModelKinds,
  type RecentModelReference,
} from "./modelReferences";

const provider = (id: string, name: string, extra: Partial<ModelCatalogProvider> = {}): ModelCatalogProvider => ({
  id,
  name,
  enabled: true,
  availability: "Ready",
  type: id,
  isDefault: false,
  defaultModel: null,
  observedAt: null,
  ...extra,
});

const model = (id: string, name: string, extra: Partial<ModelCatalogModel> = {}): ModelCatalogModel => ({
  id,
  name,
  description: null,
  efforts: [],
  defaultEffort: null,
  contextTokens: null,
  inputTokens: null,
  outputTokens: null,
  reasoning: null,
  tools: null,
  structuredOutput: null,
  imageInput: null,
  ...extra,
});

const prompt = (id: string, name: string, extra: Partial<AgentPromptEntry> = {}): AgentPromptEntry => ({
  id,
  name,
  description: null,
  kind: "Agent",
  scope: "BuiltIn",
  readOnly: true,
  shadowed: false,
  shadowedByScope: null,
  systemPromptId: null,
  append: false,
  inherits: [],
  ...extra,
});

test("formatting and effort helpers normalize casing and handle @ in model ids", () => {
  assert.equal(formatModelReference("claude-code", "opus", "High"), "`claude-code:opus@high`");
  assert.equal(formatModelReference("codex", "gpt-5-mini", null), "`codex:gpt-5-mini`");
  assert.equal(formatAgentReference("plan"), "`agent:plan`");

  const m = model("opus", "Claude Opus", { efforts: ["Low", "Medium", "High", "Max"], defaultEffort: "Medium" });
  // Precedence: remembered/recent choice > provider configured default > high > model catalog default > first non-persistent.
  assert.equal(startingEffort(m), "high");
  assert.equal(startingEffort(m, "Max"), "max");
  assert.equal(startingEffort(m, null), null);
  assert.equal(startingEffort(m, undefined, "Medium"), "medium");
  assert.equal(startingEffort(m, "Max", "Medium"), "max");
  assert.equal(startingEffort(m, undefined, "XHigh"), "high");
  assert.equal(startingEffort(model("sonnet", "Sonnet", { efforts: ["Low", "High"] })), "high");
  assert.equal(startingEffort(model("mid", "Mid", { efforts: ["Low", "Medium"], defaultEffort: "Medium" })), "medium");
  assert.equal(startingEffort(model("pers", "Pers", { efforts: ["Persistent", "Low"] })), "low");
  assert.equal(startingEffort(model("fast", "Fast", { efforts: [] })), null);
  const optional = model("optional", "Optional", { efforts: ["None", "Low", "Medium", "High"], defaultEffort: "None" });
  assert.equal(startingEffort(optional), "high");
  assert.equal(startingEffort(optional, "removed", "NONE"), "none");
  assert.equal(startingEffort(optional, null, "None"), null);
  assert.equal(startingEffort(optional, " None ", "High"), "none");

  assert.equal(matchEffortPrefix(["low", "medium", "high", "xhigh"], "hi"), "high");
  assert.equal(matchEffortPrefix(["low", "medium", "high", "xhigh"], "xh"), "xhigh");
  assert.equal(matchEffortPrefix(["low", "medium", "high"], "max"), null);

  // Tab cycles [null, low, medium, high] with wrap-around; disallowing null skips straight to efforts.
  assert.equal(nextEffort(["low", "medium", "high"], "high", 1, true), null);
  assert.equal(nextEffort(["low", "medium", "high"], null, 1, true), "low");
  assert.equal(nextEffort(["low", "medium", "high"], null, -1, true), "high");
  assert.equal(nextEffort(["low", "high"], "high", 1, false), "low");
  assert.equal(nextEffort([], null, 1, true), null);
});

test("parseReferenceQuery handles provider: scope, @effort prefix and multi-word queries", () => {
  assert.deepEqual(parseReferenceQuery(""), { providerFilter: null, effortPrefix: null, words: [] });
  assert.deepEqual(parseReferenceQuery("opus"), { providerFilter: null, effortPrefix: null, words: ["opus"] });
  assert.deepEqual(parseReferenceQuery("codex: gpt @hi"), { providerFilter: "codex", effortPrefix: "hi", words: ["gpt"] });
  assert.deepEqual(parseReferenceQuery("claude-code:opus@max"), { providerFilter: "claude-code", effortPrefix: "max", words: ["opus"] });
  assert.deepEqual(parseReferenceQuery("@med sonnet"), { providerFilter: null, effortPrefix: "med", words: ["sonnet"] });
});

test("insertModelReference handles spacing, punctuation, selection replacement, and length limit", () => {
  assert.deepEqual(insertModelReference("", 0, 0, "`claude:opus@high`"), { text: "`claude:opus@high` ", caret: 19 });
  assert.deepEqual(insertModelReference("Use", 3, 3, "`claude:opus@high`"), { text: "Use `claude:opus@high` ", caret: 23 });
  assert.deepEqual(insertModelReference("Use ", 4, 4, "`claude:opus@high`"), { text: "Use `claude:opus@high` ", caret: 23 });
  assert.deepEqual(insertModelReference("Use (model)", 5, 10, "`agent:plan`"), { text: "Use (`agent:plan`)", caret: 17 });
  assert.deepEqual(insertModelReference("Run with old. Thanks", 9, 12, "`codex:gpt-6@low`"), { text: "Run with `codex:gpt-6@low`. Thanks", caret: 26 });
  assert.equal(insertModelReference("x".repeat(32765), 0, 0, "`claude:opus@high`"), null);
});

test("kind toggles and Ctrl+M cycling keep at least one kind visible", () => {
  const both = defaultModelReferenceKinds;
  assert.deepEqual([...toggledModelKinds(both, "model", false)], ["agent"]);
  assert.deepEqual([...toggledModelKinds(new Set(["agent"]), "agent", false)], ["agent"]);
  assert.deepEqual([...toggledModelKinds(both, "agent", true)], ["agent"]);
  assert.deepEqual([...toggledModelKinds(new Set(["agent"]), "agent", true)], ["model", "agent"]);

  assert.deepEqual([...cycledModelKinds(both)], ["model"]);
  assert.deepEqual([...cycledModelKinds(new Set(["model"]))], ["agent"]);
  assert.deepEqual([...cycledModelKinds(new Set(["agent"]))], ["model", "agent"]);
});

test("buildModelReferenceSections surfaces recent first, favorite providers next, excludes shadowed/system/abstract prompts, and ranks searches", () => {
  const providers = [
    provider("openai", "OpenAI"),
    provider("claude-code", "Claude Code", { defaultModel: "opus" }),
    provider("ollama", "Ollama"),
    provider("disabled", "Disabled", { enabled: false }),
  ];
  const models = new Map<string, readonly ModelCatalogModel[]>([
    ["openai", [
      model("gpt-4o-old", "GPT-4o Old", { deprecated: true, efforts: ["Low", "High"] }),
      model("gpt-6", "GPT-6", { efforts: ["Low", "Medium", "High"], defaultEffort: "Medium" }),
    ]],
    ["claude-code", [
      model("opus", "Opus", { efforts: ["Low", "High", "Max"], defaultEffort: "High" }),
      model("sonnet", "Sonnet", { efforts: ["Low", "High"], defaultEffort: "High" }),
    ]],
  ]);
  const problems = new Map<string, string>([["ollama", "Models unavailable"]]);
  const prompts = [
    prompt("default", "Default"),
    prompt("plan", "Plan", { description: "Read-only planning mode" }),
    prompt("base", "Base", { isAbstract: true }),
    prompt("plan", "Shadowed Plan", { shadowed: true, scope: "BuiltIn" }),
    prompt("sys", "System", { kind: "System" }),
  ];
  assert.deepEqual(selectableAgentPrompts(prompts).map(entry => entry.id), ["default", "plan"]);

  const recent: readonly RecentModelReference[] = [
    { kind: "model", ref: "claude-code:opus@max", provider: "claude-code", model: "opus", effort: "max", at: 300 },
    { kind: "agent", ref: "agent:plan", id: "plan", at: 200 },
    { kind: "model", ref: "missing:ghost@high", provider: "missing", model: "ghost", effort: "high", at: 100 },
  ];

  const initial = buildModelReferenceSections({
    providers,
    models,
    problems,
    prompts,
    recent,
    providerPreferences: { enabledFirst: true, favorites: ["claude-code", "ollama"] },
    kinds: defaultModelReferenceKinds,
    query: "",
  });

  // Recent comes first with only still-present entries; favorite provider precedes non-favorite; the unavailable provider shows
  // its note after every provider with models, favorite or not; agents last.
  assert.deepEqual(initial.sections.map(s => s.key), ["recent", "provider:claude-code", "provider:openai", "provider:ollama", "agents"]);
  const ollamaSection = initial.sections.find(s => s.key === "provider:ollama");
  assert.ok(ollamaSection && ollamaSection.kind === "provider" && ollamaSection.favorite && ollamaSection.problem === "Models unavailable" && ollamaSection.rows.length === 0);
  assert.equal(initial.rows[0].kind, "model");
  assert.equal(initial.rows[0].recent, true);
  if (initial.rows[0].kind === "model") assert.equal(initial.rows[0].initialEffort, "max");
  assert.equal(initial.rows[1].kind, "agent");
  assert.equal(initial.rows[1].recent, true);

  // Deprecated model sinks to the end of its provider section; models without recent/provider defaults start at `high`.
  const openaiSection = initial.sections.find(s => s.key === "provider:openai");
  assert.ok(openaiSection && openaiSection.kind === "provider");
  assert.deepEqual(openaiSection.rows.map(r => r.kind === "model" ? r.model.id : ""), ["gpt-6", "gpt-4o-old"]);
  assert.equal(openaiSection.rows[0].kind === "model" && openaiSection.rows[0].initialEffort, "high");

  // Provider configured defaultReasoningEffort applies when no recent choice exists for that model, while recent wins.
  const configuredView = buildModelReferenceSections({
    providers: [provider("openai", "OpenAI", { defaultReasoningEffort: "Low" })],
    models: new Map([["openai", [
      model("gpt-6", "GPT-6", { efforts: ["Low", "Medium", "High"], defaultEffort: "Medium" }),
      model("gpt-7", "GPT-7", { efforts: ["Low", "Medium", "High"], defaultEffort: "Medium" }),
    ]]]),
    problems: new Map(),
    prompts: [],
    recent: [{ kind: "model", ref: "openai:gpt-7@medium", provider: "openai", model: "gpt-7", effort: "medium", at: 100 }],
    providerPreferences: { enabledFirst: true, favorites: [] },
    kinds: defaultModelReferenceKinds,
    query: "",
  });
  const configuredOpenai = configuredView.sections.find(s => s.key === "provider:openai");
  assert.ok(configuredOpenai && configuredOpenai.kind === "provider");
  assert.deepEqual(
    configuredOpenai.rows.map(r => r.kind === "model" ? [r.model.id, r.initialEffort] : []),
    [["gpt-6", "low"], ["gpt-7", "medium"]],
  );

  // Searching with `claude-code:` + `@max` filters out non-matching providers, models without max, and agent prompts.
  const filtered = buildModelReferenceSections({
    providers,
    models,
    problems,
    prompts,
    recent,
    providerPreferences: { enabledFirst: true, favorites: ["claude-code"] },
    kinds: defaultModelReferenceKinds,
    query: "claude-code: @max",
  });
  assert.deepEqual(filtered.sections.map(s => s.key), ["provider:claude-code"]);
  assert.deepEqual(filtered.rows.map(r => r.kind === "model" ? `${r.provider.id}:${r.model.id}@${r.initialEffort}` : ""), ["claude-code:opus@max"]);
  assert.deepEqual(filtered.counts, { model: 1, agent: 0 });

  // Searching with `agent:` filters directly to agent prompts.
  const agentFiltered = buildModelReferenceSections({
    providers,
    models,
    problems,
    prompts,
    recent,
    providerPreferences: { enabledFirst: true, favorites: ["claude-code"] },
    kinds: defaultModelReferenceKinds,
    query: "agent:plan",
  });
  assert.deepEqual(agentFiltered.sections.map(s => s.key), ["agents"]);
  assert.deepEqual(agentFiltered.rows.map(r => r.kind === "agent" ? r.prompt.id : ""), ["plan"]);
});
test("search distinguishes literal model identifiers from provider and effort operators", () => {
  const tagged = model("llama:8b@001", "Llama", { efforts: ["Low", "High"] });
  const models = new Map([["local", [tagged, model("fast@002", "Fast")]], ["local-alt", [model("other", "Other")]]]);
  const search = (query: string) => buildModelReferenceSections({
    providers: [provider("local", "Local"), provider("local-alt", "Local Alt"), provider("agents", "Agents")],
    models, problems: new Map(), prompts: [], recent: [], query, kinds: defaultModelReferenceKinds,
    providerPreferences: { favorites: [], enabledFirst: true },
  }).rows.map(row => row.kind === "model" ? [row.model.id, row.initialEffort] : []);
  assert.deepEqual(search("local:"), [["llama:8b@001", "high"], ["fast@002", null]]);
  assert.deepEqual(search("fast@002"), [["fast@002", null]]);
  assert.deepEqual(search("llama:8b@001@lo"), [["llama:8b@001", "low"]]);
  for (const query of ["llama:8b", "local:llama:8b@001", "local: llama:8b@001"]) {
    assert.deepEqual(search(query), [["llama:8b@001", "high"]], query);
  }
});

test("stale recent efforts never duplicate rows nor omit a required effort on versioned models", () => {
  const view = buildModelReferenceSections({
    providers: [provider("p", "P", { defaultReasoningEffort: "Medium" })],
    models: new Map([["p", [model("m@1", "M", { efforts: ["Medium", "High", "Max"] })]]]),
    problems: new Map(), prompts: [], query: "", kinds: defaultModelReferenceKinds,
    recent: [null, "low", "Max"].map(effort => ({ kind: "model", ref: "p:m@1" + (effort ? "@" + effort : ""), provider: "p", model: "m@1", effort, at: 1 })),
    providerPreferences: { favorites: [], enabledFirst: true },
  });
  assert.deepEqual(view.rows.map(row => row.kind === "model" && row.initialEffort), ["max", "max"]);
});

test("search inherits only the newest supported choice for the same provider and model", () => {
  const shared = model("m", "Shared", { efforts: ["Low", "High", "Max"] });
  const view = buildModelReferenceSections({
    providers: [provider("p", "P"), provider("q", "Q")], models: new Map([["p", [shared]], ["q", [shared]]]),
    problems: new Map(), prompts: [], query: "shared", kinds: defaultModelReferenceKinds,
    recent: ["medium", "low", "max"].map(effort => ({ kind: "model", ref: "P:M@" + effort, provider: "P", model: "M", effort, at: 1 })),
    providerPreferences: { favorites: [], enabledFirst: true },
  });
  assert.deepEqual(view.rows.map(row => row.kind === "model" && row.initialEffort), ["low", "high"]);
});

test("replacement stays inside quotes and before a line break", () => {
  assert.deepEqual(insertModelReference('"x"', 1, 2, "`a`"), { text: '"`a`"', caret: 4 });
  assert.deepEqual(insertModelReference("（x）", 1, 2, "`a`"), { text: "（`a`）", caret: 4 });
  assert.deepEqual(insertModelReference("x\r\ny", 0, 1, "`a`"), { text: "`a`\r\ny", caret: 3 });
});
