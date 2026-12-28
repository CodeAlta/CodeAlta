import { memo, useCallback, useEffect, useId, useImperativeHandle, useLayoutEffect, useMemo, useRef, useState, type KeyboardEvent, type MouseEvent, type ReactNode, type Ref } from "react";
import type { ProjectGitHistoryCommit } from "#neoastra";
import { AppIcon } from "../AppIcon";
import { Counts } from "../changes/ChangeCounts";
import type { Locale } from "../localization";
import { sessionTime } from "../sessionTime";
import { useShellLanguage } from "../shellLanguage";
import type { RefBadge } from "./gitModel";
import { laneCount, linkPath, type GraphRow } from "./graphLayout";
import type { UncommittedChanges } from "./useGit";

export const commitRowHeight = 28;
const overscan = 12, laneLimit = 14, shownBadges = 3;

/** Lets the view bring a row into sight and give the list the keyboard. */
export type CommitListHandle = Readonly<{ reveal: (index: number, center?: boolean) => void; focus: () => void }>;

/** The place of a lane, from the left of the graph: many lanes stand closer together, and the last ones on one another. */
export function laneOffsets(lanes: number): Readonly<{ width: number; x: (lane: number) => number }> {
  const shown = Math.min(lanes, laneLimit * 2), step = shown <= 8 ? 14 : shown <= laneLimit ? 11 : 8;
  return { width: 20 + (shown - 1) * step, x: lane => 10 + Math.min(lane, shown - 1) * step };
}

/** The badge of a branch, of a branch of a remote or of a tag, on the row of its commit. */
export function RefBadgeView({ badge }: { badge: RefBadge }) {
  const { t } = useShellLanguage();
  const title = badge.kind === "head" ? t("The checkout is at this commit, on no branch") : badge.kind === "tag" ? t("Tag {name}", { name: badge.name }) : badge.kind === "remote" ? t("Remote branch {name}", { name: badge.name })
    : [t("Branch {branch}", { branch: badge.name }), badge.current ? t("Checked out") : "", badge.worktree ? t("Checked out in {path}", { path: badge.worktree }) : "", badge.remotes ? t("The same on {remotes}", { remotes: badge.remotes.join(", ") }) : ""].filter(Boolean).join("\n");
  return <span className="git-ref" data-kind={badge.kind} data-current={badge.current || undefined} title={title}>
    <AppIcon name={badge.kind === "tag" ? "tag" : badge.kind === "remote" ? "cloud" : badge.worktree ? "worktree" : badge.current ? "check" : "branch"} size={11} />
    <span>{badge.name}</span>{badge.remotes && <span className="git-ref-remote"><AppIcon name="cloud" size={11} /><span>{badge.remotes.join(" ")}</span></span>}</span>;
}

/** The lines of a row: those that arrive from the row above and those that leave for the row below, cut at its edges. */
function RowGraph({ row, above, width, x, hollow }: { row: GraphRow; above: GraphRow | undefined; width: number; x: (lane: number) => number; hollow: boolean }) {
  const middle = commitRowHeight / 2;
  const line = (link: GraphRow["links"][number], top: number, key: string) => <path key={key} d={linkPath(link, x, top, commitRowHeight)} data-color={link.color} data-soft={link.soft || undefined} />;
  return <svg className="git-graph" width={width} height={commitRowHeight} aria-hidden="true">
    {above?.links.map((link, index) => line(link, middle - commitRowHeight, `a${index}`))}
    {row.links.map((link, index) => line(link, middle, `b${index}`))}
    <circle cx={x(row.lane)} cy={middle} r={hollow ? 4.5 : row.merge ? 3 : 4} data-color={row.color} data-hollow={hollow || undefined} />
  </svg>;
}

const CommitRow = memo(function CommitRow({ commit, row, above, badges, width, lanes, index, id, selected, head, locale, now, onPress, onMenu, onOpen }: {
  commit: ProjectGitHistoryCommit; row: GraphRow | null; above: GraphRow | undefined; badges: readonly RefBadge[] | undefined; width: number; lanes: number; index: number; id: string; selected: boolean; head: boolean;
  locale: Locale; now: number; onPress: (index: number) => void; onMenu: (index: number, event: MouseEvent<HTMLElement>) => void; onOpen: (index: number) => void;
}) {
  const { t } = useShellLanguage();
  const time = sessionTime(commit.time, locale, now);
  const rest = badges && badges.length > shownBadges ? badges.slice(shownBadges - 1) : [];
  return <div role="option" id={id} aria-selected={selected} aria-posinset={index + 1} aria-setsize={-1} className="git-row" data-commit={commit.id} data-head={head || undefined} data-merge={commit.parents.length > 1 || undefined}
    style={{ top: index * commitRowHeight }} onClick={() => onPress(index)} onDoubleClick={() => onOpen(index)} onContextMenu={event => onMenu(index, event)}>
    {row && <RowGraph row={row} above={above} width={width} x={laneOffsets(lanes).x} hollow={head} />}
    <span className="git-row-subject">
      {badges?.slice(0, rest.length ? shownBadges - 1 : shownBadges).map(badge => <RefBadgeView key={`${badge.kind}:${badge.name}`} badge={badge} />)}
      {rest.length > 0 && <span className="git-ref git-ref-more" title={rest.map(badge => badge.name).join("\n")}>+{rest.length}</span>}
      <span className="git-row-text" title={commit.subject}>{commit.subject || t("(no message)")}</span></span>
    <span className="git-row-author" title={commit.author}>{commit.author}</span>
    <time className="git-row-time" dateTime={time.dateTime} title={time.title}>{time.label}</time>
    <code className="git-row-hash">{commit.shortId}</code>
  </div>;
});

