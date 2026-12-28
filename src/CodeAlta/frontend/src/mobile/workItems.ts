// What the phone shows of the work items of this computer (the tasks and the plans of its projects), without the DOM: their
// addresses, their words, their order and what can be done to each, as the Work items tab of the desktop has them.
import type { KeyValueStore } from "./api";
import type { WorkItem, WorkItemAction, WorkStage, WorkStageCounts } from "./contract";

/** The address of the list of work items. */
export const workListHash = "#/work";

/** The address of a work item; its ids are escaped, as a session's is. */
export const workHash = (item: Pick<WorkItem, "projectId" | "kind" | "id">) => `#/work/${encodeURIComponent(item.projectId)}/${item.kind}/${encodeURIComponent(item.id)}`;

/** The address of the form that starts a work item in a new session. */
export const workStartHash = (item: Pick<WorkItem, "projectId" | "kind" | "id">) => `${workHash(item)}/start`;

/** What an address of the work items shows: their list, one item, or the form that starts one. */
export type WorkRoute = Readonly<{ page: "list" }> | Readonly<{ page: "item" | "start"; projectId: string; kind: "task" | "plan"; id: string }>;

/** The route an address names; null when it is no address of the work items. */
export function parseWorkHash(hash: string): WorkRoute | null {
  if (hash === workListHash) return { page: "list" };
  const found = /^#\/work\/([^/]+)\/(task|plan)\/([^/]+)(\/start)?$/u.exec(hash);
  if (!found) return null;
  try {
    const projectId = decodeURIComponent(found[1]), id = decodeURIComponent(found[3]);
    return projectId && id ? { page: found[4] ? "start" : "item", projectId, kind: found[2] as "task" | "plan", id } : null;
  } catch { return null; }
}

/** The key of an item among the items of the page. */
export const workKey = (item: Pick<WorkItem, "projectId" | "kind" | "id">) => `${item.projectId}\n${item.kind}\n${item.id}`;

/** The colour of a mark: none, the accent, green, yellow or red. */
export type WorkTone = "none" | "primary" | "success" | "warning" | "danger";

/** The status of an item, as the person reads it. */
export function workStatusLabel(item: Pick<WorkItem, "kind" | "status" | "stage">): string {
  if (item.stage === "running") return "In progress";
  if (item.kind === "task") return item.status === "later" ? "Backlog" : item.status === "done" ? "Done" : item.status === "dismissed" ? "Dismissed" : "Inbox";
  return item.status === "approved" ? "Ready" : item.status === "blocked" ? "Blocked" : item.status === "done" ? "Done" : "Draft";
}

export function workStatusTone(item: Pick<WorkItem, "status" | "stage">): WorkTone {
  if (item.stage === "running") return "primary";
  if (item.status === "done") return "success";
  if (item.status === "blocked") return "danger";
  return item.status === "approved" || item.status === "pending" ? "warning" : "none";
}

/** What an item is: a plan, or why a task exists. */
export function workKindLabel(item: Pick<WorkItem, "kind" | "category">): string {
  return item.kind === "plan" ? "Plan" : item.category === "gap" ? "Gap" : item.category === "problem" ? "Problem" : "Improvement";
}

export function workKindTone(item: Pick<WorkItem, "kind" | "category">): WorkTone {
  return item.kind === "plan" ? "primary" : item.category === "problem" ? "danger" : item.category === "gap" ? "warning" : "primary";
}

/** The four stages of the list, in the order the Work items tab of the desktop shows them. */
export const workStages: readonly WorkStage[] = ["todo", "running", "later", "closed"];

/** Where the phone keeps the stage last chosen on the list of work items. */
export const workStageKey = "alta.workStage";

const stageLabels: Readonly<Record<WorkStage, string>> = { todo: "Inbox", running: "In progress", later: "Backlog", closed: "Closed" };
const stageEmpty: Readonly<Record<WorkStage, string>> = {
  todo: "Nothing waits for a decision.",
  running: "Nothing is in progress.",
  later: "Nothing is set aside for later.",
  closed: "Nothing here. The settings say whether closed tasks and completed plans are kept.",
};

/** The name of a stage, as the Work items tab of the desktop writes it. */
export const workStageLabel = (stage: WorkStage): string => stageLabels[stage];

/** What the list says when a stage has no items. */
export const workStageEmptyText = (stage: WorkStage): string => stageEmpty[stage];

/** The stage last chosen on this phone, or Inbox when none (or an unknown value) was kept. */
export function readWorkStage(store: Pick<KeyValueStore, "get">): WorkStage {
  const kept = store.get(workStageKey);
  return kept === "todo" || kept === "running" || kept === "later" || kept === "closed" ? kept : "todo";
}

/**
 * The items of one stage, newest first (an item that does not say when it was created comes last; the same day is ordered by
 * title, so that the list does not move).
 */
export function workStageItems(items: readonly WorkItem[], stage: WorkStage): readonly WorkItem[] {
  const newest = (a: WorkItem, b: WorkItem) => (a.created && b.created ? b.created.localeCompare(a.created) : a.created ? -1 : b.created ? 1 : 0) || a.title.localeCompare(b.title);
  return items.filter(item => item.stage === stage).sort(newest);
}

/** The count of every stage: what the computer answered, or counted from `items` when an older CodeAlta did not send counts. */
export function workStageCounts(items: readonly WorkItem[], counts?: Partial<WorkStageCounts> | null): WorkStageCounts {
  if (counts) return { todo: counts.todo ?? 0, running: counts.running ?? 0, later: counts.later ?? 0, closed: counts.closed ?? 0 };
  const counted = { todo: 0, running: 0, later: 0, closed: 0 };
  for (const item of items) counted[item.stage]++;
  return counted;
}

