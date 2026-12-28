import type { Api, KeyValueStore } from "./api";
import type { WorkItem, WorkItemAction, WorkItemListStatus, WorkItemPage, WorkStage, WorkStageCounts } from "./contract";
import { el, icon } from "./dom";
import { sessionHash } from "./machines";
import type { MarkdownView } from "./markdownView";
import {
  readWorkStage, workCommands, workDay, workDoneText, workHash, workKey, workKindLabel, workKindTone, workListHash,
  workStageCounts, workStageEmptyText, workStageItems, workStageKey, workStageLabel, workStages, workStartHash, workStartable,
  workStatusLabel, workStatusTone, type WorkRoute,
} from "./workItems";

/**
 * The work items of this computer on the phone: the four stages of tasks and plans (Inbox, In progress, Backlog and Closed),
 * with their counts at the top in `list`, and one item with its text and what can be done to it in `item`. Closed items are
 * read only when the Closed stage is opened, so they never crowd out open ones. The server decides what the phone may read
 * and do; nothing is kept here but what it last answered and the last stage chosen.
 */
export function createWorkItemsPage(options: Readonly<{
  window: Window & typeof globalThis;
  api: Pick<Api, "workItems" | "workItem" | "actOnWorkItem">;
  store: KeyValueStore;
  /** The page of the list (`#work`) and the page of one item (`#work-item`). */
  list: HTMLElement; item: HTMLElement;
  markdown: MarkdownView;
  /** The projects the list keeps to: those of the list of sessions of this computer. */
  projects: () => readonly string[];
  toast: (text: string) => void;
  /** What to say of a failed call; null when the phone was signed out, which the page says itself. */
  failure: (error: unknown) => string | null;
  /** Called once an item changed or went: what the page knows of the items of its project is out of date. */
  changed?: (projectId: string) => void;
}>) {
  const { window, api } = options, document = window.document;
  const make = <K extends keyof HTMLElementTagNameMap>(tag: K, className?: string | null, text?: string | number | null) => el(document, tag, className, text);
  const tabsBar = options.list.querySelector<HTMLElement>(".work-tabs")!;
  const listNote = options.list.querySelector<HTMLElement>(".work-note")!;
  const panel = options.list.querySelector<HTMLElement>(".work-panel")!;
  const itemNote = options.item.querySelector<HTMLElement>(".work-note")!, body = options.item.querySelector<HTMLElement>(".work-item")!;
  let stage: WorkStage = readWorkStage(options.store);
  let openItems: readonly WorkItem[] | null = null, closedItems: readonly WorkItem[] | null = null;
  let counts: WorkStageCounts | null = null;
  let openTruncated = false, closedTruncated = false;
  let openError: string | null = null, closedError: string | null = null;
  let loadedProjectsKey: string | null = null, inFlightBucket: WorkItemListStatus | null = null;
  let listRead = 0, itemRead = 0;
  let shown: WorkItemPage | null = null, shownRoute: Extract<WorkRoute, { page: "item" | "start" }> | null = null;
  let busy = false, armed: WorkItemAction | null = null, armTimer = 0;

  const bucketOf = (value: WorkStage): WorkItemListStatus => value === "closed" ? "closed" : "open";
  const activeItems = () => stage === "closed" ? closedItems : openItems;

  const tabs = new Map<WorkStage, { button: HTMLButtonElement; count: HTMLSpanElement }>();
  for (const kind of workStages) {
    const button = make("button", "work-tab");
    button.type = "button";
    button.id = `work-tab-${kind}`;
    button.dataset.stage = kind;
    button.setAttribute("role", "tab");
    button.setAttribute("aria-controls", panel.id);
    const count = make("span", "work-tab-count");
    count.hidden = true;
    button.append(make("span", null, workStageLabel(kind)), count);
    button.addEventListener("click", () => chooseStage(kind));
    tabs.set(kind, { button, count });
    tabsBar.append(button);
  }
  tabsBar.addEventListener("keydown", event => {
    const current = workStages.indexOf(stage);
    const next = event.key === "ArrowRight" ? (current + 1) % workStages.length
      : event.key === "ArrowLeft" ? (current - 1 + workStages.length) % workStages.length
      : event.key === "Home" ? 0
      : event.key === "End" ? workStages.length - 1 : -1;
    if (next < 0) return;
    event.preventDefault();
    const chosen = workStages[next];
    chooseStage(chosen);
    tabs.get(chosen)?.button.focus();
  });

  const tag = (className: string, text: string, tone?: string) => { const mark = make("span", className, text); if (tone) mark.dataset.tone = tone; return mark; };

  // What tells an item apart, on one line: what it is, its short id, its project, its tags, and its status when the stage does not say it.
  function facts(entry: WorkItem, status: boolean, project: boolean): HTMLDivElement {
    const line = make("div", "work-facts");
    line.append(tag("work-kind", workKindLabel(entry), workKindTone(entry)));
    if (status) line.append(tag("work-status", workStatusLabel(entry), workStatusTone(entry)));
    if (entry.shortId) line.append(make("code", "work-id", entry.shortId));
    if (project && entry.project) line.append(make("span", "work-project", entry.project));
    for (const name of entry.tags) line.append(make("span", "work-tag", `#${name}`));
    return line;
  }

  function card(entry: WorkItem, stageLabel: string, now: Date): HTMLLIElement {
    const row = make("li", "work-row"), element = make("div", "card work-card"), anchor = make("a", "card-link");
    row.dataset.key = workKey(entry);
    anchor.href = workHash(entry);
    const head = make("div", "head");
    head.append(make("div", "title", entry.title));
    const day = workDay(entry.created, now);
    if (day) head.append(make("span", "ago", day));
    anchor.append(head, facts(entry, workStatusLabel(entry) !== stageLabel, true));
    const text = entry.summary ?? entry.statusText;
    if (text) anchor.append(make("div", "line work-summary", text));
    element.append(anchor);
    row.append(element);
    return row;
  }

  function renderTabs() {
    for (const kind of workStages) {
      const { button, count } = tabs.get(kind)!;
      const selected = kind === stage;
      button.setAttribute("aria-selected", String(selected));
      button.tabIndex = selected ? 0 : -1;
      if (counts) {
        const value = counts[kind];
        count.textContent = String(value);
        count.hidden = false;
        if (value === 0) count.dataset.zero = ""; else delete count.dataset.zero;
      } else {
        count.textContent = "";
        count.hidden = true;
        delete count.dataset.zero;
      }
    }
    panel.setAttribute("aria-labelledby", `work-tab-${stage}`);
  }

  function renderList() {
    renderTabs();
    const bucket = activeItems();
    if (bucket === null) { panel.replaceChildren(); return; }
    const label = workStageLabel(stage), matching = workStageItems(bucket, stage);
    if (!matching.length) {
      panel.replaceChildren(make("p", "muted work-empty", workStageEmptyText(stage)));
      return;
    }
    const now = new Date(), list = make("ul", "list");
    list.setAttribute("aria-label", label);
    list.append(...matching.map(entry => card(entry, label, now)));
    panel.replaceChildren(list);
  }

  function updateListNote() {
    const closed = stage === "closed";
    const bucket = activeItems();
    const error = closed ? closedError : openError;
    const truncated = closed ? closedTruncated : openTruncated;
    if (error) { listNote.textContent = error; return; }
    if (bucket === null) { listNote.textContent = inFlightBucket === bucketOf(stage) ? "Loading…" : ""; return; }
    listNote.textContent = truncated
      ? `Only the first ${bucket.length} ${closed ? "closed " : ""}work items are listed: keep the list to fewer projects to see the others.`
      : "";
  }

  function chooseStage(next: WorkStage) {
    if (next === stage) return;
    stage = next;
    options.store.set(workStageKey, next);
    const target = bucketOf(next);
    if (activeItems() !== null) {
      if (inFlightBucket && inFlightBucket !== target) { listRead++; inFlightBucket = null; }
      renderList();
      updateListNote();
      return;
    }
    renderList();
    if (inFlightBucket === target) { updateListNote(); return; }
    void readList(false);
  }

  /** Reads the list again, of the projects it keeps to now. */
  async function readList(invalidateOther = true) {
    const read = ++listRead, projects = options.projects(), projectsKey = JSON.stringify(projects);
    const target = bucketOf(stage);
    if (projectsKey !== loadedProjectsKey) {
      openItems = closedItems = counts = null;
      openTruncated = closedTruncated = false;
      openError = closedError = null;
      loadedProjectsKey = projectsKey;
    } else if (invalidateOther) {
      if (target === "closed") { openItems = null; openTruncated = false; openError = null; }
      else { closedItems = null; closedTruncated = false; closedError = null; }
    }
    inFlightBucket = target;
    renderTabs();
    if (activeItems() === null) { panel.replaceChildren(); listNote.textContent = "Loading…"; }
    try {
      const page = await api.workItems(projects, target);
      if (read !== listRead) return;
      inFlightBucket = null;
      const received = page.items ?? [];
      if (target === "closed") {
        closedItems = received;
        closedTruncated = !!page.truncated;
        closedError = page.error ?? null;
        counts = page.counts ? workStageCounts([], page.counts) : { ...(counts ?? { todo: 0, running: 0, later: 0, closed: 0 }), closed: received.length };
      } else {
        openItems = received;
        openTruncated = !!page.truncated;
        openError = page.error ?? null;
        counts = workStageCounts(received, page.counts);
      }
      renderList();
      updateListNote();
    } catch (error) {
      const text = options.failure(error);
      if (read === listRead) {
        inFlightBucket = null;
        if (text !== null) listNote.textContent = `Work items not read: ${text}`;
      }
    }
  }

  function disarm() { window.clearTimeout(armTimer); armed = null; }

  // A command that may delete the file of the item asks again in its own button, for a few seconds.
  function commandButton(entry: WorkItem, command: ReturnType<typeof workCommands>[number]): HTMLButtonElement {
    const asking = armed === command.action;
    const button = make("button", `ghost work-command${asking ? " armed" : ""}`, asking ? `${command.label}?` : command.label);
    button.type = "button";
    button.dataset.action = command.action;
    button.disabled = busy;
    button.addEventListener("click", () => {
      if (command.confirm && !asking) {
        disarm();
        armed = command.action;
        armTimer = window.setTimeout(() => { armed = null; renderItem(); }, 4000);
        renderItem();
        options.item.querySelector<HTMLButtonElement>(`.work-command[data-action="${command.action}"]`)?.focus();
        return;
      }
      void act(entry, command.action);
    });
    return button;
  }

  function renderItem() {
    if (!shown) { body.hidden = true; return; }
    const entry = shown.item;
    const head = facts(entry, true, false);
    const title = make("h1", "work-title", entry.title);
    const meta = make("div", "work-meta");
    const day = workDay(entry.created, new Date());
    for (const text of [entry.project, day]) {
      if (!text) continue;
      // A space between facts: where the line may break.
      if (meta.lastChild) meta.append(document.createTextNode(" "));
      meta.append(make("span", "meta-item", text));
    }
    const parts: HTMLElement[] = [head, title, meta];
    if (entry.statusText) parts.push(make("p", "work-status-text", entry.statusText));
    if (entry.session) {
      const link = make("a", "work-session");
      link.href = sessionHash(entry.session.id);
      link.setAttribute("aria-label", `Open the session that does it: ${entry.session.title || "untitled session"}`);
      link.append(icon(document, "chat"), make("span", "work-session-title", entry.session.title || "(untitled session)"), icon(document, "chevron"));
      parts.push(link);
    }
    const actions = make("div", "work-actions");
    if (workStartable(entry)) {
      const start = make("a", "primary work-start", "Start");
      start.href = workStartHash(entry);
      start.prepend(icon(document, "send"));
      actions.append(start);
    }
    actions.append(...workCommands(entry).map(command => commandButton(entry, command)));
    if (actions.childElementCount) parts.push(actions);
    const text = make("div", "markdown-content work-text");
    const fill = () => { options.markdown.fill(text, shown?.markdown ?? "", fill); };
    fill();
    parts.push(text);
    if (shown.truncated) parts.push(make("p", "muted work-cut", "The rest of the text is not shown."));
    body.replaceChildren(...parts);
    body.hidden = false;
  }

  async function act(entry: WorkItem, action: WorkItemAction) {
    if (busy) return;
    disarm();
    busy = true;
    renderItem();
    try {
      const result = await api.actOnWorkItem(entry.projectId, entry.kind, entry.id, action);
      options.toast(workDoneText(action, entry));
      options.changed?.(entry.projectId);
      const key = workKey(entry);
      const without = (list: readonly WorkItem[] | null) => list ? list.filter(known => workKey(known) !== key) : null;
      const upsert = (list: readonly WorkItem[] | null, next: WorkItem) => list ? [next, ...list.filter(known => workKey(known) !== key)] : null;
      if (result.item) {
        const nextClosed = result.item.stage === "closed";
        openItems = nextClosed ? without(openItems) : upsert(openItems, result.item);
        closedItems = nextClosed ? upsert(closedItems, result.item) : without(closedItems);
      } else {
        openItems = without(openItems);
        closedItems = without(closedItems);
      }
      if (counts && entry.stage !== result.item?.stage) {
        const next = { ...counts };
        next[entry.stage] = Math.max(0, next[entry.stage] - 1);
        if (result.item) next[result.item.stage]++;
        counts = next;
      }
      if (shown && workKey(shown.item) === key) {
        // An item whose file is gone has nothing left to show: back to the list.
        if (!result.item) { shown = null; shownRoute = null; busy = false; window.location.hash = workListHash; return; }
        shown = { ...shown, item: result.item };
      }
    } catch (error) {
      const text = options.failure(error);
      if (text !== null) itemNote.textContent = `Not done: ${text}`;
    } finally {
      busy = false;
      renderItem();
    }
  }

  /** Shows an item: what the page holds of it at once (the list, or an answer just read), then what the computer says of it now. */
  async function showItem(route: Extract<WorkRoute, { page: "item" | "start" }>, known?: WorkItemPage | null) {
    const read = ++itemRead, key = workKey(route);
    if (!shown || workKey(shown.item) !== key) { shown = known ?? null; disarm(); }
    shownRoute = route;
    itemNote.textContent = shown ? "" : "Loading…";
    renderItem();
    try {
      const page = known && workKey(known.item) === key ? known : await api.workItem(route.projectId, route.kind, route.id);
      if (read !== itemRead) return;
      shown = page;
      itemNote.textContent = page.error ?? "";
      renderItem();
    } catch (error) {
      const text = options.failure(error);
      if (read !== itemRead || text === null) return;
      shown = null;
      itemNote.textContent = `Not read: ${text}`;
      renderItem();
    }
  }

  renderTabs();
  options.markdown.handle(body, text => options.toast(text));

  return {
    readList: () => readList(true),
    showItem,
    /** Reads again what is on screen. */
    refresh: (page: WorkRoute["page"] | null) => page === "list" ? readList(true) : page === "item" && shownRoute ? showItem(shownRoute) : Promise.resolve(),
    /** The item shown, when it is the one a route names. */
    shownItem: (route: Pick<WorkItem, "projectId" | "kind" | "id">) => shown && workKey(shown.item) === workKey(route) ? shown.item : null,
    /** The items last listed in the active bucket. */
    items: () => activeItems() ?? [],
    /** Forgets what was read: the phone was signed out. */
    clear() {
      openItems = closedItems = counts = null;
      openTruncated = closedTruncated = false;
      openError = closedError = null;
      loadedProjectsKey = inFlightBucket = null;
      shown = null; shownRoute = null; listRead++; itemRead++;
      renderTabs(); panel.replaceChildren(); body.hidden = true; listNote.textContent = itemNote.textContent = "";
    },
  };
}

/** The page of the work items. */
export type WorkItemsPage = ReturnType<typeof createWorkItemsPage>;
