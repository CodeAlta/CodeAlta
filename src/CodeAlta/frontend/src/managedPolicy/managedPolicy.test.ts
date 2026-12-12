import assert from "node:assert/strict";
import test from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import type { CopilotPolicySnapshot, ManagedPolicyReading, ManagedPolicyResponse } from "#neoastra";
import { ManagedPolicyView } from "./ManagedPolicyPanel";
import { locales, translate } from "../localization";
import { managedPolicyMessages } from "./messages";
import { createManagedPolicyPoller, downloadSize, managedPolicyLines, managedPolicyPollMilliseconds, readingUnderWay, type ManagedPolicyApi, type PollTimers } from "./managedPolicy";

// Timers the test fires by hand, and promises it settles by hand.
function manualTimers() {
  const pending: { callback: () => void; milliseconds: number }[] = [];
  const timers: PollTimers = { set: (callback, milliseconds) => { const entry = { callback, milliseconds }; pending.push(entry); return entry; },
    clear: timer => { const at = pending.indexOf(timer as typeof pending[number]); if (at >= 0) pending.splice(at, 1); } };
  return { timers, pending, fire: () => pending.shift()!.callback() };
}
const flush = () => new Promise<void>(resolve => setTimeout(resolve, 0));
function deferred<T>() {
  let resolve!: (value: T) => void; let reject!: (reason: unknown) => void;
  const promise = new Promise<T>((ok, fail) => { resolve = ok; reject = fail; });
  return { promise, resolve, reject };
}

const policy = (change: Partial<ManagedPolicyResponse> = {}): ManagedPolicyResponse => ({
  status: "ok", managed: true, source: "GitHub Copilot", account: "copilot", bypassPermissionsDisabled: false, assistedPermissionsDisabled: false,
  defaultPermissionMode: null, sandboxRequired: false, sandboxUnavailableBlocks: false, runOutsideSandboxDisallowed: false, freshPolicyMissing: false, supportUrl: null,
  managedKeys: [], readAt: null, copilot: null, ...change,
});
const reading = (change: Partial<ManagedPolicyReading>): ManagedPolicyReading => ({ state: "ready", details: null, message: null, receivedKilobytes: null, totalKilobytes: null, readAt: null, ...change });

test("the policy of the organization says what it enforces, one sentence each, the blocking one first", () => {
  assert.deepEqual(managedPolicyLines(null), []);
  assert.deepEqual(managedPolicyLines(policy({ managed: false, bypassPermissionsDisabled: true })), [], "a policy that narrows nothing says nothing");
  assert.deepEqual(managedPolicyLines(policy({
    bypassPermissionsDisabled: true, assistedPermissionsDisabled: true, defaultPermissionMode: "default", sandboxRequired: true,
    runOutsideSandboxDisallowed: true, freshPolicyMissing: true,
  })), [
    { key: "No session runs until the policy is read again." },
    { key: "Bypass permissions is turned off." },
    { key: "Assisted Permissions and Claude Code Auto are turned off." },
    { key: "New sessions start in {mode}.", mode: "default" },
    { key: "Every session runs in the sandbox." },
    { key: "No command runs outside the sandbox." },
  ]);
});

const snapshot = (changes: Partial<CopilotPolicySnapshot> = {}): CopilotPolicySnapshot => ({
  providerKey: "work", account: "account-1", host: "company.ghe.com", sources: ["server"], state: "ready", hasPolicy: true,
  readAt: "2026-11-18T12:15:00Z", restricts: false, managedKeys: [], entries: [], ...changes,
});
const render = (policy: ManagedPolicyResponse | null, failed = false) => renderToStaticMarkup(createElement(ManagedPolicyView,
  { policy, refreshing: false, refresh: () => {}, failed, providerKey: "work" }));

test("the disclosure shows every value as text and distinguishes enforced settings from information", () => {
  const values = ["false", '""', "[]", "{}", "null", '{"nested":[9007199254740993,"<script>"]}'];
  const details = snapshot({ restricts: true, entries: values.map((json, i) => ({
    key: i ? `future.${i}` : "sandbox.allowBypass", json, enforced: !i, source: i === 1 ? "device" : null,
  })) });
  const html = render(policy({ runOutsideSandboxDisallowed: true, copilot: reading({ details }) }));
  assert.match(html, /company.ghe.com.*Organization.*account-1.*Last read:.*Read successfully/);
  assert.match(html, /No command runs outside the sandbox.*<details class="managed-policy-details"><summary>Full policy details<\/summary>/);
  assert.match(html, /sandbox.allowBypass.*>Enforced<.*<pre>false<\/pre>/);
  assert.match(html, /future.1.*This computer.*Not enforced by CodeAlta.*>Informational</);
  assert.deepEqual([...html.matchAll(/<pre>(.*?)<\/pre>/g)].map(match => match[1]),
    ["false", "&quot;&quot;", "[]", "{}", "null", "{&quot;nested&quot;:[9007199254740993,&quot;&lt;script&gt;&quot;]}"]);
  assert.doesNotMatch(html, /No organization policy|unavailable|No CodeAlta-enforced/);
});

