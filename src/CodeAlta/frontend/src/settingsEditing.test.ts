import assert from "node:assert/strict";
import test from "node:test";
import type { McpServerEntry } from "#neoastra";
import { mcpServerEdit, mcpServerEnabledFailure, mcpServerForm, mcpServerFormDirty, mcpServerId, mcpServerReadOnly, mcpServerTestBlocked, mcpServerTestFailure, mcpServerToolFailure, scopedKey, settingsFailure, validateMcpServerForm, mcpServerSwitchOfAnother } from "./settingsEditing";

const entry: McpServerEntry = { key: "files", scope: "Project", transport: "Stdio", enabled: true, command: "npx", arguments: ["-y", "server", "[redacted]"],
  argumentsRedacted: true, workingDirectory: null, url: null, urlRedacted: false, disabledTools: [], overridesGlobal: false, shadowed: false,
  environment: [{ name: "TOKEN", hasValue: true }, { name: "EMPTY", hasValue: false }], headers: [], authorized: false, authorizationExpiresAt: null,
  inheritedFrom: null, disabledByRepository: null, origin: "CodeAlta", source: ".alta/mcp.json", tools: [], toolsListedAt: null, toolsOmitted: 0 };

test("a failed settings call explains itself, success is silent", () => {
  assert.equal(settingsFailure("ok"), null);
  assert.equal(settingsFailure("stale_epoch")!.intent, "warning");
  assert.deepEqual(settingsFailure("invalid", "bad key"), { key: "The values were not accepted.", intent: "danger", detail: "bad key" });
  assert.equal(settingsFailure("archived_project")!.key, settingsFailure("unknown_project")!.key);
  assert.equal(settingsFailure("something_new")!.key, "The operation did not complete.");
});

test("an existing server maps to a form without revealing stored values, and back to an edit that keeps them", () => {
  const form = mcpServerForm(entry);
  assert.equal(form.scope, "Project");
  assert.equal(form.arguments, "-y\nserver\n[redacted]");
  assert.deepEqual(form.environment, [{ name: "TOKEN", value: "", stored: true }, { name: "EMPTY", value: "", stored: false }]);
  assert.equal(mcpServerFormDirty(form, mcpServerForm(entry)), false);
  const edit = mcpServerEdit({ ...form, command: " npx ", arguments: "-y\n\n server \n[redacted]\n" });
  assert.equal(edit.command, "npx");
  assert.deepEqual(edit.arguments, ["-y", "server", "[redacted]"]);
  assert.deepEqual(edit.environment, [{ name: "TOKEN", value: null }, { name: "EMPTY", value: "" }]);
  assert.equal(edit.url, null);
  assert.equal(edit.headers, null);
  assert.equal(mcpServerFormDirty({ ...form, enabled: false }, form), true);
});

test("an HTTP server sends its URL and headers only", () => {
  const edit = mcpServerEdit({ ...mcpServerForm(null), key: "remote", transport: "Http", url: " https://example.test/mcp ", command: "ignored",
    headers: [{ name: " Authorization ", value: "Bearer x", stored: false }], environment: [{ name: "X", value: "1", stored: false }] });
  assert.deepEqual(edit, { key: "remote", transport: "Http", enabled: true, command: null, arguments: null, workingDirectory: null,
    url: "https://example.test/mcp", environment: null, headers: [{ name: "Authorization", value: "Bearer x" }] });
});

test("validation names the first problem and allows keeping an item's own name", () => {
  const blank = mcpServerForm(null);
  assert.match(validateMcpServerForm(blank, [], null)!, /1 to 128/);
  assert.match(validateMcpServerForm({ ...blank, key: "bad name" }, [], null)!, /1 to 128/);
  assert.match(validateMcpServerForm({ ...blank, key: "a" }, [], null)!, /command/);
  assert.match(validateMcpServerForm({ ...blank, key: "a", transport: "Http", url: "ftp://x" }, [], null)!, /URL/);
  assert.equal(validateMcpServerForm({ ...blank, key: "a", transport: "Http", url: "[redacted]" }, [], null), null);
  assert.match(validateMcpServerForm({ ...blank, key: "files", scope: "Project", command: "x" }, [entry], null)!, /already exists/);
  assert.equal(validateMcpServerForm({ ...blank, key: "files", scope: "Global", command: "x" }, [entry], null), null);
  assert.equal(validateMcpServerForm(mcpServerForm(entry), [entry], entry), null);
  assert.match(validateMcpServerForm({ ...mcpServerForm(entry), environment: [{ name: "", value: "1", stored: false }] }, [entry], entry)!, /needs a name/);
  assert.match(validateMcpServerForm({ ...mcpServerForm(entry), environment: [{ name: "A", value: "1", stored: false }, { name: "A", value: "2", stored: false }] }, [entry], entry)!, /unique/);
  assert.notEqual(scopedKey("Global", "a"), scopedKey("Project", "a"));
});

