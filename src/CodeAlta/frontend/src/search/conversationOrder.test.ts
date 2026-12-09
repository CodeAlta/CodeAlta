import assert from "node:assert/strict";
import { test } from "node:test";
import { defaultConversationOrder, persistConversationOrder, restoreConversationOrder } from "./conversationOrder";

test("the window starts on the soft preference for the newer until another order was kept", () => {
  assert.equal(defaultConversationOrder, "recent");
  assert.equal(restoreConversationOrder(() => null), "recent");
  assert.equal(restoreConversationOrder(() => "something else"), "recent");
  assert.equal(restoreConversationOrder(() => { throw new Error("storage is off"); }), "recent");
});

test("a kept order comes back, and a storage that refuses is told", () => {
  for (const order of ["relevance", "recent", "newest"] as const) {
    let held: string | null = null;
    assert.equal(persistConversationOrder(value => { held = value; }, order), true);
    assert.equal(restoreConversationOrder(() => held), order);
  }
  assert.equal(persistConversationOrder(() => { throw new Error("full"); }, "newest"), false);
});
