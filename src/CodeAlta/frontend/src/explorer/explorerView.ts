/**
 * What the Explorer shows: `projects`, or a view a plugin gives it (a canvas of placement Explorer), named by its canvas (`plugin/canvas`,
 * as `canvasRef` writes it). The window keeps the choice; a view whose plugin is not enabled leaves the projects shown.
 */
export type ExplorerView = string;
export const explorerViewStorageKey = "codealta.desktop.explorerView.v1";

/** Reads a kept choice: the projects for nothing, or for what does not name a canvas. */
export function readExplorerView(value: string | null): ExplorerView {
  if (!value || value.length > 600 || /[\u0000-\u001f\u007f]/u.test(value)) return "projects";
  const slash = value.lastIndexOf("/");
  return slash > 0 && /^[A-Za-z0-9._-]{1,64}$/u.test(value.slice(slash + 1)) ? value : "projects";
}