/** Whether an item can be started in a new session: it waits, or it is set aside. */
export const workStartable = (item: Pick<WorkItem, "stage">) => item.stage === "todo" || item.stage === "later";

/** Something the phone does to an item; `confirm` when it may delete its file, so that one tap does not. */
export type WorkCommand = Readonly<{ action: WorkItemAction; label: string; confirm?: boolean }>;

/** What can be done to an item where it is, in the order the desktop offers it. */
export function workCommands(item: Pick<WorkItem, "kind" | "status" | "stage">): readonly WorkCommand[] {
  const closed = item.stage === "closed";
  if (item.kind === "plan") {
    return [
      ...(item.status === "draft" ? [{ action: "ready", label: "Mark ready" } as const] : []),
      ...(closed ? [{ action: "reopen", label: "Reopen" } as const] : [{ action: "complete", label: "Mark done", confirm: true } as const]),
    ];
  }
  return [
    ...(item.stage === "todo" ? [{ action: "later", label: "Backlog" } as const] : []),
    ...(item.stage === "later" || closed ? [{ action: "reopen", label: "Back to Inbox" } as const] : []),
    ...(closed ? [] : [{ action: "complete", label: "Mark done", confirm: true } as const]),
    ...(item.stage === "todo" || item.stage === "later" ? [{ action: "dismiss", label: "Dismiss", confirm: true } as const] : []),
  ];
}

/** What the page says once a command is done. */
export function workDoneText(action: WorkItemAction, item: Pick<WorkItem, "kind" | "title">): string {
  const title = item.title.length > 40 ? `${item.title.slice(0, 39)}…` : item.title;
  const done = action === "later" ? "Moved to the backlog" : action === "dismiss" ? "Dismissed" : action === "complete" ? "Marked done" : action === "ready" ? "Marked ready"
    : item.kind === "plan" ? "Reopened" : "Back in the inbox";
  return `${done}: “${title}”`;
}

/**
 * The file of a task or of a plan that a link of a message names (`<folder>/.alta/tasks/<id>.md`, `<folder>/<plansFolder>/<id>.md`,
 * with or without a place in the file), with the folder it is in: empty for a path relative to the folder the session works
 * in. Null for a link to anything else.
 */
export function workItemLink(href: string | null | undefined, plansFolder = ".alta/plans"): Readonly<{ kind: "task" | "plan"; id: string; folder: string }> | null {
  if (!href) return null;
  let path = href.split("#", 1)[0].replace(/:\d+(?::\d+)?$/u, "");
  try { path = decodeURIComponent(path); } catch { /* Not escapes: the path is as it is written. */ }
  // As the folders are written: on a system that tells cases apart, `.ALTA` is another folder.
  const taskFound = /^(?:(.*)[\\/])?\.alta[\\/]tasks[\\/]([^\\/]+)\.md$/u.exec(path);
  if (taskFound) {
    const folder = (taskFound[1] ?? "").replace(/^\.(?:[\\/]|$)/u, "");
    return { kind: "task", id: taskFound[2], folder };
  }
  const normalizedPlans = (plansFolder || ".alta/plans").trim().replace(/\\/gu, "/").replace(/\/+$/u, "");
  if (!normalizedPlans) return null;
  const escaped = normalizedPlans.split("/").map(segment => segment.replace(/[.*+?^${}()|[\]\\]/gu, "\\$&")).join("[\\\\/]");
  const planFound = new RegExp(`^(?:(.*)[\\\\/])?${escaped}[\\\\/]([^\\\\/]+)\\.md$`, "u").exec(path);
  if (!planFound) return null;
  const folder = (planFound[1] ?? "").replace(/^\.(?:[\\/]|$)/u, "");
  return { kind: "plan", id: planFound[2], folder };
}

/** Extracts the configured plans folder from a project's work items (from any plan's `file` path), or `.alta/plans` when unknown. */
export function plansFolderOfItems(items: readonly Pick<WorkItem, "kind" | "file">[]): string {
  for (const item of items) {
    if (item.kind !== "plan" || !item.file) continue;
    const normalized = item.file.replace(/\\/gu, "/");
    const slash = normalized.lastIndexOf("/");
    if (slash > 0) return normalized.slice(0, slash);
  }
  return ".alta/plans";
}

/**
 * Whether such a file is the one of an item of the project of the session that links it: a path relative to a session that
 * works in the folder of the project, or a path in that folder. A file of a worktree of the session, or of another project,
 * is not: it may be another text under the same name, and what the phone does to an item is done to the one of the project.
 */
export function linksProjectItem(link: Readonly<{ folder: string }>, session: Readonly<{ worktree?: string | null }>, projectPath: string | null | undefined): boolean {
  if (link.folder === "") return !session.worktree;
  if (!projectPath) return false;
  // The folder as the computer writes it, whatever its separators. Its case counts: the page cannot ask the disk whether two
  // spellings are one folder, and a link that is not known to be the item opens as a file.
  const plain = (path: string) => path.replace(/\\/gu, "/").replace(/\/+$/u, "");
  return plain(link.folder) === plain(projectPath);
}

/** The day an item was created, as a card says it: the day and the month, with the year when it is not this one. */
export function workDay(created: string | null | undefined, now: Date, locale?: string): string | null {
  const day = /^(\d{4})-(\d{2})-(\d{2})/u.exec(created?.trim() ?? "");
  if (!day) return null;
  const date = new Date(Number(day[1]), Number(day[2]) - 1, Number(day[3]));
  if (Number.isNaN(date.getTime())) return null;
  return new Intl.DateTimeFormat(locale, { day: "numeric", month: "short", ...(date.getFullYear() === now.getFullYear() ? {} : { year: "numeric" }) }).format(date);
}
