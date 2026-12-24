import assert from "node:assert/strict";
import test from "node:test";
import type { AltaRpc } from "../../pluginScript/alta";
import { changedEvent, createMobileApi, type MobileWatchEvent } from "./api";
import { mobileView, qrPath, quietZone, readStatus, type MobileStatus } from "./status";

const serving = (overrides: Partial<MobileStatus> = {}, provider: Partial<MobileStatus["provider"]> = {}): MobileStatus => ({
  server: "listening", port: 51234, serverDetail: null,
  provider: { id: "tailscale", state: "serving", url: "https://pc.tail1.ts.net:8443", detail: "Published on the tailnet.", fixUrl: null, working: false, name: "Tailscale", actions: [], ...provider },
  connectUrl: "https://pc.tail1.ts.net:8443/#k=secret", address: "https://pc.tail1.ts.net:8443", qr: ["101", "010", "111"], ...overrides,
});

test("the QR rows become one path of dark runs inside the quiet zone", () => {
  const { size, path } = qrPath(["110", "011", "101"]);
  assert.equal(size, 3 + 2 * quietZone);
  assert.equal(path, "M4 4h2v1h-2zM5 5h2v1h-2zM4 6h1v1h-1zM6 6h1v1h-1z");
  assert.equal(qrPath(["000", "000", "000"]).path, "");
});

test("a status is read as the plugin sends it, and what is not one is refused", () => {
  assert.deepEqual(readStatus(JSON.parse(JSON.stringify(serving()))), serving());
  assert.equal(readStatus({ server: "dancing", provider: { id: "tailscale", state: "serving" } }), null);
  assert.equal(readStatus({ ...serving(), provider: { state: "serving" } }), null, "a provider without its id");
  assert.equal(readStatus(null), null);
  assert.equal(readStatus({ ...serving(), qr: ["10", "1"] })?.qr, null, "a code that is not square is left out");
  assert.equal(readStatus({ ...serving(), qr: ["1x", "01"] })?.qr, null);
});

test("a desktop's other machines are hidden unless explicitly lent to its phones", () => {
  assert.equal(readStatus(serving({ hasOtherMachines: true }))?.showOtherMachines, false);
  assert.equal(readStatus(serving({ hasOtherMachines: true, showOtherMachines: true }))?.showOtherMachines, true);
  assert.equal(readStatus(serving({ hasOtherMachines: false }))?.hasOtherMachines, false);
});

test("through Dev Tunnels: the code of the tunnel, no word of Tailscale, the sign-in offered, and each state said", () => {
  const tunnel = (overrides: Partial<MobileStatus> = {}, provider: Partial<MobileStatus["provider"]> = {}) => serving({
    connectUrl: "https://abc-2584.euw.devtunnels.ms/?k=secret", address: "https://abc-2584.euw.devtunnels.ms", ...overrides },
    { id: "devtunnel", state: "serving", url: "https://abc-2584.euw.devtunnels.ms", detail: "Dev Tunnels serves it.", ...provider });
  const read = readStatus(JSON.parse(JSON.stringify(tunnel())));
  assert.deepEqual([read?.provider.id, read?.provider.state, read?.provider.url], ["devtunnel", "serving", "https://abc-2584.euw.devtunnels.ms"]);
  const served = mobileView(tunnel());
  assert.deepEqual([served.code?.address, served.problems], ["https://abc-2584.euw.devtunnels.ms", []]);
  assert.equal(mobileView(tunnel({ address: null })).code?.address, "https://abc-2584.euw.devtunnels.ms/", "the token of the link, in its query or its fragment, is never shown");
  assert.equal(mobileView(serving({ address: null })).code?.address, "https://pc.tail1.ts.net:8443/");
  assert.equal(served.instruction, "Scan it with the camera of the phone. The first time, the phone signs in with the same GitHub account.");

  const out = { connectUrl: null, address: null, qr: null };
  const signIn = mobileView(tunnel(out, { state: "not-signed-in", url: null, detail: "Sign in." })).problems;
  assert.deepEqual(signIn.map(problem => [problem.key, problem.title, problem.detail, problem.actions.map(action => action.action), problem.retry]),
    [["provider", "Sign in to Dev Tunnels.", null, ["signin-github"], false]], "the title says it, the buttons of the provider follow");
  const missing = mobileView(tunnel(out, { state: "not-installed", url: null, detail: "Install it.", fixUrl: "https://learn.microsoft.com/dev-tunnels" })).problems[0];
  assert.deepEqual([missing.intent, missing.fix, missing.retry], ["danger", { label: "Install Dev Tunnels", url: "https://learn.microsoft.com/dev-tunnels" }, true]);
  assert.deepEqual(mobileView(tunnel(out, { state: "failed", url: null, detail: "devtunnel host did not start: boom" })).problems.map(problem => [problem.title, problem.detail]),
    [["The Dev Tunnel did not open.", "devtunnel host did not start: boom"]]);
  assert.equal(mobileView(tunnel(out, { state: "signing-in", working: true, url: null })).waiting, "Waiting for the sign-in in the browser…");
  assert.equal(mobileView(tunnel(out, { state: "pending", working: true, url: null })).waiting, "Dev Tunnels is opening the tunnel.");
  assert.equal(mobileView(serving()).instruction, "Scan it with the camera of the phone. The phone must be signed in to the same tailnet.");
});

