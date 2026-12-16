import type { WorkspaceProject, WorkspaceSession } from "#neoastra";
import { modelBrand, type Brand } from "../brands";
import type { Label } from "../labels/labels";
import { keepOrder } from "../calmOrder";
import { plainTitle } from "../sessionTitle";

/** Live visual state of a session card, ordered from highest to lowest attention priority. */
export type SessionCardState = "waiting" | "running" | "failed" | "background" | "idle";

/** State snapshot for a session used to compute card state and sub-session summaries without touching the DOM. */
export type SessionLiveFlags = Readonly<{
  waiting: boolean;
  running: boolean;
  failed: boolean;
  background: number;
  unread: boolean;
}>;

/** A single dot shown in a parent card's collapsible sub-sessions footer bar. */
export type SubSessionDot = Readonly<{
  id: string;
  state: SessionCardState;
  unread: boolean;
}>;

/** Compact status summary of a session's sub-sessions for card view (shown even while sub-sessions are collapsed). */
export type SubSessionSummary = Readonly<{
  /** Number of direct sub-sessions in this view. */
  directCount: number;
  /** Total descendants in this session's subtree (including remote/unloaded active descendants reported by activity ancestry). */
  totalCount: number;
  /** Descendants currently running (turn active or background tasks). */
  activeCount: number;
  /** Descendants currently waiting for user input or approval. */
  waitingCount: number;
  /** Descendants whose last run failed. */
  failedCount: number;
  /** Descendants with unread updates. */
  unreadCount: number;
  /** Status dots for direct children (ordered with active/waiting/failed first when truncated). */
  dots: readonly SubSessionDot[];
  /** Number of additional direct children beyond `dots`. */
  overflowDots: number;
}>;

/** Tree connector rails for an indented entry in card view. */
export type CardRailGuide = Readonly<{
  /** For each ancestor depth `0 .. depth - 2`, whether a vertical continuation line passes down through this row. */
  rails: readonly boolean[];
  /** Whether a sibling follows this row at the same depth under the same parent. */
  hasNextSibling: boolean;
}>;

/** A label chip rendered subtly on a top-level card (either a session label or a non-duplicate project label). */
export type CardLabelChip = Readonly<{
  label: Label;
  kind: "session" | "project";
}>;

/** Project badge and deduplicated labels resolved for a top-level card. */
export type CardProjectMeta = Readonly<{
  /** Display name of the project, or null for a global Chat. */
  projectName: string | null;
  /** Optional parent repository name for sub-projects. */
  repositoryName: string | null;
  /** Optional accent color when a matching project label folds directly into the project badge (not repeated as a pill). */
  projectColor: string | null;
  /** Optional icon borrowed from a matching project label. */
  projectLabelIcon: string | null;
  /** Labels to display as compact pills on a top-level card (session labels first, then non-duplicate project labels). */
  labels: readonly CardLabelChip[];
  /** Primary accent color for the top-level card (session label color first, else project label color). */
  accentColor: string | null;
  /** Up to 3 distinct colors for the top-level card's integrated left color strip (session labels first, then project labels). */
  stripColors: readonly string[];
}>;

/** A single item emitted by `buildFlattenedCardFeed`. */
export type FlattenedCardEntry =
  | Readonly<{
    kind: "card";
    session: WorkspaceSession;
    /** The scope of this session (`projectId` for project sessions, `null` for Chats). */
    scope: string | null;
    /** Nesting depth (0 for root cards, 1+ for expanded sub-session cards). */
    depth: number;
    /** True ONLY for genuine top-level sessions (not sub-sessions, even when their parent is archived or omitted). */
    isTopLevel: boolean;
    /** True when this sub-session belongs to the same project/scope as its visible parent (avoids repeating the project badge). */
    sameProjectAsParent: boolean;
    /** Archived or unloaded parent session when this sub-session is shown at depth 0 without its parent card. */
    parentElsewhere?: WorkspaceSession;
    /** Resolved live visual state of this session. */
    state: SessionCardState;
    unread: boolean;
    background: number;
    /** Summary of sub-sessions when this card has children (null for leaf cards). */
    subSessions: SubSessionSummary | null;
    /** Whether this card's sub-sessions are currently collapsed. */
    collapsed: boolean;
    /** Tree connector rails for indented sub-session cards (`depth > 0`). */
    guide: CardRailGuide;
    /** Accessible tooltip text describing the session. */
    tooltip: string;
  }>
  | Readonly<{
    kind: "more";
    parentId: string;
    depth: number;
    hidden: number;
    extended: boolean;
    guide: CardRailGuide;
  }>;

