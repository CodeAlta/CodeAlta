import { useEffect, useId, useRef, useState, type ReactNode } from "react";
import { Button, Callout, Dialog, DialogBody, DialogFooter, type Intent } from "@blueprintjs/core";
import type { worktrees as worktreesApi } from "#neoastra";
import { useShellLanguage } from "../shellLanguage";
import { gitStatusText, type GitAction, type GitOverview } from "./gitModel";
import type { GitApi, GitOutcome, GitRepositoryState } from "./useGit";

export type GitTrees = Pick<typeof worktreesApi, "list" | "remove" | "branches" | "switch" | "create">;

/** What the dialogs of the Git view work with. */
export type GitDialogHost = Readonly<{ api: GitApi; trees: GitTrees; epoch: string; projectId: string; checkout: string | null; git: GitRepositoryState; overview: GitOverview;
  /** Something was done: said once the dialog is closed. */
  said: (text: string) => void;
  /** What git stopped on is shown by the view, not by the dialog that started it. */
  stopped: (outcome: GitOutcome) => void;
  onWorktreesChanged?: () => void; onWorktreeRemoved: (path: string) => void; onWorktreeCreated: (folder: string) => void;
  /** Runs what a dialog of more than one step ends with. */
  perform: (action: GitAction, running: string, done: string) => Promise<GitOutcome>;
  onClose: () => void }>;

/** The outcomes that leave the repository in the middle of something: the view shows what to do next. */
export const leavesOperation = (status: string) => status === "conflicts" || status === "stopped" || status === "autostash_conflicts";

/** What git refused: in the words of the page, with those of git below. */
export function GitFailure({ outcome, children }: { outcome: GitOutcome; children?: ReactNode }) {
  const { t } = useShellLanguage();
  // What a service of the worktrees refused is said in its own words already.
  const said = outcome.status === "worktree";
  return <Callout intent="danger" compact className="git-failure" role="alert"><p>{said ? outcome.message : t(gitStatusText(outcome.status))}</p>
    {!said && outcome.message && <pre>{outcome.message}</pre>}{children}</Callout>;
}

/** A form of the Git view: its fields, what git answered, and the button that does it. Enter in a field submits. */
export function GitForm({ title, subject, submit, intent = "primary", valid = true, busy, failure, wide = false, extra, onSubmit, onClose, children }: {
  title: string; subject?: ReactNode; submit: string; intent?: Intent; valid?: boolean; busy: boolean; failure: GitOutcome | null; wide?: boolean;
  /** Another button beside the one that submits. */
  extra?: ReactNode; onSubmit: () => void; onClose: () => void; children?: ReactNode;
}) {
  const { t } = useShellLanguage();
  const form = useRef<HTMLFormElement>(null);
  const id = useId();
  // The first field, or for a question the button that leaves everything as it is.
  useEffect(() => {
    const timer = window.setTimeout(() => {
      const field = form.current?.querySelector<HTMLElement>("input:not([type=checkbox]):not([type=radio]), textarea, select");
      (field ?? form.current?.closest(".bp6-dialog")?.querySelector<HTMLElement>(".git-form-cancel"))?.focus();
      if (field instanceof HTMLInputElement) field.select();
    }, 30);
    return () => window.clearTimeout(timer);
  }, []);
  return <Dialog isOpen className={`git-dialog${wide ? " git-dialog-wide" : ""}`} title={title} isCloseButtonShown={!busy} canEscapeKeyClose={!busy} canOutsideClickClose={false} onClose={onClose} autoFocus={false}>
    <form ref={form} id={id} onSubmit={event => { event.preventDefault(); if (valid && !busy) onSubmit(); }}>
      <DialogBody>
        {subject && <div className="git-form-subject">{subject}</div>}
        {children}
        {failure && <GitFailure outcome={failure} />}
      </DialogBody>
      <DialogFooter actions={<>
        <Button className="git-form-cancel" disabled={busy} onClick={onClose}>{t("Cancel")}</Button>
        {extra}
        <Button type="submit" intent={intent} loading={busy} disabled={!valid}>{submit}</Button>
      </>} />
    </form>
  </Dialog>;
}

/** Runs what a dialog asks for: closed when it went well or when git stopped in the middle, open with the answer otherwise. */
export function useGitWork(host: Pick<GitDialogHost, "git" | "said" | "stopped" | "onClose">) {
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<GitOutcome | null>(null);
  const alive = useRef(true);
  useEffect(() => { alive.current = true; return () => { alive.current = false; }; }, []);
  const settle = (outcome: GitOutcome, done: string): boolean => {
    if (outcome.status === "ok") { host.onClose(); host.said(done); return true; }
    if (leavesOperation(outcome.status)) { host.onClose(); host.stopped(outcome); return false; }
    if (alive.current) setFailure(outcome);
    return false;
  };
  const run = async (work: () => Promise<GitOutcome>, done: string): Promise<boolean> => {
    setBusy(true); setFailure(null);
    const outcome = await work();
    if (alive.current) setBusy(false);
    return settle(outcome, done);
  };
  const act = (action: GitAction, running: string, done: string) => run(() => host.git.act(action, running), done);
  return { busy, failure, setFailure, run, act };
}
