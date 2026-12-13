import type { SearchMessage, SearchPage, Session } from "./contract";
import { el } from "./dom";
import { sessionHash } from "./machines";
import { ago } from "./sessionStore";
import { timelineIcon } from "./timelineIcons";

/** The fewest characters searched, as the computer searches them. */
export const searchFrom = 2;
/** How long typing is waited for before the computer is asked. */
export const searchDelay = 250;
/** The key of the entry of the search in the history, where it keeps the entries under it: Back closes it. */
const historyKey = "listSearch";

/** The words of a query, without their case. */
export const queryWords = (query: string): string[] => query.toLowerCase().split(/\s+/u).filter(Boolean);

/** The parts of a text that the words are found in, in order and without overlap: what a result marks. */
export function wordRanges(text: string, words: readonly string[]): [start: number, end: number][] {
  const value = text.toLowerCase();
  const found: [number, number][] = [];
  for (const word of words) {
    if (!word) continue;
    for (let at = value.indexOf(word); at >= 0; at = value.indexOf(word, at + word.length)) found.push([at, at + word.length]);
  }
  found.sort((left, right) => left[0] - right[0] || right[1] - left[1]);
  const merged: [number, number][] = [];
  for (const range of found) {
    const last = merged.at(-1);
    if (last && range[0] <= last[1]) last[1] = Math.max(last[1], range[1]);
    else merged.push(range);
  }
  return merged;
}

/**
 * What the find bar of a session opens with for a message found: the words typed when the message holds them as they were
 * typed, else the longest word typed that it holds (the index finds words apart), else the words typed.
 */
export function findTextFor(query: string, snippet: string): string {
  const typed = query.trim().replace(/\s+/gu, " "), text = snippet.toLowerCase();
  if (text.includes(typed.toLowerCase())) return typed;
  const held = typed.split(" ").filter(word => text.includes(word.toLowerCase()));
  return held.reduce((longest, word) => word.length > longest.length ? word : longest, "") || typed;
}

/** Who wrote a message found, as the timeline names it. */
const roleLabel = (role: string | null): string => role === "user" ? "You" : role === "agent" ? "Agent message" : "Agent";

/** A tab of the results: the sessions whose title holds the words, the messages found, the archived sessions found. */
export type SearchTab = "sessions" | "messages" | "archived";
const tabNames: Readonly<Record<SearchTab, string>> = { sessions: "Sessions", messages: "Conversations", archived: "Archived" };
const tabEmpty: Readonly<Record<SearchTab, string>> = {
  sessions: "No session title holds these words.", messages: "No message holds these words.", archived: "No archived session title holds these words.",
};

/**
 * The tab the results show: the one the reader chose while it is there, else Sessions, or the first that found something
 * when Sessions found nothing. Archived is there only when it found something.
 */
export function shownTab(counts: Readonly<Record<SearchTab, number>>, chosen: SearchTab | null): SearchTab {
  if (chosen && (chosen !== "archived" || counts.archived > 0)) return chosen;
  return counts.sessions > 0 ? "sessions" : counts.messages > 0 ? "messages" : counts.archived > 0 ? "archived" : "sessions";
}

/**
 * The search of the sessions of this computer, from the magnifier of the list: a box at the top of the screen, with the
 * keyboard, as the find bar of a session. While it holds two characters or more, its results take the place of the list,
 * which stays as it was under them (its scroll, its folds), in tabs that each say how many they hold: the sessions whose
 * title holds the words, as cards of the list, the messages of the conversations that the index of the computer finds, and
 * the archived sessions, which a tap opens to read. A message opens its session with its find bar on the words. Back
 * closes the search, as ✕ does; a session opened from it goes back to the results, on the tab it was opened from.
 */
