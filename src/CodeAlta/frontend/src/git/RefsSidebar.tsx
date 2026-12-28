import { useMemo, useState, type KeyboardEvent, type MouseEvent, type ReactNode } from "react";
import { Button, InputGroup } from "@blueprintjs/core";
import type { ProjectGitBranch, ProjectGitRemoteBranch, ProjectGitStash, ProjectGitTag } from "#neoastra";
import { ActivitySpinner } from "../ActivitySpinner";
import { AppIcon, type IconName } from "../AppIcon";
import type { MessageKey } from "../localization";
import type { SessionMenuEntry } from "../SessionTabMenu";
import { compactSessionTime } from "../sessionTime";
import { useShellLanguage } from "../shellLanguage";
import type { Worktree } from "../worktrees/worktrees";
import { branchMenu, remoteBranchMenu, remoteMenu, stashMenu, tagMenu, worktreeMenu, type GitContext } from "./gitCommands";
import { filterNames, headRef, nameTree, remoteRef, splitRemoteBranch, tagRef, type GitPreferences, type NameRow } from "./gitModel";

/** The most rows a section shows: a longer one is narrowed with the filter. */
const rowLimit = 400;

/** How far a branch is from the one it follows. */
export function Track({ branch }: { branch: Pick<ProjectGitBranch, "ahead" | "behind" | "gone" | "upstream"> }) {
  const { t } = useShellLanguage();
  if (branch.gone) return <span className="git-track" data-gone="true" title={t("{upstream} was deleted on the remote", { upstream: branch.upstream ?? "" })}>{t("gone")}</span>;
  if (!branch.ahead && !branch.behind) return null;
  return <span className="git-track" title={[branch.ahead ? t("{count} to push", { count: branch.ahead }) : "", branch.behind ? t("{count} to pull", { count: branch.behind }) : ""].filter(Boolean).join("\n")}>
    {!!branch.ahead && <span>↑{branch.ahead}</span>}{!!branch.behind && <span>↓{branch.behind}</span>}</span>;
}

/**
 * What the repository has beside its commits: branches, worktrees, remotes, stashes and tags. A press on one shows its
 * commit in the history, a double press checks a branch out, and everything else is in its menu.
 */