test("a server of another tool is read-only: saving it writes one of the same name to the file of CodeAlta", () => {
  const shared: McpServerEntry = { ...entry, origin: "Common", source: ".mcp.json" };
  assert.equal(mcpServerReadOnly(entry), false);
  assert.equal(mcpServerReadOnly(shared), true);
  assert.equal(mcpServerReadOnly({ origin: "Copilot" }), true);
  assert.notEqual(mcpServerId(entry), mcpServerId(shared), "The same name in the same scope is listed once per file.");
  // Its name is free in the file of CodeAlta, for an edit of it and for a new server.
  assert.equal(validateMcpServerForm(mcpServerForm(shared), [shared], shared), null);
  assert.equal(validateMcpServerForm({ ...mcpServerForm(null), key: "files", scope: "Project", command: "x" }, [shared], null), null);
  // Once CodeAlta has a server of that name, saving the other one again would replace it.
  assert.match(validateMcpServerForm(mcpServerForm(shared), [entry, shared], shared)!, /already exists/);
  assert.equal(validateMcpServerForm(mcpServerForm(entry), [entry, shared], entry), null);
});

test("an overridden MCP server leaves the switch to the definition in use of its scope", () => {
  const row = (key: string, scope: string, shadowed = false) => ({ key, scope, shadowed });
  const used = row("docs", "Project"), overridden = row("docs", "Project", true), global = row("docs", "Global", true);
  assert.equal(mcpServerSwitchOfAnother(overridden, [used, overridden, global]), true);
  assert.equal(mcpServerSwitchOfAnother(used, [used, overridden, global]), false);
  assert.equal(mcpServerSwitchOfAnother(global, [used, overridden, global]), false, "the enablement of another scope is its own");
  assert.equal(mcpServerSwitchOfAnother(overridden, [overridden, row("other", "Project")]), false);
});

test("a test of an MCP server is the one of the saved server, turned on, and its failure says what the host explains", () => {
  assert.equal(mcpServerTestBlocked({ enabled: true }, false), null);
  assert.equal(mcpServerTestBlocked({ enabled: true }, true), "Save before testing.");
  assert.equal(mcpServerTestBlocked({ enabled: false }, false), "Enable the server before testing.");
  assert.equal(mcpServerTestFailure("ok", null), null);
  assert.equal(mcpServerTestFailure("canceled", null), null, "a test the page ended says nothing");
  assert.deepEqual(mcpServerTestFailure("test_failed", "did not start"), { key: "The server could not be tested.", intent: "danger", detail: "did not start" });
  assert.deepEqual(mcpServerTestFailure("timeout", null), { key: "The server did not answer in time.", intent: "warning", detail: null });
  assert.equal(mcpServerTestFailure("busy", null)!.key, "Another test is already running.");
  assert.deepEqual(mcpServerTestFailure("stale_epoch", null), settingsFailure("stale_epoch"), "a refused request reads as on the other pages");
});

test("the Enabled switch of a server that the policy of the project overrides says so, from the list and from a save", () => {
  const overridden = { key: "The project's config.toml sets whether this server is enabled.", intent: "warning" };
  assert.deepEqual(mcpServerEnabledFailure("overridden"), overridden);
  assert.deepEqual(mcpServerEnabledFailure("policy_overridden"), overridden);
  assert.equal(mcpServerEnabledFailure("policy_failed"), null, "the other statuses read as on the other pages");
});

test("a tool switch that the policy of the project overrides says so; the other statuses read as on the other pages", () => {
  assert.deepEqual(mcpServerToolFailure("overridden"), { key: "The project's config.toml sets the tools of this server.", intent: "warning" });
  assert.equal(mcpServerToolFailure("write_failed"), null);
});
