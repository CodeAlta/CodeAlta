/**
 * What the Explorer remembers between starts: the projects left open, the favorite ones, the sessions whose sub-agents
 * are hidden, and the projects whose "From Claude Code" group was left open.
 */
export type ProjectTree = Readonly<{
  /** The open scopes: project ids, and `globalScope` for the global sessions. */
  expanded: readonly string[];
  /** The favorite projects, by id, in the order they were added. */
  favorites: readonly string[];
  /** The sessions whose sub-agents are hidden in tree view, by id. */
  collapsed: readonly string[];
  /** The sessions whose sub-sessions were unfolded in card view (collapsed by default), by id; absent while none is. */
  cardExpanded?: readonly string[];
  /** The projects whose group of Claude Code sessions started elsewhere is open, by id; absent while none was. */
  claudeCode?: readonly string[];
  /** The labels whose projects are folded in the Explorer, by id, and the groups of sessions folded (`sessionLabelGroupKey`); absent while none was. */
  labelsFolded?: readonly string[];
  /** The scopes whose sessions the Explorer lists under their labels, by `scopeKey`; absent while none does. */
  sessionsByLabels?: readonly string[];
}>;

export const emptyProjectTree: ProjectTree = Object.freeze({ expanded: [], favorites: [], collapsed: [] });
export const projectTreeKey = "codealta.desktop.projectTree.v1";
/** The name of the global sessions among the open scopes; no project has an empty id. */
export const globalScope = "";
/** Most ids kept in each list, and the longest id kept. */
export const projectTreeLimit = 512;
const longestId = 128;

/** The name of a scope among the open ones. */
export const scopeKey = (projectId: string | null): string => projectId ?? globalScope;

function ids(value: unknown, global: boolean): string[] {
  if (!Array.isArray(value)) return [];
  const kept = new Set<string>();
  for (const item of value) {
    if (typeof item !== "string" || item.length > longestId || !item && !global || kept.size >= projectTreeLimit) continue;
    kept.add(item);
  }
  return [...kept];
}

/** The stored tree, or null when nothing is stored or it cannot be read: the selected project is then the one open. */
export function restoreProjectTree(read: () => string | null): ProjectTree | null {
  try {
    const raw = read();
    if (raw === null) return null;
    const value = JSON.parse(raw) as unknown;
    if (!value || typeof value !== "object" || Array.isArray(value)) return null;
    const stored = value as Record<string, unknown>;
    const claudeCode = ids(stored.claudeCode, false);
    const labelsFolded = ids(stored.labelsFolded, false);
    const sessionsByLabels = ids(stored.sessionsByLabels, true);
    const cardExpanded = ids(stored.cardExpanded, false);
    return { expanded: ids(stored.expanded, true), favorites: ids(stored.favorites, false), collapsed: ids(stored.collapsed, false),
      ...cardExpanded.length ? { cardExpanded } : {}, ...claudeCode.length ? { claudeCode } : {}, ...labelsFolded.length ? { labelsFolded } : {}, ...sessionsByLabels.length ? { sessionsByLabels } : {} };
  } catch { return null; }
}

export function persistProjectTree(write: (value: string) => void, tree: ProjectTree): boolean {
  try {
    write(JSON.stringify({ expanded: tree.expanded, favorites: tree.favorites, collapsed: tree.collapsed,
      ...tree.cardExpanded?.length ? { cardExpanded: tree.cardExpanded } : {}, ...tree.claudeCode?.length ? { claudeCode: tree.claudeCode } : {},
      ...tree.labelsFolded?.length ? { labelsFolded: tree.labelsFolded } : {}, ...tree.sessionsByLabels?.length ? { sessionsByLabels: tree.sessionsByLabels } : {} }));
    return true;
  }
  catch { return false; }
}

// The newest ids are kept when a list is full.
const added = (list: readonly string[], id: string) => [...list, id].slice(-projectTreeLimit);

export const isExpanded = (tree: ProjectTree, projectId: string | null): boolean => tree.expanded.includes(scopeKey(projectId));

/** Opens a scope; the same tree is returned when it is open already. */
export function expandScope(tree: ProjectTree, projectId: string | null): ProjectTree {
  return isExpanded(tree, projectId) ? tree : { ...tree, expanded: added(tree.expanded, scopeKey(projectId)) };
}

/** Opens a closed scope and closes an open one. */
export function toggleScope(tree: ProjectTree, projectId: string | null): ProjectTree {
  const key = scopeKey(projectId);
  return isExpanded(tree, projectId) ? { ...tree, expanded: tree.expanded.filter(value => value !== key) } : expandScope(tree, projectId);
}

/** Closes every scope; the same tree is returned when none is open. */
export function collapseAllScopes(tree: ProjectTree): ProjectTree {
  return tree.expanded.length ? { ...tree, expanded: [] } : tree;
}

