import { useEffect, useRef, useState } from "react";
import { Button, Callout, Card, CardList, FormGroup, InputGroup, Section, SectionCard, SegmentedControl, Switch, Tag, TextArea } from "@blueprintjs/core";
import { mcpServers, type McpServerEntry, type SettingsFileLocation as SettingsFileLocationEntry } from "#neoastra";
import { AppIcon } from "./AppIcon";
import { BrandIcon } from "./BrandIcon";
import { namedBrand } from "./brands";
import { McpServerAuthorization } from "./McpServerAuthorization";
import { McpServerTools } from "./McpServerTools";
import { authorizationBlocked } from "./mcpAuthorization";
import { SettingsFileLocation, SettingsFileLocations, type SettingsFiles } from "./SettingsFileLocation";
import { useSettingsFiles, type SettingsFilesApi } from "./settingsFiles";
import { RemoveButton, ScopeChoice, SettingsPage, SettingsUnavailable, useSettingsEditor, type SettingsProject } from "./SettingsPage";
import { mcpServerEdit, mcpServerEnabledFailure, mcpServerForm, mcpServerFormDirty, mcpServerId, mcpServerReadOnly, mcpServerSwitchOfAnother, mcpServerTestBlocked, mcpServerToolFailure, validateMcpServerForm, type McpServerForm, type NameValueRow } from "./settingsEditing";
import { CopilotTag } from "./CopilotTag";
import { useShellLanguage } from "./shellLanguage";
import type { MessageKey } from "./localization";
import { ResourceSpaceChip, type ResourceSpaces } from "./spaces/SpaceChips";

const added = "\u0000new";

// Why a server of a file of another tool is left out, as the host names it.
const unsupportedReasons: Record<string, MessageKey> = {
  input_variable: "Needs a value that Visual Studio Code asks for.", unknown_variable: "Uses a variable that CodeAlta does not resolve.",
  environment_file: "Reads its environment from a file.",
};

/** The source of a read-only definition: a built-in server, a Copilot file, or the name of another tool's file. */
function SourceTag({ server }: { server: { origin: string; source: string | null; inheritedFrom?: string | null } }) {
  const { t } = useShellLanguage();
  if (server.inheritedFrom) return <Tag minimal round>{t("Inherited from {repo}", { repo: server.inheritedFrom })}</Tag>;
  return server.origin === "CodeAlta" ? null : server.origin === "Copilot" && server.source !== null
    ? <CopilotTag title={server.source} /> : <Tag minimal round>{server.source ?? t("Built-in")}</Tag>;
}

/**
 * Explains why a read-only definition has no Remove button. Only imported definitions have a file to edit.
 * The list switch changes policy; the form saves a separate definition to CodeAlta's file.
 */
export function McpServerReadOnlyNote({ server, file, files, disabled }: { server: Pick<McpServerEntry, "source" | "shadowed"> & { inheritedFrom?: string | null; disabledByRepository?: string | null }; file?: SettingsFileLocationEntry; files: SettingsFiles; disabled: boolean }) {
  const { t } = useShellLanguage();
  const target = file && { kind: file.kind, scope: file.scope, id: file.id };
  const reason = server.inheritedFrom ? t("This definition is read-only. Edit it in {repo}.", { repo: server.inheritedFrom }) : t(server.source === null ? "This built-in server cannot be removed."
    : "This server comes from another tool's file. CodeAlta does not change that file. To remove the server, delete its entry there.");
  const action = server.shadowed ? t("Another definition takes precedence, so this one has no effect.")
    : server.disabledByRepository ? t("Disabled by {repo}", { repo: server.disabledByRepository }) : t("To stop using it, turn off its {enabled} switch in the list.", { enabled: t("Enabled") });
  return <Callout compact className="settings-editor-note settings-editor-wide" icon={<AppIcon name="info" size={15} className="bp6-icon" />}><div className="settings-editor-note-body">
    <span>{reason} {action}</span>
    {file && target && <SettingsFileLocation path={file.path} label={<Tag minimal round>{server.source}</Tag>} missing={!file.exists} readOnly={file.readOnly} platform={files.platform}
      disabled={disabled} onOpen={files.open && file.canOpen ? () => files.open!(target) : undefined} onReveal={() => files.reveal(target)} />}
  </div></Callout>;
}

