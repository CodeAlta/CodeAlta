import assert from "node:assert/strict";
import test from "node:test";
import { ArtifactBridge, actsInFrame, artifactBridgeVersion, compactSteps, downloadPause, pictureRegionOf, shownPartOf, downloadContentOf, invokeInputOf, maximumDownloadBytes, maximumInvokeLength, maximumInvokes, isElementSelector, isTweakId, maximumDraftLength, maximumPageTweaks, originOfView, pageOfPath, pageTweaksOf, tweakValuesOf, type ArtifactBridgeHost, type ArtifactPageError, type ArtifactPort, type ArtifactScroll, type ArtifactThreadClick } from "./artifactBridge";

function harness(overrides: Partial<ArtifactBridgeHost> = {}) {
  const events: string[] = [];
  const errors: ArtifactPageError[] = [];
  const scrolls = new Map<string, ArtifactScroll>();
  let time = 10_000;
  const host: ArtifactBridgeHost = {
    theme: () => "dark",
    proposeLink: url => { events.push(`propose ${url}`); return true; },
    onDocument: path => { events.push(`document ${path}`); },
    onError: error => { errors.push(error); },
    onFocus: editable => { events.push(`focus ${editable}`); },
    scrollOf: path => scrolls.get(path) ?? null,
    onScroll: (path, scroll) => { scrolls.set(path, scroll); },
    ...overrides,
  };
  const port = () => {
    const posted: any[] = [];
    const value: ArtifactPort & { posted: any[]; closed: boolean; say(data: unknown): void } = {
      posted, closed: false, onmessage: null,
      postMessage(message) { posted.push(message); }, close() { value.closed = true; },
      say(data) { value.onmessage?.({ data }); },
    };
    return value;
  };
  const initialize = (path = "index.html", bridgeVersion: unknown = "1.0") => ({ jsonrpc: "2.0", id: 0, method: "artifact/initialize", params: { bridgeVersion, path } });
  return { bridge: new ArtifactBridge(host, () => time), events, errors, scrolls, port, initialize, advance: (milliseconds: number) => { time += milliseconds; } };
}

test("the first message of a document starts the conversation on the port it hands over", () => {
  const { bridge, events, port, initialize } = harness();
  const first = port();

  assert.equal(bridge.connect(initialize(), first), true);

  assert.deepEqual(first.posted, [{ jsonrpc: "2.0", id: 0, result: { bridgeVersion: artifactBridgeVersion, theme: "dark", scroll: null, tweaks: {} } }]);
  assert.deepEqual(events, ["document index.html"]);
  // What is not that message starts nothing: another method, no port, another id, something that is no message.
  for (const data of [{ jsonrpc: "2.0", id: 0, method: "artifact/error", params: {} }, { jsonrpc: "2.0", id: 1, method: "artifact/initialize", params: {} },
    { id: 0, method: "artifact/initialize" }, "artifact/initialize", null, 4, []]) assert.equal(bridge.connect(data, port()), false, JSON.stringify(data));
  assert.equal(bridge.connect(initialize(), null), false);
  assert.deepEqual(events, ["document index.html"]);
});

test("a page written for another bridge is told so, and is heard no more", () => {
  for (const version of ["2.0", "0.9", "1", 1, null, "1.0; drop"]) {
    const { bridge, events, errors, port, initialize } = harness();
    const first = port();
    assert.equal(bridge.connect(initialize("index.html", version), first), true, String(version));
    assert.equal(first.posted[0].error.code, -32600);
    assert.equal(first.closed, true);
    first.say({ jsonrpc: "2.0", method: "artifact/error", params: { kind: "error", message: "late" } });
    assert.deepEqual([events, errors], [[], []]);
  }
  // A later minor version of this bridge is this bridge.
  const { bridge, port, initialize } = harness();
  const newer = port();
  bridge.connect(initialize("index.html", "1.3"), newer);
  assert.equal(newer.posted[0].result.bridgeVersion, "1.0");
});

test("what goes wrong in the page reaches the window, checked for its kind and its size", () => {
  const { bridge, errors, port, initialize } = harness();
  const page = port();
  bridge.connect(initialize(), page);

  page.say({ jsonrpc: "2.0", method: "artifact/error", params: { kind: "error", message: "x is not defined", source: "app.js", line: 3, column: 14 } });
  page.say({ jsonrpc: "2.0", method: "artifact/error", params: { kind: "policy", message: "connect-src https://example.com/" } });
  page.say({ jsonrpc: "2.0", method: "artifact/error", params: { kind: "console", message: "m".repeat(5000), line: -1, column: 1.5, source: 7 } });
  // What is no problem of a page is not one for the window.
  for (const params of [{ kind: "warning", message: "w" }, { kind: "error" }, { kind: "error", message: 4 }, null, "error"])
    page.say({ jsonrpc: "2.0", method: "artifact/error", params });
  page.say({ method: "artifact/error", params: { kind: "error", message: "not JSON-RPC" } });

  assert.deepEqual(errors.slice(0, 2), [
    { kind: "error", message: "x is not defined", source: "app.js", line: 3, column: 14 },
    { kind: "policy", message: "connect-src https://example.com/" },
  ]);
  assert.deepEqual([errors.length, errors[2].message.length, Object.keys(errors[2]).sort()], [3, 2000, ["kind", "message"]]);
});