test("a provider or a state the tab has no words for: the plugin's line under a general title, and its code when it serves", () => {
  const other = mobileView(serving({ connectUrl: null, address: null, qr: null }, { id: "pigeons", state: "lost", url: null, detail: "The pigeon got lost." }));
  assert.deepEqual(other.problems.map(problem => [problem.key, problem.title, problem.detail, problem.retry]),
    [["provider", "The phone page could not be published.", "The pigeon got lost.", true]]);
  assert.deepEqual(mobileView(serving({}, { id: "pigeons" })).problems, []);
  assert.equal(mobileView(serving({}, { id: "pigeons" })).instruction, "Scan it with the camera of the phone.");
  assert.equal(mobileView(serving({ connectUrl: null, address: null, qr: null }, { id: "pigeons", state: "pending", working: true })).waiting, "The phone page is starting.");
});

test("an own address that is not ready says why, with no code, and Try again once something of the owner can be fixed", () => {
  const own = (state: string) => mobileView(serving({ connectUrl: null, address: null, qr: null }, { id: "own-address", name: "My own HTTPS address", state, url: null, detail: "line of the plugin" }));
  const said = (state: string) => own(state).problems.map(problem => [problem.title, problem.detail, problem.retry]);
  assert.deepEqual(said("no-address"), [["An HTTPS address is needed.", "line of the plugin", false]]);
  assert.deepEqual(said("not-reached"), [["The address does not reach the phone page.", "line of the plugin", true]]);
  assert.deepEqual(said("failed"), [["The phone page could not be published.", "line of the plugin", true]]);
  assert.deepEqual([own("no-address").code, own("not-reached").code], [null, null]);
  assert.equal(mobileView(serving({}, { id: "own-address" })).instruction, "Scan it with the camera of the phone.");
});

test("served: the code, the address and nothing wrong", () => {
  const view = mobileView(serving());
  assert.equal(view.code?.address, "https://pc.tail1.ts.net:8443");
  assert.equal(view.code?.size, 3 + 2 * quietZone);
  assert.deepEqual(view.problems, []);
  assert.equal(view.waiting, null);
});

test("starting: a line that says so, and no problem", () => {
  assert.equal(mobileView(serving({ server: "starting", connectUrl: null, address: null, qr: null }, { state: "pending", working: true })).waiting, "The phone page is starting.");
  const pending = mobileView(serving({ connectUrl: null, address: null, qr: null }, { state: "pending", working: true }));
  assert.equal(pending.waiting, "Tailscale is starting to publish the page.");
  assert.deepEqual(pending.problems, []);
});

