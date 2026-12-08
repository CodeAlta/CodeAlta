import { Fragment, useEffect, useMemo, useState, type KeyboardEvent } from "react";
import { Button, Card, Checkbox, HTMLSelect, InputGroup, SegmentedControl, Tag } from "@blueprintjs/core";
import type { MemoryDiagnosticDto, MemoryOverviewResponse, MemoryRecordDto } from "#neoastra";
import { ActivitySpinner } from "../ActivitySpinner";
import { AppIcon } from "../AppIcon";
import type { MessageKey } from "../localization";
import { compactSessionTime } from "../sessionTime";
import { useShellLanguage } from "../shellLanguage";
import { MemoryDetail } from "./MemoryDetail";
import { groupingLabels, groupMemories, groupName, memoryGroupings, memorySorts, memoryTabs, memoryTypes, scopeIcons, scopeName, sortLabels, sortMemories, typeLabels, typeName,
  type MemoryApi, type MemoryGrouping, type MemorySort, type MemoryTab, type MemoryTarget } from "./memoryModel";
import { useChecked } from "./MemoryTriage";

const tabLabels: Readonly<Record<MemoryTab, MessageKey>> = { all: "All", project: "Project", space: "Space", user: "User", trash: "Trash" };
// What was read: `key` names the request whole, `source` where it reads (the host, the space, the project and the tab).
type Listing = Readonly<{ key: string; source: string; items: readonly MemoryRecordDto[]; diagnostics: readonly MemoryDiagnosticDto[]; failed: boolean }>;
const keyOf = (item: MemoryRecordDto) => `${item.bucket}:${item.scope}:${item.id}`;
// The order of a search, which the host ranks: offered while one is shown.
const ranking = "relevance";

/**
 * The memories in use, by scope, and the Trash: a list on one side, with a search over their names and texts, a filter
 * by type, an order and groups that fold, and on the other side the memory selected, whole, with what can be done with
 * it. The rows that are checked are moved to the Trash, or restored from it, together. The list keeps its height and
 * scrolls, so that hundreds of memories leave the page as short as a few. It is read again whenever the page read its
 * overview again (`revision`).
 */