test("a message for the session is proposed to the person, one at a time, and a page writes in no prompt", () => {
  const proposed: string[] = [];
  let shown = true;
  const { bridge, port, initialize, advance } = harness({ proposeMessage: text => { if (shown) proposed.push(text); return shown; } });
  const page = port();
  bridge.connect(initialize(), page);
  const ask = (id: number, text: unknown) => { page.say({ jsonrpc: "2.0", id, method: "artifact/send-message", params: { text } }); return page.posted.at(-1); };

  // The page is told that it was shown, never that anything was sent.
  assert.deepEqual(ask(1, "Explain the third chart."), { jsonrpc: "2.0", id: 1, result: { sent: false, proposed: true } });
  // A second one at once is a page that fills the prompt of the person.
  assert.deepEqual(ask(2, "And the fourth.").result, { sent: false, proposed: false });
  advance(1999);
  assert.deepEqual(ask(3, "And the fourth.").result, { sent: false, proposed: false });
  advance(1);
  // What is no text, an empty one, and one longer than a person reads in a strip are none; they do not count as one either.
  for (const [id, text] of [[4, ""], [5, "  \n "], [6, "x".repeat(maximumDraftLength + 1)], [7, 12], [8, undefined], [9, { text: "x" }]] as const)
    assert.deepEqual(ask(id, text).result, { sent: false, proposed: false }, String(id));
  assert.deepEqual(ask(10, "x".repeat(maximumDraftLength)).result, { sent: false, proposed: true });
  assert.deepEqual(proposed.map(text => text.length), [24, maximumDraftLength]);
  // A window that does not show it (a copy from outside, no session beside the tab) says so; a notification asks for nothing.
  advance(2000);
  shown = false;
  assert.deepEqual(ask(11, "Hello").result, { sent: false, proposed: false });
  const posted = page.posted.length;
  page.say({ jsonrpc: "2.0", method: "artifact/send-message", params: { text: "Hello" } });
  assert.equal(page.posted.length, posted);

  // A window that takes no message at all answers the same.
  const plain = harness();
  const other = plain.port();
  plain.bridge.connect(plain.initialize(), other);
  other.say({ jsonrpc: "2.0", id: 1, method: "artifact/send-message", params: { text: "Hello" } });
  assert.deepEqual(other.posted.at(-1).result, { sent: false, proposed: false });
});

test("a link to the web is proposed to the user, one at a time, and a page opens nothing", () => {
  const { bridge, events, port, initialize, advance } = harness();
  const page = port();
  bridge.connect(initialize(), page);
  const ask = (id: number, url: unknown) => { page.say({ jsonrpc: "2.0", id, method: "artifact/open-link", params: { url } }); return page.posted.at(-1); };

  // The page is told that nothing opened: the window shows the link, and the user decides.
  assert.deepEqual(ask(1, "https://example.com/docs?page=2"), { jsonrpc: "2.0", id: 1, result: { opened: false, proposed: true } });
  // A second one at once is a page that proposes link after link.
  assert.deepEqual(ask(2, "https://example.com/again").result, { opened: false, proposed: false });
  advance(1000);
  for (const [id, url] of [[3, "file:///etc/hosts"], [4, "javascript:alert(1)"], [5, "artifact://other/v/x/"], [6, "app://codealta/index.html"], [7, "https://" + "a".repeat(2048)], [8, 4], [9, undefined],
    // What is not read as one address, or hides where it goes.
    [12, "https://user:secret@example.com/"], [13, "https://example.com@evil.example/"], [14, "https://example.com/a b"], [15, "https://example.com/\u0000"],
    [16, "https://example.com\\@evil.example/"], [17, "https:///nowhere"], [18, " https://example.com/"]] as const)
    assert.deepEqual(ask(id, url).result, { opened: false, proposed: false }, String(url));
  assert.deepEqual(ask(10, "http://localhost:8080/").result, { opened: false, proposed: true });
  assert.deepEqual(events, ["document index.html", "propose https://example.com/docs?page=2", "propose http://localhost:8080/"]);
  // A notification asks for nothing, and a method the window does not have is answered so.
  const posted = page.posted.length;
  page.say({ jsonrpc: "2.0", method: "artifact/open-link", params: { url: "https://example.com/" } });
  assert.equal(page.posted.length, posted);
  page.say({ jsonrpc: "2.0", id: 11, method: "artifact/session.start", params: { prompt: "do this" } });
  assert.equal(page.posted.at(-1).error.code, -32601);
  page.say({ jsonrpc: "2.0", method: "artifact/unknown" });
  assert.equal(page.posted.length, posted + 1);
  // The id of a request goes back with its answer: one that is no number and no short text is the id of no request.
  for (const id of ["i".repeat(65), Number.NaN, {}, null, true]) page.say({ jsonrpc: "2.0", id, method: "artifact/session.start" });
  assert.equal(page.posted.length, posted + 1);
  page.say({ jsonrpc: "2.0", id: "short", method: "artifact/session.start" });
  assert.equal(page.posted.at(-1).id, "short");
});

test("a document that follows another one in the frame starts again, and finds where it was scrolled", () => {
  const { bridge, events, errors, scrolls, port, initialize } = harness();
  const first = port(), second = port(), third = port();
  bridge.connect(initialize("index.html"), first);
  first.say({ jsonrpc: "2.0", method: "artifact/scroll", params: { x: 0, y: 640.4 } });
  first.say({ jsonrpc: "2.0", method: "artifact/focus", params: { editable: true } });
  for (const params of [{ x: -1, y: 2 }, { x: "0", y: 2 }, { x: 0, y: Number.NaN }, {}]) first.say({ jsonrpc: "2.0", method: "artifact/scroll", params });
  assert.deepEqual(scrolls.get("index.html"), { x: 0, y: 640 });

  // The page goes to another document of its artifact: a new port, and the one before is closed and heard no more.
  bridge.connect(initialize("pages/two.html"), second);
  assert.equal(first.closed, true);
  first.say({ jsonrpc: "2.0", method: "artifact/error", params: { kind: "error", message: "from the document before" } });
  assert.deepEqual(errors, []);
  assert.equal(second.posted[0].result.scroll, null);
  // Shown again after an edit, the first document is told where it was.
  bridge.connect(initialize("index.html"), third);
  assert.deepEqual(third.posted[0].result.scroll, { x: 0, y: 640 });
  assert.deepEqual(events, ["document index.html", "focus true", "document pages/two.html", "document index.html"]);

  bridge.contextChanged();
  assert.deepEqual(third.posted.at(-1), { jsonrpc: "2.0", method: "host/context-changed", params: { theme: "dark" } });
  bridge.stop();
  assert.equal(third.closed, true);
  bridge.contextChanged();
  third.say({ jsonrpc: "2.0", method: "artifact/focus", params: { editable: false } });
  assert.equal(events.length, 4);
});

test("the origin of a view is what a message of its frame names", () => {
  assert.equal(originOfView("artifact://5048220c133b70f340a62a97d2c02147/v/3fa557262aacc87d329e5737934ba88e/"), "artifact://5048220c133b70f340a62a97d2c02147");
});

