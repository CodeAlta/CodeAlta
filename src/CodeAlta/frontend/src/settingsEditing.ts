import type { McpServerEdit, McpServerEntry, McpServerValueName } from "#neoastra";
import type { MessageKey } from "./localization";

/** Where a setting is stored: the user's global configuration or the selected project's. */
export type SettingsScope = "Global" | "Project";
export type SettingsNotice = Readonly<{ key: MessageKey; intent: "success" | "warning" | "danger"; detail?: string | null;
  /** The values of the placeholders of its message. */
  values?: Readonly<Record<string, string | number>>;
  /** Optional inline action rendered inside the notice banner (for example, releasing UI tools). */
  action?: Readonly<{ label: MessageKey; onClick: () => void; disabled?: boolean }> }>;

/** The user-facing reason a settings read or write did not succeed; null when it did. */
export function settingsFailure(status: string, message?: string | null): SettingsNotice | null {
  switch (status) {
    case "ok": return null;
    case "unavailable": return { key: "Editing settings requires the desktop app.", intent: "warning" };
    case "stale_epoch": return { key: "CodeAlta restarted. Close and reopen Settings.", intent: "warning" };
    case "unknown_project": case "archived_project": case "project_unavailable":
      return { key: "The selected project is not available for editing.", intent: "warning" };
    case "read_failed": return { key: "The settings could not be read.", intent: "danger" };
    case "write_failed": return { key: "The change could not be written.", intent: "danger" };
    case "config_invalid": return { key: "The configuration file could not be parsed. Fix it in Configuration file first.", intent: "danger" };
    case "repository_locked": return { key: "Disabled by repository", intent: "warning" };
    case "conflict": return { key: "The name is already used, or it changed on disk. Reload and try again.", intent: "warning" };
    case "not_found": return { key: "It no longer exists. Reload to see the current list.", intent: "warning" };
    case "invalid": return { key: "The values were not accepted.", intent: "danger", detail: message ?? null };
    case "read_only": return { key: "Built-in items cannot be changed.", intent: "warning" };
    case "too_large": return { key: "The text is too large.", intent: "danger" };
    case "policy_failed": return { key: "Saved, but the enabled state could not be updated.", intent: "warning" };
    case "trash_unavailable": case "trash_failed": return { key: "It could not be moved to the Trash.", intent: "danger" };
    default: return { key: "The operation did not complete.", intent: "danger", detail: message ?? null };
  }
}

/** Why a test of an MCP server is not offered right now, or null: the test is the one of the saved server, which must be on. */
export function mcpServerTestBlocked(server: { enabled: boolean }, dirty: boolean): MessageKey | null {
  return dirty ? "Save before testing." : !server.enabled ? "Enable the server before testing." : null;
}

/** The notice for a test of an MCP server that did not list its tools, by its status, with the host's explanation when it gave one; null when it did, or was canceled. */
export function mcpServerTestFailure(status: string, detail: string | null): SettingsNotice | null {
  switch (status) {
    case "ok": case "canceled": return null;
    case "test_failed": case "unsupported": return { key: "The server could not be tested.", intent: "danger", detail };
    case "timeout": return { key: "The server did not answer in time.", intent: "warning", detail };
    case "busy": return { key: "Another test is already running.", intent: "warning" };
    default: return settingsFailure(status, detail);
  }
}

/**
 * What the statuses of the Enabled switch of an MCP server mean: the file was written and the server is as it was (`overridden`
 * for the switch of the list, `policy_overridden` for a save of the form, which saved the definition too).
 */
export function mcpServerEnabledFailure(status: string): SettingsNotice | null {
  return status === "overridden" || status === "policy_overridden" ? { key: "The project's config.toml sets whether this server is enabled.", intent: "warning" } : null;
}

/** What the status of a tool switch of its own means: the file was written and the tool is as it was. */
export function mcpServerToolFailure(status: string): SettingsNotice | null {
  return status === "overridden" ? { key: "The project's config.toml sets the tools of this server.", intent: "warning" } : null;
}

/** One editable environment variable or HTTP header. `stored` marks a value the host keeps and never returns. */
export type NameValueRow = Readonly<{ name: string; value: string; stored: boolean }>;
export type McpServerForm = Readonly<{
  key: string; scope: SettingsScope; transport: "Stdio" | "Http"; enabled: boolean;
  command: string; arguments: string; workingDirectory: string; url: string;
  environment: readonly NameValueRow[]; headers: readonly NameValueRow[];
}>;

