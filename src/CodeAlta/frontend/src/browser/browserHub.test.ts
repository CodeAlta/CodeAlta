import assert from "node:assert/strict";
import test from "node:test";
import type { BrowserPageItem, BrowserPlaceRequest, BrowserReply } from "#neoastra";
import { boxOf, createBrowserHub, sameBox, type BrowserApi } from "./browserHub";

const ok: BrowserReply = { status: "ok", session: null, pageId: null };

// A host that answers at once and records the places it is told: it has the built-in browser.
function fakeHost() {
  const places: BrowserPlaceRequest[] = [];
  const api = {
    state: async (request: { sessionId: string }) => (request.sessionId ? ok : { ...ok, status: "invalid" }),
    open: async () => ok, close: async () => ok, select: async () => ok, move: async () => ok,
    navigate: async () => ok, command: async () => ok, answerDialog: async () => ok, capture: async () => ({ status: "ok", image: "data:image/jpeg;base64,", width: 1, height: 1 }),
    place: async (request: BrowserPlaceRequest) => { places.push(request); return ok; },
  } as unknown as BrowserApi;
  return { api, places };
}

const tick = () => new Promise(resolve => setTimeout(resolve, 0));

test("a place is a rectangle with an area, and two places are the same to a quarter of a pixel", () => {
  assert.deepEqual(boxOf({ left: 10, top: 20, width: 300, height: 200 }), { x: 10, y: 20, width: 300, height: 200 });
  assert.equal(boxOf({ left: 10, top: 20, width: 0, height: 200 }), null);
  assert.equal(boxOf({ left: Number.NaN, top: 20, width: 10, height: 200 }), null);
  assert.equal(sameBox({ x: 1, y: 2, width: 3, height: 4 }, { x: 1.1, y: 2, width: 3, height: 4 }), true);
  assert.equal(sameBox({ x: 1, y: 2, width: 3, height: 4 }, { x: 1.5, y: 2, width: 3, height: 4 }), false);
  assert.equal(sameBox(null, null), true);
  assert.equal(sameBox(null, { x: 1, y: 2, width: 3, height: 4 }), false);
});

test("the host is told where this window shows a browser once for each change, and that it no longer shows it when the page stops listening", async () => {
  const host = fakeHost();
  const hub = createBrowserHub(host.api, { set: () => 0, clear: () => { } });
  const disconnect = hub.connect("epoch-1");
  await tick();
  assert.equal(hub.supported(), true);

  hub.place("s1", { x: 10, y: 20, width: 300, height: 200 });
  hub.place("s1", { x: 10, y: 20, width: 300, height: 200 });
  await tick();
  hub.place("s1", { x: 10.1, y: 20, width: 300, height: 200 });
  await tick();
  assert.deepEqual(host.places.map(place => [place.sessionId, place.visible, place.x]), [["s1", true, 10]], "The same place is told once.");

  hub.place("s1", { x: 40, y: 20, width: 300, height: 200 });
  await tick();
  // Covered by something of the window: the same box, parked, is another place.
  hub.place("s1", { x: 40, y: 20, width: 300, height: 200 }, true);
  await tick();
  hub.place("s1", null);
  await tick();
  assert.deepEqual(host.places.map(place => [place.visible, place.x, place.parked]), [[true, 10, false], [true, 40, false], [true, 40, true], [false, 0, false]]);

  hub.place("s2", { x: 0, y: 0, width: 100, height: 100 });
  await tick();
  disconnect();
  await tick();
  assert.deepEqual(host.places.slice(-2).map(place => [place.sessionId, place.visible]), [["s2", true], ["s2", false]], "No view stays where nothing draws its frame.");
});

