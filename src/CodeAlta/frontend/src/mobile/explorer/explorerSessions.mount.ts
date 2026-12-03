// The view of the Explorer alone, in a rail as wide as the one the window starts with, over a fixture of the Mobile plugin: the test gives
// the phone's style sheet and the sessions, pushes live states and reads which sessions a click opened.
import type { Live, SessionPage } from "../contract";
import { createExplorerSessions } from "./explorerSessions";

type Fixture = { opened: string[]; push: ((update: Live) => void) | null; start(css: string, page: SessionPage): void };
const fixture: Fixture = {
  opened: [],
  push: null,
  start(css, page) {
    const host = document.getElementById("root")!;
    host.style.cssText = "width: 272px; height: 640px";
    const kept = new Map<string, string>();
    createExplorerSessions({
      window, host, css, open: id => fixture.opened.push(id), store: { get: key => kept.get(key) ?? null, set: (key, value) => kept.set(key, value) },
      api: {
        page: async (offset, limit) => {
          const sessions = (page.sessions ?? []).slice(offset, offset + limit);
          return { ...page, sessions, next: offset + sessions.length, hasMore: offset + sessions.length < (page.sessions ?? []).length };
        },
        live: (onUpdate, signal) => new Promise<void>(resolve => { fixture.push = onUpdate; signal.addEventListener("abort", () => resolve()); }),
      },
    });
  },
};
(window as unknown as { explorer: Fixture }).explorer = fixture;