export function MemoryExplorer({ api, target, overview, revision, projectName = null, busy, canPromote, onNew, onEdit, onPromote, onDelete, onRestore, onDeleteBatch, onRestoreBatch }: {
  api: MemoryApi; target: MemoryTarget; overview: MemoryOverviewResponse;
  /** Changes when the memories may have changed. */
  revision: unknown;
  /** Display name of the project currently inspected; null when browsing Space and User memories only. */
  projectName?: string | null;
  busy: boolean;
  /** Whether a project is selected, whose instructions a memory can be promoted to. */
  canPromote: boolean;
  onNew: (scope: string) => void;
  onEdit: (item: MemoryRecordDto) => void;
  onPromote: (item: MemoryRecordDto) => void;
  onDelete: (item: MemoryRecordDto) => void;
  onRestore: (item: MemoryRecordDto) => void;
  onDeleteBatch: (items: readonly MemoryRecordDto[]) => void;
  onRestoreBatch: (items: readonly MemoryRecordDto[]) => void;
}) {
  const { t, locale } = useShellLanguage();
  const [tab, setTab] = useState<MemoryTab>("all");
  const [type, setType] = useState<string | null>(null);
  const [typed, setTyped] = useState("");
  const [query, setQuery] = useState("");
  const [listing, setListing] = useState<Listing | null>(null);
  const [chosen, setChosen] = useState<string | null>(null);
  const [sort, setSort] = useState<MemorySort>("updated");
  // The search the user chose an order for: any other search is shown as the host ranked it.
  const [sortedSearch, setSortedSearch] = useState<string | null>(null);
  const [grouping, setGrouping] = useState<MemoryGrouping>("none");
  const [folded, setFolded] = useState<ReadonlySet<string>>(() => new Set());
  // What is typed is searched once the typing rests.
  useEffect(() => {
    const timer = setTimeout(() => setQuery(typed.trim()), 250);
    return () => clearTimeout(timer);
  }, [typed]);
  const trash = tab === "trash";
  const source = JSON.stringify([target.expectedEpoch, target.spaceId, target.projectId, tab]);
  const key = JSON.stringify([source, type, trash ? "" : query]);
  useEffect(() => {
    const controller = new AbortController();
    void api.list({ ...target, scope: tab === "all" || trash ? null : tab, type, bucket: trash ? "trash" : "active", query: trash || !query ? null : query },
      { signal: controller.signal, timeoutMilliseconds: 20_000 }).then(value => {
      if (!controller.signal.aborted) setListing({ key, source, items: value.status === "ok" ? value.items : [], diagnostics: value.status === "ok" ? value.diagnostics : [], failed: value.status !== "ok" });
    }, () => { if (!controller.signal.aborted) setListing({ key, source, items: [], diagnostics: [], failed: true }); });
    return () => controller.abort();
    // The key names everything the read depends on; the revision asks for it again.
  }, [api, key, revision]);
  const current = listing?.key === key ? listing : null;
  // A list that is read again, or filtered, keeps what it showed: the rows do not blink away. The rows of another tab,
  // space, project or host are not kept: they are not the memories asked for, and nothing is done to them.
  const shown = current ?? (listing?.source === source ? listing : null);
  // Nothing is changed while the rows shown are not the answer to what is asked.
  const waiting = busy || !current;
  const searching = !trash && !!query;
  const ranked = searching && sortedSearch !== query;
  const { items, groups } = useMemo(() => {
    // In the Trash the filter is applied here: the host lists everything it holds there.
    const listed = shown ? shown.items.filter(item => (!type || item.type === type) && (!trash || !query || `${item.name}\n${item.description}\n${item.body}`.toLowerCase().includes(query.toLowerCase()))) : [];
    const ordered = ranked ? listed : sortMemories(listed, sort, locale);
    return { items: ordered, groups: groupMemories(ordered, grouping) };
  }, [shown, type, trash, query, ranked, sort, grouping, locale]);
  const foldKey = (group: string) => `${grouping}:${group}`;
  // The rows drawn: those of the groups that are not folded.
  const rows = groups.flatMap(group => folded.has(foldKey(group.key)) ? [] : group.items);
  // The memory shown: the one chosen while it is listed, else the first row.
  const selected = items.find(item => keyOf(item) === chosen) ?? rows[0] ?? null;
  const keys = useMemo(() => items.map(keyOf), [items]);
  const picks = useChecked(keys);
  const picked = items.filter(item => picks.has(keyOf(item)));
  const newScope = tab === "space" || tab === "user" ? tab : overview.projectKey ? "project" : "user";
  // Up and Down move through the rows, as in a list of files.
  function moveSelection(event: KeyboardEvent<HTMLUListElement>) {
    const at = selected ? rows.indexOf(selected) : -1;
    const next = event.key === "ArrowDown" ? at + 1 : event.key === "ArrowUp" ? at - 1 : event.key === "Home" ? 0 : event.key === "End" ? rows.length - 1 : null;
    if (next === null || next < 0 || next >= rows.length) return;
    event.preventDefault();
    setChosen(keyOf(rows[next]));
    event.currentTarget.querySelectorAll<HTMLElement>(".memory-row")[next]?.focus();
  }
  const fold = (group: string) => setFolded(current => { const next = new Set(current); if (!next.delete(group)) next.add(group); return next; });

  return <Card className="appearance-settings memory-explorer" aria-labelledby="settings-memory-explorer-title" data-setting="memory.memories">
    <div className="memory-explorer-heading">
      <h2 id="settings-memory-explorer-title">{t("Memories")}</h2>
      {projectName && <Tag minimal className="memory-explorer-project" icon={<AppIcon name="folder" size={12} />}>{projectName}</Tag>}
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
      : <>
        <div className="memory-list-bar" data-picked={picked.length || undefined}>
          <Checkbox className="memory-check memory-select-all" checked={picked.length === items.length} indeterminate={picked.length > 0 && picked.length < items.length} disabled={waiting}
            label={picked.length > 0 ? t("{selected} of {count} selected", { selected: picked.length, count: items.length }) : t("Select all ({count})", { count: items.length })}
            onChange={() => picks.set(keys, picked.length < items.length)} />
          {picked.length > 0 && <>
            <Button size="small" variant="minimal" className="memory-bulk-clear" disabled={waiting} onClick={() => picks.set(keys, false)}>{t("Clear")}</Button>
            {trash ? <Button size="small" className="memory-bulk-restore" icon={<AppIcon name="rewind" size={14} />} disabled={waiting} onClick={() => onRestoreBatch(picked)}>{t("Restore {count}", { count: picked.length })}</Button>
              : <Button size="small" intent="danger" variant="outlined" className="memory-bulk-delete" icon={<AppIcon name="trash" size={14} />} disabled={waiting}
                onClick={() => onDeleteBatch(picked)}>{t("Move {count} to Trash", { count: picked.length })}</Button>}
          </>}
          <span className="memory-spacer" />
          <label className="memory-list-option">{t("Sort by")}
            <HTMLSelect className="memory-sort" value={ranked ? ranking : sort} onChange={event => {
              const value = event.target.value;
              if (value === ranking) { setSortedSearch(null); return; }
              setSort(value as MemorySort);
              if (searching) setSortedSearch(query);
            }}>
              {searching && <option value={ranking}>{t("Best match")}</option>}
              {memorySorts.map(value => <option key={value} value={value}>{t(sortLabels[value])}</option>)}
            </HTMLSelect></label>
          <label className="memory-list-option">{t("Group by")}
            <HTMLSelect className="memory-grouping" value={grouping} onChange={event => setGrouping(event.target.value as MemoryGrouping)}>
              {memoryGroupings.map(value => <option key={value} value={value}>{t(groupingLabels[value])}</option>)}
            </HTMLSelect></label>
        </div>
        <div className="memory-browser" data-memory-list={tab}>
          <ul className="memory-rows" aria-label={t("Memories")} onKeyDown={moveSelection}>
            {groups.map(group => {
              const open = !folded.has(foldKey(group.key));
              const groupKeys = group.items.map(keyOf);
              const checked = groupKeys.filter(picks.has).length;
              const name = grouping === "none" ? "" : groupName(grouping, group.key, t);
              return <Fragment key={group.key}>
                {grouping !== "none" && <li className="memory-group" data-memory-group={group.key}>
                  <Checkbox className="memory-check" checked={checked === groupKeys.length} indeterminate={checked > 0 && checked < groupKeys.length} disabled={waiting}
                    aria-label={t("Select {name}", { name })} onChange={() => picks.set(groupKeys, checked < groupKeys.length)} />
                  <button type="button" className="memory-group-toggle" aria-expanded={open} onClick={() => fold(foldKey(group.key))}>
                    <AppIcon name={open ? "chevronDown" : "chevronRight"} size={13} /><span className="memory-group-name">{name}</span>
                    <Tag minimal round className="memory-group-count">{group.items.length}</Tag>
                  </button>
                </li>}
                {open && group.items.map(item => {
                  // How long ago it changed, in a few characters: the name keeps the line, and the memory shown says the date.
                  const modified = compactSessionTime(item.modified, locale);
                  const active = item === selected;
                  return <li key={keyOf(item)} className="memory-row-item">
                    <Checkbox className="memory-check" checked={picks.has(keyOf(item))} disabled={waiting} aria-label={t("Select {name}", { name: item.name })} onChange={() => picks.toggle(keyOf(item))} />
                    <button type="button" className="memory-row" aria-current={active || undefined} tabIndex={active ? 0 : -1} data-memory-id={item.id} data-memory-scope={item.scope}
                      data-memory-type={item.type} data-memory-origin={item.origin} onClick={() => setChosen(keyOf(item))}>
                      <span className="memory-row-name" title={item.name}>{item.name}</span>
                      <time dateTime={modified.dateTime} title={modified.title}>{modified.label}</time>
                      <span className="memory-row-facts">
                        <Tag minimal round className="memory-type" data-type={item.type}>{typeName(item.type, t)}</Tag>
                        {(tab === "all" || trash) && <span className="memory-row-scope" title={scopeName(item.scope, t)}><AppIcon name={scopeIcons[item.scope] ?? "folder"} size={12} />{scopeName(item.scope, t)}</span>}
                        {item.promotedTo && <span className="memory-row-promoted" title={t("Promoted to {path}", { path: item.promotedTo })}><AppIcon name="arrowUp" size={12} /></span>}
                        {item.description && <span className="memory-row-description">{item.description}</span>}
                      </span>
                    </button>
                  </li>;
                })}
              </Fragment>;
            })}
          </ul>
          {selected && <MemoryDetail key={keyOf(selected)} item={selected} actions={trash
            ? <Button size="small" className="memory-restore" icon={<AppIcon name="rewind" size={14} />} disabled={waiting} onClick={() => onRestore(selected)}>{t("Restore")}</Button>
            : <>
              <Button size="small" className="memory-edit" icon={<AppIcon name="edit" size={14} />} disabled={waiting} onClick={() => onEdit(selected)}>{t("Edit")}</Button>
              <Button size="small" className="memory-promote-open" icon={<AppIcon name="arrowUp" size={14} />} disabled={waiting || !canPromote}
                title={t(canPromote ? "Promote to the instructions of the project…" : "Select a project to promote a memory to its instructions.")} onClick={() => onPromote(selected)}>{t("Promote…")}</Button>
              <Button size="small" variant="minimal" intent="danger" className="memory-delete" icon={<AppIcon name="trash" size={14} />} disabled={waiting}
                aria-label={t("Move {name} to the Trash", { name: selected.name })} title={t("Move to the Trash")} onClick={() => onDelete(selected)} />
            </>} />}
        </div>
      </>}
  </Card>;
}