test("the person points at an element only while the window asks, and what the page says of it is bounded", () => {
  const picks: unknown[] = [];
  const { bridge, port, initialize } = harness({ onPick: pick => { picks.push(pick); } });
  const page = port();
  bridge.connect(initialize("pages/start.html"), page);
  const pick = (params: unknown) => page.say({ jsonrpc: "2.0", method: "artifact/pick.selected", params });

  // A page that says an element was chosen while nobody asked is not heard.
  pick({ selector: "h1", tag: "h1", text: "Start", rect: { x: 0, y: 0, width: 10, height: 10 } });
  assert.deepEqual(picks, []);

  bridge.pickMode(true);
  assert.deepEqual(page.posted.at(-1), { jsonrpc: "2.0", method: "host/pick-mode", params: { on: true } });
  pick({ selector: "main > h1, script", tag: "H1 onclick", text: "  Start\n of  the report " + "y".repeat(400), rect: { x: 8.4, y: 16.6, width: 320, height: Number.NaN } });
  assert.equal(picks.length, 1);
  const first = picks[0] as { page: string; selector: string; tag: string; text: string; rect: unknown };
  assert.equal(first.page, "pages/start.html");
  assert.equal(first.selector, "", "What is not an element as the helper names one is not kept.");
  assert.equal(first.tag, "", "A tag that is none is not kept.");
  assert.ok(first.text.startsWith("Start of the report y") && first.text.length === 300);
  assert.equal(first.rect, null, "A rectangle with a value that is no number is none.");
  // One choice for one question: a second one is not heard until the window asks again.
  pick({ selector: "p", tag: "p", text: "again" });
  assert.equal(picks.length, 1);

  bridge.pickMode(true);
  pick({ selector: "#total", tag: "td", text: "42", rect: { x: 8.4, y: 16.6, width: 320, height: 40 } });
  assert.deepEqual(picks[1], { page: "pages/start.html", selector: "#total", tag: "td", text: "42", rect: { x: 8, y: 17, width: 320, height: 40 } });

  // Escape in the page leaves the mode, and the window is told.
  bridge.pickMode(true);
  page.say({ jsonrpc: "2.0", method: "artifact/pick.cancelled", params: {} });
  assert.equal(picks[2], null);
  page.say({ jsonrpc: "2.0", method: "artifact/pick.cancelled", params: {} });
  assert.equal(picks.length, 3);

  // A document that follows another one ends the pointing, and the window is told: the person asked to point at the
  // page they saw. Whoever hands over a port meanwhile is not told that they point, and what it says is not a choice.
  bridge.pickMode(true);
  const next = port();
  bridge.connect(initialize("pages/my%20report/"), next);
  assert.equal(picks.length, 4);
  assert.equal(picks[3], null);
  assert.ok(next.posted.every(message => message.method !== "host/pick-mode"));
  next.say({ jsonrpc: "2.0", method: "artifact/pick.selected", params: { selector: "h1", tag: "h1", text: "Mine" } });
  assert.equal(picks.length, 4);
  // The person points again, in the new document: its page is named as a document of the artifact.
  bridge.pickMode(true);
  next.say({ jsonrpc: "2.0", method: "artifact/pick.selected", params: { selector: "h1", tag: "h1", text: "Title" } });
  assert.deepEqual(picks[4], { page: "pages/my report/index.html", selector: "h1", tag: "h1", text: "Title", rect: null });
  bridge.pickMode(false);
  assert.deepEqual(next.posted.at(-1), { jsonrpc: "2.0", method: "host/pick-mode", params: { on: false } });
});

test("an element is named as the helper of the host names one, and a page as a document of the artifact", () => {
  for (const selector of ["#total", "td", "tr:nth-of-type(2) > td:nth-of-type(2)", "main#content > section:nth-of-type(3) > p > b", "svg > foreignObject"])
    assert.ok(isElementSelector(selector), selector);
  for (const selector of ["", "h1\n", "h1 > ", "h1 p", "*", "h1:hover", "#a b", "a[href]", "h1, script", "h1 > " + Array(12).fill("p").join(" > "), "x".repeat(600)])
    assert.ok(!isElementSelector(selector), JSON.stringify(selector));

  assert.equal(pageOfPath("index.html"), "index.html");
  assert.equal(pageOfPath(""), "index.html");
  assert.equal(pageOfPath("docs/"), "docs/index.html");
  assert.equal(pageOfPath("pages/my%20report.html"), "pages/my report.html");
  assert.equal(pageOfPath("pages/%E0%A4%A.html"), "pages/%E0%A4%A.html", "A path that does not decode is kept as it is written.");
});

test("a document starts with the tweaks the person set, and is given each change of them", () => {
  let values: Record<string, string> = { gap: "12", accent: "#c2410c" };
  const { bridge, port, initialize } = harness({ tweaks: () => values });
  const page = port();
  bridge.connect(initialize(), page);
  assert.deepEqual(page.posted[0].result.tweaks, { gap: "12", accent: "#c2410c" });
  bridge.applyTweaks({ gap: "16" });
  assert.deepEqual(page.posted.at(-1), { jsonrpc: "2.0", method: "host/tweaks-apply", params: { values: { gap: "16" } } });
  // The document that follows starts with what is set by then.
  values = { gap: "16" };
  const next = port();
  bridge.connect(initialize("pages/other.html"), next);
  assert.deepEqual(next.posted[0].result.tweaks, { gap: "16" });
});

test("a document says when it was read and ran its scripts, each one for itself", () => {
  const { bridge, events, port, initialize } = harness({ onLoaded: () => { events.push("loaded"); } });
  const first = port();
  bridge.connect(initialize(), first);
  first.say({ jsonrpc: "2.0", method: "artifact/ready", params: { title: "Report" } });
  assert.deepEqual(events, ["document index.html"], "Ready is the conversation, not the document.");
  first.say({ jsonrpc: "2.0", method: "artifact/loaded", params: {} });
  // A link of the page leads to another document, which says it for itself; the port before is heard no more.
  const second = port();
  bridge.connect(initialize("pages/more.html"), second);
  first.say({ jsonrpc: "2.0", method: "artifact/loaded", params: {} });
  second.say({ jsonrpc: "2.0", method: "artifact/loaded", params: {} });
  assert.deepEqual(events, ["document index.html", "loaded", "document pages/more.html", "loaded"]);
});