/** Result of `buildFlattenedCardFeed`. */
export type FlattenedCardFeed = Readonly<{
  entries: readonly FlattenedCardEntry[];
  /** Total root sessions matching the current view (before `limit`). */
  totalRoots: number;
  /** Root sessions hidden beyond `limit`. */
  hiddenRoots: number;
  /** Count of root sessions currently active (running or waiting, including via descendants). */
  activeRoots: number;
  /** Displayed root session ids in the order actually emitted (after applying calm `held` ranks). */
  shownRootIds: readonly string[];
  /** Root session ids in the latest pure recency order (before applying `held` ranks), for calm-order settling. */
  latestRootIds: readonly string[];
  /** All displayed session card ids (roots and expanded sub-sessions) in emitted order, for calm-order tracking. */
  shownIds: readonly string[];
  /** All displayed session card ids in pure recency order (before applying `held` ranks), for calm-order settling. */
  latestIds: readonly string[];
}>;

/** Options for `buildFlattenedCardFeed`. */
export type FlattenedCardFeedOptions = Readonly<{
  /** All known sessions (including archived) for resolving `parentElsewhere` titles. */
  lineageSessions: readonly WorkspaceSession[];
  /** Live flags for a session (already scoped to the session's own scope). */
  flagsOf: (session: WorkspaceSession) => SessionLiveFlags;
  /** Map of ancestor session id -> waiting descendant ids from the host activity feed (covers omitted/deep descendants). */
  waitingBelow?: ReadonlyMap<string, readonly { sessionId: string }[]>;
  /** Map of ancestor session id -> running descendant ids from the host activity feed (covers omitted/deep descendants). */
  workingBelow?: ReadonlyMap<string, readonly { sessionId: string }[]>;
  /** Whether a parent's sub-sessions are collapsed. */
  collapsed: (sessionId: string) => boolean;
  /** Currently selected session id (always kept visible beyond `limit` and `subLimit`). */
  activeSessionId: string | null;
  /** Maximum root cards to display (active/waiting roots and the selected session bypass this cap). */
  limit: number;
  /** Default number of direct sub-sessions shown per expanded parent. */
  subLimit: number;
  /** Extra sub-sessions requested for a parent via "Show more…". */
  extraSub: (sessionId: string) => number;
  /** Optional lowercase filter words from the Explorer filter box. */
  filterWords?: readonly string[];
  /** Resolves searchable text (project name, label names, etc.) for a session during filtering. */
  searchTextOf?: (session: WorkspaceSession) => string;
  /** Calm-order ranks from the previous render so running/updating sessions stay put until the list is quiet. */
  held?: ReadonlyMap<string, number> | null;
}>;

const stateRank: Readonly<Record<SessionCardState, number>> = {
  waiting: 4,
  running: 3,
  failed: 2,
  background: 1,
  idle: 0,
};

/** Resolves the highest-priority visual state from a session's live flags. */
export function resolveCardState(flags: SessionLiveFlags): SessionCardState {
  if (flags.waiting) return "waiting";
  if (flags.running) return "running";
  if (flags.failed) return "failed";
  if (flags.background > 0) return "background";
  return "idle";
}

/** Combines two states, keeping whichever requires more immediate attention. */
export function strongerCardState(a: SessionCardState, b: SessionCardState): SessionCardState {
  return stateRank[a] >= stateRank[b] ? a : b;
}

/** Resolves the scope (`projectId` or `null` for Chats) of a session. */
export const sessionScopeOf = (session: WorkspaceSession): string | null =>
  session.scopeKind === "project" ? (session.projectId ?? null) : null;

/**
 * Counts top-level root sessions in the flattened card feed (total and, when filtering, matching roots).
 * Mirrors `buildFlattenedCardFeed`'s parent linking and filter propagation without building DOM entries.
 */
