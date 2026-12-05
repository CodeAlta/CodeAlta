// The row of a project alone, with the forms its menu opens beside it: its labels, its pseudonymization and its sandbox.
// The test takes away what offers each of them, as a plugin turned off or a host that left does, and gives it back.
import { StrictMode, useState } from "react";
import { createRoot } from "react-dom/client";
import type { WorkspaceProject, WorkspaceSnapshot } from "#neoastra";
import { ProjectRailRows } from "./ProjectRailRows";
import type { ProjectRowAuthority } from "./ProjectRowActions";

const project: WorkspaceProject = { id: "p", name: "Project", path: "/p", archived: false };
const snapshot: WorkspaceSnapshot = { configured: true, projectsTruncated: false, sessionsTruncated: false, displayTextTruncated: false, projects: [project], sessions: [] };
const context = { snapshot, projectId: project.id, sessionId: null, hostEpoch: "epoch", hostAvailable: true, refreshVersion: 0, refreshReady: true, active: true,
  generation: 0, modalGeneration: 0, canMutate: true, locked: false };
const nothing = () => { };
// A host that never answers: the sandbox form shows that it reads.
const silent = { read: () => new Promise<never>(nothing), setScope: () => new Promise<never>(nothing) };
type Offered = Readonly<{ labels: boolean; security: boolean; sandbox: boolean }>;

function Fixture() {
  const [offered, setOffered] = useState<Offered>({ labels: true, security: true, sandbox: true });
  Object.assign(window, { rowForms: { offer: (change: Partial<Offered>) => setOffered(current => ({ ...current, ...change })) } });
  const form = (name: string) => (shown: WorkspaceProject, close: () => void) => <div className="row-form" data-form={name}>{shown.name}<button type="button" onClick={close}>Close</button></div>;
  const actions: ProjectRowAuthority = {
    current: () => context, open: nothing, rename: nothing, archive: nothing,
    labels: offered.labels ? form("labels") : undefined,
    security: offered.security ? form("security") : undefined,
    sandbox: offered.sandbox ? { epoch: "epoch", api: silent as never } : undefined,
  };
  return <div className="ide-shell" style={{ width: 320 }}><aside className="project-rail">
    <ProjectRailRows projects={[project]} selectedId={project.id} onSelect={nothing} canRename renameBusy={false} onRename={nothing} actions={actions} />
  </aside></div>;
}

createRoot(document.getElementById("root")!).render(<StrictMode><Fixture /></StrictMode>);