/**
 * The commits as rows of one height, of which only those in sight are drawn: the history can be as long as it is. The
 * first row is that of the changes that are not committed, when there are some. The keyboard moves the selection, and
 * the menu of a commit opens where the pointer is or, from the keyboard, under its row.
 */
export function CommitList({ commits, rows, uncommitted, badges, head, selected, onSelect, onMenu, onOpen, onNearEnd, footer, handle }: {
  commits: readonly ProjectGitHistoryCommit[];
  /** The graph, one row for each row of the list; null for a list without lines: what a search found is not joined. */
  rows: readonly GraphRow[] | null;
  uncommitted: UncommittedChanges | null; badges: ReadonlyMap<string, readonly RefBadge[]>; head: string | null;
  /** The row that is selected: the id of a commit, or `uncommitted`. */
  selected: string | null; onSelect: (id: string) => void;
  onMenu: (commit: ProjectGitHistoryCommit, at: Readonly<{ x: number; y: number }>, anchor: HTMLElement) => void;
  /** Enter or a double click on a row: the keyboard goes to what it shows. */
  onOpen: () => void;
  /** The end of what was read is about to be in sight. */
  onNearEnd: () => void; footer: ReactNode; handle?: Ref<CommitListHandle>;
}) {
  const { t, locale } = useShellLanguage();
  const scroller = useRef<HTMLDivElement>(null), rowId = useId();
  const [view, setView] = useState({ top: 0, height: 600 });
  // One clock for every row, read again each minute and with new commits: none of them is of the future.
  const [minute, setMinute] = useState(0);
  // eslint-disable-next-line react-hooks/exhaustive-deps
  const now = useMemo(() => Date.now(), [commits, minute]);
  useEffect(() => { const timer = window.setInterval(() => setMinute(value => value + 1), 60_000); return () => window.clearInterval(timer); }, []);
  const first = uncommitted ? 1 : 0, count = commits.length + first;
  const measure = useCallback(() => {
    const element = scroller.current;
    if (element) setView(current => current.top === element.scrollTop && current.height === element.clientHeight ? current : { top: element.scrollTop, height: element.clientHeight });
  }, []);
  useLayoutEffect(() => {
    measure();
    const observer = new ResizeObserver(measure);
    if (scroller.current) observer.observe(scroller.current);
    return () => observer.disconnect();
  }, [measure]);
  const near = count * commitRowHeight - view.top - view.height < Math.max(600, view.height);
  const nearEnd = useRef(onNearEnd); nearEnd.current = onNearEnd;
  useLayoutEffect(() => { if (near && view.height > 0 && commits.length > 0) nearEnd.current(); }, [near, commits.length, view.height]);
  const reveal = useCallback((index: number, center = false) => {
    const element = scroller.current;
    if (!element) return;
    const top = index * commitRowHeight, bottom = top + commitRowHeight;
    if (center && (top < element.scrollTop || bottom > element.scrollTop + element.clientHeight)) element.scrollTop = Math.max(0, top - element.clientHeight / 2);
    else if (top < element.scrollTop) element.scrollTop = top;
    else if (bottom > element.scrollTop + element.clientHeight) element.scrollTop = bottom - element.clientHeight;
    measure();
  }, [measure]);
  useImperativeHandle(handle, () => ({ reveal, focus: () => scroller.current?.focus({ preventScroll: true }) }), [reveal]);

  // Commits that come in above the ones in sight leave them where they are; at the top, the new ones are shown.
  const before = useRef({ commits, first });
  useLayoutEffect(() => {
    const element = scroller.current, old = before.current;
    before.current = { commits, first };
    if (!element || old.commits === commits || element.scrollTop < commitRowHeight) return;
    const at = Math.max(0, Math.floor(element.scrollTop / commitRowHeight) - old.first), rows = Math.ceil(element.clientHeight / commitRowHeight);
    if (old.commits[at] === commits[at] && old.first === first) return;
    // The first row in sight that is still there: a rebase makes others of the ones above it.
    const places = new Map(commits.map((commit, index) => [commit.id, index]));
    for (let index = at; index < Math.min(old.commits.length, at + rows); index++) {
      const place = places.get(old.commits[index].id);
      if (place === undefined) continue;
      element.scrollTop += (place + first - index - old.first) * commitRowHeight;
      measure();
      return;
    }
  }, [commits, first, measure]);

  const start = Math.max(0, Math.floor(view.top / commitRowHeight) - overscan), end = Math.min(count, Math.ceil((view.top + view.height) / commitRowHeight) + overscan);
  // The width follows the lanes in sight and around: a part of the history with many of them does not push the rest aside.
  const lanes = rows ? laneCount(rows, start - 100, end + 100) : 0;
  const { width, x } = laneOffsets(Math.max(1, lanes));
  const index = selected === null ? -1 : selected === "uncommitted" ? uncommitted ? 0 : -1 : commits.findIndex(commit => commit.id === selected) + first;
  const chosen = selected !== null && selected !== "uncommitted" && index < first ? -1 : index;
  const pick = useRef((_: number) => { }); pick.current = at => { onSelect(at < first ? "uncommitted" : commits[at - first].id); scroller.current?.focus({ preventScroll: true }); };
  const press = useCallback((at: number) => pick.current(at), []);
  const menu = useRef((_: number, __: MouseEvent<HTMLElement>) => { });
  menu.current = (at, event) => { event.preventDefault(); pick.current(at); onMenu(commits[at - first], { x: event.clientX, y: event.clientY }, scroller.current!); };
  const openMenu = useCallback((at: number, event: MouseEvent<HTMLElement>) => menu.current(at, event), []);
  const opened = useRef(onOpen); opened.current = onOpen;
  const open = useCallback(() => opened.current(), []);

  function keyDown(event: KeyboardEvent<HTMLDivElement>) {
    if (event.defaultPrevented || event.ctrlKey || event.metaKey || event.altKey || !count) return;
    const page = Math.max(1, Math.floor(view.height / commitRowHeight) - 1);
    if ((event.key === "ContextMenu" || event.key === "F10" && event.shiftKey) && chosen >= first) {
      event.preventDefault();
      const box = event.currentTarget.getBoundingClientRect();
      onMenu(commits[chosen - first], { x: box.left + width + 40, y: box.top + (chosen + 1) * commitRowHeight - view.top }, event.currentTarget);
      return;
    }
    if (event.key === "Enter") { if (chosen >= 0) { event.preventDefault(); onOpen(); } return; }
    const next = event.key === "ArrowDown" || event.key === "j" && !event.shiftKey ? chosen + 1
      : event.key === "ArrowUp" || event.key === "k" && !event.shiftKey ? chosen < 0 ? 0 : chosen - 1
      : event.key === "PageDown" ? chosen + page : event.key === "PageUp" ? chosen - page
      : event.key === "Home" ? 0 : event.key === "End" ? count - 1 : null;
    if (next === null) return;
    event.preventDefault();
    const at = Math.min(count - 1, Math.max(0, next));
    onSelect(at < first ? "uncommitted" : commits[at - first].id);
    reveal(at);
  }

  return <div ref={scroller} className="git-list" data-flat={!rows || undefined} role="listbox" tabIndex={0} aria-label={t("Commits")} aria-activedescendant={chosen >= start && chosen < end ? `${rowId}-${chosen}` : undefined} onScroll={measure} onKeyDown={keyDown}>
    <div className="git-list-rows" style={{ height: count * commitRowHeight }}>
      {uncommitted && start === 0 && <div role="option" id={`${rowId}-0`} aria-selected={selected === "uncommitted"} className="git-row git-row-uncommitted" style={{ top: 0 }} onClick={() => press(0)} onDoubleClick={open}>
        {rows && rows.length > 0 && <RowGraph row={rows[0]} above={undefined} width={width} x={x} hollow />}
        <span className="git-row-subject"><span className="git-row-text">{t("Uncommitted changes")}</span></span>
        <span className="git-row-totals"><span>{t(uncommitted.files === 1 ? "{count} file" : "{count} files", { count: uncommitted.files })}</span><Counts insertions={uncommitted.insertions} deletions={uncommitted.deletions} /></span>
      </div>}
      {commits.slice(Math.max(0, start - first), Math.max(0, end - first)).map((commit, offset) => {
        const at = Math.max(0, start - first) + offset + first;
        return <CommitRow key={commit.id} commit={commit} row={rows?.[at] ?? null} above={rows?.[at - 1]} badges={badges.get(commit.id)} width={width} lanes={Math.max(1, lanes)} index={at} id={`${rowId}-${at}`}
          selected={at === chosen} head={commit.id === head} locale={locale} now={now} onPress={press} onMenu={openMenu} onOpen={open} />;
      })}
    </div>
    {footer}
  </div>;
}