export function countCardFeedRoots(
  sessions: readonly WorkspaceSession[],
  options: Readonly<{
    filterWords?: readonly string[];
    searchTextOf?: (session: WorkspaceSession) => string;
  }> = {},
): Readonly<{ total: number; matched: number }> {
  const byId = new Map<string, WorkspaceSession>();
  for (const s of sessions) byId.set(s.id.toLowerCase(), s);
  const childrenOf = new Map<string, WorkspaceSession[]>();
  const roots: WorkspaceSession[] = [];
  for (const s of sessions) {
    const pid = s.parentSessionId?.toLowerCase();
    const parent = pid && pid !== s.id.toLowerCase() ? byId.get(pid) : undefined;
    if (parent) {
      // Guard against cycles by walking ancestors.
      let cur: WorkspaceSession | undefined = parent;
      let cycle = false;
      const seen = new Set<string>([s.id.toLowerCase()]);
      while (cur?.parentSessionId) {
        const upKey = cur.parentSessionId.toLowerCase();
        if (seen.has(upKey)) { cycle = true; break; }
        seen.add(upKey);
        cur = byId.get(upKey);
      }
      if (!cycle) {
        let list = childrenOf.get(parent.id);
        if (!list) { list = []; childrenOf.set(parent.id, list); }
        list.push(s);
        continue;
      }
    }
    roots.push(s);
  }
  const words = (options.filterWords ?? []).map(w => w.trim().toLowerCase()).filter(Boolean);
  if (words.length === 0) return { total: roots.length, matched: roots.length };

  const branchMatches = (s: WorkspaceSession): boolean => {
    const hay = `${plainTitle(s.fullTitle || s.title)} ${s.id} ${s.providerKey ?? ""} ${s.modelId ?? ""} ${options.searchTextOf?.(s) ?? ""}`.toLowerCase();
    if (words.every(w => hay.includes(w))) return true;
    for (const child of childrenOf.get(s.id) ?? []) {
      if (branchMatches(child)) return true;
    }
    return false;
  };
  let matched = 0;
  for (const r of roots) if (branchMatches(r)) matched++;
  return { total: roots.length, matched };
}

/**
 * Returns the ancestor session IDs of `sessionId` (root-first), cycle-safe.
 * Used to reveal a selected sub-session when entering card view or navigating externally.
 */
export function ancestorChainOf(sessions: readonly WorkspaceSession[], sessionId: string | null): string[] {
  if (!sessionId) return [];
  const byId = new Map<string, WorkspaceSession>();
  for (const s of sessions) byId.set(s.id.toLowerCase(), s);
  const visited = new Set<string>([sessionId.toLowerCase()]);
  const ancestors: string[] = [];
  let current = byId.get(sessionId.toLowerCase());
  while (current?.parentSessionId) {
    const key = current.parentSessionId.toLowerCase();
    if (visited.has(key)) break;
    visited.add(key);
    const parent = byId.get(key);
    if (!parent) break;
    ancestors.push(parent.id);
    current = parent;
  }
  ancestors.reverse();
  return ancestors;
}

const maxSummaryDots = 6;

/**
 * Builds the flattened, cross-project + Chats Explorer card feed.
 *
 * - All active/waiting sessions (or sessions with active/waiting sub-sessions) float to the top in
 *   most-recent-activity order regardless of project, followed by all other sessions by recency.
 * - Sub-sessions nest cleanly under their parent (even across projects) and start collapsed unless
 *   expanded via `options.collapsed`.
 * - Activity feed ancestry (`waitingBelow` / `workingBelow`) is reconciled by ID so waiting or
 *   running descendants omitted from a bounded snapshot still surface on their parent card.
 */
