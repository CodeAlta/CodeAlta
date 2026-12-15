import assert from "node:assert/strict";
import test from "node:test";
import { composerBrowserStatus, composerStatusItems, sameComposerBrowser, sameComposerStatus } from "./pluginStatus";

const mcp = { pluginId: "mcp", name: "mcp-status", label: "MCP", text: "2/3 · 1 unavailable · tools not loaded", tone: "warning", settingsPage: "mcp", builtIn: true };

test("composer status accepts the items of the asked project", () => {
  assert.deepEqual(composerStatusItems({ status: "ok", projectId: "p1", items: [mcp] }, "p1"), [
    { key: "mcp/mcp-status", pluginId: "mcp", label: "MCP", text: "2/3 · 1 unavailable · tools not loaded", tone: "warning", settingsPage: "mcp", commandId: null, builtIn: true, alternatives: [] }]);
  assert.deepEqual(composerStatusItems({ status: "ok", projectId: null, items: [] }, null), []);
  assert.deepEqual(composerStatusItems({ status: "ok", items: [] }, null), []);
  // An item can name a plugin command that it runs when clicked.
  assert.equal(composerStatusItems({ status: "ok", projectId: null, items: [{ ...mcp, commandId: "source:Sample/command:hello" }] }, null)?.[0].commandId, "source:Sample/command:hello");
  assert.equal(composerStatusItems({ status: "ok", projectId: null, items: [{ ...mcp, commandId: "x".repeat(513) }] }, null)?.[0].commandId, null);
  // Only an item that says so is of a plugin of the application, whose texts the window translates.
  assert.equal(composerStatusItems({ status: "ok", projectId: null, items: [{ ...mcp, builtIn: "yes" }] }, null)?.[0].builtIn, false);
});

test("composer status refuses another project's answer, refusals and malformed answers", () => {
  assert.equal(composerStatusItems({ status: "ok", projectId: "p2", items: [mcp] }, "p1"), null);
  assert.equal(composerStatusItems({ status: "stale_epoch", projectId: "p1", items: [] }, "p1"), null);
  assert.equal(composerStatusItems({ status: "ok", projectId: "p1" }, "p1"), null);
  assert.equal(composerStatusItems(null, "p1"), null);
});

test("composer status leaves out malformed and repeated items and defaults an unknown tone", () => {
  const items = composerStatusItems({ status: "ok", projectId: null, items: [
    mcp, mcp, null, { ...mcp, name: "other", tone: "loud", settingsPage: "../x" }, { ...mcp, name: "bad", text: "two\nlines" },
    { ...mcp, name: "empty", label: "", text: "" }, { ...mcp, pluginId: "has space" }] }, null);
  assert.deepEqual(items?.map(item => [item.key, item.tone, item.settingsPage]), [["mcp/mcp-status", "warning", "mcp"], ["mcp/other", "info", null]]);
});

test("composer status compares what is shown", () => {
  const [item] = composerStatusItems({ status: "ok", projectId: null, items: [mcp] }, null)!;
  assert.equal(sameComposerStatus([item], [{ ...item }]), true);
  assert.equal(sameComposerStatus([item], [{ ...item, text: "3/3 · tools not loaded" }]), false);
  assert.equal(sameComposerStatus([item], [{ ...item, builtIn: false }]), false);
  assert.equal(sameComposerStatus([item], []), false);
});

test("composer status keeps the other ways to run an item, and leaves out the malformed ones", () => {
  const browser = { pluginId: "plugins", name: "status-0", label: "Browser", text: "Open", tone: "muted", settingsPage: null, commandId: "browser/open",
    alternatives: [{ label: "Firefox", commandId: "browser/open", argument: "firefox" }, { label: "CodeAlta (built-in)", commandId: "browser/open", argument: "codealta" },
      { label: "", commandId: "browser/open", argument: "x" }, { label: "No command", commandId: "" }, "nonsense", { label: "Bad\u0001", commandId: "c" }] };
  const [item] = composerStatusItems({ status: "ok", projectId: null, items: [browser] }, null)!;
  assert.deepEqual(item.alternatives, [{ label: "Firefox", commandId: "browser/open", argument: "firefox" }, { label: "CodeAlta (built-in)", commandId: "browser/open", argument: "codealta" }]);
  const [same] = composerStatusItems({ status: "ok", projectId: null, items: [browser] }, null)!;
  assert.equal(sameComposerStatus([item], [same]), true);
  const [fewer] = composerStatusItems({ status: "ok", projectId: null, items: [{ ...browser, alternatives: browser.alternatives.slice(1) }] }, null)!;
  assert.equal(sameComposerStatus([item], [fewer]), false, "Another menu is another item.");
});

