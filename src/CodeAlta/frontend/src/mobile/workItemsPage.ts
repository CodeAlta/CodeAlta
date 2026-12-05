import type { Api } from "./api";
import type { WorkItem, WorkItemAction, WorkItemPage } from "./contract";
import { el, icon } from "./dom";
import { sessionHash } from "./machines";
import type { MarkdownView } from "./markdownView";
import { workCommands, workDay, workDoneText, workHash, workKey, workKindLabel, workKindTone, workListHash, workSections, workStartHash, workStartable, workStatusLabel, workStatusTone, type WorkRoute } from "./workItems";

/**
 * The work items of this computer on the phone: the list of the tasks and the plans that are not closed, in `list`, and one
 * item with its text and what can be done to it, in `item`. The server decides what the phone may read and do; nothing is
 * kept here but what it last answered.
 */
export function createWorkItemsPage(options: Readonly<{
  window: Window & typeof globalThis;
  api: Pick<Api, "workItems" | "workItem" | "actOnWorkItem">;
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
  const listNote = options.list.querySelector<HTMLElement>(".work-note")!, sections = options.list.querySelector<HTMLElement>(".work-sections")!;
  const itemNote = options.item.querySelector<HTMLElement>(".work-note")!, body = options.item.querySelector<HTMLElement>(".work-item")!;
  let items: readonly WorkItem[] = [], listRead = 0, itemRead = 0;
  let shown: WorkItemPage | null = null, shownRoute: Extract<WorkRoute, { page: "item" | "start" }> | null = null;
  let busy = false, armed: WorkItemAction | null = null, armTimer = 0;

  const tag = (className: string, text: string, tone?: string) => { const mark = make("span", className, text); if (tone) mark.dataset.tone = tone; return mark; };

  // What tells an item apart, on one line: what it is, its short id, its project, its tags, and its status when the section does not say it.
  function facts(entry: WorkItem, status: boolean, project: boolean): HTMLDivElement {
    const line = make("div", "work-facts");
    line.append(tag("work-kind", workKindLabel(entry), workKindTone(entry)));
    if (status) line.append(tag("work-status", workStatusLabel(entry), workStatusTone(entry)));
    if (entry.shortId) line.append(make("code", "work-id", entry.shortId));
    if (project && entry.project) line.append(make("span", "work-project", entry.project));
    for (const name of entry.tags) line.append(make("span", "work-tag", `#${name}`));
    return line;
  }

  function card(entry: WorkItem, sectionLabel: string, now: Date): HTMLLIElement {
    const row = make("li", "work-row"), element = make("div", "card work-card"), anchor = make("a", "card-link");
    row.dataset.key = workKey(entry);
    anchor.href = workHash(entry);
    const head = make("div", "head");
    head.append(make("div", "title", entry.title));
    const day = workDay(entry.created, now);
    if (day) head.append(make("span", "ago", day));
    anchor.append(head, facts(entry, workStatusLabel(entry) !== sectionLabel, true));
    const text = entry.summary ?? entry.statusText;
    if (text) anchor.append(make("div", "line work-summary", text));
    element.append(anchor);
    row.append(element);
    return row;
  }

  function renderList() {
    const now = new Date();
    sections.replaceChildren(...workSections(items).map(section => {
      const block = make("section", "work-section");
      block.dataset.stage = section.stage;
      const heading = make("h2", "work-heading", section.label);
      heading.append(make("span", "work-count", section.items.length));
      const list = make("ul", "list");
      list.setAttribute("aria-label", section.label);
      list.append(...section.items.map(entry => card(entry, section.label, now)));
      block.append(heading, list);
      return block;
    }));
  }

  /** Reads the list again, of the projects it keeps to now. */
  async function readList() {
    const read = ++listRead, projects = options.projects();
    if (!items.length) listNote.textContent = "Loading…";
    try {
      const page = await api.workItems(projects);
      if (read !== listRead) return;
      items = page.items ?? [];
      renderList();
      listNote.textContent = page.error || (page.truncated ? `Only the first ${items.length} work items are listed: keep the list to fewer projects to see the others.` : items.length ? "" : projects.length > 1 ? "No work items in these projects." : projects.length ? "No work items in this project." : "No work items.");
    } catch (error) {
      const text = options.failure(error);
      if (read === listRead && text !== null) listNote.textContent = `Work items not read: ${text}`;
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
      items = result.item ? items.map(known => workKey(known) === key ? result.item! : known) : items.filter(known => workKey(known) !== key);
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

  options.markdown.handle(body, text => options.toast(text));

  return {
    readList,
    showItem,
    /** Reads again what is on screen. */
    refresh: (page: WorkRoute["page"] | null) => page === "list" ? readList() : page === "item" && shownRoute ? showItem(shownRoute) : Promise.resolve(),
    /** The item shown, when it is the one a route names. */
    shownItem: (route: Pick<WorkItem, "projectId" | "kind" | "id">) => shown && workKey(shown.item) === workKey(route) ? shown.item : null,
    /** The items last listed. */
    items: () => items,
    /** Forgets what was read: the phone was signed out. */
    clear() { items = []; shown = null; shownRoute = null; listRead++; itemRead++; sections.replaceChildren(); body.hidden = true; listNote.textContent = itemNote.textContent = ""; },
  };
}

/** The page of the work items. */
export type WorkItemsPage = ReturnType<typeof createWorkItemsPage>;