test("a port in use says which, and why when the plugin knows it", () => {
  const [problem] = mobileView(serving({ server: "port-in-use", serverDetail: null, connectUrl: null, qr: null }, { state: "stopped" })).problems;
  assert.deepEqual([problem.key, problem.intent, problem.title, problem.parameters, problem.hint, problem.fix, problem.retry],
    ["server", "danger", "The port {port} is in use by another program.", { port: 51234 }, "Another CodeAlta with the Mobile plugin on may be using it.", null, false]);
  const failed = mobileView(serving({ server: "failed", serverDetail: "Access denied." }));
  assert.deepEqual([failed.problems[0].title, failed.problems[0].detail], ["The server of the phone page did not start.", "Access denied."]);
  assert.equal(failed.waiting, null);
});

test("each Tailscale state that keeps a phone out says what fixes it, and Try again only where the state can change", () => {
  const problem = (state: string, fixUrl: string | null = null) =>
    mobileView(serving({ connectUrl: null, address: null, qr: null }, { state, fixUrl, detail: "line of the plugin" })).problems[0];
  const notInstalled = problem("not-installed", "https://tailscale.com/download");
  assert.deepEqual([notInstalled.intent, notInstalled.fix, notInstalled.retry], ["danger", { label: "Download Tailscale", url: "https://tailscale.com/download" }, true]);
  const serve = problem("serve-disabled", "https://login.tailscale.com/admin/settings/features");
  assert.deepEqual([serve.title, serve.fix?.label, serve.retry], ["Tailscale Serve is not enabled for this tailnet.", "Enable it in the admin console", true]);
  assert.deepEqual([problem("not-running").retry, problem("not-running").fix], [true, null]);
  assert.equal(problem("port-taken").retry, true);
  assert.equal(problem("failed").retry, true);
  assert.equal(problem("failed", "https://example.com/help").fix?.label, "Open the page that fixes it");
  assert.equal(problem("stopped").retry, false);
  assert.equal(problem("failed").detail, "line of the plugin");
  assert.equal(mobileView(serving({}, { state: "serving" })).problems.length, 0);
});

// A plugin the test plays: the calls answer from `answers`, the event reaches the listeners that subscribed.
function plugin() {
  const handlers = new Set<(value: unknown) => void>();
  const generation = { value: 0, listeners: new Set<(value: number) => void>() };
  const calls: string[] = [];
  let answers: Array<unknown> = [];
  const rpc: AltaRpc = {
    invoke: async name => { calls.push(name); const next = answers.shift(); if (next instanceof Error) throw next; return next; },
    stream: async () => { throw new Error("not used"); },
    subscribe: async (name, handler) => { calls.push(`subscribe ${name}`); handlers.add(handler); return () => { handlers.delete(handler); }; },
    generation: { get value() { return generation.value; }, subscribe: listener => { generation.listeners.add(listener); return () => { generation.listeners.delete(listener); }; } },
  };
  return {
    rpc, calls, handlers,
    answer(...values: unknown[]) { answers = values; },
    publish(value: unknown) { for (const handler of handlers) handler(value); },
    reconnect() { generation.value++; for (const listener of generation.listeners) listener(generation.value); },
  };
}
const settle = () => new Promise(resolve => setTimeout(resolve, 0));

test("the tab listens before it reads the status, follows the changes, and listens again after a reconnection", async () => {
  const fake = plugin();
  const events: MobileWatchEvent[] = [];
  fake.answer(serving({ server: "starting" }));
  const stop = createMobileApi(fake.rpc).watch(event => events.push(event));
  await settle();
  assert.deepEqual(fake.calls, [`subscribe ${changedEvent}`, "mobile.status"]);
  assert.deepEqual(events.map(e => e.kind === "status" && e.status.server), ["starting"]);
  fake.publish(serving());
  fake.publish({ nonsense: true });
  assert.deepEqual(events.map(e => e.kind === "status" && e.status.server), ["starting", "listening"]);
  fake.answer(serving());
  fake.reconnect();
  await settle();
  assert.deepEqual(fake.calls.slice(2), [`subscribe ${changedEvent}`, "mobile.status"]);
  assert.equal(fake.handlers.size, 1, "the listening of the old connection is stopped");
  stop();
  assert.equal(fake.handlers.size, 0);
});