test("the browser catalog is not truncated to a plugin item's twelve alternatives", () => {
  const browsers = Array.from({ length: 14 }, (_, index) => ({ id: `browser-${index}`, name: `Browser ${index}` }));
  const browser = { commandId: "browser/open", activeBrowserId: "browser-13", browsers };
  const status = composerBrowserStatus({ status: "ok", projectId: null, items: [], browser }, null);
  assert.equal(status?.browsers.at(-1)?.id, browser.activeBrowserId);
});

test("composer browser status validates browser options and active state", () => {
  const raw = {
    commandId: "builtin:browser/command:browser-open",
    activeBrowserId: "chrome",
    activeBrowserName: "Chrome",
    defaultBrowserId: "codealta",
    defaultBrowserName: "CodeAlta (built-in)",
    profile: "isolated",
    isOpen: true,
    pageCount: 2,
    tone: "info",
    sandboxed: false,
    browsers: [
      { id: "codealta", name: "CodeAlta (built-in)", builtIn: true },
      { id: "chrome", name: "Google Chrome", builtIn: false },
      { id: "CHROME", name: "Duplicate", builtIn: false },
      { id: "", name: "Invalid", builtIn: false },
      { id: "bad", name: "Bad\u0001", builtIn: false },
    ],
  };
  const parsed = composerBrowserStatus({ status: "ok", projectId: "p1", items: [], browser: raw }, "p1");
  assert.deepEqual(parsed, {
    commandId: "builtin:browser/command:browser-open",
    activeBrowserId: "chrome",
    activeBrowserName: "Chrome",
    defaultBrowserId: "codealta",
    defaultBrowserName: "CodeAlta (built-in)",
    profile: "isolated",
    isOpen: true,
    pageCount: 2,
    tone: "info",
    sandboxed: false,
    browsers: [
      { id: "codealta", name: "CodeAlta (built-in)", builtIn: true },
      { id: "chrome", name: "Google Chrome", builtIn: false },
    ],
  });
  assert.equal(composerBrowserStatus({ status: "ok", projectId: "p2", items: [], browser: raw }, "p1"), null);
  assert.equal(composerBrowserStatus({ status: "ok", projectId: "p1", items: [], browser: null }, "p1"), null);
  assert.equal(composerBrowserStatus({ status: "ok", projectId: "p1", items: [], browser: { ...raw, commandId: "" } }, "p1"), null);

  // When idle (no activeBrowserId), active-only fields are cleared cleanly.
  const idle = composerBrowserStatus({ status: "ok", projectId: "p1", items: [], browser: { ...raw, activeBrowserId: null, isOpen: true, pageCount: 3, tone: "warning" } }, "p1");
  assert.equal(idle?.activeBrowserId, null);
  assert.equal(idle?.isOpen, false);
  assert.equal(idle?.pageCount, 0);
  assert.equal(idle?.tone, null);

  // Equality checks every visible field.
  assert.equal(sameComposerBrowser(parsed, { ...parsed!, browsers: [...parsed!.browsers] }), true);
  assert.equal(sameComposerBrowser(parsed, { ...parsed!, pageCount: 3 }), false);
  assert.equal(sameComposerBrowser(parsed, { ...parsed!, tone: "warning" }), false);
  assert.equal(sameComposerBrowser(parsed, { ...parsed!, browsers: parsed!.browsers.slice(0, 1) }), false);
  assert.equal(sameComposerBrowser(parsed, null), false);
  assert.equal(sameComposerBrowser(null, null), true);
});
