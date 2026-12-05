// The bridge of the spaces fixture, whose host activity a test drives, with a list of sessions the test changes:
// a session named in `sessionListFixture.titles` is listed under that title from the next reading of the list.
// No native bridge or user catalog is touched.
import type { WorkspaceSnapshot } from "#neoastra";
import { workspace as fixtureWorkspace } from "./spaces/spaces.neoastra.mount";
export * from "./spaces/spaces.neoastra.mount";

const fixture: {
  titles: Record<string, string>;
  /** With `hold`, a reading of the list waits (`waiting`) until the test lets it go on. */
  hold: boolean; waiting: (() => void) | null;
  /**
   * Keeps the page busy for `busyMilliseconds`, then lets the reading that waits go on: what the pointer does
   * meanwhile reaches the page right after the list is answered, before the page is drawn with it.
   */
  answerAfterBusy: (busyMilliseconds: number) => void;
} = { titles: {}, hold: false, waiting: null, answerAfterBusy: busyMilliseconds => {
  const answer = fixture.waiting;
  fixture.waiting = null;
  for (const end = performance.now() + busyMilliseconds; performance.now() < end;) { /* The page answers nothing meanwhile. */ }
  answer?.();
} };
Object.assign(window, { sessionListFixture: fixture });
export const workspace = { ...fixtureWorkspace,
  snapshot: async (): Promise<WorkspaceSnapshot> => {
    if (fixture.hold) await new Promise<void>(resolve => { fixture.waiting = resolve; });
    const snapshot = await fixtureWorkspace.snapshot() as WorkspaceSnapshot;
    return { ...snapshot, sessions: snapshot.sessions.map(row => row.id in fixture.titles ? { ...row, title: fixture.titles[row.id] } : row) };
  },
};
