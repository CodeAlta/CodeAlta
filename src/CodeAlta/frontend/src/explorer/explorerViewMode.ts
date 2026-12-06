/** How the Explorer renders sessions inside Projects and Chats: compact single-line tree rows or desktop session cards. */
export type ExplorerViewMode = "tree" | "cards";

export const explorerViewModes: readonly ExplorerViewMode[] = ["tree", "cards"];
export const explorerViewModeStorageKey = "codealta.desktop.explorerViewMode.v1";

/** Switches between tree view and card view. */
export const toggleExplorerViewMode = (mode: ExplorerViewMode): ExplorerViewMode => (mode === "cards" ? "tree" : "cards");

/** Persists the chosen Explorer view mode; returns false if storage fails. */
export function persistExplorerViewMode(write: (value: string) => void, mode: ExplorerViewMode): boolean {
  try {
    write(mode);
    return true;
  } catch {
    return false;
  }
}