test("a plugin that does not answer is told, and asked again when it may answer later", async () => {
  const fake = plugin();
  const events: MobileWatchEvent[] = [];
  fake.answer(Object.assign(new Error("connection closed"), { retryable: true }), serving());
  const stop = createMobileApi(fake.rpc, { retryMilliseconds: 1 }).watch(event => events.push(event));
  await new Promise(resolve => setTimeout(resolve, 30));
  assert.deepEqual(events.map(e => e.kind), ["failed", "status"]);
  assert.deepEqual(events[0], { kind: "failed", message: "connection closed" });
  stop();
});

test("Try again asks the provider again and gives the new status, and an action of the provider goes with its name", async () => {
  const fake = plugin();
  fake.answer(serving({}, { state: "serving" }));
  const status = await createMobileApi(fake.rpc).retry();
  assert.deepEqual(fake.calls, ["mobile.retry"]);
  assert.equal(status.provider.state, "serving");
  fake.answer(serving({}, { id: "devtunnel", state: "signing-in", working: true }));
  const acted = await createMobileApi(fake.rpc).act("signin-github");
  assert.deepEqual(fake.calls, ["mobile.retry", "mobile.act"], "an action of the provider goes through mobile.act");
  assert.equal(acted.provider.state, "signing-in");
  fake.answer({ wrong: true });
  await assert.rejects(createMobileApi(fake.rpc).status(), /cannot read/);
});
test("a network a plugin brings, which the tab has no words for, shows its own line and the buttons of its state in its own words", () => {
  const view = mobileView(serving({ connectUrl: null, address: null, qr: null }, {
    id: "acme-vpn", name: "Acme VPN", state: "not-signed-in", url: null, detail: "Sign in to Acme first.",
    actions: [{ action: "acme-login", label: "Sign in to Acme" }],
  }));
  assert.equal(view.problems.length, 1);
  const problem = view.problems[0]!;
  assert.equal(problem.detail, "Sign in to Acme first.");
  assert.deepEqual(problem.actions, [{ action: "acme-login", text: "Sign in to Acme", primary: true }]);
  assert.equal(readStatus({ ...serving(), provider: { ...serving().provider, actions: [{ action: "x", label: "y".repeat(81) }, { action: "ok", label: "Fine" }] } })?.provider.actions.length, 1,
    "a label too long is left out");
});

test("what a node says of its phones is read, and a desktop's status carries none of it", () => {
  const node = readStatus({ ...serving({ connectUrl: null, address: null, qr: null }), served: "https://pc.tail1.ts.net:8443", phones: 2, pairsOnce: true, pairingSeconds: 0 });
  assert.equal(node?.pairsOnce, true);
  assert.equal(node?.served, "https://pc.tail1.ts.net:8443");
  assert.equal(node?.phones, 2);
  assert.equal(node?.pairingSeconds, null, "a code that ended says no time");
  assert.equal(readStatus({ ...serving(), pairsOnce: true, pairingSeconds: 290.7 })?.pairingSeconds, 290);
  // A standing code has no life: nothing of a node is read from a status that does not say it is one.
  assert.deepEqual(readStatus(JSON.parse(JSON.stringify({ ...serving(), phones: 3, served: "https://x" }))), serving());
});

test("a host without a window gives a code when it is asked for: pair answers with the status", async () => {
  const calls: string[] = [];
  const rpc: AltaRpc = {
    invoke: async name => { calls.push(name); return serving(); },
    stream: async () => { throw new Error("not used"); },
    subscribe: async () => () => { },
    generation: { value: 0, subscribe: () => () => { } },
  };
  assert.deepEqual(await createMobileApi(rpc).pair(), serving());
  assert.deepEqual(calls, ["mobile.pair"]);
});
