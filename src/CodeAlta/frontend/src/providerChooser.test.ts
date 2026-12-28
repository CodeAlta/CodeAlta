import test from "node:test";
import assert from "node:assert/strict";
import { providerChoiceStatus, providerSelectionMessage } from "./ProviderChooser";
import { locales, translate } from "./localization";

test("a switch refused for an actionable reason says what to do, in every language", () => {
  for (const status of ["queue_pending", "turn_unfinished", "stale_selection", "stale_runtime", "stale_attachment", "unsupported", "machine_offline", "forbidden", "policy_refused", "fleet_stopped"]) {
    const message = providerSelectionMessage(status);
    assert.ok(message, status);
    for (const locale of locales.filter(value => value !== "en")) assert.notEqual(translate(locale, message), message, `${locale}: ${status}`);
  }
  assert.match(providerSelectionMessage("queue_pending")!, /queued/);
  assert.match(providerSelectionMessage("unsupported")!, /older version/);
  assert.match(providerSelectionMessage("machine_offline")!, /offline/);
  assert.match(providerSelectionMessage("forbidden")!, /cannot change/);
  assert.match(providerSelectionMessage("policy_refused")!, /policy/);
  assert.match(providerSelectionMessage("fleet_stopped")!, /stopped/);
  // The other statuses keep the generic message that names them.
  for (const status of ["selection_unconfirmed", "busy", "interaction_pending"]) assert.equal(providerSelectionMessage(status), null, status);
});

test("provider choices must describe the open session, runtime and provider, including an unlisted current provider", () => {
  const snapshot = { epoch: "e", sessionId: "s", runtimeInstanceId: "runtime", revision: "7", attachmentGeneration: null,
    status: "ok", providerKey: "old", providers: [{ id: "new", name: "Remote" }] };
  const status = (change: Partial<typeof snapshot>) => providerChoiceStatus({ ...snapshot, ...change }, "e", "s", "old");
  assert.equal(status({}), null);
  assert.equal(status({ status: "unsupported" }), "unsupported");
  for (const change of [{ epoch: "other" }, { sessionId: "other" }, { providerKey: "new" }, { runtimeInstanceId: "" },
    { revision: "" }, { providers: Array(33).fill(snapshot.providers[0]) }]) assert.equal(status(change), "stale_selection");
});
