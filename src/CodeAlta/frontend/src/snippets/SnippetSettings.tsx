import { useEffect, useMemo, useState } from "react";
import { Button, Callout, Card, CardList, FormGroup, HTMLSelect, InputGroup, NonIdealState, Section, SectionCard, SegmentedControl, Tag } from "@blueprintjs/core";
import { snippets as defaultSnippetsApi, type SnippetItem } from "#neoastra";
import { AppIcon } from "../AppIcon";
import { formatLocale, type MessageKey } from "../localization";
import { CodeEditor } from "../monaco/CodeEditor";
import { SettingsFileLocation, SettingsFileLocations } from "../SettingsFileLocation";
import { useSettingsFiles, type SettingsFilesApi } from "../settingsFiles";
import { RemoveButton, SettingsPage, SettingsUnavailable, useSettingsEditor, type SettingsProject } from "../SettingsPage";
import { useShellLanguage } from "../shellLanguage";
import { scopeLabelKey, shortcutSlotStatus, snippetBodyPreview, type SnippetScope } from "./snippetModel";
import { useSnippetWatch, type SnippetsApi } from "./useSnippets";

type SnippetForm = Readonly<{
  scope: SnippetScope;
  id: string | null;
  title: string;
  body: string;
  shortcut: number | null;
  revision: string | null;
}>;

const addedKey = "\u0000new";
const itemKey = (item: Pick<SnippetItem, "scope" | "spaceId" | "id">) => `${item.scope}:${item.spaceId ?? ""}:${item.id}`;
const scopeIcon = (scope: string) => scope === "project" ? "folder" : scope === "space" ? "space" : "globe";

const formOf = (item: SnippetItem): SnippetForm => ({
  scope: item.scope as SnippetScope,
  id: item.id,
  title: item.title,
  body: item.body,
  shortcut: item.shortcut,
  revision: item.revision,
});

/**
 * Dedicated Settings -> Snippets page with scope filtering, project/space context bar, shortcut conflict/override
 * hints, scope moving, and a Monaco Markdown code editor for viewing and editing snippets.
 */
export function SnippetSettings({
  epoch,
  spaceId,
  spaceName = null,
  project,
  projects,
  onOpenFile,
  api = defaultSnippetsApi,
  filesApi,
}: {
  epoch: string | null;
  spaceId: string | null;
  spaceName?: string | null;
  project: SettingsProject;
  projects?: readonly NonNullable<SettingsProject>[];
  onOpenFile?: () => void;
  api?: SnippetsApi;
  filesApi?: SettingsFilesApi;
}) {
  const { locale } = useShellLanguage();

  const projectChoices = useMemo(() => {
    const map = new Map<string, NonNullable<SettingsProject>>();
    for (const item of projects ?? []) map.set(item.id, item);
    if (project && !map.has(project.id)) map.set(project.id, project);
    const collator = new Intl.Collator(formatLocale(locale), { numeric: true, sensitivity: "base" });
    return [...map.values()].sort((a, b) => collator.compare(a.name, b.name));
  }, [projects, project, locale]);

  const workspaceProjectId = project?.id ?? null;
  const [projectOverride, setProjectOverride] = useState<{ forWorkspaceId: string | null; selectedId: string | null } | null>(null);
  useEffect(() => { setProjectOverride(null); }, [workspaceProjectId]);

  const selectedProjectId = projectOverride && projectOverride.forWorkspaceId === workspaceProjectId
    ? projectOverride.selectedId
    : workspaceProjectId;
  const selectProjectId = (nextId: string | null) =>
    setProjectOverride(nextId === workspaceProjectId ? null : { forWorkspaceId: workspaceProjectId, selectedId: nextId });
  const inspectedProject: SettingsProject = selectedProjectId === null ? null
    : projectChoices.find(item => item.id === selectedProjectId) ?? (project?.id === selectedProjectId ? project : null);

  const targetKey = `${epoch ?? ""}:${spaceId ?? ""}:${inspectedProject?.id ?? ""}`;
  return <SnippetEditor key={targetKey} {...{ epoch, spaceId, spaceName, project, projectChoices, inspectedProject, selectProjectId, onOpenFile, api, filesApi }} />;
}

