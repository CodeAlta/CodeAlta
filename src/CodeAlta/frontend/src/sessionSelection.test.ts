import assert from "node:assert/strict";
import test from "node:test";
import { changeSelection, completeSelection, modelNotOffered, restoreSelection, sameModels, validSelection } from "./sessionSelection";
import { captureSubmission, createMutationCapability, createOwnedSubmissions } from "./sessionOperations";
import type { SessionChoicesResponse, SessionSelection, SessionSendRequest } from "#neoastra";

const current: SessionSelection = { providerKey: "provider", agentPromptId: "default", modelId: "one", reasoningEffort: "High" };
const choices: SessionChoicesResponse = { status: "ok", epoch: "epoch", sessionId: "session", current,
  prompts: [{ id: "default", name: "Default" }, { id: "plan", name: "Plan" }],
  models: [{ id: "one", name: "One", efforts: ["High"], imageInput: null, startEffort: "High" },
    { id: "two", name: "Two", efforts: ["Low", "Medium"], imageInput: null, startEffort: "Medium" },
    { id: "plain", name: "Plain", efforts: [], imageInput: null, startEffort: null }] };

test("another model starts with its own effort; prompt and supported effort changes are functional", () => {
  const changed = changeSelection(choices, current, "modelId", "two")!;
  assert.equal(changed.modelId, "two");
  assert.equal(changed.reasoningEffort, "Medium");
  assert.equal(changeSelection(choices, changed, "reasoningEffort", "Low")?.reasoningEffort, "Low");
  assert.equal(changeSelection(choices, changed, "reasoningEffort", "High"), null);
  assert.equal(changeSelection(choices, current, "agentPromptId", "plan")?.agentPromptId, "plan");
  assert.deepEqual(changeSelection(choices, current, "modelId", "plain"), { ...current, modelId: "plain", reasoningEffort: null });
});

test("a selection names a listed model and one of its efforts: there is no default one", () => {
  assert.equal(changeSelection(choices, current, "modelId", ""), null);
  assert.equal(validSelection(choices, { ...current, modelId: null, reasoningEffort: null }), false);
  assert.equal(validSelection(choices, { ...current, reasoningEffort: null }), false);
  assert.equal(validSelection(choices, { ...current, modelId: "plain", reasoningEffort: null }), true);
  // A provider that lists nothing leaves the model open, so that the prompt can still be chosen.
  const unlisted = { ...choices, current: { ...current, modelId: null, reasoningEffort: null }, models: [] };
  assert.equal(validSelection(unlisted, { ...current, modelId: null, reasoningEffort: null }), true);
  assert.equal(changeSelection(unlisted, unlisted.current, "agentPromptId", "plan")?.agentPromptId, "plan");
});

test("a model the provider lists no longer is known not offered; a provider that lists nothing says nothing", () => {
  assert.equal(modelNotOffered(choices, "one"), false);
  assert.equal(modelNotOffered(choices, "glm-exl3"), true, "the provider lists models, not this one");
  assert.equal(modelNotOffered({ ...choices, models: [] }, "glm-exl3"), false, "a provider not ready lists nothing: nothing is known");
  assert.equal(modelNotOffered({ ...choices, adaptive: true }, "glm-exl3"), false, "Adaptive chooses the model of each turn");
  assert.equal(modelNotOffered(choices, null), false);
  assert.equal(modelNotOffered(undefined, "glm-exl3"), false);
  // The composer takes choices read again only when their models differ.
  assert.equal(sameModels(choices, { models: [...choices.models] }), true);
  assert.equal(sameModels(choices, { ...choices, models: choices.models.slice(1) }), false);
  assert.equal(sameModels(choices, { models: [{ ...choices.models[0], imageInput: true }, ...choices.models.slice(1)] }), false, "a model that reads images now");
  assert.equal(sameModels(choices, undefined), false);
});

test("a model that lists no effort takes the one the session holds, or none", () => {
  // The session was given an effort elsewhere (the alta tool, an automation, a work item) for a model whose
  // provider does not say which efforts it has: the selection is one the session can be sent with.
  const held = { ...current, modelId: "plain", reasoningEffort: "Low" };
  assert.equal(validSelection(choices, { ...held, reasoningEffort: "Persistent" }), false);
  const value = { ...choices, current: held };
  assert.equal(validSelection(value, held), true);
  assert.equal(validSelection(value, { ...held, reasoningEffort: null }), true);
  // Its other choices can be made, and keep the effort.
  assert.deepEqual(changeSelection(value, held, "agentPromptId", "plan"), { ...held, agentPromptId: "plan" });
  assert.deepEqual(restoreSelection(() => JSON.stringify(held), value), held);
  assert.equal(completeSelection(value, held), held);
  // Another model starts with its own effort, and this model is chosen without one.
  assert.deepEqual(changeSelection(value, held, "modelId", "two"), { ...held, modelId: "two", reasoningEffort: "Medium" });
  assert.deepEqual(changeSelection(choices, current, "modelId", "plain"), { ...current, modelId: "plain", reasoningEffort: null });
  // A model that lists its efforts still takes one of them only.
  assert.equal(validSelection(choices, { ...current, modelId: "two", reasoningEffort: "High" }), false);
  assert.equal(changeSelection(choices, { ...current, modelId: "two", reasoningEffort: "High" }, "agentPromptId", "plan"), null);
});