export function RefsSidebar({ context, preferences, update, checkout, selected, shownRef, onJump, onStash, onMenu }: {
  context: GitContext; preferences: GitPreferences; update: (change: Partial<GitPreferences>) => void;
  /** The worktree that is shown; null for the folder of the project. */
  checkout: (worktree: Worktree) => boolean;
  /** The commit that is selected in the history. */
  selected: string | null;
  /** The branch the history is narrowed to, by its full name. */
  shownRef: string | null;
  onJump: (commit: string, reference: string, label: string) => void; onStash: (stash: ProjectGitStash) => void;
  onMenu: (items: SessionMenuEntry[], title: string, at: Readonly<{ x: number; y: number }>, anchor: HTMLElement) => void;
}) {
  const { t, locale } = useShellLanguage();
  const { overview, worktrees, open } = context;
  const [filter, setFilter] = useState("");
  const [current, setCurrent] = useState<string | null>(null);
  // While a row has the keyboard the tree itself is no stop of Tab: going back from a row leaves the tree.
  const [within, setWithin] = useState(false);
  const filtering = !!filter.trim();
  const closed = useMemo(() => new Set(preferences.closed), [preferences.closed]);
  const toggle = (key: string) => update({ closed: closed.has(key) ? preferences.closed.filter(item => item !== key) : [...preferences.closed, key] });
  const none = useMemo(() => new Set<string>(), []);
  const folders = filtering ? none : closed;
  // The branch that is checked out comes first, under its whole name: among many it would be deep in a folder that is closed.
  const checkedOut = filtering ? undefined : overview.branches.find(branch => branch.current);
  const branches = useMemo(() => nameTree(filterNames(overview.branches, filter).filter(branch => branch !== checkedOut), folders, "branches:"), [overview.branches, checkedOut, filter, folders]);
  const remoteNames = useMemo(() => overview.remotes.map(remote => remote.name), [overview.remotes]);
  const remoteRows = useMemo(() => {
    const groups = new Map<string, { name: string; branch: ProjectGitRemoteBranch }[]>(remoteNames.map(name => [name, []]));
    for (const branch of filterNames(overview.remoteBranches, filter)) {
      const { remote, branch: name } = splitRemoteBranch(branch.name, remoteNames);
      const list = groups.get(remote);
      if (list) list.push({ name, branch }); else groups.set(remote, [{ name, branch }]);
    }
    return [...groups].map(([remote, list]) => ({ remote, count: list.length, rows: nameTree(list, folders, `remote:${remote}/`) }));
  }, [overview.remoteBranches, remoteNames, filter, folders]);
  const tags = useMemo(() => [...filterNames(overview.tags, filter)].sort((a, b) => (b.time ?? "").localeCompare(a.time ?? "") || b.name.localeCompare(a.name, "en", { numeric: true })), [overview.tags, filter]);
  const trees = filterNames(worktrees, filter), stashes = filterNames(overview.stashes.map(stash => ({ name: stash.message, stash })), filter);

  // One row of the sidebar: what a press, a second press and its menu do.
  function row({ key, icon, name, title, depth = 0, active = false, marked = false, muted = false, extra, menu, onPress, onOpen }: {
    key: string; icon: IconName; name: string; title: string; depth?: number; active?: boolean; marked?: boolean; muted?: boolean; extra?: ReactNode; menu: () => SessionMenuEntry[]; onPress: () => void; onOpen?: () => void;
  }) {
    const show = (event: MouseEvent<HTMLElement>, at: Readonly<{ x: number; y: number }>) => { event.preventDefault(); event.stopPropagation(); setCurrent(key); onMenu(menu(), name, at, event.currentTarget.closest<HTMLElement>(".git-refs-row")!); };
    return <div key={key} role="treeitem" aria-level={depth + 2} aria-selected={active} tabIndex={-1} className="git-refs-row" data-row={key} data-current={marked || undefined} data-muted={muted || undefined} style={{ paddingLeft: 12 + depth * 14 }}
      title={title} onClick={() => { setCurrent(key); onPress(); }} onDoubleClick={onOpen} onContextMenu={event => show(event, { x: event.clientX, y: event.clientY })}
      onKeyDown={event => {
        if (event.key === "Enter" || event.key === " ") { event.preventDefault(); (event.key === "Enter" && event.ctrlKey ? onOpen ?? onPress : onPress)(); }
        else if (event.key === "ContextMenu" || event.key === "F10" && event.shiftKey) {
          event.preventDefault();
          const box = event.currentTarget.getBoundingClientRect();
          onMenu(menu(), name, { x: box.left + 24, y: box.bottom }, event.currentTarget);
        }
      }}>
      <AppIcon name={icon} size={13} /><span className="git-refs-name">{name}</span>{extra}
      <button type="button" className="git-refs-more" tabIndex={-1} aria-label={t("Actions of {name}", { name })} title={t("Actions of {name}", { name })}
        onClick={event => { const box = event.currentTarget.getBoundingClientRect(); show(event, { x: box.left, y: box.bottom + 2 }); }} onDoubleClick={event => event.stopPropagation()}><AppIcon name="ellipsis" size={14} /></button>
    </div>;
  }
  function folder(item: Extract<NameRow<unknown>, { kind: "folder" }>, base = 0) {
    return <button type="button" key={item.key} role="treeitem" aria-level={base + item.depth + 2} aria-expanded={!item.closed} tabIndex={-1} className="git-refs-row git-refs-folder" data-row={item.key} style={{ paddingLeft: 12 + (base + item.depth) * 14 }}
      onClick={() => { setCurrent(item.key); toggle(item.key); }}><AppIcon name={item.closed ? "chevronRight" : "chevronDown"} size={13} /><span className="git-refs-name">{item.name}</span><span className="git-refs-count">{item.count}</span></button>;
  }
  const branchRow = (branch: ProjectGitBranch, name: string, depth: number) => {
    const elsewhere = !!branch.worktree && !branch.current;
    return row({ key: `branch:${branch.name}`, icon: branch.current ? "check" : elsewhere ? "worktree" : "branch", name, depth, active: selected === branch.commit && (shownRef === null || shownRef === headRef(branch.name)), marked: branch.current,
      title: [branch.name, branch.upstream ? t("Follows {upstream}", { upstream: branch.upstream }) : "", elsewhere ? t("Checked out in {path}", { path: branch.worktree! }) : ""].filter(Boolean).join("\n"), extra: <Track branch={branch} />,
      menu: () => branchMenu(context, branch), onPress: () => onJump(branch.commit, headRef(branch.name), branch.name), onOpen: branch.current || elsewhere ? undefined : () => context.checkOut(branch.name) });
  };
  const remoteBranchRow = (item: { name: string; branch: ProjectGitRemoteBranch }, name: string, depth: number) => row({ key: `remote:${item.branch.name}`, icon: "branch", name, depth, active: selected === item.branch.commit && shownRef === remoteRef(item.branch.name),
    title: item.branch.name, menu: () => remoteBranchMenu(context, item.branch), onPress: () => onJump(item.branch.commit, remoteRef(item.branch.name), item.branch.name) });

  function section(key: string, label: MessageKey, count: number, content: () => ReactNode, add?: Readonly<{ label: MessageKey; onPress: () => void; disabled?: boolean }>, empty?: MessageKey) {
    const shut = closed.has(key) && !filtering;
    if (filtering && !count) return null;
    return <section key={key} className="git-refs-section" role="group" aria-label={t(label)}>
      <div className="git-refs-heading">
        <button type="button" role="treeitem" aria-level={1} aria-expanded={!shut} tabIndex={-1} data-row={key} onClick={() => { setCurrent(key); toggle(key); }}><AppIcon name={shut ? "chevronRight" : "chevronDown"} size={13} />
          <span>{t(label)}</span><span className="git-refs-count">{count}</span></button>
        {add && <Button variant="minimal" size="small" icon={<AppIcon name="plus" size={13} />} disabled={add.disabled} aria-label={t(add.label)} title={t(add.label)} onClick={add.onPress} />}
      </div>
      {!shut && (count || !empty ? content() : <p className="git-refs-empty">{t(empty)}</p>)}
    </section>;
  }
  const more = (count: number) => count > rowLimit && <p className="git-refs-empty">{t("{count} more: narrow them with the filter.", { count: count - rowLimit })}</p>;

  // The arrows go through the rows in the order they are shown; left and right close and open.
  function keyDown(event: KeyboardEvent<HTMLElement>) {
    if (event.defaultPrevented || event.ctrlKey || event.metaKey || event.altKey) return;
    const items = [...event.currentTarget.querySelectorAll<HTMLElement>('[role="treeitem"]')];
    const at = items.indexOf(document.activeElement as HTMLElement);
    const expanded = items[at]?.getAttribute("aria-expanded");
    if (event.key === "ArrowRight" && expanded === "false" || event.key === "ArrowLeft" && expanded === "true") { event.preventDefault(); items[at].click(); return; }
    const next = event.key === "ArrowDown" ? at + 1 : event.key === "ArrowUp" ? at - 1 : event.key === "Home" ? 0 : event.key === "End" ? items.length - 1 : null;
    if (next === null) return;
    event.preventDefault();
    const item = items[Math.min(items.length - 1, Math.max(0, next))];
    if (item) { setCurrent(item.dataset.row ?? null); item.focus(); }
  }

  const head = overview.head;
  return <div className="git-refs">
    <div className="git-refs-filter"><InputGroup size="small" type="search" leftIcon={<AppIcon name="search" size={14} className="bp6-icon" />} placeholder={t("Filter branches, tags…")} aria-label={t("Filter branches, tags…")} value={filter} onValueChange={setFilter}
      onKeyDown={event => { if (event.key === "Escape" && filter) { event.stopPropagation(); setFilter(""); } }} /></div>
    <div className="git-refs-tree" role="tree" tabIndex={within ? -1 : 0} aria-label={t("Branches, worktrees, remotes, stashes and tags")} onKeyDown={keyDown}
      // The keyboard comes in where it was, or at the branch that is checked out.
      onBlur={event => { if (!event.currentTarget.contains(event.relatedTarget)) setWithin(false); }}
      onFocus={event => { setWithin(true); if (event.target === event.currentTarget) ((current && event.currentTarget.querySelector<HTMLElement>(`[data-row="${CSS.escape(current)}"]`)) || event.currentTarget.querySelector<HTMLElement>("[data-current]") || event.currentTarget.querySelector<HTMLElement>('[role="treeitem"]'))?.focus(); }}>
      {overview.truncated && <p className="git-refs-warning"><AppIcon name="warning" size={13} />{t("The repository has too many branches and tags to list them all: some are missing here.")}</p>}
      {section("branches", "Branches", filterNames(overview.branches, filter).length, () => <>
        {overview.detached && head && !filtering && row({ key: "head", icon: "check", name: "HEAD", marked: true, title: t("The checkout is at this commit, on no branch"), extra: <code>{overview.branch}</code>, menu: () => [
          { key: "branch", label: t("Create a branch here…"), icon: "branchPlus", onSelect: () => open({ kind: "branch", target: head, label: "HEAD" }) }], onPress: () => onJump(head, head, "HEAD") })}
        {checkedOut && branchRow(checkedOut, checkedOut.name, 0)}
        {branches.slice(0, rowLimit).map(item => item.kind === "folder" ? folder(item) : branchRow(item.item, item.name, item.depth))}{more(branches.length)}</>,
        { label: "Create a branch…", disabled: !head, onPress: () => open({ kind: "branch", target: null, label: overview.branch ?? "HEAD" }) }, "The repository has no branch yet.")}
      {section("worktrees", "Worktrees", trees.length, () => trees.map(worktree => row({ key: `worktree:${worktree.path}`, icon: worktree.main ? "folder" : "worktree", name: worktree.name, marked: checkout(worktree), muted: worktree.missing,
        title: `${worktree.path}${worktree.branch ? `\n${t("Branch {branch}", { branch: worktree.branch })}` : ""}${worktree.missing ? `\n${t("The folder is gone.")}` : ""}${worktree.locked ? `\n${t("Locked")}` : ""}`,
        extra: worktree.busy ? <span className="git-refs-busy" title={t("A session is working here")}><ActivitySpinner size={11} /></span> : <small>{worktree.missing ? t("Folder gone") : worktree.branch === worktree.name ? "" : worktree.branch ?? worktree.head}</small>,
        menu: () => worktreeMenu(context, worktree, checkout(worktree)), onPress: () => { if (!worktree.missing) context.showWorktree(worktree); } })),
        { label: "Create a worktree…", disabled: !head || !context.canAddWorktree, onPress: () => open({ kind: "worktree", branch: null, base: null, label: null }) })}
      {section("remotes", "Remotes", filtering ? remoteRows.filter(group => group.count).length : remoteRows.length, () => remoteRows.filter(group => !filtering || group.count).map(({ remote, count, rows }) => {
        const key = `remote:${remote}`, shut = closed.has(key) && !filtering, known = overview.remotes.find(item => item.name === remote);
        return <div key={key} role="none">
          {known ? row({ key, icon: shut ? "chevronRight" : "chevronDown", name: remote, title: known.url, extra: <span className="git-refs-count">{count}</span>, menu: () => remoteMenu(context, known), onPress: () => toggle(key) }) : null}
          {!shut && rows.slice(0, rowLimit).map(item => item.kind === "folder" ? folder(item, 1) : remoteBranchRow(item.item, item.name, item.depth + 1))}{!shut && more(rows.length)}</div>;
      }), { label: "Add a remote…", onPress: () => open({ kind: "remote", name: null, url: "" }) }, "The repository has no remote.")}
      {section("stashes", "Stashes", stashes.length, () => stashes.map(({ stash }) => row({ key: `stash:${stash.commit}`, icon: "archive", name: stash.message, title: stash.message, active: selected === stash.commit,
        extra: <small>{compactSessionTime(stash.time, locale).label}</small>, menu: () => stashMenu(context, stash), onPress: () => onStash(stash) })), { label: "Stash the changes…", disabled: !head || overview.busy, onPress: () => open({ kind: "stash" }) }, "No stash.")}
      {section("tags", "Tags", tags.length, () => <>{tags.slice(0, rowLimit).map((tag: ProjectGitTag) => row({ key: `tag:${tag.name}`, icon: "tag", name: tag.name, title: tag.name, active: selected === tag.commit,
        extra: <small>{compactSessionTime(tag.time, locale).label}</small>, menu: () => tagMenu(context, tag), onPress: () => onJump(tag.commit, tagRef(tag.name), tag.name) }))}{more(tags.length)}</>,
        { label: "Create a tag…", disabled: !head, onPress: () => open({ kind: "tag", target: null, label: overview.branch ?? "HEAD" }) }, "No tag.")}
      {filtering && !branches.length && !trees.length && !tags.length && !stashes.length && !remoteRows.some(group => group.count) && <p className="git-refs-empty">{t("Nothing matches the filter.")}</p>}
    </div>
  </div>;
}