export function buildFlattenedCardFeed(
  sessions: readonly WorkspaceSession[],
  options: FlattenedCardFeedOptions,
): FlattenedCardFeed {
  const byId = new Map<string, WorkspaceSession>();
  for (const s of sessions) byId.set(s.id.toLowerCase(), s);
  const lineageById = new Map<string, WorkspaceSession>();
  for (const s of options.lineageSessions) lineageById.set(s.id.toLowerCase(), s);

  type Node = {
    session: WorkspaceSession;
    scope: string | null;
    flags: SessionLiveFlags;
    ownState: SessionCardState;
    parent: Node | null;
    parentElsewhere?: WorkspaceSession;
    children: Node[];
    /** All descendant ids already present in this node's loaded subtree. */
    descendantIds: Set<string>;
    branchActivity: number;
    branchState: SessionCardState;
    branchUnread: boolean;
    totalDescendants: number;
    activeDescendants: number;
    waitingDescendants: number;
    failedDescendants: number;
    unreadDescendants: number;
    matchesFilter: boolean;
    branchMatchesFilter: boolean;
  };

  const words = (options.filterWords ?? []).map(w => w.trim().toLowerCase()).filter(Boolean);
  const filtering = words.length > 0;

  const nodes = new Map<string, Node>();
  for (const s of sessions) {
    const flags = options.flagsOf(s);
    const ownState = resolveCardState(flags);
    let matchesFilter = true;
    if (filtering) {
      const hay = `${plainTitle(s.fullTitle || s.title)} ${s.id} ${s.providerKey ?? ""} ${s.modelId ?? ""} ${options.searchTextOf?.(s) ?? ""}`.toLowerCase();
      matchesFilter = words.every(w => hay.includes(w));
    }
    nodes.set(s.id.toLowerCase(), {
      session: s,
      scope: sessionScopeOf(s),
      flags,
      ownState,
      parent: null,
      children: [],
      descendantIds: new Set<string>(),
      branchActivity: Date.parse(s.updatedAt) || 0,
      branchState: ownState,
      branchUnread: flags.unread,
      totalDescendants: 0,
      activeDescendants: 0,
      waitingDescendants: 0,
      failedDescendants: 0,
      unreadDescendants: 0,
      matchesFilter,
      branchMatchesFilter: matchesFilter,
    });
  }

  // Link parents and children across the entire unified feed (cycle-safe).
  const roots: Node[] = [];
  for (const node of nodes.values()) {
    const parentId = node.session.parentSessionId;
    if (parentId) {
      const candidate = nodes.get(parentId.toLowerCase());
      if (candidate && candidate !== node) {
        let up: Node | null = candidate;
        let cycle = false;
        while (up) {
          if (up === node) { cycle = true; break; }
          up = up.parent;
        }
        if (!cycle) {
          node.parent = candidate;
          candidate.children.push(node);
          continue;
        }
      } else {
        const archivedOrElsewhere = lineageById.get(parentId.toLowerCase());
        if (archivedOrElsewhere && archivedOrElsewhere.id !== node.session.id) {
          node.parentElsewhere = archivedOrElsewhere;
        }
      }
    }
    roots.push(node);
  }

  // Filter pruning: when filtering, keep any node that matches OR has a matching descendant.
  const computeFilter = (node: Node): boolean => {
    let anyChild = false;
    for (const child of node.children) {
      if (computeFilter(child)) anyChild = true;
    }
    node.branchMatchesFilter = node.matchesFilter || anyChild;
    return node.branchMatchesFilter;
  };
  if (filtering) {
    for (const root of roots) computeFilter(root);
  }

  const visibleChildren = (node: Node): Node[] =>
    filtering ? node.children.filter(c => c.branchMatchesFilter) : node.children;

  // Compute branch rollups bottom-up, reconciling activity-feed ancestry for omitted/deep descendants.
  const rollup = (node: Node) => {
    const children = visibleChildren(node);
    for (const child of children) {
      rollup(child);
      node.descendantIds.add(child.session.id);
      for (const id of child.descendantIds) node.descendantIds.add(id);
      node.branchActivity = Math.max(node.branchActivity, child.branchActivity);
      node.branchState = strongerCardState(node.branchState, child.branchState);
      node.branchUnread = node.branchUnread || child.branchUnread;
      node.totalDescendants += 1 + child.totalDescendants;
      node.waitingDescendants += (child.ownState === "waiting" ? 1 : 0) + child.waitingDescendants;
      node.activeDescendants += (child.ownState === "running" || child.ownState === "background" ? 1 : 0) + child.activeDescendants;
      node.failedDescendants += (child.ownState === "failed" ? 1 : 0) + child.failedDescendants;
      node.unreadDescendants += (child.flags.unread ? 1 : 0) + child.unreadDescendants;
    }
    // Reconcile unseen waiting/running descendants reported by host activity feed (e.g. omitted from bounded snapshot).
    if (!filtering) {
      const seenWaiting = new Set<string>();
      for (const item of options.waitingBelow?.get(node.session.id) ?? []) {
        if (!node.descendantIds.has(item.sessionId) && !seenWaiting.has(item.sessionId)) {
          seenWaiting.add(item.sessionId);
          node.waitingDescendants++;
          node.totalDescendants++;
          node.branchState = strongerCardState(node.branchState, "waiting");
        }
      }
      const seenActive = new Set<string>();
      for (const item of options.workingBelow?.get(node.session.id) ?? []) {
        if (!node.descendantIds.has(item.sessionId) && !seenWaiting.has(item.sessionId) && !seenActive.has(item.sessionId)) {
          seenActive.add(item.sessionId);
          node.activeDescendants++;
          node.totalDescendants++;
          node.branchState = strongerCardState(node.branchState, "running");
        }
      }
    }
  };

  const visibleRoots = filtering ? roots.filter(r => r.branchMatchesFilter) : roots;
  for (const root of visibleRoots) rollup(root);

  const isBranchActive = (node: Node): boolean =>
    node.branchState === "waiting" || node.branchState === "running";

  // Sort all sessions purely by most recent branch activity (newest at top), matching mobile's sessionTree.
  const compareByRecency = (a: Node, b: Node): number => {
    if (a.branchActivity !== b.branchActivity) return b.branchActivity - a.branchActivity;
    return b.session.id.localeCompare(a.session.id);
  };

  const applyCalmOrder = (list: Node[], held: ReadonlyMap<string, number> | null): Node[] => {
    const latest = [...list].sort(compareByRecency);
    if (!held) return latest;
    const byIdMap = new Map(latest.map(n => [n.session.id, n]));
    return keepOrder(latest.map(n => n.session.id), held).map(id => byIdMap.get(id)!);
  };

  const latestOrderedRoots = [...visibleRoots].sort(compareByRecency);
  const orderedRoots = applyCalmOrder(visibleRoots, options.held ?? null);
  const sortChildren = (list: Node[]) => {
    for (const node of list) {
      if (node.children.length > 1) {
        node.children = applyCalmOrder(node.children, options.held ?? null);
      }
      if (node.children.length > 0) sortChildren(node.children);
    }
  };
  sortChildren(orderedRoots);

  // Track lineage of the currently selected session so it always stays visible beyond count limits.
  const activeLineage = new Set<string>();
  if (options.activeSessionId) {
    let cur = nodes.get(options.activeSessionId.toLowerCase());
    while (cur) {
      activeLineage.add(cur.session.id);
      cur = cur.parent ?? undefined;
    }
  }

  const summarize = (node: Node): SubSessionSummary | null => {
    const children = visibleChildren(node);
    const unseenActive = !filtering ? Math.max(0, node.activeDescendants - countInChildren(children, "active")) : 0;
    const unseenWaiting = !filtering ? Math.max(0, node.waitingDescendants - countInChildren(children, "waiting")) : 0;
    if (children.length === 0 && unseenActive === 0 && unseenWaiting === 0) return null;

    let allDots: SubSessionDot[] = children.map(child => ({
      id: child.session.id,
      state: child.branchState,
      unread: child.branchUnread,
    }));
    for (let i = 0; i < unseenWaiting; i++) allDots.push({ id: `unseen-w-${i}`, state: "waiting", unread: false });
    for (let i = 0; i < unseenActive; i++) allDots.push({ id: `unseen-a-${i}`, state: "running", unread: false });

    let dots = allDots;
    if (dots.length > maxSummaryDots) {
      const urgent = dots.filter(d => d.state !== "idle" || d.unread);
      const quiet = dots.filter(d => d.state === "idle" && !d.unread);
      dots = [...urgent, ...quiet].slice(0, maxSummaryDots);
    }
    const directCount = children.length + unseenWaiting + unseenActive;
    return {
      directCount,
      totalCount: node.totalDescendants,
      activeCount: node.activeDescendants,
      waitingCount: node.waitingDescendants,
      failedCount: node.failedDescendants,
      unreadCount: node.unreadDescendants,
      dots,
      overflowDots: Math.max(0, allDots.length - dots.length),
    };
  };

  function countInChildren(children: readonly Node[], kind: "active" | "waiting"): number {
    let total = 0;
    for (const c of children) {
      if (kind === "waiting") total += (c.ownState === "waiting" ? 1 : 0) + c.waitingDescendants;
      else total += (c.ownState === "running" || c.ownState === "background" ? 1 : 0) + c.activeDescendants;
    }
    return total;
  }

  const rawEntries: Array<Omit<Extract<FlattenedCardEntry, { kind: "card" }>, "guide"> | Omit<Extract<FlattenedCardEntry, { kind: "more" }>, "guide">> = [];

  const emitNode = (node: Node, depth: number) => {
    const children = visibleChildren(node);
    const subSessions = summarize(node);
    const hasExpandableChildren = children.length > 0;
    const collapsed = hasExpandableChildren && options.collapsed(node.session.id);
    const isTopLevel = depth === 0 && !node.parentElsewhere && !node.session.parentSessionId;
    const sameProjectAsParent = node.parent !== null && node.scope === node.parent.scope;
    const tooltip = plainTitle(node.session.fullTitle || node.session.title);

    rawEntries.push({
      kind: "card",
      session: node.session,
      scope: node.scope,
      depth,
      isTopLevel,
      sameProjectAsParent,
      parentElsewhere: node.parentElsewhere,
      state: node.ownState,
      unread: node.flags.unread,
      background: node.flags.background,
      subSessions,
      collapsed,
      tooltip,
    });

    if (!hasExpandableChildren || collapsed) return;
    const extra = Math.max(0, options.extraSub(node.session.id));
    const maxSubs = filtering ? Number.MAX_SAFE_INTEGER : options.subLimit + extra;
    let shown = 0;
    let hidden = 0;
    for (const child of children) {
      if (shown < maxSubs || activeLineage.has(child.session.id) || isBranchActive(child)) {
        shown++;
        emitNode(child, depth + 1);
      } else {
        hidden++;
      }
    }
    if (hidden > 0 || extra > 0) {
      rawEntries.push({
        kind: "more",
        parentId: node.session.id,
        depth: depth + 1,
        hidden,
        extended: extra > 0,
      });
    }
  };

  let shownRoots = 0;
  let hiddenRoots = 0;
  let activeRoots = 0;
  const shownRootIds: string[] = [];
  for (const root of orderedRoots) {
    const active = isBranchActive(root);
    if (active) activeRoots++;
    if (filtering || active || activeLineage.has(root.session.id) || shownRoots < options.limit) {
      shownRoots++;
      shownRootIds.push(root.session.id);
      emitNode(root, 0);
    } else {
      hiddenRoots++;
    }
  }
  const shownIds = rawEntries.flatMap(entry => entry.kind === "card" ? [entry.session.id] : []);

  // Compute the pure recency order of roots (and expanded sub-sessions) so calmOrder detects both reorders
  // among visible cards and older sessions that newly enter the top `limit`.
  const latestRootIds: string[] = [];
  const latestIds: string[] = [];
  const collectLatest = (node: Node) => {
    latestIds.push(node.session.id);
    const children = visibleChildren(node);
    if (children.length === 0 || options.collapsed(node.session.id)) return;
    const latestChildren = children.length > 1 ? [...children].sort(compareByRecency) : children;
    const extra = Math.max(0, options.extraSub(node.session.id));
    const maxSubs = filtering ? Number.MAX_SAFE_INTEGER : options.subLimit + extra;
    let shown = 0;
    for (const child of latestChildren) {
      if (shown < maxSubs || activeLineage.has(child.session.id) || isBranchActive(child)) {
        shown++;
        collectLatest(child);
      }
    }
  };
  let latestShownRoots = 0;
  for (const root of latestOrderedRoots) {
    if (filtering || isBranchActive(root) || activeLineage.has(root.session.id) || latestShownRoots < options.limit) {
      latestShownRoots++;
      latestRootIds.push(root.session.id);
      collectLatest(root);
    }
  }

  // Compute exact tree connector rails for every indented entry (both cards and "Show more…" disclosures).
  const depths = rawEntries.map(e => e.depth);
  const entries: FlattenedCardEntry[] = rawEntries.map((entry, index) => {
    const depth = depths[index];
    if (depth <= 0) return { ...entry, guide: { rails: [], hasNextSibling: false } } as FlattenedCardEntry;
    let hasNextSibling = false;
    for (let next = index + 1; next < depths.length; next++) {
      if (depths[next] < depth) break;
      if (depths[next] === depth) { hasNextSibling = true; break; }
    }
    const rails: boolean[] = [];
    for (let level = 1; level < depth; level++) {
      let continues = false;
      for (let next = index + 1; next < depths.length; next++) {
        if (depths[next] < level) break;
        if (depths[next] === level) { continues = true; break; }
      }
      rails.push(continues);
    }
    return { ...entry, guide: { rails, hasNextSibling } } as FlattenedCardEntry;
  });

  return {
    entries,
    totalRoots: visibleRoots.length,
    hiddenRoots,
    activeRoots,
    shownRootIds,
    latestRootIds,
    shownIds,
    latestIds,
  };
}

