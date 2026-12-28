import type { ProjectGitRebaseCommit, ProjectGitRebaseStep } from "#neoastra";
import type { MessageKey } from "../localization";

/** What becomes of a commit: kept, kept with another message, melted into the one below (with its message or without), or left out. */
export type RebaseAction = "pick" | "reword" | "squash" | "fixup" | "drop";
export const rebaseActions: readonly RebaseAction[] = ["pick", "reword", "squash", "fixup", "drop"];
export const rebaseActionLabels: Readonly<Record<RebaseAction, MessageKey>> = { pick: "Pick", reword: "Reword", squash: "Squash", fixup: "Fixup", drop: "Drop" };
/** The key that chooses an action on a row of the plan, as the letters of git's own instructions. */
export const rebaseActionKeys: Readonly<Record<string, RebaseAction>> = { p: "pick", r: "reword", s: "squash", f: "fixup", d: "drop" };

/** A commit of the plan, the newest first. `message` is the one that was written; null keeps what git would write. */
export type RebaseRow = Readonly<{ commit: ProjectGitRebaseCommit; action: RebaseAction; message: string | null }>;

export const rebaseRows = (commits: readonly ProjectGitRebaseCommit[]): readonly RebaseRow[] => commits.map(commit => ({ commit, action: "pick", message: null }));

/** The longest message the host takes, in UTF-16 units. */
export const messageLimit = 16 * 1024;

const melts = (row: RebaseRow) => row.action === "squash" || row.action === "fixup";

/** The row a melted commit goes into: the nearest older one that is kept. Null when there is none, and for the other rows. */
export function meltsInto(rows: readonly RebaseRow[], index: number): number | null {
  if (!melts(rows[index])) return null;
  for (let below = index + 1; below < rows.length; below++) if (rows[below].action !== "drop" && !melts(rows[below])) return below;
  return null;
}

/** The rows melted into a kept one, the oldest first. */
export function meltedInto(rows: readonly RebaseRow[], index: number): readonly RebaseRow[] {
  const melted: RebaseRow[] = [];
  for (let above = index - 1; above >= 0; above--) {
    if (rows[above].action === "drop") continue;
    if (!melts(rows[above])) break;
    melted.push(rows[above]);
  }
  return melted;
}

/** The message a kept commit gets when none is written: its own, then those of the squashed ones. */
export const plannedMessage = (rows: readonly RebaseRow[], index: number): string =>
  [rows[index], ...meltedInto(rows, index).filter(row => row.action === "squash")].map(row => row.commit.message.trim()).filter(Boolean).join("\n\n");

/** Whether the message of a kept commit is there to be written: it is reworded, or others are squashed into it. */
export const writesMessage = (rows: readonly RebaseRow[], index: number): boolean =>
  rows[index].action === "reword" || rows[index].action === "pick" && meltedInto(rows, index).some(row => row.action === "squash");

export function withAction(rows: readonly RebaseRow[], index: number, action: RebaseAction): readonly RebaseRow[] {
  return rows.map((row, at) => at === index ? { ...row, action, message: action === "reword" ? row.message : action === "pick" && writesMessage(rows, index) ? row.message : null } : row);
}
export const withMessage = (rows: readonly RebaseRow[], index: number, message: string | null): readonly RebaseRow[] => rows.map((row, at) => at === index ? { ...row, message } : row);

export function moveRow(rows: readonly RebaseRow[], from: number, to: number): readonly RebaseRow[] {
  if (from === to || from < 0 || to < 0 || from >= rows.length || to >= rows.length) return rows;
  const next = [...rows];
  next.splice(to, 0, ...next.splice(from, 1));
  return next;
}

/** Why the plan cannot be done; null when it can. */
export function planProblem(rows: readonly RebaseRow[]): MessageKey | null {
  if (rows.every(row => row.action === "drop")) return "Every commit is dropped: reset the branch instead.";
  if (rows.some((row, index) => melts(row) && meltsInto(rows, index) === null)) return "The oldest commit that is kept has none below it to be joined to.";
  if (rows.some((row, index) => writesMessage(rows, index) && row.message !== null && !row.message.trim())) return "A commit needs a message.";
  if (rows.some((row, index) => writesMessage(rows, index) && (row.message ?? plannedMessage(rows, index)).trim().length > messageLimit)) return "The message is too long: git takes 16,384 characters here.";
  return null;
}

/** Whether the plan changes anything: its commits are not those the branch has, in their order. */
export const planChanges = (rows: readonly RebaseRow[], commits: readonly ProjectGitRebaseCommit[]): boolean =>
  rows.some((row, index) => row.commit.id !== commits[index]?.id || row.action !== "pick" && !(row.action === "reword" && (row.message === null || row.message.trim() === row.commit.message.trim())));

/** How many commits the branch has of them after the rebase. */
export const keptCommits = (rows: readonly RebaseRow[]): number => rows.filter(row => row.action === "pick" || row.action === "reword").length;

/** The plan as the host takes it, the oldest commit first. */
export const planSteps = (rows: readonly RebaseRow[]): readonly ProjectGitRebaseStep[] => rows.map((row, index): ProjectGitRebaseStep => ({
  commit: row.commit.id, action: row.action === "reword" ? "pick" : row.action,
  message: writesMessage(rows, index) && row.message !== null && row.message.trim() !== plannedMessage(rows, index) ? row.message.trim() : null })).reverse();
