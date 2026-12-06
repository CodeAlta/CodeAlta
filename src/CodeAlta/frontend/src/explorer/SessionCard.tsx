import type { WorkspaceProject, WorkspaceSession } from "#neoastra";
import { useContext, useEffect, useId, useMemo, useRef, useState, useSyncExternalStore, type CSSProperties, type KeyboardEvent, type ReactNode } from "react";
import { AppIcon } from "../AppIcon";
import { openElsewhereEntries } from "../claudeCodeOpen/openElsewhereEntries";
import { KeyGesture } from "../KeyGesture";
import { labelPath, projectLabels, sessionLabels, type Label } from "../labels/labels";
import { LabelBadge, LabelIcon } from "../labels/LabelViews";
import { sessionRowProviderName } from "../machines/machineProviderNames";
import { createCalmOrder } from "../mobile/calmOrder";
import { usePluginMenuEntries } from "../pluginButtons/pluginMenu";
import { PluginIcon } from "../pluginButtons/PluginIcon";
import { ModelIcon, ProviderBrandsContext, ProviderIcon, useProviderBrand } from "../ProviderIcon";
import { providerHasRemoteControl } from "../remoteControl";
import { isSessionContextKey, keepPromptOnContextClick, sessionRowGesture, sessionRowShortcut, type SessionAction } from "../sessionRowActions";
import { SessionTabMenu, type SessionMenuEntry } from "../SessionTabMenu";
import { compactSessionTime } from "../sessionTime";
import { plainTitle } from "../sessionTitle";
import { useShellLanguage } from "../shellLanguage";
import { UnreadMark } from "../UnreadMark";
import { MachineChip, SessionListDisclosure, sessionTwistKey, type SessionTwist } from "./ExplorerSessions";
import {
  buildFlattenedCardFeed,
  cardProjectAndLabels,
  cardShowsDistinctModelIcon,
  formatCardModelName,
  formatCardReasoning,
  sessionScopeOf,
  type CardProjectMeta,
  type CardRailGuide,
  type FlattenedCardEntry,
  type SessionLiveFlags,
  type SubSessionSummary,
} from "./sessionCards";
import type { SessionRowDrag } from "./sessionDrag";
import { SessionOriginLine } from "./sessionFamily";

const noopSubscribe = () => () => {};

/**
 * Arrow-key navigation inside the flattened card feed: Up/Down move between visible cards,
 * Home/End jump to first/last, and Left on an expanded child (or leaf child) steps back to its parent card.
 */
function cardFeedKeyDown(event: KeyboardEvent<HTMLDivElement>) {
  const row = event.target instanceof HTMLElement && event.target.matches(".session-row > button:first-child") ? event.target : null;
  if (!row || event.altKey || event.ctrlKey || event.metaKey || event.shiftKey || event.nativeEvent.isComposing) return;
  const feed = event.currentTarget;
  const rows = () => Array.from(feed.querySelectorAll<HTMLElement>(".session-row > button:first-child")).filter(el => el.offsetParent !== null);
  let target: HTMLElement | undefined;
  if (event.key === "ArrowDown" || event.key === "ArrowUp") {
    const all = rows();
    target = all[all.indexOf(row) + (event.key === "ArrowDown" ? 1 : -1)] ?? row;
  } else if (event.key === "Home") {
    target = rows()[0];
  } else if (event.key === "End") {
    target = rows().at(-1);
  } else if (event.key === "ArrowLeft") {
    // If focused on a nested sub-session card (not handled by sessionTwistKey), move up to its parent card.
    const card = row.closest<HTMLElement>(".session-card-row");
    const depth = Number(card?.dataset.cardDepth ?? "0");
    if (depth <= 0) return;
    const all = rows();
    const index = all.indexOf(row);
    for (let i = index - 1; i >= 0; i--) {
      const candidateDepth = Number(all[i].closest<HTMLElement>(".session-card-row")?.dataset.cardDepth ?? "0");
      if (candidateDepth < depth) { target = all[i]; break; }
    }
    if (!target) return;
  } else {
    return;
  }
  event.preventDefault();
  target?.focus();
}