test("what is selected in a page is told by the ids of its elements, bounded, and a document that follows starts with none", async () => {
  const selections: (readonly string[])[] = [];
  const { bridge, port, initialize, advance } = harness({ onSelection: ids => { selections.push(ids); } });
  const page = port();
  bridge.connect(initialize(), page);
  assert.deepEqual(selections, [[]], "A document starts with nothing selected.");

  page.say({ jsonrpc: "2.0", method: "artifact/selection.changed", params: { ids: ["slide-2", "slide-2", "title.main", "not an id", 4, "x".repeat(65), ...Array.from({ length: 40 }, (_, index) => `n${index}`)] } });
  const told = selections.at(-1)!;
  assert.deepEqual(told.slice(0, 2), ["slide-2", "title.main"], "Once each, and only what can be the id of an element.");
  assert.ok(told.length <= 32);
  advance(200);
  page.say({ jsonrpc: "2.0", method: "artifact/selection.changed", params: { ids: "slide-2" } });
  assert.deepEqual(selections.at(-1), []);

  // A page that changes it again and again is followed once per interval, and what it said last stays.
  const before = selections.length;
  for (const id of ["a", "b", "a", "b", "c"]) page.say({ jsonrpc: "2.0", method: "artifact/selection.changed", params: { ids: [id] } });
  assert.equal(selections.length, before, "Nothing more is told within the interval.");
  await new Promise(resolve => setTimeout(resolve, 160));
  assert.equal(selections.length, before + 1);
  assert.deepEqual(selections.at(-1), ["c"]);
  advance(200);

  // The window sets it: the page is told, with the same checks.
  bridge.select(["slide-3", "<script>"]);
  assert.deepEqual(page.posted.at(-1), { jsonrpc: "2.0", method: "host/selection.set", params: { ids: ["slide-3"] } });

  // What the page says is selected right before it hands over another port is not heard on the new one, and the new
  // port is not heard sooner than the bridge hears a page.
  page.say({ jsonrpc: "2.0", method: "artifact/selection.changed", params: { ids: ["slide-3"] } });
  page.say({ jsonrpc: "2.0", method: "artifact/selection.changed", params: { ids: ["slide-4"] } });
  const next = port();
  bridge.connect(initialize("pages/next.html"), next);
  assert.deepEqual(selections.at(-1), []);
  const known = selections.length;
  next.say({ jsonrpc: "2.0", method: "artifact/selection.changed", params: { ids: ["slide-5"] } });
  assert.equal(selections.length, known, "Within the interval of the bridge.");
  await new Promise(resolve => setTimeout(resolve, 160));
  assert.deepEqual(selections.slice(known), [["slide-5"]]);
});