/**
 * Resolves the subtle project indicator and visual label chips for a top-level session card.
 *
 * - Explicit session labels come first (`kind: "session"`).
 * - Project labels are folded subtly into the card: a project label whose name matches the project
 *   name (case-insensitive) tints/icons the project badge instead of duplicating its name as a pill;
 *   other project labels appear as subtle compact pills (`kind: "project"`).
 */
export function cardProjectAndLabels(
  project: WorkspaceProject | null | undefined,
  projLabels: readonly Label[],
  sessLabels: readonly Label[],
): CardProjectMeta {
  const projectName = project?.name ?? null;
  const repositoryName = project?.subPath && project.repositoryName ? project.repositoryName : null;
  const lowerProj = projectName?.trim().toLowerCase() ?? "";

  let matchingLabel: Label | undefined;
  const otherProjLabels: Label[] = [];
  for (const label of projLabels) {
    if (lowerProj && label.name.trim().toLowerCase() === lowerProj && !matchingLabel) {
      matchingLabel = label;
    } else {
      otherProjLabels.push(label);
    }
  }

  const seenNames = new Set<string>();
  const chips: CardLabelChip[] = [];
  for (const label of sessLabels) {
    seenNames.add(label.name.trim().toLowerCase());
    chips.push({ label, kind: "session" });
  }
  for (const label of otherProjLabels) {
    const key = label.name.trim().toLowerCase();
    if (seenNames.has(key)) continue;
    seenNames.add(key);
    chips.push({ label, kind: "project" });
  }

  // Only tint the project icon when a matching label folded into the project itself; avoid triple-encoding when a separate project label pill is shown.
  const projectColor = matchingLabel?.color ?? null;
  const projectLabelIcon = matchingLabel?.icon ?? null;
  const stripColors: string[] = [];
  const seenColors = new Set<string>();
  const addColor = (color: string | null | undefined) => {
    const trimmed = color?.trim();
    if (!trimmed) return;
    const key = trimmed.toLowerCase();
    if (seenColors.has(key) || stripColors.length >= 3) return;
    seenColors.add(key);
    stripColors.push(trimmed);
  };
  for (const label of sessLabels) addColor(label.color);
  addColor(matchingLabel?.color);
  for (const label of otherProjLabels) addColor(label.color);
  const accentColor = stripColors[0] ?? null;

  return {
    projectName,
    repositoryName,
    projectColor,
    projectLabelIcon,
    labels: chips,
    accentColor,
    stripColors,
  };
}