// Remount for a new target so neither the previous listing nor an in-flight reply can supply a draft to another project.
function SnippetEditor({ epoch, spaceId, spaceName, project, projectChoices, inspectedProject, selectProjectId, onOpenFile, api, filesApi }: {
  epoch: string | null;
  spaceId: string | null;
  spaceName: string | null;
  project: SettingsProject;
  projectChoices: readonly NonNullable<SettingsProject>[];
  inspectedProject: SettingsProject;
  selectProjectId: (id: string | null) => void;
  onOpenFile?: () => void;
  api: SnippetsApi;
  filesApi?: SettingsFilesApi;
}) {
  const { t } = useShellLanguage();
  const { listing, loading, busy, notice, setNotice, reload, refresh, mutate } = useSettingsEditor(
    ({ signal }) => api.list({ expectedEpoch: epoch ?? "", projectId: inspectedProject?.id ?? null, spaceId }, { signal }),
    "snippets",
  );
  useSnippetWatch(api, epoch, refresh);

  const files = useSettingsFiles({
    page: "snippets",
    spaceId,
    epoch,
    projectId: inspectedProject?.id ?? null,
    revision: listing,
    onOpened: onOpenFile,
    setNotice,
    api: filesApi,
  });

  const items = listing?.items ?? [];
  const [scopeFilter, setScopeFilter] = useState<"all" | SnippetScope>("all");
  const [query, setQuery] = useState("");
  const [selected, setSelected] = useState<string | null>(null);
  const [draft, setDraft] = useState<SnippetForm | null>(null);

  const filtered = useMemo(() => {
    const q = query.trim().toLowerCase();
    return items.filter(item => {
      if (scopeFilter !== "all" && item.scope !== scopeFilter) return false;
      if (!q) return true;
      const shortcutText = item.shortcut ? `ctrl+${item.shortcut}` : "";
      return item.title.toLowerCase().includes(q)
        || item.body.toLowerCase().includes(q)
        || item.id.toLowerCase().includes(q)
        || shortcutText.includes(q);
    });
  }, [items, scopeFilter, query]);

  // A watch refresh can update the baseline, but never the text or revision of a dirty draft.
  const entry = selected === addedKey ? null : items.find(item => itemKey(item) === selected)
    ?? (draft ? null : filtered[0] ?? null);
  const baseline = entry ? formOf(entry) : null;
  const form = draft ?? baseline;
  const dirty = !!draft && (selected === addedKey
    ? draft.title.trim() !== "" || draft.body.trim() !== "" || draft.shortcut !== null
    : JSON.stringify(draft) !== JSON.stringify(baseline));
  const readOnly = busy || loading || !!entry?.inherited;
  const stale = !!draft && selected !== addedKey && (!entry || entry.revision !== draft.revision);
  const conflict = "This snippet changed on disk. Reload to see the latest version.";

  const problem: MessageKey | null = !form ? null
    : !form.title.trim() ? "Enter a title for the snippet."
    : !form.body.trim() ? "Enter the snippet text."
    : form.scope === "project" && !inspectedProject ? "Project snippets require an open project."
    : null;

  function edit(patch: Partial<SnippetForm>) {
    if (!form || readOnly) return;
    if (entry) setSelected(itemKey(entry));
    setDraft(current => ({ ...(current ?? form), ...patch }));
  }

  function startNew() {
    if (busy || dirty) return;
    setNotice(null);
    setSelected(addedKey);
    const initialScope: SnippetScope = scopeFilter !== "all"
      ? (scopeFilter === "project" && !inspectedProject ? "global" : scopeFilter === "space" && !spaceId ? "global" : scopeFilter)
      : (inspectedProject ? "project" : "global");
    setDraft({ scope: initialScope, id: null, title: "", body: "", shortcut: null, revision: null });
  }

  async function save() {
    if (!form || problem || readOnly || !dirty || stale || !epoch) return;
    const isNew = selected === addedKey;
    const movedScope = !isNew && entry && entry.scope !== form.scope;
    let savedItem: SnippetItem | null = null;

    const ok = await mutate(async () => {
      if (movedScope && entry) {
        // Apply the edits only at the destination, under the same locks as the move.
        const moved = await api.move({
          expectedEpoch: epoch,
          sourceScope: entry.scope,
          targetScope: form.scope,
          projectId: inspectedProject?.id ?? null,
          spaceId,
          targetProjectId: form.scope === "project" ? inspectedProject?.id ?? null : null,
          targetSpaceId: form.scope === "space" ? spaceId : null,
          id: entry.id,
          expectedRevision: entry.revision,
          restoreId: null,
          restoreRevision: null,
          edits: { title: form.title.trim(), body: form.body, shortcut: form.shortcut },
          replaceShortcut: true,
        });
        savedItem = moved.snippet;
        return { status: moved.status, message: moved.message };
      }

      const reply = await api.save({
        expectedEpoch: epoch,
        scope: form.scope,
        projectId: form.scope === "project" ? inspectedProject?.id ?? null : null,
        spaceId: form.scope === "space" ? spaceId : null,
        id: isNew ? null : form.id,
        title: form.title.trim(),
        body: form.body,
        shortcut: form.shortcut,
        expectedRevision: isNew ? null : form.revision,
        replaceShortcut: true,
      });
      savedItem = reply.snippet;
      return { status: reply.status, message: reply.message };
    }, "Saved.", (status, message) => status === "conflict"
      ? { key: conflict, intent: "warning" }
      : status === "invalid"
        ? { key: "The values were not accepted.", intent: "danger", detail: message ?? null }
        : null);

    if (ok && savedItem) {
      setDraft(null);
      setSelected(itemKey(savedItem));
      setScopeFilter("all");
      setQuery("");
    }
  }

  async function remove() {
    if (!entry || readOnly || stale || !epoch) return;
    const ok = await mutate(
      () => api.delete({
        expectedEpoch: epoch,
        scope: entry.scope,
        projectId: entry.scope === "project" ? inspectedProject?.id ?? null : null,
        spaceId: entry.scope === "space" ? spaceId : null,
        id: entry.id,
        expectedRevision: entry.revision,
        restoreId: null,
        restoreRevision: null,
      }),
      "Removed.", status => status === "conflict" ? { key: conflict, intent: "warning" } : null,
    );
    if (ok) { setSelected(null); setDraft(null); }
  }

  const slotStatus = form?.shortcut
    ? shortcutSlotStatus(items, form.scope, form.shortcut, selected === addedKey ? null : (entry?.scope === form.scope ? form.id : null))
    : null;

  return <SettingsPage
    className="snippet-settings"
    label={t("Snippets")}
    group="Agent & models"
    title="Snippets"
    description="Reusable text inserted into the prompt with a shortcut or from the snippets dialog."
    notice={notice}
    loading={loading}
    busy={busy}
    onReload={() => { setDraft(null); setSelected(selected === addedKey ? null : selected); setNotice(null); reload(); }}
    actions={<Button intent="primary" icon={<AppIcon name="plus" size={15} />} disabled={!listing || busy || dirty} onClick={startNew}>
      {t("New snippet")}
    </Button>}>

    <div className="memory-scope-bar snippet-scope-bar" data-project-id={inspectedProject?.id ?? ""}>
      <label className="memory-scope-picker" htmlFor="settings-snippets-project">
        <span className="memory-scope-label">{t("Project")}</span>
        <HTMLSelect
          id="settings-snippets-project"
          className="memory-project-select"
          value={inspectedProject?.id ?? ""}
          disabled={busy || dirty}
          onChange={event => selectProjectId(event.target.value || null)}>
          <option value="">{t("No project (Space & User only)")}</option>
          {projectChoices.map(item => (
            <option key={item.id} value={item.id}>
              {project && item.id === project.id ? t("{project} (current)", { project: item.name }) : item.name}
            </option>
          ))}
        </HTMLSelect>
      </label>
      {spaceName && <Tag minimal className="memory-scope-space" icon={<AppIcon name="space" size={12} />}>{spaceName}</Tag>}
      <span className="memory-scope-summary">{t("Shortcut override order: Project > Space > Global.")}</span>
    </div>

    {!listing ? <SettingsUnavailable loading={loading} icon="snippet" title="Snippets unavailable" /> : <>
      <SettingsFileLocations files={files} disabled={busy} />

      <div className="snippet-settings-toolbar">
        <SegmentedControl
          small
          value={scopeFilter}
          onValueChange={value => { setScopeFilter(value as "all" | SnippetScope); if (!draft) setSelected(null); }}
          options={[
            { label: t("All scopes"), value: "all" },
            { label: t("Project"), value: "project", disabled: !inspectedProject },
            { label: t("Space"), value: "space", disabled: !spaceId },
            { label: t("Global"), value: "global" },
          ]}
        />
        <InputGroup
          small
          type="search"
          className="snippet-settings-search"
          leftIcon={<AppIcon name="search" size={14} className="bp6-icon" />}
          placeholder={t("Search snippets…")}
          value={query}
          onChange={event => { setQuery(event.target.value); if (!draft) setSelected(null); }}
        />
      </div>

      <div className="settings-editor-layout settings-split" data-setting="snippets.list">
        <CardList compact className="settings-editor-list settings-split-list snippet-settings-list" aria-label={t("Snippets")}>
          {selected === addedKey && (
            <Card interactive selected>
              <span className="settings-editor-name"><strong>{form?.title || t("New snippet")}</strong></span>
              <Tag minimal round intent="warning">{t("Unsaved changes")}</Tag>
            </Card>
          )}
          {filtered.map(item => {
            const key = itemKey(item);
            const isOverridden = item.shortcut !== null && item.effectiveShortcut === null;
            const preview = snippetBodyPreview(item.body, 72);
            return <Card
              key={key}
              interactive={!busy && !dirty}
              selected={!!entry && itemKey(entry) === key}
              className="snippet-settings-row"
              onClick={() => { if (!busy && !dirty) { setNotice(null); setDraft(null); setSelected(key); } }}>
              <div className="snippet-settings-row-main">
                <div className="snippet-settings-row-top">
                  <strong className="snippet-settings-row-title">{item.title}</strong>
                  <span className="snippet-settings-row-tags">
                    {item.shortcut !== null && (
                      <Tag
                        minimal
                        intent={isOverridden ? "none" : "primary"}
                        className={`snippet-key-tag${isOverridden ? " snippet-key-overridden" : ""}`}
                        title={isOverridden && item.overriddenByScope
                          ? t("Overridden by {scope}", { scope: t(scopeLabelKey(item.overriddenByScope)) })
                          : undefined}>
                        Ctrl+{item.shortcut}
                      </Tag>
                    )}
                    <Tag minimal className="snippet-scope-tag" icon={<AppIcon name={scopeIcon(item.scope)} size={11} />}>
                      {t(scopeLabelKey(item.scope))}
                    </Tag>
                  </span>
                </div>
                {preview !== item.title && <span className="snippet-settings-row-preview">{preview}</span>}
              </div>
            </Card>;
          })}
          {filtered.length === 0 && selected !== addedKey && (
            <NonIdealState
              className="snippet-settings-empty"
              icon={<AppIcon name="snippet" size={24} />}
              title={t(items.length === 0 ? "No snippets yet" : "No snippets match.")}
              action={items.length === 0 ? <Button small intent="primary" icon={<AppIcon name="plus" size={14} />} onClick={startNew}>{t("New snippet")}</Button> : undefined}
            />
          )}
        </CardList>

        {form ? (
          <Section
            key={entry ? itemKey(entry) : selected}
            className="settings-editor-form snippet-settings-form settings-split-detail"
            title={selected === addedKey ? t("New snippet") : entry?.title || form.title}
            subtitle={selected === addedKey
              ? t(scopeLabelKey(form.scope))
              : `${t(scopeLabelKey(entry?.scope ?? form.scope))} · ${entry?.id ?? ""}`}>

            {entry?.file && selected !== addedKey && (
              <SectionCard className="settings-editor-file">
                <SettingsFileLocation
                  path={entry.file}
                  platform={files.platform}
                  disabled={busy}
                  onOpen={files.open ? () => files.open!({ kind: "snippet", scope: entry.scope, id: entry.id, part: entry.spaceId ?? undefined }) : undefined}
                  onReveal={() => files.reveal({ kind: "snippet", scope: entry.scope, id: entry.id, part: entry.spaceId ?? undefined })}
                />
              </SectionCard>
            )}

            <SectionCard className="settings-editor-fields snippet-settings-fields">
              <FormGroup label={t("Snippet title")} labelFor="snippet-title" className="settings-editor-wide">
                <InputGroup
                  id="snippet-title"
                  value={form.title}
                  maxLength={80}
                  disabled={readOnly}
                  placeholder={t("Snippet title")}
                  onChange={event => edit({ title: event.target.value })}
                />
              </FormGroup>

              <FormGroup label={t(selected === addedKey ? "Scope" : "Move to scope")}>
                <SegmentedControl
                  small
                  value={form.scope}
                  disabled={readOnly}
                  onValueChange={value => edit({ scope: value as SnippetScope })}
                  options={[
                    { label: t("Project"), value: "project", disabled: !inspectedProject },
                    { label: t("Space"), value: "space", disabled: !spaceId },
                    { label: t("Global"), value: "global" },
                  ]}
                />
              </FormGroup>

              <FormGroup label={t("Shortcut")} labelFor="snippet-shortcut">
                <HTMLSelect
                  id="snippet-shortcut"
                  fill
                  value={form.shortcut === null ? "" : String(form.shortcut)}
                  disabled={readOnly}
                  onChange={event => edit({ shortcut: event.target.value ? Number(event.target.value) : null })}>
                  <option value="">{t("No shortcut")}</option>
                  {[1, 2, 3, 4, 5, 6, 7, 8, 9].map(slot => {
                    const status = shortcutSlotStatus(items, form.scope, slot, selected === addedKey ? null : (entry?.scope === form.scope ? form.id : null));
                    const suffix = status.sameScopeHolder
                      ? ` — ${t("Held by {title}", { title: status.sameScopeHolder.title })}`
                      : status.higherScopeHolder
                        ? ` — ${t("Overridden by {scope}", { scope: t(scopeLabelKey(status.higherScopeHolder.scope)) })}`
                        : "";
                    return <option key={slot} value={slot}>Ctrl+{slot}{suffix}</option>;
                  })}
                </HTMLSelect>
              </FormGroup>

              {slotStatus?.sameScopeHolder && (
                <Callout className="settings-editor-wide" intent="warning" compact icon={<AppIcon name="warning" size={14} className="bp6-icon" />}>
                  {t("This shortcut is already used in this scope. Saving will reassign it.")}
                </Callout>
              )}
              {slotStatus?.higherScopeHolder && !slotStatus.sameScopeHolder && (
                <Callout className="settings-editor-wide" intent="none" compact icon={<AppIcon name="info" size={14} className="bp6-icon" />}>
                  {t("Overridden by {scope}", { scope: `${t(scopeLabelKey(slotStatus.higherScopeHolder.scope))} (${slotStatus.higherScopeHolder.title})` })}
                </Callout>
              )}
            </SectionCard>

            <SectionCard className="snippet-settings-editor">
              <CodeEditor
                language="markdown"
                wrap
                label={t("Snippet text")}
                value={form.body}
                readOnly={readOnly}
                onSave={() => void save()}
                onChange={body => edit({ body })}
              />
            </SectionCard>

            <SectionCard className="settings-editor-footer settings-split-footer">
              {entry?.inherited && <Tag minimal>{t("Read-only")}</Tag>}
              {dirty && entry && !stale && <Tag minimal intent="warning">{t("Unsaved changes")}</Tag>}
              {stale && <span className="settings-editor-problem" role="alert">{t(conflict)}</span>}
              {problem && dirty && <span className="settings-editor-problem" role="alert">{t(problem)}</span>}
              <Button intent="primary" disabled={!dirty || !!problem || readOnly || stale} onClick={() => void save()}>{t("Save")}</Button>
              <Button
                disabled={selected !== addedKey && !dirty || busy}
                onClick={() => {
                  if (selected === addedKey) {
                    setDraft(null);
                    setSelected(filtered[0] ? itemKey(filtered[0]) : null);
                  } else {
                    setDraft(null);
                  }
                }}>
                {t(selected === addedKey ? "Cancel" : "Revert")}
              </Button>
              <span className="settings-editor-spacer" />
              {entry && !entry.inherited && (
                <RemoveButton key={entry.revision} text name={entry.title} disabled={readOnly || stale || dirty} onRemove={() => void remove()} />
              )}
            </SectionCard>
          </Section>
        ) : (
          <Section className="settings-editor-form settings-split-detail snippet-settings-placeholder" title={t("Snippets")}>
            <SectionCard>
              <NonIdealState
                icon={<AppIcon name="snippet" size={32} />}
                title={t(items.length ? "No snippets match." : "No snippets yet")}
                description={t("Create reusable prompt text or select text in the prompt and press Ctrl+Shift+1–9.")}
                action={<Button intent="primary" icon={<AppIcon name="plus" size={14} />} onClick={startNew}>{t("New snippet")}</Button>}
              />
            </SectionCard>
          </Section>
        )}
      </div>
    </>}
  </SettingsPage>;
}