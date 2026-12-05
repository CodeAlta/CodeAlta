// The bridge of the spaces fixture, whose host activity a test drives, with a list of sessions the test changes:
// a session named in `sessionListFixture.titles` is listed under that title from the next reading of the list.
// No native bridge or user catalog is touched.
import type { WorkspaceSnapshot } from "#neoastra";
import { workspace as fixtureWorkspace } from "./spaces/spaces.neoastra.mount";
export * from "./spaces/spaces.neoastra.mount";

const fixture: { titles: Record<string, string> } = { titles: {} };
Object.assign(window, { sessionListFixture: fixture });
export const workspace = { ...fixtureWorkspace,
  snapshot: async (): Promise<WorkspaceSnapshot> => {
    const snapshot = await fixtureWorkspace.snapshot() as WorkspaceSnapshot;
    return { ...snapshot, sessions: snapshot.sessions.map(row => row.id in fixture.titles ? { ...row, title: fixture.titles[row.id] } : row) };
  },
};