test("no policy, informational, incomplete, failed and offline readings have distinct displays", () => {
  const show = (details: CopilotPolicySnapshot | null) => render(policy({ managed: false, copilot: reading({ details }) }));
  const none = show(snapshot({ hasPolicy: false }));
  assert.match(none, /No organization policy exists/);
  assert.doesNotMatch(none, /<details|unavailable|No CodeAlta-enforced/);
  const empty = show(snapshot());
  assert.match(empty, /No CodeAlta-enforced restrictions apply.*Full policy details.*<pre>{}<\/pre>/);
  const startup = show(snapshot({ restricts: true, entries: [{ key: "forceRemoteSettingsRefresh", json: "true", source: null, enforced: true }] }));
  assert.match(startup, /A fresh policy is required at startup/);
  const partial = show(snapshot({ state: "unavailable", managedKeys: ["model", "unknown"], entries: [
    { key: "model", json: '"some model"', source: "values", enforced: false },
  ] }));
  assert.match(partial, /Policy details unavailable.*Managed keys: model, unknown.*Available policy settings.*some model/);
  assert.doesNotMatch(partial, /Full policy details|No organization policy|No CodeAlta-enforced/);
  assert.match(show(null), /Policy details unavailable.*No settings were returned/);
  const offline = render(policy({ sandboxRequired: true, copilot: reading({ state: "failed", message: "offline" }) }));
  assert.match(offline, /could not be read.*offline.*Try again.*Policy details unavailable.*Only the restrictions in effect.*Every session runs in the sandbox/);
  assert.match(render(null, true), /could not be read.*Try again/);
});

test("refresh updates the selected provider's restrictions and values together, even with an older poll in flight", async () => {
  const { timers, fire } = manualTimers();
  const late = deferred<ManagedPolicyResponse>();
  const before = policy({ managed: false, copilot: reading({ details: snapshot({ hasPolicy: false }) }) });
  const after = policy({ sandboxRequired: true, sandboxUnavailableBlocks: true, copilot: reading({ details: snapshot({
    restricts: true, entries: [{ key: "sandbox.enabled", json: "true", enforced: true, source: null }],
  }) }) });
  const requests: (string | null)[] = [];
  const api: ManagedPolicyApi = {
    read: async request => { requests.push(request.providerKey); return requests.length === 1 ? before : late.promise; },
    refresh: async request => { requests.push(request.providerKey); return after; },
  };
  let html = "";
  const poller = createManagedPolicyPoller("epoch", api, value => { html = render(value); }, timers, "work");
  await flush();
  assert.match(html, /No organization policy exists/);
  fire();
  poller.refresh();
  await flush();
  late.resolve(before);
  await flush();
  assert.deepEqual(requests, ["work", "work", "work"]);
  assert.match(html, /Every session runs in the sandbox.*Commands are blocked.*Full policy details.*sandbox.enabled.*<pre>true<\/pre>/);
  poller.stop();
});

test("the reading of the Copilot accounts shows the download of its runtime in megabytes", () => {
  assert.equal(readingUnderWay(null), false);
  assert.equal(readingUnderWay(reading({ state: "installing" })), true);
  assert.equal(readingUnderWay(reading({ state: "reading" })), true);
  assert.equal(readingUnderWay(reading({ state: "failed" })), false);
  assert.deepEqual(downloadSize(reading({ state: "installing", receivedKilobytes: 51_200, totalKilobytes: 94_360 })), { received: "50", total: "92" });
  assert.deepEqual(downloadSize(reading({ state: "installing", receivedKilobytes: 200_000, totalKilobytes: 94_360 })), { received: "92", total: "92" }, "never more than the whole");
  assert.equal(downloadSize(reading({ state: "installing", receivedKilobytes: 10 })), null, "no size, no figure");
  assert.equal(downloadSize(reading({ state: "reading", receivedKilobytes: 10, totalKilobytes: 20 })), null);
});

test("the policy is read again after a failed read, soon while a reading is under way", async () => {
  const { timers, pending, fire } = manualTimers();
  const answers: (() => Promise<ManagedPolicyResponse>)[] = [
    () => Promise.reject(new Error("the host is busy")),
    async () => policy({ copilot: reading({ state: "installing" }) }),
    async () => policy({ bypassPermissionsDisabled: true }),
  ];
  const api: ManagedPolicyApi = { read: () => answers.shift()!(), refresh: () => Promise.reject(new Error("not asked")) };
  const seen: (ManagedPolicyResponse | null)[] = [];
  const poller = createManagedPolicyPoller("epoch", api, value => seen.push(value), timers);
  await flush();
  assert.deepEqual(pending.map(entry => entry.milliseconds), [managedPolicyPollMilliseconds.idle], "a failed read schedules the next one");
  fire(); await flush();
  assert.deepEqual(pending.map(entry => entry.milliseconds), [managedPolicyPollMilliseconds.underWay], "soon while the runtime is downloaded");
  fire(); await flush();
  assert.equal(seen.at(-1)?.bypassPermissionsDisabled, true);
  poller.stop();
  assert.equal(pending.length, 0, "a stopped poller schedules nothing");
});

test("a refresh of the host of an earlier epoch never gives its answer to the page", async () => {
  const { timers } = manualTimers();
  const refreshed = deferred<ManagedPolicyResponse>();
  const api: ManagedPolicyApi = { read: async () => policy(), refresh: () => refreshed.promise };
  const seen: (ManagedPolicyResponse | null)[] = [];
  const old = createManagedPolicyPoller("old-epoch", api, value => seen.push(value), timers);
  await flush();
  old.refresh();
  old.stop();
  refreshed.resolve(policy({ bypassPermissionsDisabled: true, account: "old host" }));
  await flush();
  assert.ok(seen.every(value => value?.account !== "old host"), "the answer of the earlier host is dropped");
});

test("every sentence of the policy is translated, and keeps its parameters", () => {
  for (const key of Object.keys(managedPolicyMessages) as (keyof typeof managedPolicyMessages)[]) {
    const parameters = [...key.matchAll(/\{(\w+)\}/g)].map(match => match[1]);
    for (const locale of locales) {
      const text = translate(locale, key, Object.fromEntries(parameters.map(name => [name, `<${name}>`])));
      assert.ok(text.length > 0, `${key} in ${locale}`);
      for (const name of parameters) assert.ok(text.includes(`<${name}>`), `${key} in ${locale} keeps {${name}}`);
    }
  }
});