export function createListSearch(options: Readonly<{
  window: Window & typeof globalThis;
  /** The page of the list, whose content the results replace. */
  home: HTMLElement;
  /** Searches the computer; `signal` cancels a search that a newer one replaces. */
  search: (query: string, signal: AbortSignal) => Promise<SearchPage>;
  /** The card of a session found, as the list draws it. */
  card: (session: Session) => HTMLElement;
  /** Whether the list shows the sessions of other machines than this computer, which the search does not look through. */
  elsewhere: () => boolean;
  /** Whether the page shown is the list. */
  onList: () => boolean;
  /** Opens the session of a message, its find bar on `text`. */
  openMessage: (message: SearchMessage, text: string) => void;
  /** Opens an archived session, to read: it is restored from its page. */
  openArchived: (session: Session) => void;
  /** What to tell of a failure; null when the page already told it (the phone was signed out). */
  failure: (error: unknown) => string | null;
}>) {
  const { window, home } = options, document = window.document;
  const make = <K extends keyof HTMLElementTagNameMap>(tag: K, className?: string | null, text?: string | number | null) => el(document, tag, className, text);

  const bar = make("div", "find-bar list-search");
  bar.setAttribute("role", "search");
  bar.setAttribute("aria-label", "Search sessions");
  bar.hidden = true;
  const row = make("div", "find-bar-row");
  const input = make("input", "find-bar-query");
  input.type = "search";
  input.enterKeyHint = "search";
  input.placeholder = "Search sessions";
  input.maxLength = 200;
  input.autocomplete = "off";
  input.spellcheck = false;
  input.setAttribute("autocapitalize", "off");
  input.setAttribute("autocorrect", "off");
  input.setAttribute("aria-label", "Search sessions");
  const close = make("button", "icon-btn find-bar-close");
  close.type = "button";
  close.setAttribute("aria-label", "Close the search");
  close.title = "Close the search";
  close.append(timelineIcon(document, "close"));
  row.append(input, close);
  bar.append(row);
  document.body.append(bar);

  const results = make("section", "search-results");
  results.setAttribute("aria-label", "Search results");
  results.hidden = true;
  const note = make("p", "search-note muted");
  note.setAttribute("role", "status");
  note.setAttribute("aria-live", "polite");
  const tabList = make("div", "search-tabs");
  tabList.setAttribute("role", "tablist");
  tabList.setAttribute("aria-label", "Results");
  tabList.hidden = true;
  const panel = make("div", "search-panel");
  panel.id = "search-panel";
  panel.setAttribute("role", "tabpanel");
  const tabs = new Map<SearchTab, HTMLButtonElement>();
  for (const tab of Object.keys(tabNames) as SearchTab[]) {
    const button = make("button", "search-tab");
    button.type = "button";
    button.id = `search-tab-${tab}`;
    button.dataset.tab = tab;
    button.setAttribute("role", "tab");
    button.setAttribute("aria-controls", panel.id);
    button.append(make("span", null, tabNames[tab]), make("span", "search-tab-count"));
    button.addEventListener("click", () => {
      if (tab === shown) return;
      chosen = tab;
      draw();
      window.scrollTo(0, 0);
    });
    tabs.set(tab, button);
    tabList.append(button);
  }
  results.append(note, tabList, panel);
  home.prepend(results);

  // `away`: a session or the new-session form was opened from the search, which waits for the way back to the list.
  // `pushed`: the entry of the search in the history is the one it pushed, which Back leaves for the list.
  // `chosen`: the tab the reader tapped, kept while the words change; `shown`: the tab drawn.
  let open = false, away = false, pushed = false, page: SearchPage | null = null;
  let chosen: SearchTab | null = null, shown: SearchTab = "sessions";
  let timer = 0, running: AbortController | null = null, listScroll = 0, resultsScroll = 0;

  const ownEntry = () => !!(window.history.state as Record<string, unknown> | null)?.[historyKey];
  const markEntry = () => window.history.replaceState({ ...(window.history.state as object | null ?? {}), [historyKey]: true }, "");

  // The results in place of the list, or the list back where it was.
  function showResults(shown: boolean) {
    if (shown === home.classList.contains("searching")) return;
    if (shown) listScroll = window.scrollY;
    home.classList.toggle("searching", shown);
    results.hidden = !shown;
    const target = shown ? 0 : listScroll;
    window.scrollTo(0, target);
    if (!shown) {
      // Closing search via history.back() runs in popstate; browsers may apply history scroll restoration right after.
      window.requestAnimationFrame(() => {
        if (!home.classList.contains("searching") && options.onList()) window.scrollTo(0, target);
      });
    }
  }

  function cancel() {
    window.clearTimeout(timer);
    timer = 0;
    running?.abort();
    running = null;
    results.removeAttribute("aria-busy");
  }

  // What is typed is searched once typing pauses; less than two characters shows the list.
  function typed() {
    cancel();
    const text = input.value.trim();
    if (text.length < searchFrom) { clear(); showResults(false); return; }
    showResults(true);
    timer = window.setTimeout(() => void run(text), searchDelay);
  }

  async function run(text: string) {
    timer = 0;
    const mine = new AbortController();
    running = mine;
    results.setAttribute("aria-busy", "true");
    if (!page) note.textContent = "Searching…";
    try {
      const found = await options.search(text, mine.signal);
      if (running !== mine) return;
      page = found;
      draw();
    } catch (error) {
      if (running !== mine) return;
      const said = options.failure(error);
      note.textContent = said ? `Not searched: ${said}` : "";
    } finally {
      if (running === mine) { running = null; results.removeAttribute("aria-busy"); }
    }
  }

  function draw() {
    if (!page) return;
    const words = queryWords(page.query), now = Date.now();
    const said: string[] = [];
    if (options.elsewhere()) said.push(`Searching on ${page.machine}.`);
    if (page.error) said.push(page.error);
    if (page.searchOff) said.push("Search is off on this computer: only the titles of the sessions were searched.");
    const counts: Record<SearchTab, number> = { sessions: page.sessions.length, messages: page.messages.length, archived: page.archived.length };
    const found = counts.sessions + counts.messages + counts.archived > 0;
    if (!found) said.push("Nothing found.");
    note.textContent = said.join(" ");
    tabList.hidden = !found;
    if (!found) { panel.replaceChildren(); return; }
    shown = shownTab(counts, chosen);
    for (const [tab, button] of tabs) {
      button.hidden = tab === "archived" && counts.archived === 0;
      button.setAttribute("aria-selected", String(tab === shown));
      button.tabIndex = tab === shown ? 0 : -1;
      button.lastElementChild!.textContent = String(counts[tab]);
    }
    panel.setAttribute("aria-labelledby", tabs.get(shown)!.id);
    const rows = shown === "sessions" ? page.sessions.map(sessionRow)
      : shown === "messages" ? page.messages.map(message => messageRow(message, words, now))
      : page.archived.map(session => archivedRow(session, now));
    if (!rows.length) { panel.replaceChildren(make("p", "search-empty muted", tabEmpty[shown])); return; }
    const list = make("ul", "list");
    list.setAttribute("aria-label", tabNames[shown]);
    list.append(...rows);
    panel.replaceChildren(list);
  }

  // No results: nothing found yet, or the words are too short; the tab chosen stays for the next words.
  function clear() {
    page = null;
    panel.replaceChildren();
    tabList.hidden = true;
    note.textContent = "";
  }

  function sessionRow(session: Session): HTMLLIElement {
    const item = make("li", "search-row");
    item.dataset.id = session.id;
    item.append(options.card(session));
    return item;
  }

  // The head of a row: the title of its session and the time.
  function head(title: string | null, when: string | null, now: number): HTMLElement {
    const line = make("div", "head");
    line.append(make("div", "title", title || "(untitled session)"));
    if (when) line.append(make("span", "ago", ago(when, now)));
    return line;
  }

  function messageRow(message: SearchMessage, words: readonly string[], now: number): HTMLLIElement {
    const item = make("li", "search-row");
    const card = make("div", "card search-card");
    const link = make("a", "card-link search-message");
    link.href = sessionHash(message.sessionId);
    const facts = make("div", "meta", [roleLabel(message.role), message.project].filter(Boolean).join(" · "));
    const snippet = make("p", "search-snippet");
    let at = 0;
    for (const [start, end] of wordRanges(message.snippet, words)) {
      snippet.append(document.createTextNode(message.snippet.slice(at, start)), make("mark", null, message.snippet.slice(start, end)));
      at = end;
    }
    snippet.append(document.createTextNode(message.snippet.slice(at)));
    link.append(head(message.title, message.at, now), facts, snippet);
    link.addEventListener("click", event => {
      event.preventDefault();
      options.openMessage(message, findTextFor(page?.query ?? "", message.snippet));
    });
    card.append(link);
    item.append(card);
    return item;
  }

  function archivedRow(session: Session, now: number): HTMLLIElement {
    const item = make("li", "search-row");
    item.dataset.id = session.id;
    const card = make("div", "card search-card");
    const link = make("a", "card-link search-archived");
    link.href = sessionHash(session.id);
    link.append(head(session.title, session.lastActivity, now), make("div", "meta", session.project ?? ""));
    link.addEventListener("click", event => {
      event.preventDefault();
      options.openArchived(session);
    });
    card.append(link);
    item.append(card);
    return item;
  }

  // The bar stays on the top of what is seen, where a browser that does not shrink the page for its keyboard has moved it,
  // and the tabs stay under it while the results scroll.
  function place() {
    if (!open || away) return;
    bar.style.top = `${Math.max(0, window.visualViewport?.offsetTop ?? 0)}px`;
    tabList.style.top = `${bar.getBoundingClientRect().bottom}px`;
  }

  // The arrows go from tab to tab, as in any list of tabs: only the tab shown is in the order of Tab.
  tabList.addEventListener("keydown", event => {
    const step = event.key === "ArrowRight" ? 1 : event.key === "ArrowLeft" ? -1 : 0;
    if (!step) return;
    event.preventDefault();
    const visible = [...tabs.values()].filter(button => !button.hidden);
    const next = visible[(visible.indexOf(tabs.get(shown)!) + step + visible.length) % visible.length];
    next.click();
    next.focus();
  });
  window.visualViewport?.addEventListener("resize", place);
  window.visualViewport?.addEventListener("scroll", place);

  input.addEventListener("input", typed);
  input.addEventListener("keydown", event => {
    // The Search key of the keyboard closes it: the results are searched as they are typed. Enter that ends a composition is the input method's.
    if (event.key === "Enter" && !event.isComposing && event.keyCode !== 229) { event.preventDefault(); input.blur(); }
  });
  bar.addEventListener("keydown", event => {
    if (event.key !== "Escape") return;
    event.preventDefault();
    event.stopPropagation();
    leave();
  });
  // A tap on ✕ leaves the keyboard as it is until the search closes.
  bar.addEventListener("mousedown", event => { if ((event.target as Element | null)?.closest("button")) event.preventDefault(); });
  close.addEventListener("click", () => leave());

  // The search left the list for a session: it waits, hidden, with its results and where they were scrolled.
  function leaveList() {
    if (away) return;
    away = true;
    resultsScroll = home.classList.contains("searching") ? window.scrollY : 0;
    bar.hidden = true;
    if (document.activeElement === input) input.blur();
  }
  // Back on the list: the search shows again as it was left, the cards with what their sessions do now. Its entry in the
  // history is the one the page came back to, else the list's own entry takes it, so that Back closes the search there too.
  function backOnList() {
    if (!away) return;
    away = false;
    if (!ownEntry()) { markEntry(); pushed = false; }
    bar.hidden = false;
    place();
    draw();
    if (home.classList.contains("searching")) window.requestAnimationFrame(() => window.scrollTo(0, resultsScroll));
  }
  const popped = () => {
    if (!open) return;
    if (!options.onList()) leaveList();
    else if (away) backOnList();
    else if (!ownEntry()) end();
  };

  /** Opens the search on the text looked for last, with the keyboard: called from a tap, as the keyboard opens only then. */
  function start() {
    if (open) { input.focus(); input.select(); return; }
    open = true;
    away = false;
    pushed = true;
    bar.hidden = false;
    window.history.pushState({ ...(window.history.state as object | null ?? {}), [historyKey]: true }, "");
    window.addEventListener("popstate", popped);
    place();
    input.focus({ preventScroll: true });
    input.select();
    typed();
  }
  // Closes the search by its entry in the history, when it pushed the one shown.
  function leave() {
    if (!open) return;
    if (pushed && ownEntry()) { window.history.back(); return; }
    end();
    unmarkEntry();
  }
  /** Clears the results and their history marker without navigating, such as when a phone is signed out. */
  function dismiss() {
    end();
    input.value = "";
    unmarkEntry();
  }
  function unmarkEntry() {
    if (ownEntry()) {
      const state = { ...(window.history.state as Record<string, unknown>) };
      delete state[historyKey];
      window.history.replaceState(state, "");
    }
  }
  /** Closes the search at once: the list shows again as it was. */
  function end() {
    if (!open) return;
    open = false;
    away = false;
    window.removeEventListener("popstate", popped);
    cancel();
    if (document.activeElement === input) input.blur();
    bar.hidden = true;
    clear();
    chosen = null;
    showResults(false);
  }

  return {
    open: start,
    close: leave,
    dismiss,
    /** The page shown changed: the search hides while a session or the new-session form is shown, and shows again on the list. */
    pageShown(list: boolean) {
      if (!open) return;
      if (list) backOnList(); else leaveList();
    },
  };
}

/** The search of the sessions of the list. */
export type ListSearch = ReturnType<typeof createListSearch>;