test("switching models before Send respects unsent Persistent changes in both directions", () => {
  const models: SessionChoicesResponse["models"] = [
    { id: "astra", name: "Astra", efforts: ["Low", "High", "Persistent"], imageInput: null, startEffort: "High", defaultEffort: "Low" },
    { id: "astra2", name: "Astra 2", efforts: ["Low", "High", "Persistent"], imageInput: null, startEffort: "High", defaultEffort: "Low" },
    { id: "other", name: "Other", efforts: ["Low", "High"], imageInput: null, startEffort: "High", defaultEffort: "Low" },
  ];
  const withPersistent: SessionChoicesResponse = { ...choices, current: { ...current, modelId: "astra", reasoningEffort: "High" }, models };
  // Starting from High, selecting Persistent then switching to a model without Persistent uses that model's default (Low).
  const chosenPersistent = changeSelection(withPersistent, withPersistent.current!, "reasoningEffort", "Persistent")!;
  assert.equal(changeSelection(withPersistent, chosenPersistent, "modelId", "other")?.reasoningEffort, "Low");
  // Starting from Persistent, selecting Low then switching to another Persistent-capable model does not reactivate Persistent.
  const hostPersistent: SessionChoicesResponse = { ...withPersistent, current: { ...current, modelId: "astra", reasoningEffort: "Persistent" } };
  const chosenLow = changeSelection(hostPersistent, hostPersistent.current!, "reasoningEffort", "Low")!;
  assert.equal(changeSelection(hostPersistent, chosenLow, "modelId", "astra2")?.reasoningEffort, "High");
  // Staying on Persistent keeps Persistent on another Persistent-capable model.
  assert.equal(changeSelection(hostPersistent, hostPersistent.current!, "modelId", "astra2")?.reasoningEffort, "Persistent");
});

test("a selection kept without a model or an effort takes what the session runs with", () => {
  const open = { ...current, agentPromptId: "plan", modelId: null, reasoningEffort: null };
  assert.deepEqual(completeSelection(choices, open), { ...current, agentPromptId: "plan" });
  assert.deepEqual(completeSelection(choices, { ...current, modelId: "two", reasoningEffort: null }), { ...current, modelId: "two", reasoningEffort: "Medium" });
  assert.deepEqual(completeSelection(choices, { ...current, modelId: "plain", reasoningEffort: null }), { ...current, modelId: "plain", reasoningEffort: null });
  assert.equal(completeSelection(choices, current), current);
  assert.deepEqual(completeSelection(choices, { ...open, providerKey: "other" }), { ...open, providerKey: "other" });
  // What an earlier version saved as "provider default" is restored as the model of the session.
  assert.deepEqual(restoreSelection(() => JSON.stringify(open), choices), { ...current, agentPromptId: "plan" });
});

test("stored session choices cannot revive a removed model, prompt or another provider", () => {
  assert.deepEqual(restoreSelection(() => JSON.stringify(current), choices), current);
  assert.equal(restoreSelection(() => "invalid", choices), null);
  assert.equal(restoreSelection(() => { throw Error("storage denied"); }, choices), null);
  assert.equal(validSelection(choices, { ...current, providerKey: "other" }), false);
  assert.equal(validSelection(choices, { ...current, agentPromptId: "missing" }), false);
  assert.equal(validSelection(choices, { ...current, modelId: "missing" }), false);
});

test("send freezes selected settings and an uncertain retry never retargets to new settings", async () => {
  const selected = { ...current };
  const request = captureSubmission("epoch", "session", "text", "key", selected)!;
  selected.modelId = "two";
  assert.equal(request.selection?.modelId, "one");
  const sent: SessionSendRequest[] = [];
  const owner = createOwnedSubmissions(async value => { sent.push(value); throw Error("transport"); }, async () => { throw Error("unused"); });
  const capability = createMutationCapability("epoch");
  const signal = new AbortController().signal;
  await owner.submit(request, signal, capability, () => {});
  const retained = owner.pending("session")!.request;
  await owner.submit(captureSubmission("epoch", "session", "text", "other", selected)!, signal, capability, () => {});
  assert.equal(sent.length, 1);
  await owner.submit(retained, signal, capability, () => {});
  assert.equal(sent.length, 2);
  assert.equal(sent[1], retained);
  assert.equal(sent[1].selection?.modelId, "one");
  assert.ok(Object.isFrozen(retained.selection));
});