/** Visual tree connector rails drawn beside an expanded sub-session card (`depth > 0`). Placed AFTER the main button so `:first-child` stays the button. */
export function SessionCardRails({ guide, depth }: { guide: CardRailGuide; depth: number }) {
  if (depth <= 0) return null;
  const clamped = Math.min(depth, 4);
  return (
    <span className="session-card-rails" aria-hidden="true">
      {guide.rails.slice(0, clamped - 1).map((continues, level) =>
        continues ? <span key={level} className="session-card-rail" style={{ "--rail-level": level } as CSSProperties} /> : null,
      )}
      {guide.hasNextSibling && (
        <span className="session-card-rail" style={{ "--rail-level": clamped - 1 } as CSSProperties} />
      )}
      <span className="session-card-elbow" style={{ "--rail-level": clamped - 1 } as CSSProperties} />
    </span>
  );
}

/**
 * Compact collapsible sub-sessions footer bar docked at the bottom of a parent card.
 * Always renders dots horizontally (never overridden by `.nav-list` grid rules) and displays smart active/waiting/failed counts.
 */
export function SessionCardSubAgentsBar({
  summary,
  twist,
}: {
  summary: SubSessionSummary;
  twist?: SessionTwist;
}) {
  const { t } = useShellLanguage();
  if (summary.directCount <= 0) return null;

  const countText = summary.directCount === 1 ? t("1 sub-session") : t("{count} sub-sessions", { count: summary.directCount });
  const stateParts: { kind: "waiting" | "active" | "failed"; text: string }[] = [];
  if (summary.waitingCount > 0) stateParts.push({ kind: "waiting", text: t("{count} waiting", { count: summary.waitingCount }) });
  if (summary.activeCount > 0) stateParts.push({ kind: "active", text: t("{count} active", { count: summary.activeCount }) });
  if (summary.failedCount > 0) stateParts.push({ kind: "failed", text: t("{count} failed", { count: summary.failedCount }) });

  const actionLabel = twist ? (twist.collapsed ? t("Show sub-sessions") : t("Hide sub-sessions")) : countText;
  const fullAria = twist
    ? `${actionLabel}: ${countText}${stateParts.length ? ` (${stateParts.map(p => p.text).join(", ")})` : ""}`
    : `${countText}${stateParts.length ? ` (${stateParts.map(p => p.text).join(", ")})` : ""}`;

  const showDots = summary.dots.length > 0 && (
    summary.directCount >= 2 || summary.activeCount > 0 || summary.waitingCount > 0 || summary.failedCount > 0 || summary.unreadCount > 0
  );

  const content = (
    <>
      {twist && <AppIcon name="chevronDown" size={11} className={twist.collapsed ? "tree-chevron" : "tree-chevron expanded"} />}
      <span className="session-card-subagents-count">{countText}</span>
      {showDots && (
        <span className="session-card-subagents-dots" aria-hidden="true">
          {summary.dots.map(dot => (
            <span
              key={dot.id}
              className={`session-card-subdot${dot.unread && dot.state === "idle" ? " unread" : ""}`}
              data-state={dot.state}
            />
          ))}
          {summary.overflowDots > 0 && <span className="session-card-subagents-more">+{summary.overflowDots}</span>}
        </span>
      )}
      {stateParts.length > 0 && (
        <span className="session-card-subagents-states">
          {stateParts.map((part, idx) => (
            <span key={part.kind} className={`session-card-substate-${part.kind}`}>
              {idx > 0 && <span className="session-card-substate-sep" aria-hidden="true">·</span>}
              {part.text}
            </span>
          ))}
        </span>
      )}
    </>
  );

  if (!twist) {
    return (
      <div className="session-card-subagents session-card-subagents-static" title={fullAria} aria-label={fullAria}>
        {content}
      </div>
    );
  }

  return (
    <button
      type="button"
      className="session-card-subagents"
      aria-expanded={!twist.collapsed}
      aria-label={fullAria}
      title={fullAria}
      data-has-active={summary.activeCount > 0 || summary.waitingCount > 0 ? "true" : undefined}
      onClick={event => {
        event.stopPropagation();
        twist.toggle();
      }}
      onDoubleClick={event => event.stopPropagation()}
    >
      {content}
    </button>
  );
}

