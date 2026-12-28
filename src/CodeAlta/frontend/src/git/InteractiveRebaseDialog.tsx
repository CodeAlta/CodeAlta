import { useEffect, useRef, useState, type KeyboardEvent, type PointerEvent } from "react";
import { Button, Callout, Checkbox, HTMLSelect, TextArea } from "@blueprintjs/core";
import type { ProjectGitRebaseCommitsResponse } from "#neoastra";
import { ActivitySpinner } from "../ActivitySpinner";
import { AppIcon } from "../AppIcon";
import { sessionTime } from "../sessionTime";
import { useShellLanguage } from "../shellLanguage";
import { currentName, type GitDialog } from "./gitCommands";
import { GitForm, useGitWork, type GitDialogHost } from "./GitForm";
import { gitStatusText } from "./gitModel";
import { keptCommits, meltsInto, moveRow, planChanges, plannedMessage, planProblem, planSteps, rebaseActionKeys, rebaseActionLabels, rebaseActions, rebaseRows, withAction, withMessage, writesMessage,
  type RebaseAction, type RebaseRow } from "./rebasePlan";

/**
 * Plans an interactive rebase of the current branch and runs it whole: the commits, the newest first as in the history,
 * are moved, reworded, melted into the one below or dropped. Every message is written here, so that git stops only on a
 * conflict. A row is moved by its grip, its buttons or Alt and an arrow; P, R, S, F and D choose what becomes of it.
 */