test("a page declares controls of its own and says the values the person set in it: bounded, paced, in their order, and answered with what the window keeps", async () => {
  const heard: string[] = [];
  let given: Record<string, string> | null = { accent: "#ff0000" };
  let said: Record<string, string> = {};
  const { bridge, port, initialize, advance } = harness({
    onTweaksRegistered: tweaks => { heard.push(`declared ${tweaks.map(tweak => `${tweak.id}:${tweak.kind}`).join(",")}`); return given; },
    onTweaksChanged: values => { said = { ...values }; heard.push(`said ${Object.keys(values).sort().join(",")}`); return given; },
  });
  const wait = () => new Promise(resolve => setTimeout(resolve, 160));
  const declare = (page: ReturnType<typeof port>, tweaks: unknown) => page.say({ jsonrpc: "2.0", method: "artifact/tweaks.register", params: { tweaks } });
  const say = (page: ReturnType<typeof port>, values: unknown) => page.say({ jsonrpc: "2.0", method: "artifact/tweaks.changed", params: { values } });
  const page = port();
  bridge.connect(initialize(), page);
  assert.deepEqual(heard, [], "A document that starts says nothing of controls.");

  // The controls of the page, all of them: the window is told, and the page is given the values it has then.
  declare(page, [
    { id: "accent", label: "Accent", kind: "color", default: "#2d72d2" }, { id: "gap", label: "Gap", kind: "number", default: 8, min: 0, max: 48, step: 4 },
    { id: "accent", label: "Twice", kind: "text" }, { id: "no label", label: "x" }, { id: "empty", label: "  " }, "not a control",
  ]);
  assert.deepEqual(heard, ["declared accent:color,gap:number"]);
  assert.deepEqual(page.posted.at(-1), { jsonrpc: "2.0", method: "host/tweaks-apply", params: { values: { accent: "#ff0000" } } });

  // A page that declares again and again is heard once per interval, for each thing it did and in its order. A value
  // it says after a declaration is never heard before that declaration, and one it said before is of the controls before.
  heard.length = 0;
  say(page, { gap: 4 });
  for (const id of ["a", "b", "c"]) declare(page, [{ id, label: id }]);
  say(page, { c: "of the last declaration" });
  assert.deepEqual(heard, [], "Nothing more is heard within the interval.");
  await wait();
  assert.deepEqual([heard, said], [["said gap", "declared a:text", "declared b:text", "declared c:text", "said c"], { c: "of the last declaration" }]);
  advance(200);

  // What waits is what the page did, in its order: a page that takes its controls back and declares them again did
  // both, also within one interval, and a value it said before that was said of the controls before.
  heard.length = 0;
  declare(page, [{ id: "first", label: "First" }]);
  say(page, { c: "before" });
  declare(page, []);
  declare(page, []);
  say(page, "values that name nothing are no step");
  declare(page, [{ id: "c", label: "C" }]);
  declare(page, [{ id: "c", label: "C" }, { id: "d", label: "D" }]);
  say(page, { d: "after" });
  assert.deepEqual(heard, ["declared first:text"]);
  await wait();
  assert.deepEqual(heard, ["declared first:text", "said c", "declared ", "declared c:text", "declared c:text,d:text", "said d"]);
  // A page that takes more turns in one interval than wait is heard for what it declares last; one that only says
  // values after too many turns loses the oldest of them, never a declaration its values were said after.
  advance(200);
  heard.length = 0;
  declare(page, [{ id: "z", label: "Z" }]);
  for (let turn = 0; turn < 20; turn++) { declare(page, []); declare(page, [{ id: `t${turn}`, label: "T" }]); }
  say(page, { t19: "last" });
  await wait();
  assert.ok(heard.length <= 10, heard.join(" | "));
  assert.deepEqual(heard.slice(-2), ["declared t19:text", "said t19"]);
  advance(200);
  // What is told in fewer steps still says that a control was not there all along: a page that took its controls
  // back among too many steps is heard to have done so, before what it declares last, so that what the person set
  // for the control before is not given to the one after.
  const both = (id: string) => [{ id: "gap", label: "Gap" }, { id, label: id }];
  heard.length = 0;
  declare(page, [{ id: "gap", label: "Gap" }]);
  for (let turn = 0; turn < 7; turn++) declare(page, both(`a${turn}`));
  declare(page, []);
  declare(page, [{ id: "gap", label: "Gap" }]);
  await wait();
  assert.deepEqual(heard, ["declared gap:text", "declared ", "declared gap:text"]);
  advance(200);
  heard.length = 0;
  say(page, { gap: "1" });
  declare(page, []);
  for (let turn = 0; turn < 7; turn++) declare(page, both(`a${turn}`));
  say(page, { a6: "1" });
  await wait();
  assert.deepEqual(heard, ["said gap", "declared ", "declared gap:text,a6:text", "said a6"]);
  // A control that stayed all along keeps what was set for it: it is declared first, alone; one that changed its
  // kind on the way is not it. Steps that fit are told as they are.
  const step = (...ids: string[]) => ({ declared: ids.map(id => ({ id: id.split(":")[0], label: id, kind: id.split(":")[1] ?? "text", options: [] })), values: {} });
  const told = (steps: ReturnType<typeof compactSteps>) => steps.map(entry => entry.declared ? entry.declared.map(tweak => `${tweak.id}:${tweak.kind}`).join(",") : `said ${Object.keys(entry.values).join(",")}`);
  assert.deepEqual(told(compactSteps([step("gap", "a"), { declared: null, values: { a: "1" } }, step("gap", "b"), step("gap", "b", "c"), { declared: null, values: { c: "2" } }])),
    ["gap:text", "gap:text,b:text,c:text", "said c"]);
  assert.deepEqual(told(compactSteps([step("gap:number"), step("gap")])), ["", "gap:text"]);
  assert.deepEqual(told(compactSteps([step("gap"), step("gap")])), ["gap:text"]);
  advance(200);

  // The values the person set in the page: texts, by ids that can be ones.
  heard.length = 0;
  say(page, { gap: 12, accent: "#00ff00", dark: true, "not an id": "x", long: "x".repeat(501), nested: { a: 1 } });
  assert.deepEqual([heard, said], [["said accent,dark,gap"], { gap: "12", accent: "#00ff00", dark: "true" }]);
  // What is said in between is heard together, the latest of each, and no more ids wait than a page says at once.
  say(page, { gap: 16 });
  for (let batch = 0; batch < 20; batch++) say(page, Object.fromEntries(Array.from({ length: 64 }, (_, index) => [`b${batch}-${index}`, "x"])));
  say(page, { gap: 20, late: "no room" });
  assert.equal(heard.length, 1);
  await wait();
  assert.deepEqual([Object.keys(said).length, said.gap, said.late, said["b0-62"], said["b1-0"]], [64, "20", undefined, "x", undefined]);
  // A window that kept nothing gives nothing back.
  advance(200);
  given = null;
  const posted = page.posted.length;
  say(page, { gap: 24 });
  assert.deepEqual([said, page.posted.length], [{ gap: "24" }, posted]);
  say(page, "not values");
  say(page, { "not an id": 1 });
  // (And it takes no turn: what the page says next is heard at once.)
  advance(200);
  say(page, { gap: 28 });
  assert.deepEqual(said, { gap: "28" }, "What names no control is not even told.");

  // A page hands over a new port whenever it wants: what waited on the port before is not heard, and the page is
  // not heard sooner for it.
  advance(200);
  heard.length = 0;
  say(page, { gap: 28 });
  say(page, { gap: 32 });
  const next = port();
  bridge.connect(initialize("pages/next.html"), next);
  say(next, { gap: 36 });
  assert.deepEqual(heard, ["said gap"], "The new port is within the interval of the bridge.");
  await wait();
  assert.deepEqual([heard, said], [["said gap", "said gap"], { gap: "36" }]);
});