/** Editable name/value rows (environment variables or HTTP headers). Stored values are never shown. */
function NameValueRows({ rows, onChange, disabled, addLabel, namePlaceholder }: {
  rows: readonly NameValueRow[]; onChange: (rows: NameValueRow[]) => void; disabled: boolean; addLabel: MessageKey; namePlaceholder: string;
}) {
  const { t } = useShellLanguage();
  const edit = (index: number, change: Partial<NameValueRow>) => onChange(rows.map((row, at) => at === index ? { ...row, ...change } : row));
  return <div className="settings-name-values">
    {rows.map((row, index) => <div className="settings-name-value" key={index}>
      <InputGroup value={row.name} disabled={disabled} spellCheck={false} placeholder={namePlaceholder} aria-label={t("Name")} onChange={event => edit(index, { name: event.target.value })} />
      <InputGroup value={row.value} disabled={disabled} spellCheck={false} type="password" autoComplete="off" aria-label={t("Value")}
        placeholder={row.stored ? t("Stored — leave blank to keep") : t("Value")} onChange={event => edit(index, { value: event.target.value })} />
      <Button variant="minimal" icon={<AppIcon name="trash" size={15} />} disabled={disabled} aria-label={t("Remove")} title={t("Remove")}
        onClick={() => onChange(rows.filter((_, at) => at !== index))} />
    </div>)}
    <Button variant="outlined" size="small" icon={<AppIcon name="plus" size={14} />} disabled={disabled} text={t(addLabel)}
      onClick={() => onChange([...rows, { name: "", value: "", stored: false }])} />
  </div>;
}