export const isFavorite = (tree: ProjectTree, projectId: string): boolean => tree.favorites.includes(projectId);

/** Makes a project a favorite, or no longer one; the same tree is returned when nothing changes. */
export function setFavorite(tree: ProjectTree, projectId: string, favorite: boolean): ProjectTree {
  if (!projectId || projectId.length > longestId || isFavorite(tree, projectId) === favorite) return tree;
  return { ...tree, favorites: favorite ? added(tree.favorites, projectId) : tree.favorites.filter(value => value !== projectId) };
}

export const isCollapsed = (tree: ProjectTree, sessionId: string): boolean => tree.collapsed.includes(sessionId);

/** Hides the sub-agents of a session, or shows them again; the same tree is returned when nothing changes. */
export function setCollapsed(tree: ProjectTree, sessionId: string, collapsed: boolean): ProjectTree {
  if (!sessionId || sessionId.length > longestId || isCollapsed(tree, sessionId) === collapsed) return tree;
  return { ...tree, collapsed: collapsed ? added(tree.collapsed, sessionId) : tree.collapsed.filter(value => value !== sessionId) };
}

/** Whether the sub-sessions of a session are expanded in card view: collapsed by default until explicitly opened. */
export const isCardExpanded = (tree: ProjectTree, sessionId: string): boolean => tree.cardExpanded?.includes(sessionId) ?? false;

/** Expands or collapses the sub-sessions of a session in card view; the same tree is returned when nothing changes. */
export function setCardExpanded(tree: ProjectTree, sessionId: string, expanded: boolean): ProjectTree {
  if (!sessionId || sessionId.length > longestId || isCardExpanded(tree, sessionId) === expanded) return tree;
  const cardExpanded = expanded ? added(tree.cardExpanded ?? [], sessionId) : (tree.cardExpanded ?? []).filter(value => value !== sessionId);
  return { ...tree, cardExpanded };
}

/** Ensures every ancestor id is expanded in card view (e.g. when revealing a selected sub-session). */
export function expandCardAncestors(tree: ProjectTree, ancestorIds: readonly string[]): ProjectTree {
  let next = tree;
  for (const id of ancestorIds) next = setCardExpanded(next, id, true);
  return next;
}

/** Collapses all expanded sub-sessions in card view; returns the same tree when none is expanded. */
export function collapseAllCardExpanded(tree: ProjectTree): ProjectTree {
  return tree.cardExpanded?.length ? { ...tree, cardExpanded: [] } : tree;
}

/** The key the group of Claude Code sessions of no project, which follows the projects, is kept open under. */
export const unplacedClaudeCodeKey = "claude-code:no-project";

/** Whether the group of Claude Code sessions started elsewhere of a project is open: it is closed until it is opened. */
export const isClaudeCodeOpen = (tree: ProjectTree, projectId: string): boolean => tree.claudeCode?.includes(projectId) ?? false;

/** Opens or closes the group of Claude Code sessions started elsewhere of a project; the same tree is returned when nothing changes. */
export function setClaudeCodeOpen(tree: ProjectTree, projectId: string, open: boolean): ProjectTree {
  if (!projectId || projectId.length > longestId || isClaudeCodeOpen(tree, projectId) === open) return tree;
  const claudeCode = open ? added(tree.claudeCode ?? [], projectId) : (tree.claudeCode ?? []).filter(value => value !== projectId);
  return { ...tree, claudeCode };
}

/** Whether the Explorer lists the sessions of a scope under their labels: it lists them in one list until it is asked to. */
export const isGroupedByLabels = (tree: ProjectTree, projectId: string | null): boolean => tree.sessionsByLabels?.includes(scopeKey(projectId)) ?? false;

/** Lists the sessions of a scope under their labels, or in one list again; the same tree is returned when nothing changes. */
export function setGroupedByLabels(tree: ProjectTree, projectId: string | null, grouped: boolean): ProjectTree {
  const key = scopeKey(projectId);
  if (key.length > longestId || isGroupedByLabels(tree, projectId) === grouped) return tree;
  const sessionsByLabels = grouped ? added(tree.sessionsByLabels ?? [], key) : (tree.sessionsByLabels ?? []).filter(value => value !== key);
  return { ...tree, sessionsByLabels };
}

/** Whether the projects of a label are folded in the Explorer: they are shown until the label is folded. */
export const isLabelFolded = (tree: ProjectTree, labelId: string): boolean => tree.labelsFolded?.includes(labelId) ?? false;

/** Folds or unfolds the projects of a label; the same tree is returned when nothing changes. */
export function setLabelFolded(tree: ProjectTree, labelId: string, folded: boolean): ProjectTree {
  if (!labelId || labelId.length > longestId || isLabelFolded(tree, labelId) === folded) return tree;
  return { ...tree, labelsFolded: folded ? added(tree.labelsFolded ?? [], labelId) : (tree.labelsFolded ?? []).filter(value => value !== labelId) };
}