test("a place told while the host changes reaches the new host", async () => {
  const places: BrowserPlaceRequest[] = [];
  const pending: { answer: (() => void) | null } = { answer: null };
  const api = {
    ...fakeHost().api,
    place: (request: BrowserPlaceRequest) => {
      places.push(request);
      // The first host answers once the second one started.
      if (request.expectedEpoch === "epoch-1") return new Promise<BrowserReply>(resolve => { pending.answer = () => resolve(ok); });
      return Promise.resolve(ok);
    },
  } as unknown as BrowserApi;
  const hub = createBrowserHub(api, { set: () => 0, clear: () => { } });
  hub.connect("epoch-1");
  hub.place("s1", { x: 10, y: 20, width: 300, height: 200 });
  await tick();
  hub.connect("epoch-2");
  pending.answer?.();
  await tick();
  assert.deepEqual(places.map(place => [place.expectedEpoch, place.visible]), [["epoch-1", true], ["epoch-2", true]]);
});

test("a dialog of a page is news, and its answer goes to the host with the page that asked", async () => {
  const page = (dialog: BrowserPageItem["dialog"]): BrowserPageItem => ({ id: "a", address: "https://example.com/", title: "", loading: false, canGoBack: false, canGoForward: false, live: true, dialog });
  const session = (dialog: BrowserPageItem["dialog"]) => ({ sessionId: "s1", pages: [page(dialog)], activePageId: "a", window: "main" });
  const answers: unknown[] = [];
  let shown = session(null);
  const api = {
    ...fakeHost().api,
    state: async (request: { sessionId: string }) => (request.sessionId ? { ...ok, session: shown } : { ...ok, status: "invalid" }),
    answerDialog: async (request: unknown) => { answers.push(request); shown = session(null); return { ...ok, session: shown }; },
  } as unknown as BrowserApi;
  const hub = createBrowserHub(api, { set: () => 0, clear: () => { } });
  hub.connect("epoch-1");
  hub.ensure("s1");
  await tick();
  const before = hub.session("s1");

  shown = session({ id: 1, kind: "prompt", message: "Your name?", defaultText: "Ada", origin: "https://frame.example/" });
  hub.ensure("s1");
  await tick();
  const asked = hub.session("s1");
  assert.notEqual(asked, before);
  assert.equal(asked?.pages[0].dialog?.message, "Your name?");
  assert.equal(asked?.pages[0].dialog?.origin, "https://frame.example/");

  // A second dialog with identical text gets a new id and is still reported as a change.
  shown = session({ id: 2, kind: "prompt", message: "Your name?", defaultText: "Ada", origin: "https://frame.example/" });
  hub.ensure("s1");
  await tick();
  assert.notEqual(hub.session("s1"), asked);
  assert.equal(hub.session("s1")?.pages[0].dialog?.id, 2);

  assert.equal((await hub.answerDialog("s1", "a", true, "Grace", 2)).status, "ok");
  assert.deepEqual(answers, [{ expectedEpoch: "epoch-1", sessionId: "s1", pageId: "a", accept: true, text: "Grace", dialogId: 2 }]);
  assert.equal(hub.session("s1")?.pages[0].dialog, null);
});

test("a transient hide or show failure is not cached as acknowledged and retries on the next poll", async () => {
  const places: BrowserPlaceRequest[] = [];
  let failNextHide = true;
  const pending: { poll: (() => void) | null } = { poll: null };
  const api = {
    ...fakeHost().api,
    place: async (request: BrowserPlaceRequest) => {
      places.push(request);
      if (!request.visible && failNextHide) {
        failNextHide = false;
        throw new Error("transient hide failure");
      }
      return ok;
    },
  } as unknown as BrowserApi;
  const hub = createBrowserHub(api, { set: run => { pending.poll = run; return 1; }, clear: () => { pending.poll = null; } });
  const disconnect = hub.connect("epoch-1");
  await tick();

  hub.place("s1", { x: 10, y: 20, width: 300, height: 200 });
  await tick();
  // First hide fails transiently: it must be retried on the next poll.
  hub.place("s1", null);
  await tick();
  assert.deepEqual(places.map(p => p.visible), [true, false]);
  assert.ok(pending.poll);
  pending.poll();
  await tick();
  assert.deepEqual(places.map(p => p.visible), [true, false, false], "failed hide retried on next poll");
  // Once acknowledged, another poll does not resend hide.
  pending.poll?.();
  await tick();
  assert.deepEqual(places.map(p => p.visible), [true, false, false]);
  disconnect();
});