/** Subtle project indicator icon inside a card (matches Explorer folder/chat/artifact/lock/remote icons). */
function CardProjectIcon({ project, labelIcon, color }: { project: WorkspaceProject | null; labelIcon: string | null; color: string | null }) {
  if (!project) {
    return <span className="session-card-project-icon" data-file-tone="teal"><AppIcon name="chat" size={11} /></span>;
  }
  if (project.machineId) {
    return <span className="session-card-project-icon" data-file-tone="teal"><AppIcon name="remote" size={11} /></span>;
  }
  if (project.secure && !project.archived) {
    return <span className="session-card-project-icon" data-file-tone="teal"><AppIcon name="lock" size={11} /></span>;
  }
  if (project.artifact && !project.archived) {
    return (
      <span className="session-card-project-icon" data-file-tone={project.artifactColor ? undefined : "blue"} style={project.artifactColor ? { color: project.artifactColor } : undefined}>
        {project.artifactIcon ? <PluginIcon icon={project.artifactIcon} size={11} /> : <AppIcon name="artifact" size={11} />}
      </span>
    );
  }
  if (labelIcon) {
    return (
      <span className="session-card-project-icon" style={color ? { color } : undefined}>
        <LabelIcon label={{ icon: labelIcon, color }} size={11} />
      </span>
    );
  }
  return (
    <span className="session-card-project-icon" data-file-tone={color ? undefined : (project.archived ? "muted" : "gold")} style={color ? { color } : undefined}>
      <AppIcon name={project.archived ? "archive" : "folder"} size={11} />
    </span>
  );
}

/** Integrated left colored strip on a top-level card (shows 1–3 distinct label/project colors at a glance). Placed AFTER `button.session-card-main` so `:first-child` stays the main button. */
function SessionCardColorStrip({ colors }: { colors: readonly string[] }) {
  if (colors.length === 0) return null;
  return (
    <span className="session-card-strip" aria-hidden="true">
      {colors.map(color => (
        <span key={color} className="session-card-strip-segment" style={{ backgroundColor: color }} />
      ))}
    </span>
  );
}

/**
 * The inner body of a single compact Explorer card:
 * - Row 1: 2-line clamped title + localized compact time + unread dot
 * - Row 2: Live status + provider & distinct model icons + model name & effort
 * - Row 3 (top-level cards only, or cross-project sub-sessions for project name only):
 *   subtle project indicator + visual label pills (NEVER shown on sub-session cards) + secondary marks.
 */