/** Settings page for MCP servers: the defined servers on the left, an edit form on the right. */
export function McpServerSettings({ epoch, project, onOpenFile, api = mcpServers, filesApi, spaceScope = null }: {
  epoch: string | null; project: SettingsProject;
  /** The spaces of the servers of the user, which each row shows and changes; null with the default space alone. */
  spaceScope?: ResourceSpaces;
  /** Called once the code editor was asked to show a file of servers: the window leaves Settings. */
  onOpenFile?: () => void;
  api?: typeof mcpServers;
  /** Says where the files of the page are and opens them; the host by default. */
  filesApi?: SettingsFilesApi;
}) {
  const { t } = useShellLanguage();
  const projectId = project?.id ?? null;
  const { listing, loading, busy, notice, setNotice, reload, mutate } = useSettingsEditor(
    options => api.list({ expectedEpoch: epoch, projectId }, options), `${epoch}:${projectId}`);
  const [selected, setSelected] = useState<string | null>(null);
  const [form, setForm] = useState<McpServerForm | null>(null);
  const servers = listing?.servers ?? [];
  const files = useSettingsFiles({ page: "mcp", epoch, projectId, revision: listing, onOpened: onOpenFile, setNotice, api: filesApi });
  const original = selected && selected !== added ? servers.find(server => mcpServerId(server) === selected) ?? null : null;
  // A read-only definition is not changed: saving writes a separate definition to the file of CodeAlta.
  const readOnly = !!original && mcpServerReadOnly(original);
  const inherited = !!original && !!original.inheritedFrom;
  const definitionDisabled = busy || inherited;
  const sourceFile = readOnly && !inherited && original.source !== null
    ? files.locations.find(location => location.kind === "mcp" && location.scope === original.scope && location.id === original.origin) : undefined;
  // The next listing follows a change of the tools of the selected server, which is not in the form: what is typed there stays.
  const keepForm = useRef(false);
  // Keep the selection across reloads; fall back to the first server.
  useEffect(() => {
    const keep = keepForm.current;
    keepForm.current = false;
    if (!listing) { setForm(null); return; }
    if (selected === added) return;
    const kept = listing.servers.find(server => mcpServerId(server) === selected);
    const current = kept ?? listing.servers[0] ?? null;
    setSelected(current ? mcpServerId(current) : null);
    if (!keep || !kept) setForm(current ? mcpServerForm(current) : null);
  }, [listing]);
  const baseline = selected === added ? mcpServerForm(null, form?.scope ?? "Global") : original ? mcpServerForm(original) : null;
  const dirty = !!form && !!baseline && mcpServerFormDirty(form, baseline);
  const problem = form ? validateMcpServerForm(form, servers, original) : null;
  const edit = (change: Partial<McpServerForm>) => setForm(current => current ? { ...current, ...change } : current);
  function choose(server: McpServerEntry | null) {
    if (busy) return;
    setNotice(null);
    setSelected(server ? mcpServerId(server) : added);
    setForm(mcpServerForm(server));
  }
  async function save() {
    if (!form || problem || definitionDisabled) return;
    const wire = mcpServerEdit(form);
    // A save whose policy failed or is overridden (`policy_`) saved the definition: the page selects it too, not the form of a new server.
    let saved = false;
    await mutate(async () => {
      const result = await api.save({ expectedEpoch: epoch, projectId, scope: form.scope, originalKey: original?.key ?? null,
        originalScope: original?.scope ?? null, originalOrigin: original?.origin ?? null, server: wire }, { timeoutMilliseconds: 30000 });
      saved = result.status === "ok" || result.status.startsWith("policy_");
      return result;
    }, "Saved.", mcpServerEnabledFailure);
    if (saved) setSelected(mcpServerId({ scope: form.scope, key: wire.key!, origin: "CodeAlta" }));
  }
  async function remove() {
    if (!original || readOnly || busy) return;
    if (await mutate(() => api.remove({ expectedEpoch: epoch, projectId, scope: original.scope, key: original.key, origin: original.origin }, { timeoutMilliseconds: 30000 }), "Removed.")) setSelected(null);
  }
  // A server is turned off in the policy of its scope; the page says when the policy of the project decides for it instead.
  const toggle = (server: McpServerEntry, enabled: boolean) => void mutate(() => api.setEnabled({ expectedEpoch: epoch, projectId, scope: server.scope, key: server.key, origin: server.origin, enabled }, { timeoutMilliseconds: 30000 }),
    undefined, mcpServerEnabledFailure);
  // A tool is turned off in the policy of the scope of its server, as the server is.
  async function toggleTool(server: McpServerEntry, tool: string, enabled: boolean) {
    if (await mutate(() => api.setToolEnabled({ expectedEpoch: epoch, projectId, scope: server.scope, key: server.key, origin: server.origin, tool, enabled }, { timeoutMilliseconds: 30000 }),
      undefined, mcpServerToolFailure)) keepForm.current = true;
  }

  return <SettingsPage className="mcp-settings" label={t("MCP Servers")} group="Extensions" title="MCP Servers" description="Model Context Protocol servers that give agents extra tools."
    notice={notice} loading={loading} busy={busy} onReload={() => { reload(); spaceScope?.refresh?.(); }}
    actions={<Button intent="primary" icon={<AppIcon name="plus" size={15} />} disabled={!listing || busy} onClick={() => choose(null)}>{t("Add server")}</Button>}>
    {!listing ? <SettingsUnavailable loading={loading} icon="server" title="MCP servers unavailable" />
      : <><SettingsFileLocations files={files} disabled={busy} /><div className="settings-editor-layout settings-split">
        <CardList compact className="settings-editor-list settings-split-list" aria-label={t("MCP Servers")} data-setting="mcp.servers">
          {servers.map(server => { const id = mcpServerId(server); return <Card key={id} interactive selected={selected === id}
            aria-current={selected === id ? "true" : undefined} onClick={() => choose(server)}>
            <span className="settings-editor-logo">{namedBrand(server.key) ? <BrandIcon name={namedBrand(server.key)!} size={20} /> : <AppIcon name="server" size={18} />}</span>
            <span className="settings-editor-name"><strong>{server.key}</strong>
              <small>{server.transport === "Http" ? server.url ?? "HTTP" : [server.command, ...server.arguments].filter(Boolean).join(" ")}</small></span>
            <Switch checked={server.enabled} disabled={busy || !!server.disabledByRepository || mcpServerSwitchOfAnother(server, servers)} aria-label={t("Enabled")} onClick={event => event.stopPropagation()}
              onChange={event => toggle(server, event.currentTarget.checked)} />
            <span className="settings-editor-tags"><Tag minimal round>{server.scope === "Project" ? t("Project") : t("Global")}</Tag>
              <SourceTag server={server} />
              {server.disabledByRepository && <Tag minimal round>{t("Disabled by {repo}", { repo: server.disabledByRepository })}</Tag>}
              {server.shadowed && <Tag minimal round intent="warning">{t("Overridden")}</Tag>}
              {server.scope !== "Project" && <ResourceSpaceChip scope={spaceScope} kind="mcp" resourceKey={server.key} name={server.key} disabled={busy} />}</span>
          </Card>; })}
          {selected === added && <Card interactive selected><span className="settings-editor-name"><strong>{form?.key || t("New server")}</strong></span>
            <Tag minimal round intent="warning">{t("Unsaved changes")}</Tag></Card>}
          {(listing.unsupported ?? []).map(server => <Card key={`${server.scope}:${server.origin}:${server.key}`} className="mcp-unsupported">
            <span className="settings-editor-name"><strong>{server.key}</strong><small>{t(unsupportedReasons[server.reason] ?? "The definition is not valid.")}</small></span>
            <span className="settings-editor-tags"><Tag minimal round>{server.scope === "Project" ? t("Project") : t("Global")}</Tag>
              <SourceTag server={server} /><Tag minimal round intent="warning">{t("Not supported")}</Tag></span>
          </Card>)}
          {servers.length === 0 && !listing.unsupported?.length && selected !== added && <Card><span className="bp6-text-muted">{t("No MCP servers are defined yet.")}</span></Card>}
        </CardList>
        {form && <Section className="settings-editor-form settings-split-detail" title={original ? original.key : t("New server")}
          rightElement={<Switch checked={form.enabled} disabled={busy || !!original?.disabledByRepository || (inherited && original.shadowed)} label={t("Enabled")} alignIndicator="end"
            onChange={event => inherited ? toggle(original, event.currentTarget.checked) : edit({ enabled: event.currentTarget.checked })} />}>
          <SectionCard className="settings-editor-fields">
            {original && readOnly && <McpServerReadOnlyNote server={original} file={sourceFile} files={files} disabled={busy} />}
            <FormGroup label={t("Name")} labelFor="mcp-key">
              <InputGroup id="mcp-key" value={form.key} disabled={definitionDisabled} maxLength={128} spellCheck={false} placeholder="my-server" onChange={event => edit({ key: event.target.value })} /></FormGroup>
            <FormGroup label={t("Connection")}>
              <SegmentedControl size="small" disabled={definitionDisabled} value={form.transport} onValueChange={value => edit({ transport: value as McpServerForm["transport"] })}
                options={[{ label: t("Local command"), value: "Stdio" }, { label: "HTTP", value: "Http" }]} /></FormGroup>
            {project && <FormGroup label={t("Stored in")} className="settings-editor-wide"><ScopeChoice value={form.scope} project={project} disabled={definitionDisabled} onChange={scope => edit({ scope })} /></FormGroup>}
            {spaceScope && original && original.scope !== "Project" && <FormGroup label={t("Spaces")} className="settings-editor-wide">
              <ResourceSpaceChip scope={spaceScope} kind="mcp" resourceKey={original.key} name={original.key} disabled={definitionDisabled} /></FormGroup>}
            {form.transport === "Stdio" ? <>
              <FormGroup label={t("Command")} labelFor="mcp-command">
                <InputGroup id="mcp-command" value={form.command} disabled={definitionDisabled} spellCheck={false} placeholder="npx" onChange={event => edit({ command: event.target.value })} /></FormGroup>
              <FormGroup label={t("Working directory")} labelFor="mcp-directory">
                <InputGroup id="mcp-directory" value={form.workingDirectory} disabled={definitionDisabled} spellCheck={false} onChange={event => edit({ workingDirectory: event.target.value })} /></FormGroup>
              <FormGroup label={t("Arguments")} labelFor="mcp-arguments" helperText={t("One argument per line.")} className="settings-editor-wide">
                <TextArea id="mcp-arguments" fill value={form.arguments} disabled={definitionDisabled} spellCheck={false} rows={4} className="bp6-monospace-text" onChange={event => edit({ arguments: event.target.value })} /></FormGroup>
              <FormGroup label={t("Environment variables")} className="settings-editor-wide">
                <NameValueRows rows={form.environment} disabled={definitionDisabled} addLabel="Add variable" namePlaceholder="API_TOKEN" onChange={environment => edit({ environment })} /></FormGroup>
            </> : <>
              <FormGroup label={t("Server URL")} labelFor="mcp-url" className="settings-editor-wide">
                <InputGroup id="mcp-url" value={form.url} disabled={definitionDisabled} spellCheck={false} placeholder="https://" onChange={event => edit({ url: event.target.value })} /></FormGroup>
              <FormGroup label={t("HTTP headers")} className="settings-editor-wide">
                <NameValueRows rows={form.headers} disabled={definitionDisabled} addLabel="Add header" namePlaceholder="Authorization" onChange={headers => edit({ headers })} /></FormGroup>
              {original?.transport === "Http" && <FormGroup label={t("Authorization")} className="settings-editor-wide mcp-authorization-group"
                helperText={t("Sign in to this server in your browser. The tokens stay on this computer, outside the server definition.")}>
                <McpServerAuthorization key={`${epoch}:${projectId}:${mcpServerId(original)}`} epoch={epoch} projectId={projectId} server={original} api={api}
                  blocked={authorizationBlocked(original, dirty)} onChanged={reload} /></FormGroup>}
            </>}
            {original && !original.shadowed && <FormGroup label={t("Tools")} className="settings-editor-wide mcp-tools-group">
              <McpServerTools key={`${epoch}:${projectId}:${mcpServerId(original)}`} epoch={epoch} projectId={projectId} server={original} api={api} busy={busy}
                blocked={mcpServerTestBlocked(original, dirty)} onToggle={(tool, enabled) => void toggleTool(original, tool, enabled)}
                onListed={() => { keepForm.current = true; reload(); }} /></FormGroup>}
          </SectionCard>
          {!inherited && <SectionCard className="settings-editor-footer settings-split-footer">
            {problem && dirty && <span className="settings-editor-problem" role="alert">{t(problem)}</span>}
            <Button intent="primary" disabled={!dirty || !!problem || busy} onClick={() => void save()}>{t("Save")}</Button>
            <Button disabled={selected !== added && !dirty || busy} onClick={() => { if (selected !== added) { if (baseline) setForm(baseline); } else if (servers[0]) choose(servers[0]); else { setSelected(null); setForm(null); } }}>{t(selected === added ? "Cancel" : "Revert")}</Button>
            <span className="settings-editor-spacer" />
            {original && !readOnly && <RemoveButton text name={original.key} disabled={busy} onRemove={() => void remove()} />}
          </SectionCard>}
        </Section>}
      </div></>}
  </SettingsPage>;
}
