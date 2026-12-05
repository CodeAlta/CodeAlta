import assert from "node:assert/strict";
import test from "node:test";
import type { ArtifactViewOpened } from "./artifactHost";
import { artifactSettleMilliseconds, artifactStartMilliseconds, keptAfterFailure, keptAfterOpen, keptAfterReload, recoveryNext } from "./artifactRecovery";

const view = (token: string, trust = "project", network: string[] = []): ArtifactViewOpened => ({
  token, url: `artifact://o/v/${token}/index.html`, prefix: `artifact://o/v/${token}/`, folder: "/p/report", revision: "r", trust, hasCode: false, network, stamp: token,
});
const a = view("a"), b = view("b"), c = view("c");
const keptA = { token: "a", url: a.url, trust: "project" };

test("the page before stays shown while the page that follows a change of the files starts, when it was good", () => {
  // The files changed: the good page stays until the new one is.
  assert.deepEqual(keptAfterReload(null, a, b, true, false), keptA);
  // They changed again before the new one was good: the last good page is still the one kept.
  assert.deepEqual(keptAfterReload(keptA, b, c, false, false), keptA);
  // A page that had a problem, or was not read and run, is not worth keeping.
  assert.equal(keptAfterReload(null, a, b, false, false), null);
  // The person asked for the reload: they get the new page.
  assert.equal(keptAfterReload(keptA, b, c, true, true), null);
});

test("no page stays with what it was opened with, and none that reaches the network is left running", () => {
  // What the artifact is trusted with changed, since the view before or since the page that is kept.
  assert.equal(keptAfterReload(null, view("a", "trusted"), view("b", "untrusted"), true, false), null);
  assert.equal(keptAfterReload(keptA, view("b", "trusted"), view("c", "trusted"), true, false), null);
  // A page with network keeps talking once its view is closed: it is not kept, nor one in front of a page that got network.
  assert.equal(keptAfterReload(null, view("a", "trusted", ["https://api.example.com"]), view("b", "trusted", ["https://api.example.com"]), true, false), null);
  assert.equal(keptAfterReload(null, a, view("b", "project", ["https://api.example.com"]), true, false), null);
  assert.equal(keptAfterReload(keptA, b, view("c", "project", ["https://api.example.com"]), true, false), null);
});

test("the page before stays when the artifact does not open after a change, and while it opens again", () => {
  // Its entry is being saved, or its manifest does not read: the good page stays, as the one already kept does.
  assert.deepEqual(keptAfterFailure(null, a, true, false), keptA);
  assert.deepEqual(keptAfterFailure(keptA, b, false, false), keptA);
  assert.equal(keptAfterFailure(null, a, false, false), null);
  assert.equal(keptAfterFailure(null, view("a", "trusted", ["https://api.example.com"]), true, false), null);
  // The person asked: they see what there is.
  assert.equal(keptAfterFailure(keptA, b, true, true), null);
  // It opens again: the kept page stays in front while the new one is read and run, unless what it is trusted with changed.
  assert.deepEqual(keptAfterOpen(keptA, c), keptA);
  assert.equal(keptAfterOpen(keptA, view("c", "untrusted")), null);
  assert.equal(keptAfterOpen(keptA, view("c", "project", ["https://api.example.com"])), null);
  assert.equal(keptAfterOpen(null, c), null);
});

test("the new page takes the place of the kept one once it was read and ran a moment without a problem", () => {
  // Nothing kept: nothing to decide.
  assert.equal(recoveryNext(false, null, true, true), null);
  // Not read and run yet (its script may never end): it has its time, then it is late.
  assert.deepEqual(recoveryNext(true, null, false, false), { after: artifactStartMilliseconds, then: "late" });
  // Read and run: it is shown after a moment without a problem.
  assert.deepEqual(recoveryNext(true, null, true, false), { after: artifactSettleMilliseconds, then: "show" });
  // A problem, whenever it comes, keeps the page before; and it stays so, whatever the page does next.
  assert.deepEqual(recoveryNext(true, null, true, true), { set: "problem" });
  assert.deepEqual(recoveryNext(true, null, false, true), { set: "problem" });
  assert.deepEqual(recoveryNext(true, "late", true, true), { set: "problem" });
  assert.equal(recoveryNext(true, "problem", true, true), null);
  assert.equal(recoveryNext(true, "problem", true, false), null);
  // A page that was only late is given its time again once it ran; until then nothing changes.
  assert.equal(recoveryNext(true, "late", false, false), null);
  assert.deepEqual(recoveryNext(true, "late", true, false), { set: null });
});
