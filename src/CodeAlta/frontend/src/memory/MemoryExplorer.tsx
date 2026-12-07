import { useEffect, useState, type KeyboardEvent } from "react";
import { Button, Card, InputGroup, SegmentedControl, Tag } from "@blueprintjs/core";
import type { MemoryDiagnosticDto, MemoryOverviewResponse, MemoryRecordDto } from "#neoastra";
import { ActivitySpinner } from "../ActivitySpinner";
import { AppIcon } from "../AppIcon";
import type { MessageKey } from "../localization";
import { timelineTime } from "../sessionTime";
import { useShellLanguage } from "../shellLanguage";
import { MemoryDetail } from "./MemoryDetail";
import { memoryTabs, memoryTypes, scopeIcons, scopeName, typeLabels, typeName, type MemoryApi, type MemoryTab, type MemoryTarget } from "./memoryModel";

const tabLabels: Readonly<Record<MemoryTab, MessageKey>> = { all: "All", project: "Project", space: "Space", user: "User", trash: "Trash" };
type Listing = Readonly<{ key: string; items: readonly MemoryRecordDto[]; diagnostics: readonly MemoryDiagnosticDto[]; failed: boolean }>;
const keyOf = (item: MemoryRecordDto) => `${item.bucket}:${item.scope}:${item.id}`;

/**
 * The memories in use, by scope, and the Trash: a list on one side, with a search over their names and texts and a filter
 * by type, and on the other side the memory selected, whole, with what can be done with it. The list is read again
 * whenever the page read its overview again (`revision`).
 */