test("a page calls the plugin of its artifact only where its code may run: bounded, a few at a time, and answered to the document that asked", async () => {
  const settle = () => new Promise(resolve => setTimeout(resolve, 0));
  const invoke = (page: ReturnType<ReturnType<typeof harness>["port"]>, id: unknown, handler: unknown, input?: unknown) =>
    page.say({ jsonrpc: "2.0", ...id === undefined ? {} : { id }, method: "artifact/plugin.invoke", params: { handler, input } });
  // An artifact whose code does not run (it has none, or nobody trusted it): the page is told so, whatever it asks.
  const plain = harness();
  const alone = plain.port();
  plain.bridge.connect(plain.initialize(), alone);
  invoke(alone, 1, "rows", { from: 1 });
  assert.deepEqual(alone.posted.at(-1), { jsonrpc: "2.0", id: 1, result: { ok: false, error: "untrusted" } });

  const calls: { handler: string; input: string | null }[] = [];
  const waiting: ((answer: { status: string; output?: string | null }) => void)[] = [];
  const { bridge, port, initialize } = harness({
    invokePlugin: (handler, input) => {
      calls.push({ handler, input });
      if (handler === "gone") return Promise.reject(new Error("the host is gone"));
      return new Promise(resolve => { waiting.push(resolve); });
    },
  });
  const page = port();
  bridge.connect(initialize(), page);
  const answers = () => page.posted.filter(message => message.id !== 0 && "result" in message).map(message => [message.id, message.result]);

  // The handler is named as the plugin names one, and the input is data, as JSON: what is neither is no call.
  invoke(page, 1, "rows", { from: 1, names: ["a"] });
  invoke(page, 2, "Rows");
  invoke(page, 3, "rows", "x".repeat(maximumInvokeLength));
  invoke(page, 4, "rows", 10n);
  invoke(page, undefined, "rows");
  assert.deepEqual(calls, [{ handler: "rows", input: '{"from":1,"names":["a"]}' }]);
  assert.deepEqual(answers(), [[2, { ok: false, error: "invalid" }], [3, { ok: false, error: "invalid" }], [4, { ok: false, error: "invalid" }]]);
  assert.deepEqual([invokeInputOf(undefined), invokeInputOf(null), invokeInputOf(0), invokeInputOf(() => 1)], [null, null, "0", undefined]);
  // What the handler answered is given as the value it is; what the host says went wrong, as a word the page knows.
  waiting.shift()!({ status: "ok", output: '{"rows":[1,2]}' });
  await settle();
  assert.deepEqual(answers().at(-1), [1, { ok: true, result: { rows: [1, 2] } }]);
  for (const [id, answer, told] of [[5, { status: "ok", output: null }, { ok: true, result: null }], [6, { status: "unknown" }, { ok: false, error: "unknown" }],
    [7, { status: "closed" }, { ok: false, error: "failed" }], [8, { status: "ok", output: "{not json" }, { ok: false, error: "failed" }]] as const) {
    invoke(page, id, "rows");
    waiting.shift()!(answer);
    await settle();
    assert.deepEqual(answers().at(-1), [id, told]);
  }

  invoke(page, 9, "gone");
  await settle();
  assert.deepEqual(answers().at(-1), [9, { ok: false, error: "failed" }]);

  // A few at a time: a page that asks for more is told to wait, and has its turn once one ended.
  calls.length = 0;
  for (let id = 10; id < 10 + maximumInvokes + 1; id++) invoke(page, id, "slow");
  assert.equal(calls.length, maximumInvokes);
  assert.deepEqual(answers().at(-1), [10 + maximumInvokes, { ok: false, error: "busy" }]);
  waiting.shift()!({ status: "ok", output: "1" });
  await settle();
  invoke(page, 20, "slow");
  assert.equal(calls.length, maximumInvokes + 1);

  // The document is gone (a link of the page led elsewhere): what was asked for it is answered to nobody, and the
  // document that follows is not given more calls for having a new port.
  const next = port();
  bridge.connect(initialize("two.html"), next);
  invoke(next, 1, "slow");
  assert.deepEqual(next.posted.at(-1), { jsonrpc: "2.0", id: 1, result: { ok: false, error: "busy" } });
  const posted = [page.posted.length, next.posted.length];
  for (const answer of waiting.splice(0)) answer({ status: "ok", output: '"late"' });
  await settle();
  assert.deepEqual([page.posted.length, next.posted.length], posted);
  invoke(next, 2, "slow");
  assert.equal(calls.at(-1)!.handler, "slow");
  assert.equal(waiting.length, 1);
});

test("a page asks to save a file it made only where its artifact may: a name, bounded bytes, one dialog at a time", async () => {
  const settle = () => new Promise(resolve => setTimeout(resolve, 0));
  const save = (page: ReturnType<ReturnType<typeof harness>["port"]>, id: unknown, params: unknown) => page.say({ jsonrpc: "2.0", id, method: "artifact/download", params });
  // An artifact that may not save files: the page is told so, whatever it asks.
  const plain = harness();
  const alone = plain.port();
  plain.bridge.connect(plain.initialize(), alone);
  save(alone, 1, { name: "rows.csv", text: "a,b" });
  assert.deepEqual(alone.posted.at(-1), { jsonrpc: "2.0", id: 1, result: { saved: false, error: "untrusted" } });

  const asked: { name: string; content: string }[] = [];
  const waiting: ((status: string) => void)[] = [];
  const { bridge, port, initialize, advance } = harness({ download: (name, content) => { asked.push({ name, content }); return new Promise(resolve => { waiting.push(resolve); }); } });
  const page = port();
  bridge.connect(initialize(), page);
  const last = () => page.posted.at(-1).result;

  // A text is saved as UTF-8, and bytes as the page gave them; the name is one of a file, and no path.
  save(page, 1, { name: "rows.csv", text: "a,é" });
  assert.deepEqual(asked, [{ name: "rows.csv", content: btoa(String.fromCharCode(...new TextEncoder().encode("a,é"))) }]);
  // One dialog at a time: what the page asks meanwhile is told to wait.
  save(page, 2, { name: "chart.png", base64: "iVBORw==" });
  assert.deepEqual(last(), { saved: false, error: "busy" });
  waiting.shift()!("ok");
  await settle();
  assert.deepEqual(last(), { saved: true });
  save(page, 3, { name: "chart.png", base64: "iVBORw==" });
  assert.deepEqual(asked.at(-1), { name: "chart.png", content: "iVBORw==" });
  waiting.shift()!("cancelled");
  await settle();
  assert.deepEqual(last(), { saved: false, error: "cancelled" });
  // The person closed the dialog: the page does not open it again at once, whatever it asks.
  advance(downloadPause - 1);
  save(page, 30, { name: "chart.png", base64: "iVBORw==" });
  assert.deepEqual([last(), asked.length], [{ saved: false, error: "busy" }, 2]);
  advance(1);
  // What is no name of a file, no bytes, or too large, is no call; what the host says, the page is told in words it knows.
  for (const bad of [{ name: "../rows.csv", text: "x" }, { name: "a/b.csv", text: "x" }, { name: "", text: "x" }, { name: "rows.csv" }, { name: "rows.csv", base64: "not base64!" },
    { name: "rows.csv", base64: "QQ" }, { name: "rows.csv", text: "x".repeat(maximumDownloadBytes + 1) }, { name: "rows.csv", text: "é".repeat(maximumDownloadBytes / 2 + 1) }, { name: 7, text: "x" }]) {
    save(page, 4, bad);
    assert.deepEqual(last(), { saved: false, error: "invalid" }, JSON.stringify(bad).slice(0, 60));
  }

  assert.equal(asked.length, 2);
  for (const [status, told] of [["invalid_name", "invalid"], ["untrusted", "untrusted"], ["closed", "failed"]] as const) {
    save(page, 5, { name: "rows.csv", text: "x" });
    waiting.shift()!(status);
    await settle();
    assert.deepEqual(last(), { saved: false, error: told });
  }

  assert.equal(downloadContentOf({ base64: "" }), "");
  // A document that is gone is told nothing, and the one that follows waits for the dialog that is open.
  save(page, 6, { name: "rows.csv", text: "x" });
  const next = port();
  bridge.connect(initialize("two.html"), next);
  save(next, 1, { name: "rows.csv", text: "x" });
  assert.deepEqual(next.posted.at(-1).result, { saved: false, error: "busy" });
  const posted = next.posted.length;
  waiting.shift()!("ok");
  await settle();
  assert.equal(next.posted.length, posted);
  save(next, 2, { name: "rows.csv", text: "x" });
  assert.equal(waiting.length, 1);
});

