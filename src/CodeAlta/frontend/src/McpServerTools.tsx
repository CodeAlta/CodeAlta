import { useEffect, useRef, useState } from "react";
import { Button, Callout, Switch, Tag } from "@blueprintjs/core";
import type { mcpServers as McpServersClient, McpServerEntry } from "#neoastra";
import { formatLocale, type MessageKey } from "./localization";
import { mcpServerTestFailure, type SettingsNotice } from "./settingsEditing";
import { useShellLanguage } from "./shellLanguage";

type Api = Pick<typeof McpServersClient, "test">;

/**
 * The tools of a saved MCP server: the ones CodeAlta last listed, each with the name agents call it by and a switch
 * that turns it off or on again, and the test that connects to the server and lists them. A tool turned off stays in
 * the list, as does a name the policy turns off and the server does not list. Mount it with a key per server of a
 * project and a host, so that leaving a server ends its test.
 */
export function McpServerTools({ epoch, projectId, server, api, busy, blocked, onToggle, onListed }: {
  epoch: string | null; projectId: string | null;
  server: Pick<McpServerEntry, "key" | "scope" | "origin" | "tools" | "toolsListedAt" | "toolsOmitted">; api: Api;
  /** A write of the page runs: the switches and the test wait for it. */
  busy: boolean;
  /** Why a test is not offered right now (unsaved changes, a server turned off), or null. */
  blocked: MessageKey | null;
  onToggle: (tool: string, enabled: boolean) => void;
  /** Called after a test listed the tools of the server. */
  onListed: () => void;
}) {
  const { t, locale } = useShellLanguage();
  const [testing, setTesting] = useState(false);
  const [notice, setNotice] = useState<SettingsNotice | null>(null);
  const work = useRef<AbortController | null>(null);
  const alive = useRef(true);
  useEffect(() => { alive.current = true; return () => { alive.current = false; work.current?.abort(); }; }, []);

  async function test() {
    if (work.current || blocked || busy) return;
    const abort = new AbortController();
    work.current = abort;
    setTesting(true); setNotice(null);
    try {
      // The call ends with the test: the server has the time its policy gives it to start.
      const reply = await api.test({ expectedEpoch: epoch, projectId, scope: server.scope, key: server.key, origin: server.origin }, { signal: abort.signal });
      if (abort.signal.aborted || !alive.current) return;
      // A test that lists the tools the page already shows changes nothing there: it says what the server answered.
      setNotice(reply.status === "ok" ? { key: "The server lists {count} tools.", intent: "success", values: { count: reply.tools } } : mcpServerTestFailure(reply.status, reply.detail));
      if (reply.status === "ok") onListed();
    } catch {
      if (alive.current && !abort.signal.aborted) setNotice({ key: "The server could not be tested.", intent: "danger" });
    } finally {
      if (work.current === abort) work.current = null;
      if (alive.current && !abort.signal.aborted) setTesting(false);
    }
  }

  const listed = server.toolsListedAt && Number.isFinite(Date.parse(server.toolsListedAt))
    ? new Intl.DateTimeFormat(formatLocale(locale), { dateStyle: "medium", timeStyle: "short" }).format(new Date(server.toolsListedAt)) : null;
  return <div className="mcp-tools" data-listed={listed !== null} data-setting="mcp.server_tools">
    <div className="mcp-tools-bar">
      <span className="bp6-text-muted" role="status">{listed ? t("Tools listed {time}", { time: listed }) : t("Its tools have not been listed yet.")}</span>
      <Button size="small" loading={testing} disabled={!!blocked || busy} title={blocked ? t(blocked) : undefined} onClick={() => void test()}>{t("Test")}</Button>
    </div>
    {notice && !testing && <Callout compact intent={notice.intent} role={notice.intent === "success" ? "status" : "alert"}>
      {t(notice.key, notice.values)}{notice.detail && <div className="config-editor-diagnostic">{notice.detail}</div>}</Callout>}
    {server.tools.length > 0 ? <ul className="mcp-tools-list" aria-label={t("Tools")}>
      {server.tools.map(tool => {
        // A tool that allowed_tools leaves out is off whatever its switch says, and the switch does not change that list.
        const off = !tool.enabled || tool.excluded;
        return <li key={tool.name} data-state={off ? "disabled" : "enabled"}>
          <span className="mcp-tool-text">
            <span className="mcp-tool-name"><code>{tool.name}</code>{tool.title && tool.title !== tool.name && <span>{tool.title}</span>}</span>
            {tool.alias && <code className="mcp-tool-alias">{tool.alias}</code>}
          </span>
          {!tool.listed && <Tag minimal round>{t("Not listed")}</Tag>}
          {tool.disabledByRepository ? <Tag minimal round>{t("Disabled by {repo}", { repo: tool.disabledByRepository })}</Tag> : off && <Tag minimal round title={tool.excluded ? t("Turned off by the policy") : undefined}>{t("Turned off")}</Tag>}
          <Switch checked={!off} disabled={busy || tool.excluded || !!tool.disabledByRepository} aria-label={tool.name} onChange={event => onToggle(tool.name, event.currentTarget.checked)} />
        </li>;
      })}
    </ul> : listed && <span className="bp6-text-muted">{t("The server lists no tools.")}</span>}
    {server.toolsOmitted > 0 && <span className="bp6-text-muted">{t("{count} more tools are not shown.", { count: server.toolsOmitted })}</span>}
  </div>;
}