function SessionCardBody({
  entry,
  project,
  projectMeta,
  allLabels,
  secondaryMarks,
  now,
}: {
  entry: Extract<FlattenedCardEntry, { kind: "card" }>;
  project: WorkspaceProject | null;
  projectMeta: CardProjectMeta | null;
  allLabels: readonly Label[];
  secondaryMarks?: ReactNode;
  now: number;
}) {
  const { t, locale } = useShellLanguage();
  const brands = useContext(ProviderBrandsContext);
  const { session, isTopLevel, sameProjectAsParent, parentElsewhere, state, unread, background } = entry;
  const automated = !!session.automationId;
  const providerLogo = useProviderBrand(session.providerKey);
  const providerDisplay = sessionRowProviderName(session, brands.get(session.providerKey?.toLowerCase() ?? "")?.name) ?? session.providerKey ?? t("No provider");
  const modelName = formatCardModelName(session.modelId);
  const reasoning = formatCardReasoning(session.reasoningEffort);
  const showModelIcon = cardShowsDistinctModelIcon(providerLogo, session.modelId);
  const time = compactSessionTime(session.updatedAt, locale, now);

  // Project and visual labels: labels appear ONLY on top-level cards, never on sub-session cards.
  const showSubProject = !isTopLevel && !sameProjectAsParent;
  const labelPaths = projectMeta && projectMeta.labels.length > 0
    ? projectMeta.labels.map(chip => labelPath(chip.label, allLabels)).join("\n")
    : undefined;

  const modelTooltip = [
    providerDisplay,
    session.modelId || null,
    reasoning ? `${t("Reasoning")}: ${reasoning}` : null,
  ].filter(Boolean).join(" · ");

  const statusLabel = state === "waiting"
    ? t("Waiting")
    : state === "running"
      ? t("Working")
      : state === "failed"
        ? t("Failed")
        : state === "background"
          ? `${background}`
          : null;

  return (
    <>
      <span className="session-card-head">
        {(parentElsewhere || (automated && isTopLevel)) && (
          <span
            className="session-card-kind"
            data-file-tone={parentElsewhere ? "teal" : "gold"}
            title={parentElsewhere ? t("Child of {title}", { title: plainTitle(parentElsewhere.title) }) : t("Started by an automation")}
          >
            <AppIcon name={parentElsewhere ? "childSession" : "automation"} size={12} />
          </span>
        )}
        <span className="session-title">{plainTitle(session.title)}</span>
        <span className="session-card-time-group">
          <UnreadMark unread={unread} />
          {time.label && (
            <time className="session-card-time" dateTime={time.dateTime} title={time.title}>
              {time.label}
            </time>
          )}
        </span>
      </span>

      <span className="session-card-meta">
        {statusLabel && (
          <span className="session-card-status" data-state={state} title={statusLabel}>
            {state === "waiting" ? <AppIcon name="ask" size={11} /> : <span className="session-card-dot" aria-hidden="true" />}
            <span>{statusLabel}</span>
          </span>
        )}
        <span className="session-card-model" title={modelTooltip}>
          <span className="session-card-icons">
            <span className="session-icon session-provider" data-file-tone={providerLogo.icon || providerLogo.symbol ? undefined : "purple"}>
              <ProviderIcon providerKey={session.providerKey} size={12} fallback="assistant" />
            </span>
            {showModelIcon && (
              <span className="session-icon session-model-icon">
                <ModelIcon modelId={session.modelId} providerKey={session.providerKey} size={12} />
              </span>
            )}
          </span>
          <span className="session-card-model-name">{modelName ?? providerDisplay}</span>
          {reasoning && <span className="session-card-effort">· {reasoning}</span>}
        </span>
        {showSubProject && (
          <span className="session-card-project session-card-project-sub" title={project?.name ?? t("Chats")}>
            <CardProjectIcon project={project} labelIcon={null} color={null} />
            <span className="session-card-project-name">{project?.name ?? t("Chats")}</span>
          </span>
        )}
        {!isTopLevel && session.machineId && <MachineChip session={session} />}
        {!isTopLevel && secondaryMarks && <span className="session-card-badges">{secondaryMarks}</span>}
      </span>

      {isTopLevel && projectMeta && (
        <span className="session-card-context">
          <span
            className="session-card-project"
            data-chat={!project ? "true" : undefined}
            title={project ? `${projectMeta.repositoryName ? `${projectMeta.repositoryName} › ` : ""}${project.name}\n${project.path}` : t("Chats")}
          >
            <CardProjectIcon project={project} labelIcon={projectMeta.projectLabelIcon} color={projectMeta.projectColor} />
            {projectMeta.repositoryName && <span className="session-card-repo-prefix">{projectMeta.repositoryName} ›</span>}
            <span className="session-card-project-name">{projectMeta.projectName ?? t("Chats")}</span>
          </span>
          {projectMeta.labels.length > 0 && (
            <span
              className="session-card-labels"
              title={labelPaths}
              aria-label={t("Labels: {names}", { names: projectMeta.labels.map(c => c.label.name).join(", ") })}
            >
              {projectMeta.labels.slice(0, 3).map(chip => (
                <span key={`${chip.kind}:${chip.label.id}`} className="session-card-label-wrap" data-label-kind={chip.kind}>
                  <LabelBadge label={chip.label} small />
                </span>
              ))}
              {projectMeta.labels.length > 3 && <span className="session-card-labels-more">+{projectMeta.labels.length - 3}</span>}
            </span>
          )}
          {session.machineId && <MachineChip session={session} />}
          {secondaryMarks && <span className="session-card-badges">{secondaryMarks}</span>}
        </span>
      )}
    </>
  );
}

/**
 * Unified, flattened cross-project + Chats card feed for the Explorer sidebar.
 *
 * Replaces the nested project/label tree while in card view so active and recent sessions from
 * every project and Chats appear together in order, with projects and labels folded subtly inside
 * each top-level card and sub-sessions collapsed by default under a compact summary bar.
 */
