import { useEffect, useState, type ReactNode } from "react";
import { Button } from "@blueprintjs/core";
import type { ProjectGitCommitDetailResponse, ProjectGitHistoryCommit, ProjectGitStash } from "#neoastra";
import { ActivitySpinner } from "../ActivitySpinner";
import { AppIcon } from "../AppIcon";
import { ProjectChangesPanel } from "../changes/ProjectChangesPanel";
import type { ChangeScope } from "../changes/projectChanges";
import type { FileTab } from "../fileTabs";
import { timelineTime } from "../sessionTime";
import { useShellLanguage } from "../shellLanguage";
import type { Worktree } from "../worktrees/worktrees";
import { RefBadgeView } from "./CommitList";
import type { RefBadge } from "./gitModel";
import type { GitApi } from "./useGit";

/** What the inspector shows: a commit, what is not committed, or a stash. */
export type Inspected = Readonly<{ kind: "commit"; id: string }> | Readonly<{ kind: "uncommitted" }> | Readonly<{ kind: "stash"; stash: ProjectGitStash }>;

const never = async (): Promise<never> => { throw new Error("Not used by a comparison inside another view."); };
const noTrees = { list: never, remove: never, branches: never, switch: never };
const nothing = () => { };

/**
 * One commit (or stash, or what is not committed): who made it and why, its files, and their diffs as the changes show
 * them. The bar at its top names it, takes the whole view or gives it back, and closes it.
 */