export function InteractiveRebaseDialog({ host, dialog }: { host: GitDialogHost; dialog: Extract<GitDialog, { kind: "interactive" }> }) {
  const { t, locale } = useShellLanguage();
  const work = useGitWork(host);
  const { api, epoch, projectId, checkout } = host;
  const [read, setRead] = useState<ProjectGitRebaseCommitsResponse | string | null>(null);
  const [rows, setRows] = useState<readonly RebaseRow[]>([]);
  const [autostash, setAutostash] = useState(true);
  const list = useRef<HTMLOListElement>(null);
  const focused = useRef<string | null>(null);
  const [dragged, setDragged] = useState<string | null>(null);
  useEffect(() => {
    const abort = new AbortController();
    void api.rebaseCommits({ expectedEpoch: epoch, projectId, worktree: checkout, from: dialog.from, onto: dialog.onto }, { signal: abort.signal, timeoutMilliseconds: 60_000 }).then(reply => {
      if (abort.signal.aborted) return;
      if (reply.status !== "ok") { setRead(reply.status); return; }
      setRead(reply); setRows(rebaseRows(reply.commits));
    }, () => { if (!abort.signal.aborted) setRead("read_failed"); });
    return () => abort.abort();
  }, [api, epoch, projectId, checkout, dialog]);
  // The row that was moved keeps the keyboard where it went.
  useEffect(() => { if (focused.current !== null) list.current?.querySelector<HTMLElement>(`[data-commit="${focused.current}"]`)?.focus(); focused.current = null; }, [rows]);

  const plan = read && typeof read !== "string" ? read : null;
  const current = currentName(host.overview);
  const problem = plan && rows.length ? planProblem(rows) : null;
  // Onto another branch the commits are made again even when they stay as they are.
  const useful = !!plan && rows.length > 0 && (dialog.onto !== null || plan.merges > 0 || planChanges(rows, plan.commits));
  const kept = keptCommits(rows);
  const published = rows.filter(row => row.commit.published).length;

  function submit() {
    if (!plan) return;
    void work.run(() => host.git.run("rebaseInteractive", t("Rebasing {branch}…", { branch: current }), () => api.rebaseInteractive({ expectedEpoch: epoch, projectId, worktree: checkout, head: plan.head,
      onto: plan.onto, steps: planSteps(rows), autostash }, { timeoutMilliseconds: 600_000 })), t("Rebased {branch}", { branch: current }));
  }
  const move = (index: number, to: number) => { if (to < 0 || to >= rows.length) return; focused.current = rows[index].commit.id; setRows(moveRow(rows, index, to)); };
  function rowKeyDown(event: KeyboardEvent<HTMLLIElement>, index: number) {
    if (event.target !== event.currentTarget || work.busy) return;
    const step = event.key === "ArrowDown" ? 1 : event.key === "ArrowUp" ? -1 : 0;
    if (step && event.altKey) move(index, index + step);
    else if (step) (event.currentTarget.parentElement!.children[index + step] as HTMLElement | undefined)?.focus();
    else if (!event.ctrlKey && !event.metaKey && !event.altKey && Object.hasOwn(rebaseActionKeys, event.key.toLowerCase())) setRows(withAction(rows, index, rebaseActionKeys[event.key.toLowerCase()]));
    else return;
    event.preventDefault(); event.stopPropagation();
  }
  // The row follows the pointer from place to place: the list is as it will be at every moment of the drag.
  function drag(event: PointerEvent<HTMLElement>, id: string) {
    if (event.button !== 0 || work.busy) return;
    event.preventDefault();
    const grip = event.currentTarget;
    grip.setPointerCapture(event.pointerId);
    setDragged(id);
    const moved = (value: globalThis.PointerEvent) => setRows(current => {
      const from = current.findIndex(row => row.commit.id === id);
      const items = [...list.current?.children ?? []].map(item => item.getBoundingClientRect());
      let to = from;
      while (to > 0 && value.clientY < items[to - 1].top + items[to - 1].height / 2) to--;
      while (to < items.length - 1 && value.clientY > items[to + 1].top + items[to + 1].height / 2) to++;
      return moveRow(current, from, to);
    });
    const done = () => { setDragged(null); grip.removeEventListener("pointermove", moved); grip.removeEventListener("pointerup", done); grip.removeEventListener("pointercancel", done); };
    grip.addEventListener("pointermove", moved); grip.addEventListener("pointerup", done); grip.addEventListener("pointercancel", done);
  }

  return <GitForm wide title={t("Interactive rebase of {branch}", { branch: current })} subject={dialog.onto !== null ? t("Onto {name}", { name: dialog.label }) : t("From {name} to the last commit", { name: dialog.label })}
    submit={kept === rows.length ? t("Rebase") : t(kept === 1 ? "Rebase into {count} commit" : "Rebase into {count} commits", { count: kept })} valid={useful && !problem} busy={work.busy} failure={work.failure} onClose={host.onClose} onSubmit={submit}>
    {read === null ? <div className="git-loading"><ActivitySpinner size={22} /></div>
      : typeof read === "string" ? <Callout intent="warning" compact>{t(gitStatusText(read))}</Callout>
      : !rows.length ? <p className="git-empty">{t("The branch has no commit of its own to rebase.")}</p>
      : <>
        <ol ref={list} className="git-rebase" aria-label={t("Commits, the newest first")}>
          {rows.map((row, index) => {
            const [subject] = row.commit.message.split("\n", 1), time = sessionTime(row.commit.time, locale), writes = writesMessage(rows, index);
            return <li key={row.commit.id} tabIndex={0} data-commit={row.commit.id} data-action={row.action} data-melted={meltsInto(rows, index) !== null || undefined} data-dragged={dragged === row.commit.id || undefined}
              aria-label={`${t(rebaseActionLabels[row.action])} ${row.commit.shortId} ${subject}`} onKeyDown={event => rowKeyDown(event, index)}>
              <div className="git-rebase-row">
                <span className="git-rebase-grip" title={t("Drag to move the commit")} onPointerDown={event => drag(event, row.commit.id)}><AppIcon name="grip" size={14} /></span>
                <HTMLSelect value={row.action} disabled={work.busy} aria-label={t("What becomes of {name}", { name: row.commit.shortId })} onChange={event => setRows(withAction(rows, index, event.target.value as RebaseAction))}>
                  {rebaseActions.map(action => <option key={action} value={action}>{t(rebaseActionLabels[action])}</option>)}
                </HTMLSelect>
                <span className="git-rebase-text" title={row.commit.message}><strong>{subject}</strong>
                  <small><code>{row.commit.shortId}</code><span>{row.commit.author}</span><time dateTime={time.dateTime} title={time.title}>{time.label}</time>
                    {row.commit.published && <span className="git-rebase-published" title={t("A remote has this commit already")}><AppIcon name="cloud" size={11} />{t("pushed")}</span>}</small></span>
                <Button variant="minimal" size="small" disabled={index === 0 || work.busy} icon={<AppIcon name="arrowUp" size={13} />} aria-label={t("Move up")} title={t("Move up")} onClick={() => move(index, index - 1)} />
                <Button variant="minimal" size="small" disabled={index === rows.length - 1 || work.busy} icon={<AppIcon name="arrowDown" size={13} />} aria-label={t("Move down")} title={t("Move down")} onClick={() => move(index, index + 1)} />
              </div>
              {writes && <TextArea fill rows={Math.min(8, Math.max(2, (row.message ?? plannedMessage(rows, index)).split("\n").length))} className="git-message" disabled={work.busy}
                aria-label={t("New message of {name}", { name: row.commit.shortId })} value={row.message ?? plannedMessage(rows, index)} onChange={event => setRows(withMessage(rows, index, event.target.value))} />}
            </li>;
          })}
        </ol>
        <p className="git-form-about">{t("Squash and fixup join a commit to the one below it; fixup leaves its message out.")}</p>
        <p className="git-form-about">{t("Drag or press Alt+Up / Alt+Down to reorder; P, R, S, F or D to pick an action.")}</p>
        <Checkbox checked={autostash} disabled={work.busy} label={t("Set aside changes that are not committed, and put them back after")} onChange={event => setAutostash(event.currentTarget.checked)} />
        {plan!.merges > 0 && <Callout intent="warning" compact>{t("The merges among these commits are left out: their commits are put in one line.")}</Callout>}
        {published > 0 && <Callout intent="warning" compact>{t("Some of these commits were pushed: after the rebase the branch has to be force pushed, and others who work on it are affected.")}</Callout>}
        {problem && <Callout intent="danger" compact>{t(problem)}</Callout>}
      </>}
  </GitForm>;
}