export function ExplorerCardFeed({
  sessions,
  lineageSessions,
  projects,
  projectLabelsAll,
  sessionLabelsAll,
  selectedSessionId,
  flagsOf,
  subscribeObservations,
  waitingBelow,
  workingBelow,
  collapsed,
  toggleSubSessions,
  extraSub,
  moreSub,
  fewerSub,
  limit,
  subLimit,
  omittedTotal,
  unreachable,
  extended,
  onMore,
  onFewer,
  onBrowse,
  browseKeys,
  filterWords,
  now,
  access,
  onAction,
  onKeep,
  onNewSession,
  secondaryMarks,
  menuEntries,
  actionEntries,
  openEntries,
  deleteAsks = true,
  archiveAsks,
  spaces = false,
  questions,
  labelsPopover,
  drag,
}: {
  sessions: readonly WorkspaceSession[];
  lineageSessions: readonly WorkspaceSession[];
  projects: readonly WorkspaceProject[];
  projectLabelsAll: readonly Label[];
  sessionLabelsAll: readonly Label[];
  selectedSessionId: string | null;
  flagsOf: (session: WorkspaceSession, scope: string | null) => SessionLiveFlags;
  subscribeObservations?: (listener: () => void) => () => void;
  waitingBelow?: ReadonlyMap<string, readonly { sessionId: string }[]>;
  workingBelow?: ReadonlyMap<string, readonly { sessionId: string }[]>;
  collapsed: (sessionId: string) => boolean;
  toggleSubSessions: (session: WorkspaceSession, collapsed: boolean) => void;
  extraSub: (sessionId: string) => number;
  moreSub: (sessionId: string) => void;
  fewerSub: (sessionId: string) => void;
  limit: number;
  subLimit: number;
  omittedTotal: number;
  unreachable: boolean;
  extended: boolean;
  onMore: () => void;
  onFewer: () => void;
  onBrowse?: () => void;
  browseKeys?: string;
  filterWords: readonly string[];
  now: number;
  access: (session: WorkspaceSession, scope: string | null) => Readonly<{
    rename: boolean; delete: boolean; archive?: boolean; fork?: boolean; "remote-control"?: boolean; move?: boolean; space?: boolean;
    "open-vs-code"?: boolean; "copy-resume-command"?: boolean; "run-in-terminal"?: boolean;
  }>;
  onAction: (session: WorkspaceSession, scope: string | null, action: SessionAction, focusPrompt?: boolean) => void;
  onKeep?: (session: WorkspaceSession, scope: string | null) => void;
  onNewSession?: (scope: string | null) => void;
  secondaryMarks?: (session: WorkspaceSession, scope: string | null) => ReactNode;
  menuEntries?: (session: WorkspaceSession, project: WorkspaceProject | undefined) => SessionMenuEntry[];
  actionEntries?: (session: WorkspaceSession, scope: string | null) => SessionMenuEntry[];
  openEntries?: (session: WorkspaceSession) => SessionMenuEntry[];
  deleteAsks?: boolean;
  archiveAsks?: (session: WorkspaceSession) => boolean;
  spaces?: boolean;
  questions?: (session: WorkspaceSession) => ReactNode;
  labelsPopover?: (session: WorkspaceSession, close: () => void) => ReactNode;
  drag?: (session: WorkspaceSession, scope: string | null) => SessionRowDrag;
}) {
  const { t } = useShellLanguage();
  const brands = useContext(ProviderBrandsContext);
  const tipId = useId();
  const [menu, setMenu] = useState<{ id: string; scope: string | null; anchor: HTMLElement; at?: Readonly<{ x: number; y: number }> } | null>(null);
  const [labeling, setLabeling] = useState<string | null>(null);
  // Calm order (same model as mobile): keep running/updating cards steady under the pointer and settle once quiet.
  const [calmTick, setCalmTick] = useState(0);
  const calmRef = useRef<ReturnType<typeof createCalmOrder> | null>(null);
  if (!calmRef.current) {
    calmRef.current = createCalmOrder({
      clock: {
        now: () => Date.now(),
        setTimer: (callback, ms) => window.setTimeout(callback, ms),
        clearTimer: timer => window.clearTimeout(timer as number),
      },
      onSettle: () => setCalmTick(v => v + 1),
    });
  }
  useEffect(() => () => calmRef.current?.dispose(), []);
  const filterKey = filterWords.join(" ");
  const lastFilterKey = useRef(filterKey);
  if (lastFilterKey.current !== filterKey) {
    lastFilterKey.current = filterKey;
    calmRef.current.settle();
  }
  const show = (id: string, scope: string | null, anchor: HTMLElement | null, at?: Readonly<{ x: number; y: number }>) =>
    setMenu(current => {
      if (!anchor || current?.id === id) return null;
      if (at) return { id, scope, anchor, at };
      // Place the menu beside the sidebar card when there is room so it never obscures the card it acts on.
      const cardRect = anchor.closest<HTMLElement>(".session-card-row")?.getBoundingClientRect() ?? anchor.getBoundingClientRect();
      const beside = cardRect.right + 230 < window.innerWidth ? { x: cardRect.right + 6, y: cardRect.top } : undefined;
      return { id, scope, anchor, at: beside };
    });

  const pluginEntries = usePluginMenuEntries("SessionMenu", menu ? { projectId: menu.scope, sessionId: menu.id } : null);

  const projectById = useMemo(() => new Map(projects.map(p => [p.id, p])), [projects]);
  const allLabels = useMemo(() => [...sessionLabelsAll, ...projectLabelsAll], [sessionLabelsAll, projectLabelsAll]);
  const projLabelsCache = useMemo(() => {
    const map = new Map<string, readonly Label[]>();
    for (const p of projects) map.set(p.id, projectLabels(p.id, projectLabelsAll));
    return map;
  }, [projects, projectLabelsAll]);

  // Subscribe once at the feed level to observation state changes as a compact primitive signature
  // so individual cards never scan the snapshot redundantly (Codex #7).
  const obsVersion = useSyncExternalStore(
    subscribeObservations ?? noopSubscribe,
    () => {
      if (!subscribeObservations) return "";
      let sig = "";
      for (const s of sessions) {
        const f = flagsOf(s, sessionScopeOf(s));
        if (f.running || f.waiting || f.failed || f.background > 0 || f.unread) {
          sig += `${s.id}:${f.waiting ? 1 : 0}${f.running ? 1 : 0}${f.failed ? 1 : 0}${f.background}${f.unread ? 1 : 0};`;
        }
      }
      return sig;
    },
  );

  const feed = useMemo(() => {
    const searchTextOf = (s: WorkspaceSession): string => {
      const scope = sessionScopeOf(s);
      const proj = scope ? projectById.get(scope) : undefined;
      const pLabels = scope ? (projLabelsCache.get(scope) ?? []) : [];
      const sLabels = sessionLabels(s, sessionLabelsAll);
      return [
        proj?.name ?? t("Chats"),
        proj?.repositoryName ?? "",
        ...pLabels.map(l => l.name),
        ...sLabels.map(l => l.name),
      ].join(" ");
    };
    return buildFlattenedCardFeed(sessions, {
      lineageSessions,
      flagsOf: s => flagsOf(s, sessionScopeOf(s)),
      waitingBelow,
      workingBelow,
      collapsed,
      activeSessionId: selectedSessionId,
      limit,
      subLimit,
      extraSub,
      filterWords,
      searchTextOf,
      held: calmRef.current?.held ?? null,
    });
    // `obsVersion` and `calmTick` invalidate the memo when live flags change or calm order settles.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [sessions, lineageSessions, projectById, projLabelsCache, sessionLabelsAll, flagsOf, waitingBelow, workingBelow, collapsed, selectedSessionId, limit, subLimit, extraSub, filterWords, t, obsVersion, calmTick]);

  useEffect(() => {
    calmRef.current?.shown(feed.shownRootIds, feed.latestRootIds);
  }, [feed.shownRootIds, feed.latestRootIds]);

  const filtered = filterWords.length > 0;

  return (
    <div
      className="session-cards-feed"
      role="region"
      aria-label={t("Sessions")}
      onKeyDown={cardFeedKeyDown}
      onPointerEnter={() => calmRef.current?.down()}
      onPointerLeave={() => calmRef.current?.up()}
      onPointerDown={() => calmRef.current?.down()}
      onScroll={() => calmRef.current?.scrolled()}
    >
      <div className="session-list session-cards-list">
        {feed.entries.map((entry, index) => {
          if (entry.kind === "more") {
            const clampedDepth = Math.min(entry.depth, 4);
            return (
              <div
                key={`more:${entry.parentId}`}
                className="session-list-disclosure sub-agent-disclosure session-card-more"
                style={{ "--card-depth": clampedDepth } as CSSProperties}
              >
                {entry.hidden > 0 && (
                  <button type="button" className="quiet-button" onClick={() => moreSub(entry.parentId)}>
                    {t("Show more…")} <span className="muted-text">({entry.hidden})</span>
                  </button>
                )}
                {entry.extended && (
                  <button type="button" className="quiet-button" onClick={() => fewerSub(entry.parentId)}>
                    {t("Show fewer")}
                  </button>
                )}
                <SessionCardRails guide={entry.guide} depth={entry.depth} />
              </div>
            );
          }

          const { session, scope, depth, isTopLevel, parentElsewhere, state, unread, subSessions, collapsed: isSubCollapsed, guide, tooltip } = entry;
          const project = scope ? (projectById.get(scope) ?? null) : null;
          const projLabelsList = scope ? (projLabelsCache.get(scope) ?? []) : [];
          const sessLabelsList = isTopLevel ? sessionLabels(session, sessionLabelsAll) : [];
          const projectMeta = isTopLevel ? cardProjectAndLabels(project, projLabelsList, sessLabelsList) : null;
          const stripColors = projectMeta?.stripColors ?? [];
          const hasStrip = isTopLevel && stripColors.length > 0;
          const selected = session.id === selectedSessionId;
          const shown = menu?.id === session.id ? menu : null;
          const allowed = shown ? access(session, scope) : null;
          const hasExpandable = !!subSessions && subSessions.directCount > 0;
          const twist: SessionTwist | undefined = hasExpandable
            ? { collapsed: isSubCollapsed, toggle: () => toggleSubSessions(session, !isSubCollapsed) }
            : undefined;

          const clampedDepth = Math.min(depth, 4);
          const hasActiveSub = !!subSessions && (subSessions.activeCount > 0 || subSessions.waitingCount > 0);
          const cardActivity = state === "running" || state === "waiting" || state === "background" || hasActiveSub
            ? "active"
            : state === "failed" || unread
              ? "attention"
              : "inactive";
          const style: Record<string, string | number> = {};
          if (clampedDepth > 0) style["--card-depth"] = clampedDepth;

          return (
            <div
              key={session.id}
              className={`session-row session-card-row${shown ? " menu-open" : ""}${depth > 0 ? " session-card-sub" : ""}`}
              data-session-id={session.id}
              data-family-id={session.id}
              data-rename-keys
              data-session-keys
              data-card-state={state}
              data-card-activity={cardActivity}
              data-sub-active={hasActiveSub ? "true" : undefined}
              data-unread={unread && state === "idle" ? "true" : undefined}
              data-selected={selected ? "true" : undefined}
              data-has-strip={hasStrip ? "true" : undefined}
              data-has-subagents={subSessions ? "true" : undefined}
              data-card-depth={clampedDepth}
              style={Object.keys(style).length ? (style as CSSProperties) : undefined}
              {...drag?.(session, scope)}
              onMouseDown={keepPromptOnContextClick}
              onContextMenu={event => {
                const target = event.target as HTMLElement;
                if (target.closest("input, textarea, select, [contenteditable='true'], .session-actions-menu")) return;
                event.preventDefault();
                show(session.id, scope, event.currentTarget.querySelector<HTMLElement>(".session-actions-trigger"), { x: event.clientX, y: event.clientY });
              }}
              onKeyDown={event => {
                const editing = !!(event.target as HTMLElement).closest("input, textarea, select, [contenteditable='true']");
                const composing = event.nativeEvent.isComposing || event.nativeEvent.keyCode === 229;
                const shortcut = sessionRowShortcut(event, composing);
                if (shortcut && event.target === event.currentTarget.firstElementChild) {
                  event.preventDefault();
                  event.stopPropagation();
                  if (access(session, scope)[shortcut]) onAction(session, scope, shortcut);
                  return;
                }
                if (!isSessionContextKey(event.key, event.shiftKey, composing, editing)) return;
                event.preventDefault();
                event.stopPropagation();
                show(session.id, scope, event.currentTarget.querySelector<HTMLElement>(".session-actions-trigger"));
              }}
            >
              {/* Main clickable button MUST remain `:first-child` so keyboard navigation, shortcuts, and OverflowTip work on both root and sub-session cards. */}
              <button
                type="button"
                className="session-card-main"
                aria-pressed={selected}
                aria-expanded={twist ? !twist.collapsed : undefined}
                aria-describedby={`${tipId}-${index}`}
                title={tooltip}
                data-full-text={plainTitle(session.fullTitle || session.title)}
                onClick={event => onAction(session, scope, "open", event.detail > 0)}
                onDoubleClick={() => onKeep?.(session, scope)}
                onKeyDown={event => sessionTwistKey(event, twist)}
              >
                <SessionCardBody
                  entry={entry}
                  project={project}
                  projectMeta={projectMeta}
                  allLabels={allLabels}
                  secondaryMarks={secondaryMarks?.(session, scope)}
                  now={now}
                />
              </button>

              {hasStrip && <SessionCardColorStrip colors={stripColors} />}

              <span id={`${tipId}-${index}`} role="tooltip" className="session-tooltip" tabIndex={tooltip.length > 256 ? 0 : undefined}>
                {tooltip}
              </span>

              <button
                type="button"
                className="icon-button session-actions-trigger session-card-actions"
                aria-label={t("Actions for {title} (ID: {id})", { title: session.title, id: session.id })}
                aria-haspopup="menu"
                aria-expanded={!!shown}
                onClick={event => show(session.id, scope, event.currentTarget)}
              >
                <AppIcon name="ellipsis" size={14} />
              </button>

              <SessionOriginLine parent={parentElsewhere} depth={0} />

              {subSessions && <SessionCardSubAgentsBar summary={subSessions} twist={twist} />}

              {depth > 0 && <SessionCardRails guide={guide} depth={depth} />}

              {shown && allowed && (
                <SessionTabMenu
                  restorePrompt
                  anchor={shown.anchor}
                  at={shown.at}
                  container={document.body}
                  title={t("Session actions for {title}", { title: session.title })}
                  current={() => true}
                  onClose={() => queueMicrotask(() => setMenu(value => (value === shown ? null : value)))}
                  items={[
                    { key: "open", label: t("Open session"), icon: "open", onSelect: () => onAction(session, scope, "open") },
                    ...(onNewSession && (!project || !project.archived)
                      ? [{
                        key: "new-in-scope",
                        label: project ? t("New session in {name}", { name: project.name }) : t("New chat"),
                        icon: (project ? "newSession" : "chat") as "newSession" | "chat",
                        onSelect: () => onNewSession(scope),
                      }] : []),
                    { key: "rename", label: t("Rename…"), icon: "edit", endNode: <KeyGesture gesture={sessionRowGesture("rename")} />, disabled: !allowed.rename, onSelect: () => onAction(session, scope, "rename") },
                    { key: "fork", label: t("Fork…"), icon: "branch", endNode: <KeyGesture gesture={sessionRowGesture("fork")} />, disabled: !allowed.fork, onSelect: () => onAction(session, scope, "fork") },
                    ...(providerHasRemoteControl(brands.get(session.providerKey?.toLowerCase() ?? "")?.type)
                      ? [{ key: "remote-control", label: t("Remote Control…"), icon: "remote" as const, disabled: !allowed["remote-control"], onSelect: () => onAction(session, scope, "remote-control") }] : []),
                    ...(openEntries?.(session) ?? []),
                    ...openElsewhereEntries(t, session, brands.get(session.providerKey?.toLowerCase() ?? "")?.type, allowed, action => onAction(session, scope, action)),
                    ...(actionEntries?.(session, scope) ?? []),
                    ...(labelsPopover ? [{ key: "labels", label: `${t("Labels")}…`, icon: "tag" as const, onSelect: () => setLabeling(session.id) }] : []),
                    ...(scope === null ? [] : [{ key: "move", label: t("Move to project…"), icon: "folderInput" as const, disabled: !allowed.move, onSelect: () => onAction(session, scope, "move") }]),
                    ...(spaces ? [{ key: "space", label: t("Move to space…"), icon: "space" as const, disabled: !allowed.space, onSelect: () => onAction(session, scope, "space") }] : []),
                    { key: "archive", label: archiveAsks?.(session) ? t("Archive…") : t("Archive"), icon: "archive", endNode: <KeyGesture gesture={sessionRowGesture("archive")} />, disabled: !allowed.archive, onSelect: () => onAction(session, scope, "archive") },
                    { key: "delete", label: deleteAsks ? `${t("Delete")}…` : t("Delete"), icon: "trash", danger: true,
                      endNode: session.machineId ? undefined : <KeyGesture gesture={sessionRowGesture("delete")} />, disabled: !allowed.delete, onSelect: () => onAction(session, scope, "delete") },
                    ...(menuEntries?.(session, project ?? undefined) ?? []),
                    ...pluginEntries,
                  ]}
                />
              )}

              {questions?.(session)}
              {labeling === session.id && labelsPopover?.(session, () => setLabeling(null))}
            </div>
          );
        })}

        {feed.entries.length === 0 && !filtered && omittedTotal === 0 && (
          <div className="sidebar-empty">{t("No sessions.")}</div>
        )}

        <SessionListDisclosure
          more={feed.hiddenRoots}
          omitted={omittedTotal}
          unreachable={unreachable}
          filtered={filtered}
          extended={!filtered && extended}
          onMore={onMore}
          onFewer={onFewer}
          onBrowse={onBrowse}
          browseKeys={browseKeys}
        />
      </div>
    </div>
  );
}