test("the controls and the values a page gives are taken for what they can be, and no more", () => {
  assert.ok(isTweakId("accent-2") && isTweakId("a_b") && !isTweakId("-a") && !isTweakId("a b") && !isTweakId("") && !isTweakId(4) && !isTweakId("x".repeat(65)));
  const [gap, mode, note, unknown] = pageTweaksOf([
    { id: "gap", label: " Gap\n of the grid ", kind: "number", default: 8, min: 0, max: Number.POSITIVE_INFINITY, step: -1 },
    { id: "mode", label: "Mode", kind: "select", default: "dense", options: ["dense", "dense", "airy", 4, "", "x".repeat(200)] },
    { id: "note", label: "N".repeat(200), kind: "text", default: "x".repeat(501) },
    { id: "other", label: "Other", kind: "slider-3000", default: true },
    { id: "list", label: "A list without a choice", kind: "select", options: [] },
  ]);
  assert.deepEqual(gap, { id: "gap", label: "Gap of the grid", kind: "number", options: [], fromPage: true, value: "8", min: 0, max: null, step: null });
  // (The empty text is a choice like another; what is no text is none.)
  assert.deepEqual([mode.options.length, mode.options[0], mode.options[1], mode.options[2], mode.options[3].length, mode.value], [4, "dense", "airy", "", 100, "dense"]);
  assert.deepEqual([note.label.length, note.value], [80, null], "A value longer than a tweak holds is none.");
  assert.deepEqual([unknown.kind, unknown.value], ["text", "true"], "A kind the window does not know is a text.");
  assert.equal(pageTweaksOf(Array.from({ length: 100 }, (_, index) => ({ id: `t${index}`, label: "T" }))).length, maximumPageTweaks);
  assert.deepEqual(pageTweaksOf("nothing"), []);
  // The words of a page do not change the direction of the words of the window beside them, and only their start is read.
  assert.equal(pageTweaksOf([{ id: "x", label: "Saved \u202egnihton \u2066and\u2069 more\u200f" }])[0].label, "Saved gnihton and more");
  assert.equal(pageTweaksOf([{ id: "x", label: "L".repeat(100_000) }])[0].label.length, 80);
  // A value is a text, a number or a switch; an id such as `constructor` is one, and names nothing of an object.
  assert.deepEqual(tweakValuesOf({ a: "x", b: 1.5, c: false, d: null, e: [1], f: Number.NaN, constructor: "y" }), { a: "x", b: "1.5", c: "false", constructor: "y" });
  assert.deepEqual(tweakValuesOf(["x"]), {});
});

test("the elements of open threads are marked by what names them as the helper does, and no other", () => {
  const { bridge, port, initialize } = harness();
  const page = port();
  bridge.connect(initialize(), page);
  bridge.markThreads([{ selector: "#title", count: 2 }, { selector: "main > p:nth-of-type(3)", count: 250 }, { selector: "p, script", count: 1 }, { selector: "#x", count: 0 }, { selector: "#y", count: 1.5 }]);
  assert.deepEqual(page.posted.at(-1), { jsonrpc: "2.0", method: "host/threads-mark", params: { marks: [{ selector: "#title", count: 2 }, { selector: "main > p:nth-of-type(3)", count: 99 }] } });
  bridge.markThreads(Array.from({ length: 100 }, (_, index) => ({ selector: `#e${index}`, count: 1 })));
  assert.equal(page.posted.at(-1).params.marks.length, 64);
  // An area is marked where it is, in whole pixels; one that is no rectangle of a page is not.
  bridge.markThreads([{ rect: { x: 40.4, y: 120.6, width: 300, height: 80 }, count: 1 }, { rect: { x: 0, y: 0, width: -1, height: 4 }, count: 1 },
    { rect: { x: Number.NaN, y: 0, width: 1, height: 1 }, count: 1 }, { rect: { x: 1e9, y: 0, width: 1, height: 1 }, count: 1 }, { count: 1 }]);
  assert.deepEqual(page.posted.at(-1).params.marks, [{ rect: { x: 40, y: 121, width: 300, height: 80 }, count: 1 }]);
  bridge.markThreads([]);
  assert.deepEqual(page.posted.at(-1).params.marks, []);

  // An area the person drew while the window asked: no element is named, and the rectangle is the anchor.
  const picks: unknown[] = [];
  const pointed = harness({ onPick: pick => { picks.push(pick); } });
  const shown = pointed.port();
  pointed.bridge.connect(pointed.initialize("pages/two.html"), shown);
  pointed.bridge.pickMode(true);
  shown.say({ jsonrpc: "2.0", method: "artifact/pick.selected", params: { selector: "", tag: "", text: "", rect: { x: 40, y: 120.4, width: 300, height: 80 } } });
  assert.deepEqual(picks, [{ page: "pages/two.html", selector: "", tag: "", text: "", rect: { x: 40, y: 120, width: 300, height: 80 } }]);
  // A rectangle no page has is none.
  pointed.bridge.pickMode(true);
  shown.say({ jsonrpc: "2.0", method: "artifact/pick.selected", params: { selector: "#title", tag: "h1", text: "T", rect: { x: 1e200, y: 0, width: 4, height: 4 } } });
  assert.deepEqual(picks.at(-1), { page: "pages/two.html", selector: "#title", tag: "h1", text: "T", rect: null });
});