const rows = (values: readonly McpServerValueName[] | undefined): NameValueRow[] =>
  (values ?? []).map(value => ({ name: value.name, value: "", stored: value.hasValue }));

/** The edit form of an existing server, or a blank standard-input server for a new one. */
export function mcpServerForm(entry: McpServerEntry | null, scope: SettingsScope = "Global"): McpServerForm {
  if (!entry) return { key: "", scope, transport: "Stdio", enabled: true, command: "", arguments: "", workingDirectory: "", url: "", environment: [], headers: [] };
  return { key: entry.key, scope: entry.scope === "Project" ? "Project" : "Global", transport: entry.transport === "Http" ? "Http" : "Stdio", enabled: entry.enabled,
    command: entry.command ?? "", arguments: entry.arguments.join("\n"), workingDirectory: entry.workingDirectory ?? "", url: entry.url ?? "",
    environment: rows(entry.environment), headers: rows(entry.headers) };
}

export function mcpServerFormDirty(form: McpServerForm, baseline: McpServerForm): boolean {
  return JSON.stringify(form) !== JSON.stringify(baseline);
}

/** A server defined in a file of another tool (`.mcp.json`, `.github/mcp.json`...): CodeAlta reads it and never changes it. */
export const mcpServerReadOnly = (server: Pick<McpServerEntry, "origin">) => server.origin !== "CodeAlta";

/**
 * Whether the definition in use of this name is in the same scope as this overridden one. Enablement is kept by name
 * and scope, so the switch of this row would turn the other definition off: it is that row's switch to use.
 */
export const mcpServerSwitchOfAnother = (server: Pick<McpServerEntry, "key" | "scope" | "shadowed">, servers: readonly Pick<McpServerEntry, "key" | "scope" | "shadowed">[]) =>
  server.shadowed && servers.some(other => !other.shadowed && other.key === server.key && other.scope === server.scope);

/**
 * The first problem that prevents saving, or null. Keys follow the host's `[A-Za-z0-9._-]{1,128}` rule. A save
 * writes to the file of CodeAlta, so only its servers can already use the name: one of another tool is overridden.
 */
export function validateMcpServerForm(form: McpServerForm, existing: readonly Pick<McpServerEntry, "key" | "scope" | "origin">[],
  original: Pick<McpServerEntry, "key" | "scope" | "origin"> | null): MessageKey | null {
  const key = form.key.trim();
  if (!/^[A-Za-z0-9._-]{1,128}$/.test(key)) return "Use 1 to 128 letters, digits, dots, dashes or underscores for the name.";
  const edited = original && !mcpServerReadOnly(original) ? original : null;
  if (existing.some(entry => !mcpServerReadOnly(entry) && entry.key === key && entry.scope === form.scope && !(edited && edited.key === entry.key && edited.scope === entry.scope)))
    return "A server with this name already exists in that scope.";
  if (form.transport === "Stdio" && !form.command.trim()) return "Enter the command that starts the server.";
  if (form.transport === "Http" && !/^https?:\/\/\S+$/i.test(form.url.trim()) && form.url.trim() !== "[redacted]") return "Enter the server URL (http or https).";
  for (const list of [form.environment, form.headers]) {
    const names = list.map(row => row.name.trim());
    if (names.some(name => name === "")) return "Every variable and header needs a name.";
    if (new Set(names).size !== names.length) return "Variable and header names must be unique.";
  }
  return null;
}

/** The wire edit: a blank value of a stored variable keeps the stored secret (sent as null). */
export function mcpServerEdit(form: McpServerForm): McpServerEdit {
  const values = (list: readonly NameValueRow[]) => list.map(row => ({ name: row.name.trim(), value: row.value === "" && row.stored ? null : row.value }));
  const stdio = form.transport === "Stdio";
  return { key: form.key.trim(), transport: form.transport, enabled: form.enabled,
    command: stdio ? form.command.trim() : null,
    arguments: stdio ? form.arguments.split(/\r?\n/).map(line => line.trim()).filter(line => line !== "") : null,
    workingDirectory: stdio && form.workingDirectory.trim() ? form.workingDirectory.trim() : null,
    url: stdio ? null : form.url.trim(),
    environment: stdio ? values(form.environment) : null, headers: stdio ? null : values(form.headers) };
}

/** Stable list identity of a scoped item. */
export const scopedKey = (scope: string, key: string) => `${scope}\u0000${key}`;

/** Stable list identity of an MCP server: a scope can hold the same name once per file. */
export const mcpServerId = (server: Pick<McpServerEntry, "key" | "scope" | "origin">) => scopedKey(`${server.scope}:${server.origin}`, server.key);