export function MemoryExplorer({ api, target, overview, revision, busy, canPromote, onNew, onEdit, onPromote, onDelete, onRestore }: {
  api: MemoryApi; target: MemoryTarget; overview: MemoryOverviewResponse;
  /** Changes when the memories may have changed. */
  revision: unknown;
  busy: boolean;
  /** Whether a project is selected, whose instructions a memory can be promoted to. */
  canPromote: boolean;
  onNew: (scope: string) => void;
  onEdit: (item: MemoryRecordDto) => void;
  onPromote: (item: MemoryRecordDto) => void;
  onDelete: (item: MemoryRecordDto) => void;
  onRestore: (item: MemoryRecordDto) => void;
}) {
  const { t, locale } = useShellLanguage();
  const [tab, setTab] = useState<MemoryTab>("all");
  const [type, setType] = useState<string | null>(null);
  const [typed, setTyped] = useState("");
  const [query, setQuery] = useState("");
  const [listing, setListing] = useState<Listing | null>(null);
  const [chosen, setChosen] = useState<string | null>(null);
  // What is typed is searched once the typing rests.
  useEffect(() => {
    const timer = setTimeout(() => setQuery(typed.trim()), 250);
    return () => clearTimeout(timer);
  }, [typed]);
  const trash = tab === "trash";
  const key = JSON.stringify([target.expectedEpoch, target.spaceId, target.projectId, tab, type, trash ? "" : query]);
  useEffect(() => {
    const controller = new AbortController();
    void api.list({ ...target, scope: tab === "all" || trash ? null : tab, type, bucket: trash ? "trash" : "active", query: trash || !query ? null : query },
      { signal: controller.signal, timeoutMilliseconds: 20_000 }).then(value => {
      if (!controller.signal.aborted) setListing({ key, items: value.status === "ok" ? value.items : [], diagnostics: value.status === "ok" ? value.diagnostics : [], failed: value.status !== "ok" });
    }, () => { if (!controller.signal.aborted) setListing({ key, items: [], diagnostics: [], failed: true }); });
    return () => controller.abort();
    // The key names everything the read depends on; the revision asks for it again.
  }, [api, key, revision]);
  const current = listing?.key === key ? listing : null;
  // A list that is read again keeps what it showed: the rows do not blink away.
  const shown = current ?? listing;
  // In the Trash the filter is applied here: the host lists everything it holds there.
  const items = shown ? shown.items.filter(item => (!type || item.type === type) && (!trash || !query || `${item.name}\n${item.description}\n${item.body}`.toLowerCase().includes(query.toLowerCase()))) : [];
  // The memory shown: the one chosen while it is listed, else the first of the list.
  const selected = items.find(item => keyOf(item) === chosen) ?? items[0] ?? null;
  const newScope = tab === "space" || tab === "user" ? tab : overview.projectKey ? "project" : "user";
  // Up and Down move through the list, as in a list of files.
  function moveSelection(event: KeyboardEvent<HTMLUListElement>) {
    const at = selected ? items.indexOf(selected) : -1;
    const next = event.key === "ArrowDown" ? at + 1 : event.key === "ArrowUp" ? at - 1 : event.key === "Home" ? 0 : event.key === "End" ? items.length - 1 : null;
    if (next === null || next < 0 || next >= items.length) return;
    event.preventDefault();
    setChosen(keyOf(items[next]));
    event.currentTarget.querySelectorAll<HTMLElement>(".memory-row")[next]?.focus();
  }

  return <Card className="appearance-settings memory-explorer" aria-labelledby="settings-memory-explorer-title" data-setting="memory.memories">
    <div className="memory-explorer-heading">
      <h2 id="settings-memory-explorer-title">{t("Memories")}</h2>
      {!current && <ActivitySpinner size={13} />}
      <span className="memory-spacer" />
      <Button size="small" intent="primary" icon={<AppIcon name="plus" size={14} />} disabled={busy || trash} onClick={() => onNew(newScope)}>{t("New memory")}</Button>
    </div>
    <div className="memory-toolbar">
      <SegmentedControl className="memory-scopes" size="small" aria-label={t("Scope")} value={tab} onValueChange={value => setTab(value as MemoryTab)}
        options={memoryTabs.map(value => ({ value, label: value === "trash" && overview.trashCount > 0 ? `${t(tabLabels[value])} (${overview.trashCount})` : t(tabLabels[value]) }))} />
      <InputGroup className="memory-search" type="search" leftIcon={<AppIcon name="search" size={14} className="bp6-icon" />} value={typed} placeholder={t("Search memories")}
        aria-label={t("Search memories")} onChange={event => setTyped(event.target.value)} />
    </div>
    <div className="memory-type-filter" role="group" aria-label={t("Filter by type")}>
      <Button size="small" variant="minimal" className="memory-type-pill" aria-pressed={type === null} active={type === null} onClick={() => setType(null)}>{t("All types")}</Button>
      {memoryTypes.map(value => <Button key={value} size="small" variant="minimal" className="memory-type-pill" data-type={value} aria-pressed={type === value}
        active={type === value} onClick={() => setType(current => current === value ? null : value)}>{t(typeLabels[value])}</Button>)}
    </div>
    {trash && <p className="settings-field-help">{t("A deleted memory stays here for 30 days, then it is removed from this computer.")}</p>}
    {shown?.diagnostics.map(diagnostic => <p key={`${diagnostic.code}:${diagnostic.path ?? ""}`} className="memory-diagnostic" role="note" title={diagnostic.path ?? undefined}>
      <AppIcon name="warning" size={13} /><span>{diagnostic.message}</span>{diagnostic.path && <code><bdi>{diagnostic.path}</bdi></code>}</p>)}
    {!shown ? <p className="memory-empty" role="status">{t("Loading…")}</p>
      : shown.failed ? <p className="memory-empty" role="alert">{t("The memories could not be read.")}</p>
      : items.length === 0 ? <p className="memory-empty">{t(trash ? "The Trash is empty." : query || type ? "No memory matches." : "Nothing is remembered here yet.")}</p>
      : <div className="memory-browser" data-memory-list={tab}>
        <ul className="memory-rows" aria-label={t("Memories")} onKeyDown={moveSelection}>
          {items.map(item => {
            const modified = timelineTime(item.modified, locale);
            const active = item === selected;
            return <li key={keyOf(item)}>
              <button type="button" className="memory-row" aria-current={active || undefined} tabIndex={active ? 0 : -1} data-memory-id={item.id} data-memory-scope={item.scope}
                data-memory-type={item.type} data-memory-origin={item.origin} onClick={() => setChosen(keyOf(item))}>
                <span className="memory-row-name" title={item.name}>{item.name}</span>
                <span className="memory-row-facts">
                  <Tag minimal round className="memory-type" data-type={item.type}>{typeName(item.type, t)}</Tag>
                  {(tab === "all" || trash) && <span className="memory-row-scope" title={scopeName(item.scope, t)}><AppIcon name={scopeIcons[item.scope] ?? "folder"} size={12} />{scopeName(item.scope, t)}</span>}
                  {item.promotedTo && <span className="memory-row-promoted" title={t("Promoted to {path}", { path: item.promotedTo })}><AppIcon name="arrowUp" size={12} /></span>}
                  <time dateTime={modified.dateTime} title={modified.title}>{modified.label}</time>
                </span>
                {item.description && <span className="memory-row-description">{item.description}</span>}
              </button>
            </li>;
          })}
        </ul>
        {selected && <MemoryDetail key={keyOf(selected)} item={selected} actions={trash
          ? <Button size="small" className="memory-restore" icon={<AppIcon name="rewind" size={14} />} disabled={busy} onClick={() => onRestore(selected)}>{t("Restore")}</Button>
          : <>
            <Button size="small" className="memory-edit" icon={<AppIcon name="edit" size={14} />} disabled={busy} onClick={() => onEdit(selected)}>{t("Edit")}</Button>
            <Button size="small" className="memory-promote-open" icon={<AppIcon name="arrowUp" size={14} />} disabled={busy || !canPromote}
              title={t(canPromote ? "Promote to the instructions of the project…" : "Select a project to promote a memory to its instructions.")} onClick={() => onPromote(selected)}>{t("Promote…")}</Button>
            <Button size="small" variant="minimal" intent="danger" className="memory-delete" icon={<AppIcon name="trash" size={14} />} disabled={busy}
              aria-label={t("Move {name} to the Trash", { name: selected.name })} title={t("Move to the Trash")} onClick={() => onDelete(selected)} />
          </>} />}
      </div>}
  </Card>;
}