test("a pick says where it is seen in its frame, and a picture is taken of that part of the window", () => {
  const picks: unknown[] = [];
  const { bridge, port, initialize } = harness({ onPick: pick => { picks.push(pick); } });
  const page = port();
  bridge.connect(initialize("pages/start.html"), page);
  const pick = (params: unknown) => page.say({ jsonrpc: "2.0", method: "artifact/pick.selected", params });
  // Where it is seen in the frame is told when the helper says it, checked as the rectangle is.
  bridge.pickMode(true);
  pick({ selector: "#total", tag: "td", text: "42", rect: { x: 8, y: 617, width: 320, height: 40 }, seen: { x: 8.2, y: 17, width: 320, height: 40 } });
  assert.deepEqual((picks.at(-1) as { seen?: unknown }).seen, { x: 8, y: 17, width: 320, height: 40 });
  bridge.pickMode(true);
  pick({ selector: "#total", tag: "td", text: "42", rect: { x: 8, y: 617, width: 320, height: 40 }, seen: { x: Number.NaN, y: 17, width: 320, height: 40 } });
  assert.equal("seen" in (picks.at(-1) as object), false);

  // The part of the window a picture is taken of: the rectangle of the frame, scaled as the frame is, with a margin,
  // and never more than the frame and the window show.
  const frameAt = { left: 400, top: 100, width: 800, height: 600, innerWidth: 800, innerHeight: 600 };
  const windowSize = shownPartOf({ width: 1280, height: 860 });
  assert.deepEqual(windowSize, { left: 0, top: 0, right: 1280, bottom: 860 });
  assert.deepEqual(pictureRegionOf({ x: 50, y: 40, width: 200, height: 100 }, frameAt, windowSize), { x: 438, y: 128, width: 224, height: 124 });
  assert.deepEqual(pictureRegionOf({ x: 50, y: 40, width: 200, height: 100 }, { ...frameAt, width: 400, height: 300 }, windowSize), { x: 413, y: 108, width: 124, height: 74 }, "A frame shown at half its size.");
  assert.deepEqual(pictureRegionOf({ x: -20, y: -80, width: 2000, height: 120 }, frameAt, windowSize), { x: 400, y: 100, width: 800, height: 52 }, "What the frame does not show is not in the picture.");
  assert.deepEqual(pictureRegionOf({ x: 300, y: 500, width: 400, height: 400 }, { ...frameAt, left: 900 }, windowSize), { x: 1188, y: 588, width: 92, height: 112 }, "Nor what the window does not show.");
  assert.equal(pictureRegionOf({ x: 50, y: 900, width: 10, height: 10 }, frameAt, windowSize), null, "Nothing of it shows.");
  assert.equal(pictureRegionOf(null, frameAt, windowSize), null);
  // A frame wider than the box it scrolls in lies behind the panel beside that box: the picture ends where the box does.
  const stage = shownPartOf({ width: 1280, height: 860 }, { left: 400, top: 100, width: 500, height: 900 });
  assert.deepEqual(stage, { left: 400, top: 100, right: 900, bottom: 860 });
  assert.deepEqual(pictureRegionOf({ x: 300, y: 40, width: 400, height: 100 }, frameAt, stage), { x: 688, y: 128, width: 212, height: 124 });
  assert.equal(pictureRegionOf({ x: 600, y: 40, width: 100, height: 100 }, frameAt, stage), null, "What is behind the panel is no picture.");
  // The person acts on a page when the window has the keys and they are in its frame.
  const frame = {};
  assert.deepEqual([actsInFrame(frame, { activeElement: frame, hasFocus: () => true }), actsInFrame(frame, { activeElement: {}, hasFocus: () => true }),
    actsInFrame(frame, { activeElement: frame, hasFocus: () => false }), actsInFrame(null, { activeElement: null, hasFocus: () => true })], [true, false, false, false]);
  assert.equal(pictureRegionOf({ x: 0, y: 0, width: 10, height: 10 }, { ...frameAt, innerWidth: 0 }, windowSize), null);
});

test("studio bridge forwards bounded preview patches, agent presence, and stage wheel/key gestures", () => {
  const wheels: unknown[] = [];
  const keys: unknown[] = [];
  const { bridge, port, initialize } = harness({
    onStageWheel: e => { wheels.push(e); },
    onStageKey: e => { keys.push(e); },
  });
  const page = port();
  bridge.connect(initialize("generated/boards/colors.html"), page);

  // Preview patch strips invalid CSS var names and non-whitelisted style properties.
  bridge.previewPatch({
    cssVars: { "--color-accent": "#2563eb", "not-a-var": "red" },
    mode: "dark",
    nodeStyles: { "tok:color.accent": { color: "#fff", background: "url(javascript:alert(1))" } },
  });
  assert.deepEqual(page.posted.at(-1), {
    jsonrpc: "2.0",
    method: "host/preview-patch",
    params: {
      cssVars: { "--color-accent": "#2563eb" },
      mode: "dark",
      nodeStyles: { "tok:color.accent": { color: "#fff" } },
    },
  });

  bridge.agentPresence({ active: true, label: "Editing tokens" });
  assert.deepEqual(page.posted.at(-1), {
    jsonrpc: "2.0",
    method: "host/agent-presence",
    params: { active: true, label: "Editing tokens" },
  });

  page.say({ jsonrpc: "2.0", method: "artifact/stage.wheel", params: { deltaX: 0, deltaY: -120, clientX: 250, clientY: 180, ctrlKey: true, metaKey: false } });
  assert.deepEqual(wheels, [{ deltaX: 0, deltaY: -120, clientX: 250, clientY: 180, ctrlKey: true, metaKey: false }]);

  page.say({ jsonrpc: "2.0", method: "artifact/stage.key", params: { code: "Space", down: true } });
  assert.deepEqual(keys, [{ code: "Space", down: true }]);
});

test("clicking an inline comment pin badge forwards validated thread click details", () => {
  const clicks: ArtifactThreadClick[] = [];
  const { bridge, port, initialize } = harness({ onThreadClick: hit => clicks.push(hit) });
  const page = port();
  bridge.connect(initialize("generated/boards/colors.html"), page);

  page.say({
    jsonrpc: "2.0",
    method: "artifact/thread.clicked",
    params: { selector: "#swatch-accent", rect: null, seen: { x: 40.4, y: 80.6, width: 120, height: 48 } },
  });
  page.say({
    jsonrpc: "2.0",
    method: "artifact/thread.clicked",
    params: { selector: "", rect: { x: 10, y: 20, width: 100, height: 50 }, seen: { x: 10, y: 20, width: 100, height: 50 } },
  });
  // Invalid selector with no rect is ignored.
  page.say({
    jsonrpc: "2.0",
    method: "artifact/thread.clicked",
    params: { selector: "body *, script", rect: null },
  });

  assert.deepEqual(clicks, [
    { page: "generated/boards/colors.html", selector: "#swatch-accent", rect: null, seen: { x: 40, y: 81, width: 120, height: 48 } },
    { page: "generated/boards/colors.html", selector: "", rect: { x: 10, y: 20, width: 100, height: 50 }, seen: { x: 10, y: 20, width: 100, height: 50 } },
  ]);
});