/**
 * Whether a card should render a separate model brand icon beside the provider icon.
 * Returns true when the model has a known brand icon that is distinct from the provider's icon
 * (for example, Copilot + Claude, Claude Code + Claude, Codex + OpenAI), avoiding duplicate identical logos.
 */
export function cardShowsDistinctModelIcon(provider: Brand, modelId: string | null | undefined): boolean {
  if (!modelId) return false;
  const model = modelBrand(modelId);
  if (!model.icon) return false;
  if (provider.icon === model.icon && !provider.symbol && !provider.color) return false;
  return true;
}

/**
 * Formats a raw model identifier into a compact, readable name for a session card.
 * Strips path prefixes, trailing 8-digit version dates, and GGUF/quantization tags (the full raw ID stays in the tooltip).
 */
export function formatCardModelName(modelId: string | null | undefined): string | null {
  const raw = modelId?.trim();
  if (!raw) return null;
  const leaf = raw.includes("/") ? raw.slice(raw.lastIndexOf("/") + 1) : raw;
  if (!leaf) return null;
  const withoutQuant = leaf.replace(/:(?:[iI]?[qQ]\d[\w]*|[fF](?:16|32)|[bB][fF]16|mxfp\d+|fp\d+)$/, "");
  const withoutGguf = withoutQuant.replace(/(?:[-_.]gguf)+$/i, "");
  const stripped = (withoutGguf || leaf).replace(/[-@](?:20\d{6})$/, "");
  const lower = stripped.toLowerCase();

  const claudeNew = /^claude-(opus|sonnet|haiku|fable)(?:-(\d+(?:[.-]\d+)?))?(.*)$/i.exec(stripped);
  if (claudeNew) {
    const family = capitalize(claudeNew[1]);
    const ver = claudeNew[2] ? ` ${claudeNew[2].replace(/-/g, ".")}` : "";
    const rest = cleanSuffix(claudeNew[3]);
    return `${family}${ver}${rest}`;
  }
  const claudeOld = /^claude-(\d+(?:[.-]\d+)?)-(opus|sonnet|haiku|fable)(.*)$/i.exec(stripped);
  if (claudeOld) {
    const family = capitalize(claudeOld[2]);
    const ver = ` ${claudeOld[1].replace(/-/g, ".")}`;
    const rest = cleanSuffix(claudeOld[3]);
    return `${family}${ver}${rest}`;
  }
  if (/^(opus|sonnet|haiku|fable)$/i.test(stripped)) return capitalize(stripped);

  const gpt = /^gpt-([\d.]+)(.*)$/i.exec(stripped);
  if (gpt) {
    const rest = cleanSuffix(gpt[2]);
    return `GPT-${gpt[1]}${rest}`;
  }

  const gemini = /^gemini-([\d.]+)(.*)$/i.exec(stripped);
  if (gemini) {
    const rest = cleanSuffix(gemini[2]);
    return `Gemini ${gemini[1]}${rest}`;
  }

  const qwen = /^qwen([\d.]+)[-_](.+)$/i.exec(stripped);
  if (qwen) {
    return `Qwen ${qwen[1]} ${qwen[2].replace(/[-_]+/g, " ").replace(/\b([a-z]+)\b/gi, m => formatWord(m))}`;
  }

  const knownPrefix = /^(deepseek|qwen|gemma|mistral|codestral|devstral|grok|llama|kimi|glm|minimax)[-_](.+)$/i.exec(stripped);
  if (knownPrefix) {
    const names: Record<string, string> = {
      deepseek: "DeepSeek", qwen: "Qwen", gemma: "Gemma", mistral: "Mistral", codestral: "Codestral",
      devstral: "Devstral", grok: "Grok", llama: "Llama", kimi: "Kimi", glm: "GLM", minimax: "MiniMax",
    };
    const prefix = names[knownPrefix[1].toLowerCase()] ?? capitalize(knownPrefix[1]);
    return `${prefix} ${knownPrefix[2].replace(/[-_]+/g, " ").replace(/\b([a-z]+)\b/g, m => formatWord(m))}`;
  }

  return lower.startsWith("o") && /^o\d/.test(lower) ? stripped : stripped;
}

function capitalize(word: string): string {
  return word.length ? word[0].toUpperCase() + word.slice(1).toLowerCase() : word;
}

function formatWord(word: string): string {
  const lower = word.toLowerCase();
  if (lower === "pro" || lower === "flash" || lower === "lite" || lower === "mini" || lower === "nano" || lower === "max"
    || lower === "turbo" || lower === "codex" || lower === "coder" || lower === "astra" || lower === "sol" || lower === "luna"
    || lower === "neon" || lower === "thinking" || lower === "preview" || lower === "fast" || lower === "instruct") {
    return capitalize(lower);
  }
  return word;
}

function cleanSuffix(suffix: string): string {
  const trimmed = suffix.replace(/^[-_]+/, "");
  if (!trimmed) return "";
  return " " + trimmed.split(/[-_]+/).filter(Boolean).map(formatWord).join(" ");
}

/** Formats reasoning effort for compact display on a card; returns null for absent or "none". */
export function formatCardReasoning(effort: string | null | undefined): string | null {
  const normalized = effort?.trim().toLowerCase();
  if (!normalized || normalized === "none") return null;
  return normalized;
}