export function CommitInspector({ inspected, api, epoch, tab, projectName, checkout, commit, badges, visible, maximized, refreshKey, actions, canBack, canForward, onBack, onForward, onParents, onMaximize, onClose, onParent, onMenu, onOpenFile }: {
  inspected: Inspected; api: GitApi; epoch: string | null | undefined; tab: FileTab; projectName: string | undefined; checkout: string | null;
  /** The commit as the history has it, when it was read: shown until the rest is. */
  commit: ProjectGitHistoryCommit | null; badges: readonly RefBadge[]; visible: boolean; maximized: boolean; refreshKey: unknown;
  /** The buttons of what is shown. */
  actions?: ReactNode;
  canBack?: boolean; canForward?: boolean; onBack?: () => void; onForward?: () => void;
  /** Reports the loaded parents of the inspected commit so keyboard shortcuts can jump to them even outside loaded pages. */
  onParents?: (id: string, parents: readonly string[], subject: string) => void;
  onMaximize: () => void; onClose: () => void; onParent: (id: string) => void;
  onMenu: ((commit: ProjectGitHistoryCommit, at: Readonly<{ x: number; y: number }>, anchor: HTMLElement) => void) | null;
  onOpenFile: (path: string, worktree: string | null) => void;
}) {
  const { t, locale } = useShellLanguage();
  const id = inspected.kind === "commit" ? inspected.id : inspected.kind === "stash" ? inspected.stash.commit : null;
  const [detail, setDetail] = useState<Readonly<{ id: string; value: ProjectGitCommitDetailResponse | null }> | null>(null);
  const [copied, setCopied] = useState(false);
  useEffect(() => {
    if (!epoch || id === null || detail?.id === id) return;
    const abort = new AbortController();
    void api.commit({ expectedEpoch: epoch, projectId: tab.projectId, worktree: checkout, commit: id }, { signal: abort.signal, timeoutMilliseconds: 30_000 })
      .then(value => value.status === "ok" ? value : null, () => null).then(value => { if (!abort.signal.aborted) setDetail({ id, value }); });
    return () => abort.abort();
  }, [api, epoch, tab.projectId, checkout, id]);
  useEffect(() => { if (!copied) return; const timer = window.setTimeout(() => setCopied(false), 1400); return () => window.clearTimeout(timer); }, [copied]);

  const read = detail?.id === id ? detail.value : null;
  const message = read?.message ?? commit?.subject ?? "", [subject] = message.split("\n", 1), body = message.slice(subject.length).trim();
  useEffect(() => {
    if (inspected.kind === "commit" && read?.id === inspected.id) onParents?.(read.id, read.parents, subject);
  }, [inspected, read, subject, onParents]);
  const shortId = read?.shortId ?? commit?.shortId ?? id?.slice(0, 7) ?? "";
  const author = read?.author ?? commit?.author ?? null, authored = timelineTime(read?.authoredAt ?? commit?.time, locale);
  // Somebody else committed it, or at another time: a rebase, a cherry-pick, a pull request that was merged.
  const committed = read && (read.committer !== read.author || Math.abs(Date.parse(read.committedAt ?? "") - Date.parse(read.authoredAt ?? "")) > 60_000)
    ? timelineTime(read.committedAt, locale) : null;
  const title = inspected.kind === "uncommitted" ? t("Uncommitted changes") : inspected.kind === "stash" ? inspected.stash.message : subject || t("(no message)");
  const scope: ChangeScope = id === null ? { kind: "head" } : { kind: "commit", id };
  const menuCommit = commit ?? (read && read.id ? { id: read.id, shortId, parents: read.parents, author: read.author ?? "", time: read.committedAt ?? "", subject } : null);
  const parents = read?.parents ?? commit?.parents ?? [];

  const about = id !== null && <div className="git-detail">
    {inspected.kind === "commit" && <h3>{subject || t("(no message)")}</h3>}
    <dl>
      {author && <><dt>{t("Author")}</dt><dd title={read?.authorEmail ? `${author} <${read.authorEmail}>` : author}><strong>{author}</strong><time dateTime={authored.dateTime} title={authored.title}>{authored.label}</time></dd></>}
      {read && committed && <><dt>{t("Committer")}</dt><dd title={`${read.committer} <${read.committerEmail}>`}><strong>{read.committer}</strong><time dateTime={committed.dateTime} title={committed.title}>{committed.label}</time></dd></>}
      {!!parents.length && inspected.kind === "commit" && <><dt>{t(parents.length > 1 ? "Parents" : "Parent")}</dt>
        <dd>{parents.map((parent, index) => <button type="button" key={parent} className="git-link" title={`${t("Show the commit {name}", { name: parent.slice(0, 9) })}${index === 0 ? " (p)" : index === 1 ? " (Shift+P)" : ""}`} onClick={() => onParent(parent)}>{parent.slice(0, 9)}</button>)}</dd></>}
      {/* The third parent of a stash has the files git did not know: its own changes leave them out. */}
      {inspected.kind === "stash" && read?.parents[2] && <><dt>{t("New files")}</dt><dd><button type="button" className="git-link" title={t("Show the commit {name}", { name: read.parents[2].slice(0, 9) })} onClick={() => onParent(read.parents[2])}>{t("Show the new files")}</button></dd></>}
    </dl>
    {body && <pre className="git-detail-message">{body}</pre>}
    {detail?.id !== id && <span className="git-detail-loading"><ActivitySpinner size={12} /></span>}
  </div>;

  return <section className="git-inspector" aria-label={title}>
    <header className="git-inspector-bar">
      {(onBack || onForward) && inspected.kind === "commit" && <span className="git-nav">
        <Button variant="minimal" size="small" icon={<AppIcon name="arrowLeft" size={14} />} disabled={!canBack} aria-label={t("Previous commit")} title={`${t("Previous commit")} ([)`} onClick={onBack} />
        <Button variant="minimal" size="small" icon={<AppIcon name="arrowRight" size={14} />} disabled={!canForward} aria-label={t("Next commit")} title={`${t("Next commit")} (])`} onClick={onForward} />
      </span>}
      {id !== null && <button type="button" className="git-hash" title={`${t("Copy the hash")} (c)`} onClick={() => void navigator.clipboard.writeText(read?.id ?? id).then(() => setCopied(true), nothing)}><code>{shortId}</code><AppIcon name={copied ? "check" : "copy"} size={12} /></button>}
      {inspected.kind !== "commit" && <strong title={title}>{title}</strong>}
      <span className="git-inspector-refs">{badges.slice(0, 4).map(badge => <RefBadgeView key={`${badge.kind}:${badge.name}`} badge={badge} />)}{badges.length > 4 && <span className="git-ref git-ref-more" title={badges.slice(4).map(badge => badge.name).join("\n")}>+{badges.length - 4}</span>}</span>
      <span className="changes-spacer" />
      {actions}
      {onMenu && menuCommit && <Button variant="minimal" size="small" icon={<AppIcon name="ellipsis" size={15} />} aria-label={t("Actions of the commit")} title={t("Actions of the commit")}
        onClick={event => { const box = event.currentTarget.getBoundingClientRect(); onMenu(menuCommit, { x: box.left, y: box.bottom + 2 }, event.currentTarget); }} />}
      <Button variant="minimal" size="small" icon={<AppIcon name={maximized ? "restore" : "expand"} size={14} />} aria-pressed={maximized} aria-label={t(maximized ? "Show the history again" : "Use the whole view")} title={`${t(maximized ? "Show the history again" : "Use the whole view")} (m)`} onClick={onMaximize} />
      <Button variant="minimal" size="small" icon={<AppIcon name="close" size={15} />} aria-label={t("Close")} title={`${t("Close")} (Esc)`} onClick={onClose} />
    </header>
    <ProjectChangesPanel key={checkout ?? ""} tab={tab} projectName={projectName} epoch={epoch} visible={visible} active={false} onActivate={nothing} onOpenFile={onOpenFile} api={api} trees={noTrees} refreshKey={refreshKey}
      embedded={{ checkout, scope, detail: about }} />
  </section>;
}
