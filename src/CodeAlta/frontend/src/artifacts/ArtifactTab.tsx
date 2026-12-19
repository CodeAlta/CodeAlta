import { useCallback, useContext, useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";
import { Button, HTMLSelect, Menu, MenuDivider, MenuItem, PopoverNext, SegmentedControl, Tag } from "@blueprintjs/core";
import { ActivitySpinner } from "../ActivitySpinner";
import { AppIcon } from "../AppIcon";
import type { MessageKey } from "../localization";
import { askPluginComposer } from "../pluginUi";
import { useShellLanguage } from "../shellLanguage";
import { DeleteArtifactDialog, RenameArtifactDialog } from "./ArtifactDialogs";
import { ArtifactShellContext } from "./artifactShell";
import { ArtifactBridge, actsInFrame, maximumPageErrors, originOfView, pageOfPath, pictureRegionOf, shownPartOf, type ArtifactPageError, type ArtifactPick, type ArtifactPreviewPatch, type ArtifactScroll, type ArtifactThreadClick } from "./artifactBridge";
import { ArtifactEditor } from "./ArtifactEditor";
import { createArtifactEditorCalls, type ArtifactEditorState, type ArtifactUndoPayload } from "./artifactEditorCalls";
import { ArtifactExport } from "./ArtifactExport";
import { keptAfterFailure, keptAfterOpen, keptAfterReload, recoveryNext, type ArtifactBroken, type ArtifactKeptFrame } from "./artifactRecovery";
import { noPageTweaks, pageDeclared, pageDocumentStarted, pageEdited, pagePanelValues, pageReset, pageSaid, pageShown, pageTweakValues, pageViewChanged, type ArtifactPageTweaks } from "./artifactPageTweaks";
import { ArtifactTweaks, allowedTweak, carriedTweaks, changedTweaks, givenTweaks, startingTweaks, tweaksProblem, type ArtifactTweakValues } from "./ArtifactTweaks";
import { ArtifactComments, commentProblem, openThreads, sendProblem, threadMarks, type ArtifactCommentDraft, type ArtifactReviewSession } from "./ArtifactComments";
import { ArtifactInlineComposer, ArtifactInlineThreadPopover, matchingThreadsForPin, type InlineAnchorBox } from "./ArtifactInlineComment";
import { artifactFrameBox, artifactViewports, artifactZooms, clipBannerCaptureRect, computeFocusedSlideBannerRect, nextArtifactZoom, type ArtifactViewport } from "./artifactViewport";
import { createArtifactsHost, targetOfView, type ArtifactInputSlotStatus, type ArtifactLeaving, type ArtifactPresentShow, type ArtifactsApi, type ArtifactStagePresence, type ArtifactThread, type ArtifactThreadsResult, type ArtifactTrustAnswer, type ArtifactViewAsks, type ArtifactViewOpened, type ArtifactViewTweak } from "./artifactHost";
import { beginPaneResize, type PaneResizeEdge } from "./paneResize";
import { ArtboardCanvas, StageNavigatorRail, parseBoardManifest, resolveFocusedArtboard, resolveStageAdapter, type BoardArtboard, type BoardManifest, type StageTool, type StageViewMode } from "../stage";
import { NotesDrawer } from "./slides/NotesDrawer";
import { extractNotesFromInspect } from "./slides/notesModel";
import { SlideInsertBar } from "./slides/SlideInsertBar";
import { SlideSorter } from "./slides/SlideSorter";
import { PresenterView, type PresenterControllerHandle } from "./slides/PresenterView";
import { ArtifactActionRegistry, ArtifactViewActionError, registerLiveArtifactTab, safeJson } from "./artifactActions";
import type { MarkdownEditorHandle } from "../markdownEditor/MarkdownEditor";
import { slideHostDropEvent, type SlideHostDropDetail } from "../hostDrops";

// The page of an artifact has an origin of its own (`artifact://`) and nothing of the window: no device, no clipboard,
// no popup, no top navigation. With an origin of its own it keeps what it stores (`allow-same-origin`), apart from
// every other artifact and from the window.
const sandbox = "allow-scripts allow-same-origin allow-forms";

/** How often the tab that shows asks whether its view changed (the files, or what the artifact is trusted with), in milliseconds. */
export const artifactRefreshMilliseconds = 1500;
/** How often a tab that does not show asks: its page still runs, and must not keep what a trust that was taken back gave it. */
export const artifactHiddenRefreshMilliseconds = 5000;
/** How long a tab whose artifact did not open waits before it tries again, in milliseconds. */
export const artifactRetryMilliseconds = 3000;
/** How often the panel of the comments reads them again while it shows, in milliseconds: an agent answers meanwhile. */
export const artifactCommentsMilliseconds = 3000;
/** How long the tab waits before it tells the host what it shows, in milliseconds: what changes at once is told once. */
export const artifactShownMilliseconds = 400;
/** The longest the session beside a tab waits to be told what the tab shows, while the page keeps changing it, in milliseconds. */
export const artifactShownLatestMilliseconds = 2000;
/** The most documents of one artifact whose scroll position the tab keeps. */
export const maximumScrolls = 64;

/** Derives bounded stage presence metadata (never notes or draft text) for `artifacts.context`. */
export function buildStagePresence(
  board: BoardManifest | null,
  viewMode: StageViewMode,
  activeSlideId: string | null,
  selection: readonly string[],
): ArtifactStagePresence | null {
  if (!board) return null;
  let selectedSlideCount = 0;
  let selectedNodeCount = 0;
  for (const item of selection) {
    if (item.startsWith("board:")) selectedSlideCount += 1;
    else if (item.length > 0) selectedNodeCount += 1;
  }
  return {
    activeSlideId: activeSlideId ?? null,
    viewMode,
    selectedSlideCount,
    selectedNodeCount,
  };
}

/** Builds a persisted `TypeAnchor` JSON payload for a picked slide comment when possible. */
export function buildSlideCommentTypeAnchor(
  viewTypeId: string | null | undefined,
  slideId: string | null | undefined,
  selector: string | null | undefined,
): string | null {
  if (viewTypeId !== "slides" || !slideId) return null;
  const nodeMatch = selector ? /data-alta-id=["']([^"']+)["']/u.exec(selector) : null;
  const payload: { slideId: string; nodeId?: string } = { slideId };
  if (nodeMatch?.[1]) payload.nodeId = nodeMatch[1];
  return JSON.stringify(payload);
}

/** How the trust of an artifact reads: its short label, what it means, and whether it is a warning. Null when nothing of it needs trust. */
export function trustLook(trust: string): Readonly<{ label: MessageKey; detail: MessageKey; warning: boolean }> | null {
  switch (trust) {
    case "project": return { label: "Of the project", detail: "This artifact is a folder of the project: its code runs as the project’s does.", warning: false };
    case "trusted": return { label: "Trusted", detail: "You trusted the code of this artifact and what it asks for.", warning: false };
    case "untrusted": return { label: "Not trusted", detail: "This artifact came from outside: its page is shown, without its code and without the network.", warning: true };
    case "refused": return { label: "Its code cannot run", detail: "The code of this artifact would build more than its own folder: it does not run.", warning: true };
    default: return null;
  }
}

/**
 * What a trust of a copy would cover, one line for each thing: a message of the window and what it holds. Everything
 * is named, however long the list: a person trusts what they could read.
 */
export function asksLines(asks: ArtifactViewAsks): readonly Readonly<{ message: MessageKey; values?: Readonly<Record<string, string | number>> }>[] {
  const list = (values: readonly string[]) => values.join(", ");
  return [
    ...asks.pluginFiles.length === 1
      ? [{ message: "code that runs on this computer with your rights (1 file): {list}" as const, values: { list: list(asks.pluginFiles) } }]
      : asks.pluginFiles.length > 1
        ? [{ message: "code that runs on this computer with your rights ({count} files): {list}" as const, values: { count: asks.pluginFiles.length, list: list(asks.pluginFiles) } }]
        : [],
    ...asks.packages.length > 0 ? [{ message: "packages its code brings in: {list}" as const, values: { list: list(asks.packages) } }] : [],
    ...asks.network.length > 0 ? [{ message: "the network: {list}" as const, values: { list: list(asks.network) } }] : [],
    ...asks.downloads ? [{ message: "saving files on this computer" as const }] : [],
    ...asks.sessions ? [{ message: "starting sessions of an agent" as const }] : [],
  ];
}

/** What to tell the user after they were asked to trust an artifact and it was not trusted; null when there is nothing to tell (they said no). */
export function trustProblem(answer: ArtifactTrustAnswer): MessageKey | null {
  return answer === "unavailable" ? "This computer has no way to check that you are the one who decides: the artifact stays as it is."
    : answer === "changed" ? "The artifact changed since it was shown: look at it again before you decide."
    : answer === "failed" ? "The trust could not be recorded." : null;
}

/** What to tell the user of a view that did not open, from the status the host gave. */
export function openProblem(status: string): MessageKey {
  return status === "not_found" ? "There is no artifact in this folder."
    : status === "in_artifact" ? "This file is part of an artifact: open the artifact to see it."
    : status === "outside_project" ? "This file is in no project: only an HTML file of a project is shown here."
    : status === "invalid_artifact" ? "The manifest of this artifact cannot be read. Run `alta artifact check` on it."
    : status === "unavailable" ? "Artifacts are shown once CodeAlta has started."
    : "The artifact could not be opened.";
}

/** The start of a message a page proposed, on one line: enough for the person to decide whether to look at it in their prompt. */
export function messagePreview(text: string): string {
  const line = text.replace(/\s+/gu, " ").trim();
  return line.length <= 160 ? line : `${line.slice(0, 160)}…`;
}

/**
 * The tab of an artifact: its page in a frame of its own, under a bar that names it and says how far it is trusted.
 * The view is opened the first time the tab shows, kept while the tab lives, and closed with it.
 */
export function ArtifactTab({ api, epoch, spaceId = null, folder, title, visible, onActivate, onClose, onTitle, onOpenLink, onShowSession, sessionsOf, sessionId = null, onPickFile }: {
  api: ArtifactsApi;
  /** The space the window shows: a plugin brings the type of an artifact, its stores and its formats to the spaces it is assigned to. */
  spaceId?: string | null;
  /** The epoch of the host of the window; null in a window without a host of its own, undefined while it is not known. */
  epoch: string | null | undefined;
  /** The folder of the artifact. */
  folder: string;
  /** The title the tab has, shown until the artifact is read. */
  title?: string | null;
  visible: boolean;
  onActivate: () => void;
  /** Closes this artifact tab when requested by `alta artifact view close`. */
  onClose?: () => void;
  /** The artifact was read: its title, for the tab. */
  onTitle?: (title: string) => void;
  /** Opens a link to the web the user clicked in the page, outside the window; false when it is not opened. */
  onOpenLink?: (url: string) => boolean;
  /** The sessions the comments of an artifact of a project can be sent to (null: of no project), the one the user is in first. */
  sessionsOf?: (projectId: string | null) => readonly ArtifactReviewSession[];
  /** The session the user is in while the tab shows: its runs are told what the tab shows. Null for none. */
  sessionId?: string | null;
  /** Shows a session of the window, with its prompt: where a message the page proposed was put. */
  onShowSession?: (sessionId: string) => void;
  /** Native file picker for importing media assets (images, video) into the artifact. */
  onPickFile?: (request: Readonly<{ title?: string; kind?: string; extension?: string; extensions?: readonly string[] }>) => Promise<Readonly<{ status: string; path: string | null }>>;
}) {
  const { t } = useShellLanguage();
  // (The space as it is when a view is opened: a view is not opened again because the window shows another space.)
  const space = useRef(spaceId);
  space.current = spaceId;
  const host = useMemo(() => epoch ? createArtifactsHost(api, epoch, () => space.current) : null, [api, epoch]);
  const [view, setView] = useState<ArtifactViewOpened | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const busyRef = useRef(false);
  busyRef.current = busy;
  // The view that is open, for what closes it and for a reload; and which request is the latest, so that an answer
  // that comes late changes nothing.
  const open = useRef<ArtifactViewOpened | null>(null);
  const request = useRef(0);
  const titled = useRef(onTitle); titled.current = onTitle;
  // A tab that was never shown opens nothing: a window restored with ten artifact tabs reads the one that shows.
  const [wanted, setWanted] = useState(visible);
  useEffect(() => { if (visible) setWanted(true); }, [visible]);
  // An artifact that did not open is tried again while the tab shows: its manifest was being saved, or it is back.
  const [attempt, setAttempt] = useState(0);
  useEffect(() => {
    if (!host || !visible || view || !problem || busy) return;
    const timer = setTimeout(() => setAttempt(count => count + 1), artifactRetryMilliseconds);
    return () => clearTimeout(timer);
  }, [host, visible, view, problem, busy]);

  useEffect(() => {
    if (!host || !wanted) return;
    const asked = ++request.current;
    setBusy(true); setProblem(null);
    void host.open(folder).then(result => {
      if (asked !== request.current) { if (result.view) host.close(result.view.token); return; }
      setBusy(false);
      if (!result.view) { setProblem(result.error); return; }
      const opened = result.view;
      // A page that stayed while its artifact did not open stays while the one that opened is read and run.
      setKept(before => keptAfterOpen(before, opened)); setBroken(null);
      open.current = opened; setView(opened);
      if (opened.title) titled.current?.(opened.title);
    }, () => { if (asked === request.current) { setBusy(false); setProblem("failed"); } });
    return () => {
      request.current++;
      if (open.current) host.close(open.current.token);
      open.current = null; setView(null);
    };
  }, [host, folder, wanted, attempt]);
  // Another artifact, or another host, keeps nothing of the page before.
  useEffect(() => () => { setKept(null); setBroken(null); }, [host, folder]);

  // The page before, kept in its frame while the one that follows a change of the files starts (keptAfterReload),
  // and whether the new one has a problem: the person then chooses which they look at.
  const [kept, setKept] = useState<ArtifactKeptFrame | null>(null);
  const [broken, setBroken] = useState<ArtifactBroken>(null);
  // Whether the page of the view that is open was read and ran without a problem so far.
  const good = useRef(false);
  // How many reloads run: the tab does not ask whether its view changed while one does, since the view it would ask
  // about is the one being closed.
  const reloading = useRef(0);
  // `followed` is set for a reload nobody asked for: the files of the artifact changed.
  const reload = (followed = false) => {
    const current = open.current;
    // Nothing open: the artifact is opened from its folder, as the tab did first.
    if (host && !current) { setAttempt(count => count + 1); return; }
    if (!host || !current) return;
    const asked = ++request.current;
    reloading.current++;
    setBusy(true); setProblem(null);
    void host.reload(current).finally(() => { reloading.current--; }).then(result => {
      if (asked !== request.current) { if (result.view) host.close(result.view.token); return; }
      setBusy(false);
      // The view before is closed by the host either way: its frame goes with it, unless its page stays to be looked
      // at. Whether it was good is what it is now: a problem it reported while the host answered counts.
      const next = result.view ?? null, wasGood = good.current && open.current === current;
      setKept(before => next ? keptAfterReload(before, current, next, wasGood, !followed) : keptAfterFailure(before, current, wasGood, !followed));
      setBroken(null);
      open.current = next; setView(next);
      if (!result.view) setProblem(result.error);
      else if (result.view.title) titled.current?.(result.view.title);
    }, () => {
      if (asked !== request.current) return;
      // Whether the host closed the view is not known: it is closed, and the artifact is opened from its folder again.
      host.close(current.token);
      if (open.current === current) { open.current = null; setView(null); }
      setKept(null); setBroken(null);
      setBusy(false); setProblem("failed");
    });
  };

  // The page follows its files, and what its artifact is trusted with: the tab asks whether its view changed, and
  // opens it again when it did. An agent that edits the artifact, or the user in an editor, sees the page as it is
  // now; a trust that was taken back, here or in another tab, takes the network of the page with it. A tab that does
  // not show asks too, less often: its page still runs.
  const reloadLatest = useRef(reload); reloadLatest.current = reload;
  // Mutable file stamp so hot-applied editor operations adopt the updated stamp without tearing down the iframe!
  const stampOf = useRef("");
  useLayoutEffect(() => { stampOf.current = view?.stamp ?? ""; }, [view]);
  useEffect(() => {
    if (!host || !view) return;
    let asking = false, stopped = false;
    const timer = setInterval(() => {
      if (asking || reloading.current > 0 || presentShowRef.current) return;
      asking = true;
      void host.changed(view, stampOf.current || view.stamp).then(changed => {
        asking = false;
        if (changed && !stopped) reloadLatest.current(true);
      });
    }, visible ? artifactRefreshMilliseconds : artifactHiddenRefreshMilliseconds);
    return () => { stopped = true; clearInterval(timer); };
  }, [host, view, visible]);

  // The conversation with the page (ArtifactBridge): what goes wrong in it, the links it opens, where it is scrolled.
  const frame = useRef<HTMLIFrameElement>(null);
  const [errors, setErrors] = useState<readonly ArtifactPageError[]>([]);
  // The elements selected in the document that shows, by the ids its type gives them.
  const [selection, setSelection] = useState<readonly string[]>([]);
  const scrolls = useRef(new Map<string, ArtifactScroll>());
  const openLink = useRef(onOpenLink); openLink.current = onOpenLink;
  // A link the page proposed: the bar shows where it goes, and the user opens it or not.
  const [proposed, setProposed] = useState<string | null>(null);
  // A message the page proposed for the session beside the tab: the person puts it in the prompt of that session, or
  // not. It is kept with the session it was proposed beside, and goes when another session is beside the tab.
  const [message, setMessage] = useState<Readonly<{ text: string; sessionId: string }> | null>(null);
  const beside = useRef<string | null>(null); beside.current = visible ? sessionId : null;
  useEffect(() => { setMessage(known => known && known.sessionId !== (visible ? sessionId : null) ? null : known); }, [sessionId, visible]);
  // The tweaks of the artifact: the values the person set in this tab, which its page is given. What they changed and
  // did not save is kept when the view is opened again (its files changed), and written only when they save.
  const [tweaking, setTweaking] = useState(false);
  // The editor of the type, shown beside the page until the person closes it.
  const [editing, setEditing] = useState(true);
  const [tweakValues, setTweakValues] = useState<ArtifactTweakValues>({});
  const [tweaksNote, setTweaksNote] = useState<MessageKey | null>(null);
  const [tweaksBusy, setTweaksBusy] = useState(false);
  const tweakState = useRef<{ values: ArtifactTweakValues; saved: ArtifactTweakValues; folder: string | null }>({ values: {}, saved: {}, folder: null });
  // The controls the document that shows declared itself, and what the person set for them: kept apart from the
  // tweaks of the manifest, which no page changes and which alone are saved.
  const [pageTweaks, setPageTweaks] = useState<ArtifactPageTweaks>(noPageTweaks);
  const pageTweaksNow = useRef(pageTweaks);
  const setPageControls = (next: ArtifactPageTweaks) => { if (next !== pageTweaksNow.current) { pageTweaksNow.current = next; setPageTweaks(next); } };
  const declaredTweaks = view?.tweaks ?? [];
  // (A control the manifest has is the manifest's, whatever a page declared: its id is in the panel once, and its
  // value is the one of the manifest's tweak.)
  const pageControls = pageTweaks.controls.filter(tweak => !declaredTweaks.some(known => known.id === tweak.id));
  const tweaks = pageControls.length === 0 ? declaredTweaks : [...declaredTweaks, ...pageControls];
  // What the panel shows: the values of the controls of the page, and those of the manifest's tweaks.
  const shownTweakValues = pageControls.length === 0 ? tweakValues : { ...pagePanelValues(pageTweaks), ...tweakValues };
  // What the page is given: the values their controls allow, of its own controls and of the manifest's tweaks.
  const givenNow = (declared: readonly ArtifactViewTweak[]) => ({ ...pageTweakValues(pageTweaksNow.current), ...givenTweaks(declared, tweakState.current.values) });
  // Whether the page before is kept in front of the one that starts (set further down, with `kept`).
  const unseen = useRef(false);
  useLayoutEffect(() => {
    // The frame of the view before is gone, unless its page is kept in front: its controls go with it. What waited
    // behind a kept page was of a view that is gone too.
    if (!view) { setPageControls(unseen.current ? pageViewChanged(pageTweaksNow.current, [], true) : noPageTweaks); return; }
    const declared = view.tweaks ?? [];
    // Another artifact in this tab starts with its own values; the same one, opened again, keeps what was not saved.
    const same = tweakState.current.folder === view.folder;
    const next = carriedTweaks(declared, same ? tweakState.current.values : {}, same ? tweakState.current.saved : {});
    tweakState.current = { values: next, saved: startingTweaks(declared), folder: view.folder };
    setTweakValues(next);
    setPageControls(same ? pageViewChanged(pageTweaksNow.current, declared, unseen.current) : noPageTweaks);
  }, [view]);
  // A panel whose last control went (the page took its controls back, or another document shows) closes.
  useEffect(() => { if (tweaking && tweaks.length === 0) setTweaking(false); }, [tweaking, tweaks.length]);
  const setTweak = (id: string, value: string) => {
    setTweaksNote(null);
    if (declaredTweaks.some(tweak => tweak.id === id)) {
      const next = { ...tweakState.current.values, [id]: value };
      tweakState.current = { ...tweakState.current, values: next };
      setTweakValues(next);
    } else setPageControls(pageEdited(pageTweaksNow.current, id, value));
    bridgeOf.current?.applyTweaks(givenNow(declaredTweaks));
  };
  const resetTweaks = () => {
    const start = startingTweaks(declaredTweaks);
    tweakState.current = { ...tweakState.current, values: start };
    setTweakValues(start); setTweaksNote(null);
    setPageControls(pageReset(pageTweaksNow.current));
    bridgeOf.current?.applyTweaks(givenNow(declaredTweaks));
  };
  const saveTweaks = () => {
    const current = open.current;
    // (What the manifest declares: a control of the page is tried here, and kept by nothing.)
    const changed = changedTweaks(declaredTweaks, tweakState.current.values);
    if (!host || !current || tweaksBusy || changed.length === 0) return;
    if (changed.some(value => !allowedTweak(declaredTweaks.find(tweak => tweak.id === value.id)!, value.value))) { setTweaksNote(tweaksProblem("invalid")); return; }
    setTweaksBusy(true); setTweaksNote(null);
    // Saved, the manifest changed: the tab opens the view again, and the page starts with these values.
    void host.saveTweaks(current, changed).then(status => { setTweaksBusy(false); if (status !== "ok") setTweaksNote(tweaksProblem(status)); });
  };
  // The document the frame shows, as a path inside the artifact.
  const [page, setPage] = useState<string | null>(null);
  // The review of the artifact: its threads, the element the person points at, and the comment they write.
  const [commenting, setCommenting] = useState(false);
  const [threads, setThreads] = useState<readonly ArtifactThread[] | null>(null);
  const [pointing, setPointing] = useState(false);
  const [pickSeq, setPickSeq] = useState(0);
  const [draft, setDraft] = useState<ArtifactCommentDraft | null>(null);
  const [activePin, setActivePin] = useState<Readonly<{ hit: ArtifactThreadClick; box: InlineAnchorBox }> | null>(null);
  const [activeThreadId, setActiveThreadId] = useState<string | null>(null);
  const [reviewProblem, setReviewProblem] = useState<MessageKey | null>(null);
  const [reviewBusy, setReviewBusy] = useState(false);
  const [reviewNote, setReviewNote] = useState<number | null>(null);
  const bridgeOf = useRef<ArtifactBridge | null>(null);
  const stageWrapRef = useRef<HTMLDivElement>(null);
  const [stageWrapSize, setStageWrapSize] = useState({ width: 800, height: 600 });
  const pointingRef = useRef(pointing);
  pointingRef.current = pointing;
  const handleCommentPickRef = useRef<(pick: ArtifactPick | null, iframe: HTMLIFrameElement | null, artboard?: BoardArtboard | null, headerRect?: DOMRect | null) => void>(() => {});
  const handleThreadPinClickRef = useRef<(hit: ArtifactThreadClick, iframe: HTMLIFrameElement | null, artboard?: BoardArtboard | null, headerRect?: DOMRect | null) => void>(() => {});
  // The token of the view whose document started its conversation; and the document of it that was read and ran its
  // scripts, by the count of the documents of the view (a link of the page leads to the next one).
  const [started, setStarted] = useState<string | null>(null);
  const [loaded, setLoaded] = useState<string | null>(null);
  const documents = useRef(0);
  // Whether a page is kept in front of this one: what the page that is not seen proposes is not shown.
  unseen.current = !!kept;
  // Whether the tab shows: a tab behind another, or under the settings, takes no picture of the window and opens no dialog.
  const shows = useRef(visible); shows.current = visible;
  // A layout effect: the listener is there before the document of the frame can speak, in the task that inserts it.
  useLayoutEffect(() => {
    if (!view) return;
    const origin = originOfView(view.prefix);
    const bridge = bridgeOf.current = new ArtifactBridge({
      // The person pointed at an element, or left the mode in the page.
      // What a page the person does not see yet selects is not what they selected.
      onSelection: ids => unseen.current ? undefined : setSelection(known => known.length === ids.length && known.every((id, index) => id === ids[index]) ? known : ids),
      onPick: pick => handleCommentPickRef.current(pick, frame.current, null, null),
      onThreadClick: hit => handleThreadPinClickRef.current(hit, frame.current, null, null),
      theme: () => document.documentElement.dataset.theme === "light" ? "light" : "dark",
      // A document starts with the values the person set for the tweaks of the manifest, those it could not have by
      // itself; its own controls get theirs when it declares them.
      tweaks: () => givenTweaks(view.tweaks ?? [], tweakState.current.values),
      // The controls a document declares itself: not for a plain file, which has no tweak, and never those the manifest
      // has. A page the person does not see yet changes nothing that shows: what it declared waits until it is shown.
      onTweaksRegistered: declared => {
        if (view.document) return null;
        const before = pageTweaksNow.current;
        setPageControls(pageDeclared(before, view.tweaks ?? [], declared, unseen.current));
        return unseen.current || pageTweaksNow.current === before ? null : givenNow(view.tweaks ?? []);
      },
      // The person set values with a control of the page itself: only the controls of the page are heard (a page
      // changes no tweak of the manifest, which a save would then write). The page is given what the tab has when a
      // value changed, or when one was refused.
      onTweaksChanged: values => {
        if (unseen.current || view.document) return null;
        const said = pageSaid(pageTweaksNow.current, values);
        setPageControls(said.state);
        return said.answer ? givenNow(view.tweaks ?? []) : null;
      },
      proposeLink: url => { if (!openLink.current || unseen.current) return false; setProposed(url); return true; },
      // The plugin the artifact carries answers its page only where its code may run; the host decides again at each call.
      ...host && view.hasCode && (view.trust === "project" || view.trust === "trusted") ? { invokePlugin: (handler: string, input: string | null) => host.invoke(view, handler, input) } : {},
      // A page saves a file only where its manifest asks for it and what it asks for may run; only a page the person
      // sees and acts on, as the window sees it (what the page says of a click is its own word).
      ...host && view.downloads ? { download: (name: string, content: string) => unseen.current ? Promise.resolve("failed")
        : !shows.current || !actsInFrame(frame.current, document) ? Promise.resolve("invalid") : host.download(view, name, content) } : {},
      // Only a page the person sees, in a tab that shows, beside a session; a copy that came from outside says nothing to a session.
      proposeMessage: text => {
        const session = beside.current;
        if (unseen.current || view.fromOutside || !session) return false;
        setMessage({ text, sessionId: session });
        return true;
      },
      // The problems are those of the document that shows: another document starts with none, and with no link to open.
      onDocument: path => {
        documents.current++; setErrors([]); setProposed(null); setMessage(null); setPage(pageOfPath(path)); setStarted(view.token); setLoaded(null);
        // The controls of the document before were its own; what the person set stays for the same document read again.
        setPageControls(pageDocumentStarted(pageTweaksNow.current, pageOfPath(path), unseen.current));
      },
      onLoaded: () => {
        setLoaded(`${view.token}:${documents.current}`);
        if (pointingRef.current) bridge.pickMode(true);
      },
      onError: error => setErrors(known => [...known, error].slice(-maximumPageErrors)),
      onFocus: () => undefined,
      scrollOf: path => scrolls.current.get(path) ?? null,
      onScroll: (path, scroll) => {
        if (unseen.current) return;
        // The latest documents: a page that names path after path does not make the tab keep them all.
        scrolls.current.delete(path);
        scrolls.current.set(path, scroll);
        if (scrolls.current.size > maximumScrolls) scrolls.current.delete(scrolls.current.keys().next().value!);
      },
    });
    // Only the frame of this view starts a conversation, and only from the origin of the view.
    const received = (event: MessageEvent) => {
      if (event.source !== frame.current?.contentWindow || event.origin !== origin) return;
      if (bridge.connect(event.data, event.ports[0]) && pointingRef.current) bridge.pickMode(true);
    };
    window.addEventListener("message", received);
    const themed = new MutationObserver(() => bridge.contextChanged());
    themed.observe(document.documentElement, { attributes: true, attributeFilter: ["data-theme"] });
    return () => {
      window.removeEventListener("message", received); themed.disconnect(); bridge.stop(); bridgeOf.current = null;
      setErrors([]); setProposed(null); setMessage(null); setPointing(false); setPage(null);
    };
  }, [view]);

  // The page that follows a change of the files takes the place of the page before once it ran a moment without a
  // problem. With one, or when it does not start, the page before stays, and the person is told.
  // A page is read and ran once its document is parsed: one whose script never ends is not.
  const ran = !!view && !!loaded && loaded.startsWith(`${view.token}:`);
  good.current = ran && errors.length === 0 && !kept;
  // The problems are those of the page of this view once it started: until then they are those of the page before.
  const failing = !!view && started === view.token && errors.length > 0;
  const showNew = () => { setKept(null); setBroken(null); };
  // The page that waited behind the one before is the one the person sees now: the controls it declared are taken,
  // and it is given their values.
  // (A layout effect: the page that is seen from now on is not heard before what it declared is taken.)
  const wasKept = useRef(false);
  useLayoutEffect(() => {
    const before = pageTweaksNow.current, left = wasKept.current && !kept;
    wasKept.current = !!kept;
    if (kept) return;
    // The page before is no longer in front, and the one that follows said nothing yet (it never started, or there
    // is none): the controls of the page before go with it. What was set waits for the same document.
    if (!before.staged || !view) { if (left || before.staged) setPageControls(pageViewChanged(before, view?.tweaks ?? [], false)); return; }
    setPageControls(pageShown(before, view.tweaks ?? []));
    // (A page that has no control of its own, and takes none away, has its values already.)
    if (pageTweaksNow.current.controls.length > 0 || before.controls.length > 0) bridgeOf.current?.applyTweaks(givenNow(view.tweaks ?? []));
  }, [kept, view]);
  useEffect(() => {
    // Each document of the view is given its time: `loaded` names the one that ran.
    const next = recoveryNext(!!kept && !!view, broken, ran, failing);
    if (!next) return;
    if ("set" in next) { setBroken(next.set); return; }
    const timer = setTimeout(() => next.then === "show" ? showNew() : setBroken("late"), next.after);
    return () => clearTimeout(timer);
  }, [kept, view, loaded, ran, failing, broken]);
  // The person comments, points or tries a tweak on the page they see: it is the new one, which the window talks to.
  useEffect(() => { if (kept && view && (commenting || pointing || tweaking)) showNew(); }, [kept, view, commenting, pointing, tweaking]);

  // The threads are read when the view opens, and again while the panel shows: an agent answers them meanwhile.
  const token = view?.token;
  useEffect(() => {
    // A plain file of a project has no review.
    if (!host || !view || view.document) { setThreads(null); return; }
    let stopped = false;
    // What does not read shows nothing, and says so: threads that were read before are not left to be sent.
    const read = () => void host.comments(view).then(result => {
      if (stopped) return;
      setThreads(result.threads ?? []);
      if (result.error) setReviewProblem(commentProblem(result.error));
    });
    read();
    const timer = commenting && visible ? setInterval(read, artifactCommentsMilliseconds) : null;
    return () => { stopped = true; if (timer) clearInterval(timer); };
  }, [host, token, commenting, visible]);
  // While the person comments, the elements the open threads are about are marked on the page that shows: again for
  // each document, once it was read, and taken away when they stop commenting.
  const marksKey = JSON.stringify(commenting && threads ? threadMarks(threads, page) : []);
  useEffect(() => { bridgeOf.current?.markThreads(JSON.parse(marksKey) as { selector: string; count: number }[]); }, [marksKey, loaded, started]);
  // The session the user is in is told what the tab shows while it shows: the document, whether they comment, what
  // they point at, what went wrong in the page. A tab that hides, or closes, shows beside no session.
  // What they point at is told while its document shows: a selection made in one document is not one of the next.
  const anchor = draft?.anchor && draft.anchor.page === page ? draft.anchor : null;
  const problemCount = errors.length, lastProblem = errors.at(-1)?.message, dirty = changedTweaks(declaredTweaks, tweakValues).length > 0;
  const presenceRef = useRef<ArtifactStagePresence | null>(null);
  const shownNow = { page, commenting, selector: anchor?.selector ?? null, text: anchor?.text ?? null, problems: errors.map(error => error.message), dirty, selection, presence: presenceRef.current };
  const shownLatest = useRef(shownNow); shownLatest.current = shownNow;
  const shownDue = useRef<number | null>(null);
  // Which session the tab shows beside is said at once: a run of the session before is not told of this tab any more.
  useEffect(() => {
    if (!host || !view) return;
    host.shows(view, visible && sessionId ? sessionId : null, shownLatest.current);
  }, [host, view, visible, sessionId]);
  // What it shows there is said once it settles: a page that reports problem after problem is told of once it stops.
  const [presenceKey, setPresenceKey] = useState("");
  useEffect(() => {
    if (!host || !view || !visible || !sessionId) return;
    // Not put off for ever: a page that keeps changing what it reports is told of at least every few seconds.
    const now = Date.now();
    shownDue.current ??= now + artifactShownLatestMilliseconds;
    const timer = setTimeout(() => { shownDue.current = null; host.shows(view, sessionId, shownLatest.current); }, Math.max(0, Math.min(artifactShownMilliseconds, shownDue.current - now)));
    return () => clearTimeout(timer);
  }, [host, view, visible, sessionId, page, commenting, anchor?.selector, anchor?.text, problemCount, lastProblem, dirty, selection, presenceKey]);
  // The editor of the type: its calls run operations at the revision the tab shows, or the one its last operation gave.
  const revisionOf = useRef("");
  useLayoutEffect(() => { revisionOf.current = view?.revision ?? ""; }, [view]);

  // Multi-page spatial artboard manifest (optional `generated/board.json` served from the artifact's origin).
  const [board, setBoard] = useState<BoardManifest | null>(null);
  const [stageViewMode, setStageViewMode] = useState<StageViewMode>("board");
  const [activeBoardPage, setActiveBoardPage] = useState<string>("");
  const [lastFocusedBoardId, setLastFocusedBoardId] = useState<string | null>(null);
  const [stageTool, setStageTool] = useState<StageTool>("select");
  const [railCollapsed, setRailCollapsed] = useState(false);
  const railUserToggledRef = useRef(false);
  const boardInitializedRef = useRef<string | null>(null);
  // Inline WYSIWYG Markdown editing state for design-system Markdown artboards (direct in-artboard editing).
  const [editingBoardId, setEditingBoardId] = useState<string | null>(null);
  const [editingMarkdown, setEditingMarkdown] = useState("");
  const [editingLoaded, setEditingLoaded] = useState(false);
  const [editingDirty, setEditingDirty] = useState(false);
  const [editingSaving, setEditingSaving] = useState(false);
  const [editingLoading, setEditingLoading] = useState(false);
  const [editingError, setEditingError] = useState<string | null>(null);
  const [editingSlideMeta, setEditingSlideMeta] = useState<Readonly<{ sourceFile: string; startLine: number; spanSha256: string }> | null>(null);
  const editingLoadGenRef = useRef(0);
  const editingMarkdownRef = useRef("");
  const editingSavedMarkdownRef = useRef("");
  const editingBaseRevisionRef = useRef("");
  const editingSlideMetaRef = useRef<Readonly<{ sourceFile: string; startLine: number; spanSha256: string }> | null>(null);
  editingSlideMetaRef.current = editingSlideMeta;
  const pendingEditBoardIdRef = useRef<string | null>(null);
  const artboardEditorRef = useRef<MarkdownEditorHandle | null>(null);
  const stageViewModeRef = useRef(stageViewMode);
  stageViewModeRef.current = stageViewMode;
  const editingStateRef = useRef({ editingBoardId, editingMarkdown, editingLoaded, editingDirty, editingSaving, board });
  editingStateRef.current = { editingBoardId, editingMarkdown, editingLoaded, editingDirty, editingSaving, board };
  useEffect(() => {
    editingLoadGenRef.current++;
    editingMarkdownRef.current = "";
    editingSavedMarkdownRef.current = "";
    editingBaseRevisionRef.current = "";
    pendingEditBoardIdRef.current = null;
    setEditingBoardId(null);
    setEditingMarkdown("");
    setEditingLoaded(false);
    setEditingDirty(false);
    setEditingSaving(false);
    setEditingLoading(false);
    setEditingError(null);
    setEditingSlideMeta(null);
    setSelection([]);
    setLastFocusedBoardId(null);
    boardInitializedRef.current = null;
  }, [folder]);
  const bodyRef = useRef<HTMLDivElement>(null);
  const boardPreviewRef = useRef<((patch: ArtifactPreviewPatch) => void) | null>(null);
  const [desktopTheme, setDesktopTheme] = useState<"light" | "dark">(() => document.documentElement.dataset.theme === "light" ? "light" : "dark");
  useEffect(() => {
    const obs = new MutationObserver(() => setDesktopTheme(document.documentElement.dataset.theme === "light" ? "light" : "dark"));
    obs.observe(document.documentElement, { attributes: true, attributeFilter: ["data-theme"] });
    return () => obs.disconnect();
  }, []);

  // Auto-collapse Pages rail when studio width is compact (< 1120px) so the canvas stays primary, unless user explicitly toggled it.
  useEffect(() => {
    const el = bodyRef.current;
    if (!el || !board) return;
    const sync = () => {
      if (railUserToggledRef.current) return;
      setRailCollapsed(el.clientWidth > 0 && el.clientWidth < 1120);
    };
    sync();
    const observer = new ResizeObserver(sync);
    observer.observe(el);
    return () => observer.disconnect();
  }, [board]);

  const stageAdapter = useMemo(() => resolveStageAdapter(view?.typeId), [view?.typeId]);

  useEffect(() => {
    if (!view || view.document || !host?.board) { setBoard(null); return; }
    // Load generated/board.json via view-token RPC so Desktop's connect-src CSP is never widened to artifact://.
    if (!view.editor && !stageAdapter?.loadsBoardManifest) { setBoard(null); return; }
    let cancelled = false;
    void host.board(view)
      .then(data => {
        if (cancelled) return;
        const parsed = parseBoardManifest(data);
        setBoard(parsed);
        if (parsed) {
          if (boardInitializedRef.current !== view.folder) {
            boardInitializedRef.current = view.folder;
            setStageViewMode(parsed.defaultView);
          }
          setActiveBoardPage(prev => prev && parsed.pages.some(p => p.id === prev) ? prev : parsed.pages[0]!.id);
        }
      })
      .catch(() => { if (!cancelled) setBoard(null); });
    return () => { cancelled = true; };
  }, [host, stageAdapter, view]);

  // Frozen, allowlisted fullscreen audience presentation show (e.g. type: "slides").
  const [presentShow, setPresentShow] = useState<ArtifactPresentShow | null>(null);
  const presenterControllerRef = useRef<PresenterControllerHandle | null>(null);
  const actionRegistry = useMemo(() => new ArtifactActionRegistry(), []);
  const [registeredActionTick, setRegisteredActionTick] = useState(0);
  useEffect(() => actionRegistry.subscribe(() => setRegisteredActionTick(n => n + 1)), [actionRegistry]);
  const [notesOpenRequest, setNotesOpenRequest] = useState<Readonly<{ open: boolean; seq: number }> | null>(null);
  const [presentBusy, setPresentBusy] = useState(false);
  const [presentNote, setPresentNote] = useState<string | null>(null);
  const presentShowRef = useRef<ArtifactPresentShow | null>(null);
  presentShowRef.current = presentShow;
  const presentGenRef = useRef(0);
  const presentReturnFocusRef = useRef<HTMLElement | null>(null);

  const stopPresent = () => {
    presentGenRef.current += 1;
    const active = presentShowRef.current;
    presentShowRef.current = null;
    setPresentShow(null);
    setPresentBusy(false);
    if (active && host?.presentStop) {
      void host.presentStop(active.showId);
    }
    const returnEl = presentReturnFocusRef.current;
    presentReturnFocusRef.current = null;
    if (returnEl && returnEl.isConnected) {
      returnEl.focus();
    }
  };

  const startPresent = async () => {
    const presentHost = host;
    const current = open.current ?? viewShown.current;
    if (!presentHost?.presentStart || !current || presentBusy) return;
    const ownerToken = current.token;
    const gen = ++presentGenRef.current;
    presentReturnFocusRef.current = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    setPresentBusy(true);
    setPresentNote(null);
    const res = await presentHost.presentStart(current);
    // Discard stale async replies if the tab changed folder/host/view, unmounted, or exited while starting.
    const liveToken = (open.current ?? viewShown.current)?.token;
    if (gen !== presentGenRef.current || liveToken !== ownerToken) {
      if (res.show && presentHost.presentStop) {
        void presentHost.presentStop(res.show.showId);
      }
      return;
    }
    setPresentBusy(false);
    if (res.show) {
      // The inline slide source includes private notes. Keep the current edit, not its editor DOM, during the show.
      artboardEditorRef.current?.flush();
      setPresentShow(res.show);
    } else {
      setPresentNote(res.error || "Could not start presentation.");
    }
  };

  useEffect(() => {
    const activeHost = host;
    return () => {
      presentGenRef.current += 1;
      const active = presentShowRef.current;
      presentShowRef.current = null;
      setPresentShow(null);
      setPresentBusy(false);
      if (active && activeHost?.presentStop) {
        void activeHost.presentStop(active.showId);
      }
    };
  }, [folder, host]);

  // Bound input statuses (to show non-blocking "Upstream input updated · Update pin" banner).
  const [inputSlots, setInputSlots] = useState<readonly ArtifactInputSlotStatus[]>([]);
  const [updatingInput, setUpdatingInput] = useState<string | null>(null);
  const [inputNote, setInputNote] = useState<string | null>(null);
  useEffect(() => {
    if (!host?.inputsStatus || !view || view.document) { setInputSlots([]); return; }
    let stopped = false;
    void host.inputsStatus(view).then(slots => { if (!stopped) setInputSlots(slots); });
    return () => { stopped = true; };
  }, [host, view, visible]);
  const driftedInputs = useMemo(() => inputSlots.flatMap(s => s.bindings).filter(b => b.hasUpstreamUpdate), [inputSlots]);

  // Per-tab bounded Undo/Redo stack (<= 50 gestures), pinned to each resulting revision so external edits invalidate stale history.
  type UndoEntry = Readonly<{ undo: ArtifactUndoPayload; expectedRevision: string }>;
  const undoStackRef = useRef<UndoEntry[]>([]);
  const redoStackRef = useRef<UndoEntry[]>([]);
  const undoBusyRef = useRef(false);
  const resizeBaseRevRef = useRef<string | null>(null);
  const moveBaseRevRef = useRef<string | null>(null);
  const [undoCounts, setUndoCounts] = useState({ undo: 0, redo: 0 });
  useEffect(() => { undoStackRef.current = []; redoStackRef.current = []; setUndoCounts({ undo: 0, redo: 0 }); }, [folder]);
  useEffect(() => {
    // If an external reload arrived at a revision that diverges from the top Undo entry, invalidate stale history!
    const top = undoStackRef.current.at(-1);
    if (view?.revision && top && top.expectedRevision !== view.revision) {
      undoStackRef.current = [];
      redoStackRef.current = [];
      setUndoCounts({ undo: 0, redo: 0 });
    }
  }, [view?.revision]);

  // Resizable side panes (left Pages rail, right Inspector, right Comments & Tweaks).
  const [railWidth, setRailWidth] = useState(196);
  const [inspectorWidth, setInspectorWidth] = useState(304);
  const [commentsWidth, setCommentsWidth] = useState(340);
  const [tweaksWidth, setTweaksWidth] = useState(320);
  const [resizingPane, setResizingPane] = useState<"rail" | "inspector" | "comments" | "tweaks" | "notes" | null>(null);
  const paneResizeCleanupRef = useRef<(() => void) | null>(null);
  useEffect(() => () => paneResizeCleanupRef.current?.(), []);
  const startPaneResize = (
    pane: "rail" | "inspector" | "comments" | "tweaks",
    startWidth: number,
    edge: PaneResizeEdge,
    minWidth: number,
    maxWidth: number,
    setWidth: (next: number) => void,
  ) => (event: React.PointerEvent<HTMLDivElement>) => {
    if (event.button !== 0) return;
    paneResizeCleanupRef.current?.();
    setResizingPane(pane);
    paneResizeCleanupRef.current = beginPaneResize({
      event,
      startWidth,
      edge,
      minWidth,
      maxWidth,
      onWidth: setWidth,
      onEnd: () => {
        paneResizeCleanupRef.current = null;
        setResizingPane(null);
      },
    });
  };

  const editorShown = useRef<Omit<ArtifactEditorState, "revision">>({ id: null, type: null, folder, page: null, selection: [] });
  const effectiveEditorSelection = selection.some(s => s.startsWith("board:"))
    ? selection
    : lastFocusedBoardId
      ? ["board:" + lastFocusedBoardId, ...selection]
      : selection;
  editorShown.current = {
    id: view?.id ?? null,
    type: view?.typeId ?? null,
    folder: view?.folder ?? folder,
    page,
    selection: effectiveEditorSelection,
    viewMode: board ? stageViewMode : undefined,
    activePage: board ? activeBoardPage : null,
    canUndo: undoCounts.undo > 0,
    canRedo: undoCounts.redo > 0,
  };
  // The calls live as long as the editor does: a view opened again after a change is the same artifact, and its panel stays.
  const viewShown = useRef(view); viewShown.current = view;
  const editorPath = view?.editor?.path ?? null;
  const runHostOperation = async (operation: string, input: unknown, revision: string, recordUndo = true) => {
    if (!host) return { status: "closed" };
    // While an agent session or inline save reloads the artifact view, wait briefly for the fresh view token so
    // background inspector queries (get-model, inspect, export-format) never surface a transient "(closed)" error.
    const waitForLiveView = async (closedToken: string | null) => {
      const deadline = Date.now() + 2500;
      while (Date.now() < deadline) {
        const current = open.current ?? viewShown.current;
        if (current && current.token !== closedToken) return current;
        if (reloading.current === 0 && !busyRef.current && !current) break;
        await new Promise(resolve => setTimeout(resolve, 40));
      }
      const latest = open.current ?? viewShown.current;
      return latest && latest.token !== closedToken ? latest : null;
    };
    let sent = open.current ?? viewShown.current;
    if (!sent) sent = await waitForLiveView(null);
    if (!sent) return { status: "closed" };
    let expectedRev = revision;
    const usedCurrentRevision = !expectedRev || expectedRev === sent.revision || expectedRev === revisionOf.current;
    let reply = await host.operate(sent, operation, input, expectedRev || sent.revision);
    for (let retry = 0; retry < 3 && reply.status === "closed"; retry++) {
      const next = await waitForLiveView(sent.token);
      if (!next) break;
      sent = next;
      if (usedCurrentRevision) expectedRev = revisionOf.current || sent.revision;
      reply = await host.operate(sent, operation, input, expectedRev || sent.revision);
    }
    if (reply.status === "ok" && reply.revision && reply.revision !== revision && viewShown.current?.token === sent.token && revisionOf.current === revision) {
      revisionOf.current = reply.revision;
      if (reply.stamp && reply.hotApplied && (operation === "set-token" || operation === "batch-set-tokens")) {
        stampOf.current = reply.stamp;
      } else if (
        (operation === "resize-artboard"
          || operation === "move-artboard"
          || operation === "move-artboards"
          || operation === "reorder-pages"
          || operation === "organize-artboard")
        && host.board
      ) {
        if (reply.stamp && reply.hotApplied) stampOf.current = reply.stamp;
        void host.board(sent).then(data => {
          const parsed = parseBoardManifest(data);
          if (parsed && viewShown.current?.token === sent.token) setBoard(parsed);
        }).catch(() => undefined);
      } else if (
        (operation === "upsert-page"
          || operation === "delete-page"
          || operation === "upsert-artboard"
          || operation === "delete-artboard"
          || operation === "delete-doc")
        && host.board
      ) {
        void host.board(sent).then(data => {
          const parsed = parseBoardManifest(data);
          if (parsed && viewShown.current?.token === sent.token) setBoard(parsed);
        }).catch(() => undefined);
      }
      if (recordUndo && reply.undo) {
        undoStackRef.current = [...undoStackRef.current.slice(-49), { undo: reply.undo, expectedRevision: reply.revision }];
        redoStackRef.current = [];
        setUndoCounts({ undo: undoStackRef.current.length, redo: 0 });
      }
    }
    if (reply.status === "changed") {
      if (reply.revision && viewShown.current?.token === sent.token) {
        revisionOf.current = reply.revision;
      }
      reloadLatest.current(true);
    }
    return reply;
  };
  const performUndo = async () => {
    if (undoBusyRef.current) return null;
    const entry = undoStackRef.current.at(-1);
    if (!entry || !revisionOf.current) return null;
    if (entry.expectedRevision !== revisionOf.current) {
      undoStackRef.current = [];
      redoStackRef.current = [];
      setUndoCounts({ undo: 0, redo: 0 });
      return { status: "changed" };
    }
    undoBusyRef.current = true;
    try {
      const parsedInput = entry.undo.input ? (() => { try { return JSON.parse(entry.undo.input); } catch { return null; } })() : null;
      const reply = await runHostOperation(entry.undo.operation, parsedInput, entry.expectedRevision, false);
      if (reply.status === "ok" && reply.revision) {
        undoStackRef.current = undoStackRef.current.slice(0, -1);
        if (reply.undo) redoStackRef.current = [...redoStackRef.current.slice(-49), { undo: reply.undo, expectedRevision: reply.revision }];
        setUndoCounts({ undo: undoStackRef.current.length, redo: redoStackRef.current.length });
        bridgeOf.current?.previewPatch({ clear: true });
        boardPreviewRef.current?.({ clear: true });
      }
      return reply;
    } finally {
      undoBusyRef.current = false;
    }
  };
  const performRedo = async () => {
    if (undoBusyRef.current) return null;
    const entry = redoStackRef.current.at(-1);
    if (!entry || !revisionOf.current) return null;
    if (entry.expectedRevision !== revisionOf.current) {
      redoStackRef.current = [];
      setUndoCounts({ undo: undoStackRef.current.length, redo: 0 });
      return { status: "changed" };
    }
    undoBusyRef.current = true;
    try {
      const parsedInput = entry.undo.input ? (() => { try { return JSON.parse(entry.undo.input); } catch { return null; } })() : null;
      const reply = await runHostOperation(entry.undo.operation, parsedInput, entry.expectedRevision, false);
      if (reply.status === "ok" && reply.revision) {
        redoStackRef.current = redoStackRef.current.slice(0, -1);
        if (reply.undo) undoStackRef.current = [...undoStackRef.current.slice(-49), { undo: reply.undo, expectedRevision: reply.revision }];
        setUndoCounts({ undo: undoStackRef.current.length, redo: redoStackRef.current.length });
        bridgeOf.current?.previewPatch({ clear: true });
        boardPreviewRef.current?.({ clear: true });
      }
      return reply;
    } finally {
      undoBusyRef.current = false;
    }
  };
  const undoRef = useRef(performUndo); undoRef.current = performUndo;
  const redoRef = useRef(performRedo); redoRef.current = performRedo;
  // What the keys of a deck do, set where the stage is drawn; null for an artifact that is not presented.
  const deckKeysRef = useRef<Readonly<{ present: () => void; step: (delta: 1 | -1) => boolean }> | null>(null);
  // Scoped Ctrl+Z / Ctrl+Shift+Z per-tab host Undo/Redo: only handles keys inside this artifact tab (never steals from chat prompt or other panes).
  const onArtifactTabKeyDown = (event: React.KeyboardEvent<HTMLDivElement>) => {
    if (!visible || presentShow) return;
    const target = event.target instanceof Element ? event.target : null;
    const typing = !!target && (
      (target instanceof HTMLElement && target.isContentEditable)
      || !!target.closest("input, textarea, select, [contenteditable]:not([contenteditable='false']), [role='textbox'], .prompt-surface, .cm-editor")
    );
    // A deck: F5 presents it wherever the focus is in the tab; Page Up/Down walk its slides outside a field and the rail (which has its own keys).
    if (deckKeysRef.current && !event.ctrlKey && !event.metaKey && !event.altKey) {
      if (event.key === "F5") { event.preventDefault(); deckKeysRef.current.present(); return; }
      if ((event.key === "PageDown" || event.key === "PageUp") && !typing && !target?.closest(".stage-rail, .slides-sorter")) {
        if (deckKeysRef.current.step(event.key === "PageDown" ? 1 : -1)) event.preventDefault();
        return;
      }
    }
    if (!editorPath) return;
    if (!(event.ctrlKey || event.metaKey) || event.altKey) return;
    if (typing) return;
    if (event.key.toLowerCase() === "z") {
      if (event.shiftKey && redoStackRef.current.length > 0) { event.preventDefault(); void redoRef.current(); }
      else if (!event.shiftKey && undoStackRef.current.length > 0) { event.preventDefault(); void undoRef.current(); }
    }
  };

  const saveEditArtboard = async (): Promise<boolean> => {
    artboardEditorRef.current?.flush();
    const cur = editingStateRef.current;
    if (!cur.editingBoardId || !cur.editingLoaded || cur.editingSaving || !cur.board) return false;
    const artboard = cur.board.artboards.find(b => b.id === cur.editingBoardId);
    if (!artboard) return false;
    const isSlideEdit = cur.board.kind === "slides";
    if (!isSlideEdit && (!artboard.docId || !artboard.docKind)) return false;
    const targetBoardId = cur.editingBoardId;
    const savingText = artboardEditorRef.current?.getValue() ?? editingMarkdownRef.current;
    const baseRev = editingBaseRevisionRef.current || revisionOf.current;
    setEditingSaving(true);
    setEditingError(null);
    try {
      const slideMeta = editingSlideMetaRef.current;
      const op = isSlideEdit ? "set-slide-source" : (artboard.docKind === "notes" ? "upsert-artboard" : "upsert-doc");
      const input = isSlideEdit
        ? {
            slideId: artboard.id,
            markdown: savingText,
            expectedSpanSha256: slideMeta?.spanSha256 ?? null,
          }
        : artboard.docKind === "notes"
          ? {
              id: artboard.id,
              page: artboard.page,
              title: artboard.title,
              kind: "notes",
              width: artboard.width,
              height: artboard.height,
              ...(artboard.mode ? { mode: artboard.mode } : {}),
              markdown: savingText,
            }
          : { id: artboard.docId, markdown: savingText };
      const reply = await runHostOperation(op, input, baseRev, true);
      if (reply.status === "ok") {
        if (editingStateRef.current.editingBoardId === targetBoardId) {
          editingBaseRevisionRef.current = reply.revision || revisionOf.current;
          editingSavedMarkdownRef.current = savingText;
          if (isSlideEdit && typeof reply.output === "string") {
            try {
              const out = JSON.parse(reply.output) as { spanSha256?: string; sourceFile?: string };
              if (out.spanSha256) {
                setEditingSlideMeta(prev => ({
                  sourceFile: out.sourceFile ?? prev?.sourceFile ?? artboard.sourceFile ?? "deck.md",
                  startLine: prev?.startLine ?? 1,
                  spanSha256: out.spanSha256!,
                }));
              }
            } catch { /* ignore */ }
          }
          // Only mark clean if the user has not typed further edits while the save was in flight.
          const typedDuringSave = editingMarkdownRef.current !== savingText;
          setEditingDirty(typedDuringSave);
          reloadLatest.current(true);
          return !typedDuringSave;
        }
        reloadLatest.current(true);
        return true;
      }
      setEditingError(
        reply.message
        || (reply.status === "changed"
          ? "The artifact changed since editing began. Reload before saving to avoid overwriting external edits."
          : `Could not save (${reply.status}).`),
      );
      return false;
    } catch (err) {
      setEditingError(err instanceof Error ? err.message : "Could not save Markdown.");
      return false;
    } finally {
      setEditingSaving(false);
    }
  };
  const saveEditArtboardRef = useRef(saveEditArtboard);
  saveEditArtboardRef.current = saveEditArtboard;

  const startEditArtboard = async (artboard: BoardArtboard) => {
    const curBoard = editingStateRef.current.board;
    const isSlideEdit = curBoard?.kind === "slides";
    if (!isSlideEdit && (!artboard.docId || !artboard.docKind)) return;
    if (!host || !viewShown.current) return;
    const cur = editingStateRef.current;
    if (cur.editingSaving) return;
    if (cur.editingBoardId && cur.editingBoardId !== artboard.id && cur.editingLoaded) {
      artboardEditorRef.current?.flush();
      const hasUnsaved = cur.editingDirty || editingMarkdownRef.current !== editingSavedMarkdownRef.current;
      if (hasUnsaved) {
        const ok = await saveEditArtboardRef.current();
        if (!ok) return;
      }
    }
    const gen = ++editingLoadGenRef.current;
    editingMarkdownRef.current = "";
    editingSavedMarkdownRef.current = "";
    editingBaseRevisionRef.current = "";
    setEditingBoardId(artboard.id);
    setEditingMarkdown("");
    setEditingLoaded(false);
    setEditingLoading(true);
    setEditingDirty(false);
    setEditingError(null);
    setEditingSlideMeta(null);
    if (stageViewModeRef.current === "grid") setStageViewMode(isSlideEdit ? "focused" : "board");
    setActiveBoardPage(artboard.page);
    setSelection([`board:${artboard.id}`]);
    try {
      const loadRev = revisionOf.current;
      if (isSlideEdit) {
        const reply = await runHostOperation("get-slide-source", { slideId: artboard.id }, loadRev, false);
        if (gen !== editingLoadGenRef.current) return;
        if (reply.status !== "ok" || typeof reply.output !== "string") {
          setEditingError(reply.message || "Could not load slide Markdown.");
          setEditingLoading(false);
          return;
        }
        const parsed = JSON.parse(reply.output) as { markdown?: string; sourceFile?: string; startLine?: number; spanSha256?: string };
        const md = parsed.markdown ?? "";
        editingMarkdownRef.current = md;
        editingSavedMarkdownRef.current = md;
        editingBaseRevisionRef.current = reply.revision || loadRev;
        setEditingSlideMeta({
          sourceFile: parsed.sourceFile || artboard.sourceFile || "deck.md",
          startLine: parsed.startLine ?? 1,
          spanSha256: parsed.spanSha256 ?? "",
        });
        setEditingMarkdown(md);
        setEditingLoaded(true);
        setEditingDirty(false);
        return;
      }
      const reply = await runHostOperation("get-model", {}, loadRev, false);
      if (gen !== editingLoadGenRef.current) return;
      if (reply.status !== "ok" || typeof reply.output !== "string") {
        setEditingError(reply.message || "Could not load Markdown content.");
        setEditingLoading(false);
        return;
      }
      const parsed = JSON.parse(reply.output) as {
        docs?: readonly { id: string; markdown: string }[];
        guidelines?: string;
        pagesConfig?: { customArtboards?: readonly { id: string; markdown?: string | null }[] };
      };
      let md = "";
      if (artboard.docKind === "notes") {
        const custom = parsed.pagesConfig?.customArtboards?.find(a => a.id === artboard.id);
        md = custom?.markdown ?? `# ${artboard.title}\n\n`;
      } else {
        const doc = parsed.docs?.find(d => d.id === artboard.docId);
        md = doc ? doc.markdown : (artboard.docId === "overview" ? (parsed.guidelines ?? "") : `# ${artboard.title}\n\n`);
      }
      editingMarkdownRef.current = md;
      editingSavedMarkdownRef.current = md;
      editingBaseRevisionRef.current = reply.revision || loadRev;
      setEditingMarkdown(md);
      setEditingLoaded(true);
      setEditingDirty(false);
    } catch (err) {
      if (gen === editingLoadGenRef.current) {
        setEditingError(err instanceof Error ? err.message : "Could not load Markdown content.");
      }
    } finally {
      if (gen === editingLoadGenRef.current) setEditingLoading(false);
    }
  };
  const startEditArtboardRef = useRef(startEditArtboard);
  startEditArtboardRef.current = startEditArtboard;

  const discardEditArtboard = () => {
    if (editingStateRef.current.editingSaving) return;
    editingLoadGenRef.current++;
    editingMarkdownRef.current = "";
    editingSavedMarkdownRef.current = "";
    editingBaseRevisionRef.current = "";
    setEditingBoardId(null);
    setEditingMarkdown("");
    setEditingLoaded(false);
    setEditingDirty(false);
    setEditingLoading(false);
    setEditingError(null);
    setEditingSlideMeta(null);
  };

  const openSlideInFullEditor = async (artboard: BoardArtboard) => {
    if (!shell?.openArtifactFiles || !view) return;
    if (editingSlideMeta && editingBoardId === artboard.id) {
      shell.openArtifactFiles(view.folder, name, view.projectId ?? null, editingSlideMeta.sourceFile, editingSlideMeta.startLine);
      return;
    }
    try {
      const reply = await runHostOperation("get-slide-source", { slideId: artboard.id }, revisionOf.current, false);
      if (reply.status === "ok" && typeof reply.output === "string") {
        const parsed = JSON.parse(reply.output) as { sourceFile?: string; startLine?: number };
        shell.openArtifactFiles(view.folder, name, view.projectId ?? null, parsed.sourceFile || artboard.sourceFile || "deck.md", parsed.startLine ?? 1);
        return;
      }
    } catch { /* fall through to default deck.md */ }
    shell.openArtifactFiles(view.folder, name, view.projectId ?? null, artboard.sourceFile || "deck.md", 1);
  };

  const exitEditArtboard = async () => {
    const cur = editingStateRef.current;
    if (cur.editingSaving) return;
    artboardEditorRef.current?.flush();
    if (cur.editingLoaded && (cur.editingDirty || editingMarkdownRef.current !== editingSavedMarkdownRef.current)) {
      const ok = await saveEditArtboardRef.current();
      if (!ok) return;
      // Re-check live buffer after async save so keystrokes typed during save are never discarded.
      if (editingMarkdownRef.current !== editingSavedMarkdownRef.current) return;
    }
    discardEditArtboard();
  };
  const exitEditArtboardRef = useRef(exitEditArtboard);
  exitEditArtboardRef.current = exitEditArtboard;

  // Fulfill a deferred `editBoardId` once the refreshed board manifest contains the newly created doc/artboard.
  useEffect(() => {
    const pending = pendingEditBoardIdRef.current;
    if (!pending || !board) return;
    const targetBoard = board.artboards.find(b => b.id === pending || b.docId === pending);
    if (!targetBoard) return;
    pendingEditBoardIdRef.current = null;
    void startEditArtboardRef.current(targetBoard);
  }, [board]);

  const editorCalls = useMemo(() => !host || !editorPath ? null : createArtifactEditorCalls({
    state: () => ({ ...editorShown.current, revision: revisionOf.current }),
    operate: (operation, input, revision) => runHostOperation(operation, input, revision, true),
    select: ids => { bridgeOf.current?.select(ids); editorShown.current = { ...editorShown.current, selection: [...ids] }; setSelection([...ids]); },
    preview: patch => { bridgeOf.current?.previewPatch(patch); boardPreviewRef.current?.(patch); },
    undo: () => undoRef.current(),
    redo: () => redoRef.current(),
    registerAction: (name, handler) => actionRegistry.register(name, handler),
    unregisterAction: (name, handler) => actionRegistry.unregister(name, handler),
    setStage: next => {
      if (next.viewMode) setStageViewMode(next.viewMode);
      if (next.activePage) setActiveBoardPage(next.activePage);
      if (next.editBoardId) {
        if (!next.viewMode && stageViewModeRef.current === "grid") setStageViewMode("board");
        const targetBoard = editingStateRef.current.board?.artboards.find(b => b.id === next.editBoardId || b.docId === next.editBoardId);
        if (targetBoard) {
          pendingEditBoardIdRef.current = null;
          void startEditArtboardRef.current(targetBoard);
        } else {
          pendingEditBoardIdRef.current = next.editBoardId;
          reloadLatest.current(true);
        }
      } else if (next.editBoardId === null) {
        pendingEditBoardIdRef.current = null;
        void exitEditArtboardRef.current();
      }
    },
    fonts: {
      catalog: req => host.fontCatalog ? host.fontCatalog(open.current, req) : Promise.resolve({ status: "unavailable", fonts: [], totalCount: 0, source: "none", offline: true, localFonts: [] }),
      preview: fontId => host.fontPreview ? host.fontPreview(fontId) : Promise.resolve(null),
      install: async (fontId, options) => {
        const current = open.current;
        if (!current || !host.installFont) return { status: "unavailable", error: "Font installation is unavailable." };
        const prevRev = revisionOf.current;
        const res = await host.installFont(current, fontId, options);
        if (res.status === "ok") {
          if (res.revision) {
            revisionOf.current = res.revision;
            // Installing a font only adds assets under assets/fonts/ + assets/catalog.json; preserve compatible undo history across this asset-only revision bump.
            const topUndo = undoStackRef.current.at(-1);
            if (topUndo && topUndo.expectedRevision === prevRev) {
              undoStackRef.current = [...undoStackRef.current.slice(0, -1), { ...topUndo, expectedRevision: res.revision }];
            }
          }
          reloadLatest.current(true);
        }
        return res;
      },
      importFile: onPickFile && host.importAsset ? async () => {
        const current = open.current;
        if (!current) return { status: "closed" };
        const picked = await onPickFile({
          title: "Import font file",
          kind: "Web font",
          extensions: ["woff2", "woff", "ttf", "otf"],
        });
        if (picked.status === "canceled") return { status: "canceled" };
        if (picked.status !== "ok" || !picked.path) return { status: "failed", error: "Could not open the font file picker." };
        const fileBase = picked.path.split(/[\\/]/u).pop()?.replace(/\.[^.]+$/u, "") ?? "Custom Font";
        const inferredFamily = fileBase
          .replace(/[-_]+(thin|extralight|light|regular|medium|semibold|bold|extrabold|black|italic|variable|\d{3})+$/giu, "")
          .replace(/[-_]+/gu, " ")
          .trim() || fileBase;
        const prevRev = revisionOf.current;
        const res = await host.importAsset!(current, { sourcePath: picked.path, family: inferredFamily, weight: "400", rights: "internal-only" });
        if (res.status !== "ok" || !res.path) return { status: res.status, error: res.error ?? "Could not import font file." };
        if (res.revision) revisionOf.current = res.revision;
        // Trigger artifact type sync when supported so compiled CSS picks up the new @font-face immediately.
        const synced = await runHostOperation("sync", null, revisionOf.current, true).catch(() => null);
        if (synced?.status === "ok" && synced.revision) revisionOf.current = synced.revision;
        if (revisionOf.current && revisionOf.current !== prevRev) {
          const topUndo = undoStackRef.current.at(-1);
          if (topUndo && topUndo.expectedRevision === prevRev) {
            undoStackRef.current = [...undoStackRef.current.slice(0, -1), { ...topUndo, expectedRevision: revisionOf.current }];
          }
        }
        reloadLatest.current(true);
        return { status: "ok", path: res.path, family: inferredFamily, stack: `'${inferredFamily}', sans-serif`, revision: revisionOf.current };
      } : undefined,
    },
  }), [host, editorPath]);
  useEffect(() => { editorCalls?.changed(); }, [editorCalls, page, selection, lastFocusedBoardId, view, stageViewMode, activeBoardPage, undoCounts]);
  const point = (on: boolean) => {
    setPointing(on);
    if (on) { setDraft(null); setActivePin(null); setPickSeq(s => s + 1); }
    bridgeOf.current?.pickMode(on);
  };
  const openComments = () => {
    setCommenting(true);
    setDraft(null);
    setActivePin(null);
    setReviewProblem(null);
    setReviewNote(null);
    setPointing(true);
    setPickSeq(s => s + 1);
    bridgeOf.current?.pickMode(true);
  };
  const computeInlineTarget = (
    seen: Readonly<{ x: number; y: number; width: number; height: number }> | null | undefined,
    iframe: HTMLIFrameElement | null,
    headerRect?: DOMRect | null,
  ) => {
    const wrap = stageWrapRef.current;
    const wrapBox = wrap?.getBoundingClientRect();
    let inlineBox: InlineAnchorBox | null = null;
    if (wrapBox) {
      if (seen && iframe) {
        const frameBox = iframe.getBoundingClientRect();
        const scaleX = iframe.clientWidth > 0 ? frameBox.width / iframe.clientWidth : 1;
        const scaleY = iframe.clientHeight > 0 ? frameBox.height / iframe.clientHeight : 1;
        inlineBox = {
          x: Math.round(frameBox.left + iframe.clientLeft + seen.x * scaleX - wrapBox.left),
          y: Math.round(frameBox.top + iframe.clientTop + seen.y * scaleY - wrapBox.top),
          width: Math.max(20, Math.round(seen.width * scaleX)),
          height: Math.max(20, Math.round(seen.height * scaleY)),
        };
      } else if (headerRect) {
        inlineBox = {
          x: Math.round(headerRect.left - wrapBox.left),
          y: Math.round(headerRect.top - wrapBox.top),
          width: Math.max(20, Math.round(headerRect.width)),
          height: Math.max(20, Math.round(headerRect.height)),
        };
      } else if (iframe) {
        const frameBox = iframe.getBoundingClientRect();
        inlineBox = {
          x: Math.round(frameBox.left - wrapBox.left + 16),
          y: Math.round(frameBox.top - wrapBox.top + 16),
          width: Math.max(20, Math.round(frameBox.width)),
          height: 32,
        };
      }
    }
    const shownClip = shownPartOf(
      { width: window.innerWidth, height: window.innerHeight },
      wrap && wrapBox ? { left: wrapBox.left + wrap.clientLeft, top: wrapBox.top + wrap.clientTop, width: wrap.clientWidth, height: wrap.clientHeight } : null,
    );
    let region: { x: number; y: number; width: number; height: number } | null = null;
    if (iframe && shows.current) {
      const frameBox = iframe.getBoundingClientRect();
      if (seen) {
        region = pictureRegionOf(seen, {
          left: frameBox.left + iframe.clientLeft,
          top: frameBox.top + iframe.clientTop,
          width: frameBox.width,
          height: frameBox.height,
          innerWidth: iframe.clientWidth,
          innerHeight: iframe.clientHeight,
        }, shownClip);
      } else if (frameBox.width >= 32 && frameBox.height >= 32) {
        const left = Math.max(frameBox.left, shownClip.left);
        const top = Math.max(frameBox.top, shownClip.top);
        const right = Math.min(frameBox.right, shownClip.right);
        const bottom = Math.min(frameBox.bottom, shownClip.bottom);
        if (right - left >= 16 && bottom - top >= 16) {
          region = { x: Math.floor(left), y: Math.floor(top), width: Math.ceil(right - left), height: Math.ceil(bottom - top) };
        }
      }
    }
    return { inlineBox, region };
  };
  handleCommentPickRef.current = (pick, iframe, artboard, headerRect) => {
    if (!pick) {
      setPointing(false);
      setDraft(null);
      bridgeOf.current?.pickMode(false);
      return;
    }
    setActivePin(null);
    const currentView = open.current ?? viewShown.current;
    const typeAnchor = buildSlideCommentTypeAnchor(currentView?.typeId, artboard?.id ?? lastFocusedBoardId, pick.selector);
    const anchor = { page: pick.page, selector: pick.selector, text: pick.text, rect: pick.rect, ...(typeAnchor ? { typeAnchor } : {}) };
    const { inlineBox, region } = computeInlineTarget(pick.seen, iframe, headerRect);
    setDraft({ anchor, box: inlineBox });
    if (region && host && currentView) {
      void host.capture(currentView, { ...region, viewportWidth: window.innerWidth, viewportHeight: window.innerHeight }).then(picture => {
        if (picture) setDraft(current => current?.anchor === anchor ? { ...current, picture } : current);
      });
    }
  };
  handleThreadPinClickRef.current = (hit, iframe, _artboard, headerRect) => {
    setDraft(null);
    const { inlineBox } = computeInlineTarget(hit.seen, iframe, headerRect);
    if (!inlineBox) return;
    setActivePin({ hit, box: inlineBox });
    const matched = threads ? matchingThreadsForPin(threads, hit) : [];
    if (matched[0]) setActiveThreadId(matched[0].id);
  };
  // Track stage wrapper size so inline comment popovers clamp cleanly inside the viewport on resize.
  useEffect(() => {
    const el = stageWrapRef.current;
    if (!el) return;
    const measure = () => {
      const nextW = el.clientWidth;
      const nextH = el.clientHeight;
      setStageWrapSize(prev => (prev.width === nextW && prev.height === nextH ? prev : { width: nextW, height: nextH }));
    };
    measure();
    const observer = new ResizeObserver(measure);
    observer.observe(el);
    return () => observer.disconnect();
  }, [view?.token, board !== null]);
  // Dismiss transient inline overlays when switching stage view mode or board page.
  useEffect(() => { setActivePin(null); }, [stageViewMode, activeBoardPage, view?.token]);
  // Escape leaves pointing mode (or cancels open inline popover) from the window too.
  useEffect(() => {
    if (!pointing && !activePin && !draft) return;
    const key = (event: KeyboardEvent) => {
      if (event.defaultPrevented || event.key !== "Escape") return;
      if (draft) {
        event.preventDefault();
        const wasInline = Boolean(draft.anchor && draft.box);
        setDraft(null);
        if (commenting && wasInline) point(true);
        else unmark();
      } else if (activePin) {
        event.preventDefault();
        setActivePin(null);
      } else if (pointing) {
        event.preventDefault();
        setPointing(false);
        bridgeOf.current?.pickMode(false);
      }
    };
    window.addEventListener("keydown", key);
    return () => window.removeEventListener("keydown", key);
  }, [pointing, activePin, draft, commenting]);
  // A tab that shows no more is pointed at no more: what its page says then is no choice of the person.
  useEffect(() => { if (!visible && pointing) { setPointing(false); bridgeOf.current?.pickMode(false); } }, [visible, pointing]);
  // A change of the review; resolves to whether it was kept.
  const reviewed = async (ask: (current: ArtifactViewOpened) => Promise<ArtifactThreadsResult>, done?: () => void): Promise<boolean> => {
    const current = open.current;
    if (!host || !current || reviewBusy) return false;
    setReviewBusy(true); setReviewProblem(null); setReviewNote(null);
    const result = await ask(current);
    setReviewBusy(false);
    if (result.threads) { setThreads(result.threads); done?.(); return true; }
    setReviewProblem(commentProblem(result.error));
    return false;
  };
  // What is sent is what the panel shows: the open threads as they were read.
  const sendReview = (sessionId: string) => {
    const current = open.current;
    if (!host || !current || reviewBusy || !threads) return;
    setReviewBusy(true); setReviewProblem(null); setReviewNote(null);
    void host.sendReview(current, sessionId, threads).then(async result => {
      // Comments that changed since are shown before they can be sent.
      if (result.error === "changed") { const again = await host.comments(current); if (again.threads) setThreads(again.threads); }
      setReviewBusy(false);
      if (result.error) setReviewProblem(sendProblem(result.error)); else setReviewNote(result.sent);
    });
  };
  // The page marks nothing once the person is done with what they pointed at.
  const unmark = () => { setPointing(false); bridgeOf.current?.pickMode(false); };
  const closeComments = () => { setCommenting(false); setDraft(null); setActivePin(null); setActiveThreadId(null); setReviewProblem(null); setReviewNote(null); unmark(); };

  // The decision of the person: the system asks them to confirm, and the view is opened again with what they decided.
  const [deciding, setDeciding] = useState(false);
  const [trustNote, setTrustNote] = useState<MessageKey | null>(null);
  const decide = (action: "trust" | "revoke") => {
    const current = open.current;
    if (!host || !current || deciding) return;
    setDeciding(true); setTrustNote(null);
    // Trusted, taken back, or changed meanwhile: the view is read again, and says what it is now. The one that shows
    // by then is read again too: a page that followed its files while the person confirmed was opened before they did.
    const decided = (again: boolean, note: MessageKey | null) => {
      setDeciding(false);
      if (again && open.current) reloadLatest.current();
      setTrustNote(note);
    };
    if (action === "trust") void host.trust(current).then(answer => decided(answer === "trusted" || answer === "changed", trustProblem(answer)));
    // (Taking a trust back closes the views of the copy, also when it could not be taken back: the view is opened
    // again either way.)
    else void host.revoke(current).then(done => decided(true, done ? null : "The trust could not be taken back."));
  };

  const [browseNote, setBrowseNote] = useState<MessageKey | null>(null);
  const [refreshToken, setRefreshToken] = useState<string | null>(null);
  const refreshingBanner = !!view && view.token === refreshToken;
  const refreshAfterMenu = useRef<string | null>(null);
  const [bannerState, setBannerState] = useState<Readonly<{ token: string; hasBanner: boolean; hasCustomBanner: boolean }> | null>(null);
  const [bannerNotice, setBannerNotice] = useState<Readonly<{ kind: "status" | "alert"; message: MessageKey }> | null>(null);
  const viewHasBanner = Boolean(view && (view.hasBanner || (bannerState?.token === view.token && bannerState.hasBanner)));
  const viewHasCustomBanner = Boolean(view && (view.hasCustomBanner || (bannerState?.token === view.token && bannerState.hasCustomBanner)));
  const [loadedFrame, setLoadedFrame] = useState<HTMLIFrameElement | null>(null);
  useEffect(() => { setBannerNotice(null); }, [view?.token]);
  useEffect(() => {
    if (bannerNotice?.kind !== "status") return;
    const timer = setTimeout(() => setBannerNotice(null), 4000);
    return () => clearTimeout(timer);
  }, [bannerNotice]);
  // The export of the artifact: its formats are read when the person asks to export.
  const [exporting, setExporting] = useState(false);
  const [leaving, setLeaving] = useState<ArtifactLeaving | null>(null);
  const leavingAsked = useRef(0);
  // The strip is for the view it was opened on: an export that waits ends with that view.
  const exportToken = view?.token;
  useEffect(() => { setExporting(false); }, [exportToken]);
  // Reads where the artifact can go: when the person asks to export, and again when what they chose was no longer
  // what the list showed.
  const readLeaving = () => {
    const current = open.current;
    if (!host || !current) return;
    setLeaving(null);
    // (The answer of the latest request only: one that comes late does not change what the person chooses in.)
    const asked = ++leavingAsked.current;
    void host.leaving(current).then(read => { if (leavingAsked.current === asked && open.current?.folder === current.folder) setLeaving(read); });
  };
  const startExport = () => {
    if (!host || !open.current) return;
    setExporting(true); readLeaving();
  };
  // The same page in the web browser of the computer, where it has no window around it and keeps nothing.
  const browse = () => {
    const current = open.current;
    if (!host || !current) return;
    setBrowseNote(null);
    void host.browse(current).then(result => {
      if (open.current !== current) return;
      if (result.url) openLink.current?.(result.url);
      else setBrowseNote(result.error === "from_outside" ? "This copy came from outside your projects: it is shown here, and not given to a web browser." : "The artifact could not be shown in the browser.");
    });
  };

  // The size the page is shown at: the width of the tab, or the one of a kind of screen, drawn smaller or larger.
  const [viewport, setViewport] = useState<ArtifactViewport["id"]>("fit");
  const [zoom, setZoom] = useState(1);
  const box = artifactFrameBox(artifactViewports.find(candidate => candidate.id === viewport)?.width ?? null, zoom);
  const shell = useContext(ArtifactShellContext);
  const shellRef = useRef(shell);
  shellRef.current = shell;
  const [renaming, setRenaming] = useState(false);
  const [deleting, setDeleting] = useState(false);
  const [openingChat, setOpeningChat] = useState(false);

  const name = view?.title || title || t("Artifact");
  const trust = view ? trustLook(view.trust) : null;
  // A plain file of a project is shown, and that is all: it has no review, and nothing to export.
  const plain = !!view?.document;
  const selectedBoardIds = useMemo(
    () => selection.filter(s => s.startsWith("board:")).map(s => s.slice("board:".length)),
    [selection],
  );
  const selectedBoardId = selectedBoardIds[0] ?? null;
  useEffect(() => {
    if (selectedBoardId) setLastFocusedBoardId(selectedBoardId);
  }, [selectedBoardId]);
  const activePageId = board ? (activeBoardPage || board.pages[0]!.id) : "";
  const focusedBoard = useMemo(
    () => (board ? resolveFocusedArtboard(board, activePageId, selectedBoardId, editingBoardId, lastFocusedBoardId) : null),
    [board, activePageId, selectedBoardId, editingBoardId, lastFocusedBoardId],
  );
  const bannerBlocked = busy || !!kept || errors.length > 0 || !!presentShow || presentBusy || renaming || deleting || tweaking || commenting || !!exporting || editingBoardId !== null;
  const bannerCovered = () => document.visibilityState !== "visible" || !!document.querySelector(".bp6-overlay-open, .bp6-popover .bp6-menu");
  const computeLiveBannerRegion = () => {
    if (bannerBlocked || !visible) return null;
    const viewportSize = { width: window.innerWidth, height: window.innerHeight };
    const isBoard = !!board;
    if (!isBoard) {
      if (!good.current) return null;
      const shown = frame.current, rect = shown?.getBoundingClientRect();
      const stage = shown?.closest(".artifact-stage"), clipRect = stage?.getBoundingClientRect();
      if (!shown || !rect) return null;
      return clipBannerCaptureRect(
        {
          left: rect.left + shown.clientLeft,
          top: rect.top + shown.clientTop,
          right: rect.left + shown.clientLeft + shown.clientWidth,
          bottom: rect.top + shown.clientTop + shown.clientHeight,
        },
        clipRect && stage ? {
          left: clipRect.left + stage.clientLeft,
          top: clipRect.top + stage.clientTop,
          right: clipRect.left + stage.clientLeft + stage.clientWidth,
          bottom: clipRect.top + stage.clientTop + stage.clientHeight,
        } : null,
        viewportSize,
      );
    }
    const primaryBoard = board?.artboards[0] ?? null;
    const container = stageWrapRef.current;
    if (!primaryBoard || !container || stageViewMode !== "focused" || focusedBoard?.id !== primaryBoard.id) return null;
    const focusedEl = container.querySelector<HTMLIFrameElement>("iframe.stage-focused-frame");
    const rect = focusedEl?.getBoundingClientRect();
    // Returning from grid view can mount a different frame for the same board and token.
    if (!focusedEl || focusedEl !== loadedFrame || !rect) return null;
    if (board.kind === "slides") {
      const slideBox = computeFocusedSlideBannerRect(rect, primaryBoard.width, primaryBoard.height);
      if (!slideBox) return null;
      return clipBannerCaptureRect(
        { left: slideBox.x, top: slideBox.y, right: slideBox.x + slideBox.width, bottom: slideBox.y + slideBox.height },
        { left: rect.left, top: rect.top, right: rect.right, bottom: rect.bottom },
        viewportSize,
        false,
      );
    }
    const stageEl = focusedEl.closest(".stage-focused-view");
    const clipRect = stageEl?.getBoundingClientRect() ?? null;
    return clipBannerCaptureRect(
      { left: rect.left, top: rect.top, right: rect.right, bottom: rect.bottom },
      clipRect ? { left: clipRect.left, top: clipRect.top, right: clipRect.right, bottom: clipRect.bottom } : null,
      viewportSize,
    );
  };

  // Use the current surface after any async work, not the board or page that opened the menu.
  const liveRegion = useRef(computeLiveBannerRegion);
  liveRegion.current = computeLiveBannerRegion;
  const captureInFlight = useRef<string | null>(null);
  useEffect(() => {
    if (!host?.captureBanner || !view || !visible || plain || view.fromOutside || viewHasBanner || viewHasCustomBanner || bannerBlocked || refreshingBanner) return;
    if (board ? stageViewMode !== "focused" || !loadedFrame || focusedBoard?.id !== board.artboards[0]?.id : !ran) return;

    const delay = board ? 1500 : 1200;
    let cancelled = false;
    let retries = 1;
    let timer: ReturnType<typeof setTimeout>;
    const schedule = () => {
      clearTimeout(timer);
      if (!cancelled && document.visibilityState === "visible") timer = setTimeout(capture, delay);
    };
    const capture = async () => {
      if (cancelled || open.current !== view || !shows.current || presentShowRef.current || reloading.current) return;
      if (captureInFlight.current === view.token || bannerCovered()) {
        schedule();
        return;
      }
      const region = liveRegion.current();
      if (!region) return;
      captureInFlight.current = view.token;
      try {
        const status = await host.captureBanner!(view, { ...region, viewportWidth: window.innerWidth, viewportHeight: window.innerHeight });
        if (status === "ok" || status === "exists") shellRef.current?.invalidatePreview?.(view.folder);
        if (open.current !== view) return;
        if (status === "ok" || status === "exists" || status === "custom") {
          setBannerState({ token: view.token, hasBanner: status !== "custom", hasCustomBanner: status === "custom" });
        } else if ((status === "unavailable" || status === "failed") && retries-- > 0) {
          schedule();
        }
      } finally {
        if (captureInFlight.current === view.token) captureInFlight.current = null;
      }
    };
    schedule();
    document.addEventListener("visibilitychange", schedule);
    return () => {
      cancelled = true;
      clearTimeout(timer);
      document.removeEventListener("visibilitychange", schedule);
    };
  }, [host, view, viewHasBanner, viewHasCustomBanner, visible, plain, bannerBlocked, ran, board, stageViewMode, focusedBoard?.id, loadedFrame, refreshingBanner]);

  const forceRefreshBanner = async () => {
    const current = open.current;
    if (!host || !current || current !== view || plain || current.fromOutside || viewHasCustomBanner || refreshingBanner || busyRef.current || !shows.current) return;
    const asked = request.current;
    const stillCurrent = () => request.current === asked && open.current === current && shows.current;
    setRefreshToken(current.token);
    setBannerNotice(null);
    try {
      let status = host.refreshBanner ? (await host.refreshBanner(current.folder)).status : "chromium_unavailable";
      if (status === "chromium_unavailable" && host.captureBanner) {
        if (!stillCurrent()) return;
        if (bannerCovered()) {
          setBannerNotice({ kind: "alert", message: "The preview banner could not be refreshed." });
          return;
        }
        const region = liveRegion.current();
        if (!region) {
          setBannerNotice({ kind: "alert", message: "Switch to the first slide or page view to refresh the preview banner." });
          return;
        }
        status = await host.captureBanner(current, { ...region, viewportWidth: window.innerWidth, viewportHeight: window.innerHeight }, { force: true });
      }
      if (status === "ok") shellRef.current?.invalidatePreview?.(current.folder);
      if (!stillCurrent()) return;
      if (status === "ok") {
        setBannerState({ token: current.token, hasBanner: true, hasCustomBanner: false });
        setBannerNotice({ kind: "status", message: "Preview banner refreshed." });
      } else if (status === "custom") {
        setBannerState({ token: current.token, hasBanner: false, hasCustomBanner: true });
        setBannerNotice({ kind: "alert", message: "This artifact uses a custom banner." });
      } else {
        setBannerNotice({ kind: "alert", message: "The preview banner could not be refreshed." });
      }
    } finally {
      setRefreshToken(token => token === current.token ? null : token);
    }
  };
  deckKeysRef.current = stageAdapter?.supportsPresent && board && view && !view.fromOutside && host?.presentStart ? {
    present: () => { if (!presentShowRef.current) void startPresent(); },
    step: delta => {
      if (stageViewMode !== "focused" || board.railMode !== "filmstrip" || !focusedBoard) return false;
      const next = board.artboards[board.artboards.findIndex(b => b.id === focusedBoard.id) + delta];
      if (next) setSelection([`board:${next.id}`]);
      return true;
    },
  } : null;
  const stagePresence = useMemo(
    () => buildStagePresence(board, stageViewMode, focusedBoard?.id ?? selectedBoardId, selection),
    [board, stageViewMode, focusedBoard?.id, selectedBoardId, selection],
  );
  presenceRef.current = stagePresence;
  shownLatest.current = { ...shownLatest.current, presence: stagePresence };
  const nextPresenceKey = stagePresence ? `${stagePresence.activeSlideId ?? ""}|${stagePresence.viewMode ?? ""}|${stagePresence.selectedSlideCount ?? 0}|${stagePresence.selectedNodeCount ?? 0}` : "";
  useEffect(() => {
    setPresenceKey(prev => prev === nextPresenceKey ? prev : nextPresenceKey);
  }, [nextPresenceKey]);
  useEffect(() => {
    if (stageViewMode === "focused" && focusedBoard && focusedBoard.id !== lastFocusedBoardId) {
      setLastFocusedBoardId(focusedBoard.id);
    }
  }, [stageViewMode, focusedBoard, lastFocusedBoardId]);

  const pageTitleOf = useMemo(() => {
    if (!board) return undefined;
    const map = new Map(board.artboards.map(b => [b.file, b.title] as const));
    return (file: string) => map.get(file) ?? null;
  }, [board]);
  const activeCommentArtboard = board ? (focusedBoard ?? board.artboards.find(b => b.id === selectedBoardId) ?? null) : null;
  const activePinThreads = useMemo(
    () => (activePin && threads ? matchingThreadsForPin(threads, activePin.hit) : []),
    [activePin, threads],
  );
  useEffect(() => {
    if (activePin && threads && activePinThreads.length === 0) setActivePin(null);
  }, [activePin, threads, activePinThreads.length]);
  useEffect(() => {
    const el = stageWrapRef.current;
    if (!el || !stageAdapter?.supportsSlideInsertBar || stageViewMode !== "focused" || !focusedBoard || !view || view.fromOutside || !host?.importAsset || !editorCalls) return;
    const slideId = focusedBoard.id;
    const onHostDrop = (event: Event) => {
      const files = (event as CustomEvent<SlideHostDropDetail>).detail?.files ?? [];
      if (files.length === 0) return;
      void (async () => {
        for (const file of files) {
          const res = await host.importAsset!(view, { fileName: file.name, contentBase64: file.base64 });
          if (res.status !== "ok" || !res.path) { setEditingError(res.error || `Could not import ${file.name}.`); continue; }
          if (res.revision) revisionOf.current = res.revision;
          const kind = /\.(?:mp4|webm)$/iu.test(file.name) ? "video" : "image";
          const opRes = await editorCalls.rpc.invoke("artifact.operate", { operation: "insert-block", input: { slideId, kind, src: res.path }, expectedRevision: revisionOf.current }).catch(() => null) as { output?: { nodeId?: string } } | null;
          if (opRes?.output?.nodeId) setSelection([`board:${slideId}`, opRes.output.nodeId]);
        }
      })();
    };
    el.addEventListener(slideHostDropEvent, onHostDrop);
    return () => el.removeEventListener(slideHostDropEvent, onHostDrop);
  }, [stageAdapter, stageViewMode, focusedBoard, view, host, editorCalls]);
  // Live view state & actions registry for `alta artifact view show/do/close` and Code Mode.
  const liveSnapshotRef = useRef({
    view, visible, editing, commenting, tweaking, exporting, viewport, zoom,
    stageViewMode, activePageId, focusedBoard, selection, board, presentShow,
    onClose, startPresent, stopPresent, openComments, closeComments, startExport,
    reload: () => reloadLatest.current(true),
  });
  liveSnapshotRef.current = {
    view, visible, editing, commenting, tweaking, exporting, viewport, zoom,
    stageViewMode, activePageId, focusedBoard, selection, board, presentShow,
    onClose, startPresent, stopPresent, openComments, closeComments, startExport,
    reload: () => reloadLatest.current(true),
  };

  const buildLiveViewState = useCallback((): Record<string, unknown> => {
    const s = liveSnapshotRef.current;
    const activePanel = s.exporting ? "export"
      : s.commenting ? "comments"
      : s.tweaking ? "tweaks"
      : s.editing ? "editor"
      : "none";
    const present = presenterControllerRef.current?.getState() ?? (s.presentShow ? {
      showId: s.presentShow.showId,
      slideCount: s.presentShow.slideCount,
    } : null);
    return {
      folder: s.view?.folder ?? folder,
      typeId: s.view?.typeId ?? null,
      revision: revisionOf.current || null,
      active: s.visible,
      panel: activePanel,
      editorShown: s.editing && !s.commenting && !s.tweaking,
      commenting: s.commenting,
      tweaking: s.tweaking,
      exporting: s.exporting,
      viewport: s.viewport,
      zoom: s.zoom,
      stage: s.board ? {
        mode: s.stageViewMode,
        page: s.activePageId || null,
        activeSlideId: s.focusedBoard?.id ?? null,
        activeSlideIndex: s.focusedBoard ? s.board.artboards.findIndex(b => b.id === s.focusedBoard!.id) : -1,
        slideCount: s.board.artboards.length,
      } : null,
      selection: s.selection,
      presenting: Boolean(s.presentShow),
      present,
    };
  }, [folder]);

  useEffect(() => {
    if (!view || view.document) return;
    const waitForPresenter = async (timeoutMs = 2000): Promise<PresenterControllerHandle | null> => {
      const deadline = Date.now() + timeoutMs;
      while (Date.now() < deadline) {
        if (presenterControllerRef.current) return presenterControllerRef.current;
        await new Promise(resolve => setTimeout(resolve, 40));
      }
      return presenterControllerRef.current;
    };
    const resolveSlideTarget = (raw: unknown): { id: string; index: number } | null => {
      const s = liveSnapshotRef.current;
      const slidesList = s.presentShow?.slides ?? s.board?.artboards.map(b => ({ id: b.id })) ?? [];
      if (slidesList.length === 0) return null;
      if (typeof raw === "number" && Number.isInteger(raw)) {
        const idx = raw - 1;
        return idx >= 0 && idx < slidesList.length ? { id: slidesList[idx]!.id, index: idx } : null;
      }
      if (typeof raw === "string") {
        const key = raw.trim();
        if (/^[0-9]+$/u.test(key)) {
          const idx = Number.parseInt(key, 10) - 1;
          return idx >= 0 && idx < slidesList.length ? { id: slidesList[idx]!.id, index: idx } : null;
        }
        const curIdx = s.focusedBoard && s.board ? Math.max(0, s.board.artboards.findIndex(b => b.id === s.focusedBoard!.id)) : 0;
        if (key === "first") return { id: slidesList[0]!.id, index: 0 };
        if (key === "last") return { id: slidesList[slidesList.length - 1]!.id, index: slidesList.length - 1 };
        if (key === "next") {
          const nextIdx = Math.min(slidesList.length - 1, curIdx + 1);
          return { id: slidesList[nextIdx]!.id, index: nextIdx };
        }
        if (key === "previous" || key === "prev") {
          const prevIdx = Math.max(0, curIdx - 1);
          return { id: slidesList[prevIdx]!.id, index: prevIdx };
        }
        const foundIdx = slidesList.findIndex(item => item.id === key);
        if (foundIdx >= 0) return { id: slidesList[foundIdx]!.id, index: foundIdx };
      }
      return null;
    };

    return registerLiveArtifactTab({
      token: view.token,
      folder: view.folder,
      readState: buildLiveViewState,
      close: () => { liveSnapshotRef.current.onClose?.(); },
      invoke: async (action, rawInput) => {
        const s = liveSnapshotRef.current;
        const input = (rawInput && typeof rawInput === "object" ? rawInput : {}) as Record<string, unknown>;
        const ok = (output?: unknown) => ({
          status: "ok" as const,
          outputJson: safeJson(output ?? null),
          stateJson: safeJson(buildLiveViewState()),
        });

        // 1. Built-in host actions (`view.*`) — available on every artifact tab.
        if (action === "view.state") {
          return ok(buildLiveViewState());
        }
        if (action === "view.reload") {
          s.reload();
          return ok({ reloaded: true });
        }
        if (action === "view.panel") {
          const panel = input.panel;
          if (panel === "none") {
            setEditing(false); setTweaking(false); setExporting(false); if (s.commenting) s.closeComments();
            return ok({ panel: "none" });
          }
          if (panel === "editor") {
            setExporting(false); setTweaking(false); if (s.commenting) s.closeComments(); setEditing(true);
            return ok({ panel: "editor" });
          }
          if (panel === "comments") {
            setExporting(false); setTweaking(false); if (!s.commenting) s.openComments();
            return ok({ panel: "comments" });
          }
          if (panel === "tweaks") {
            setExporting(false); if (s.commenting) s.closeComments(); setTweaking(true);
            return ok({ panel: "tweaks" });
          }
          if (panel === "export") {
            s.startExport();
            return ok({ panel: "export", format: typeof input.format === "string" ? input.format : null });
          }
          throw new ArtifactViewActionError("view.invalidInput", "panel must be 'editor', 'comments', 'tweaks', 'export', or 'none'.");
        }
        if (action === "view.select") {
          const ids = Array.isArray(input.ids) ? input.ids.filter((v): v is string => typeof v === "string") : null;
          if (!ids) throw new ArtifactViewActionError("view.invalidInput", "ids must be an array of strings.");
          bridgeOf.current?.select(ids);
          editorShown.current = { ...editorShown.current, selection: [...ids] };
          setSelection([...ids]);
          return ok({ ids });
        }
        if (action === "view.stage") {
          if (input.mode !== undefined) {
            if (input.mode !== "focused" && input.mode !== "board" && input.mode !== "grid") {
              throw new ArtifactViewActionError("view.invalidInput", "mode must be 'focused', 'board', or 'grid'.");
            }
            setStageViewMode(input.mode);
          }
          if (typeof input.page === "string" && input.page) {
            setActiveBoardPage(input.page);
          }
          return ok({ mode: input.mode ?? s.stageViewMode, page: typeof input.page === "string" ? input.page : s.activePageId });
        }
        if (action === "view.viewport") {
          if (input.size !== undefined) {
            const normalizedSize = input.size === "mobile" ? "phone" : input.size;
            if (normalizedSize !== "fit" && normalizedSize !== "desktop" && normalizedSize !== "tablet" && normalizedSize !== "phone") {
              throw new ArtifactViewActionError("view.invalidInput", "size must be 'fit', 'desktop', 'tablet', or 'phone'.");
            }
            setViewport(normalizedSize);
          }
          if (typeof input.zoom === "number" && Number.isFinite(input.zoom)) {
            setZoom(Math.max(0.25, Math.min(4, input.zoom)));
          }
          return ok({ size: input.size ?? s.viewport, zoom: typeof input.zoom === "number" ? input.zoom : s.zoom });
        }
        if (action === "view.undo") {
          const undone = await undoRef.current();
          return ok(undone ? { status: undone.status, revision: undone.revision ?? null } : { status: "empty", revision: null });
        }
        if (action === "view.redo") {
          const redone = await redoRef.current();
          return ok(redone ? { status: redone.status, revision: redone.revision ?? null } : { status: "empty", revision: null });
        }

        // Copies from outside only allow built-in `view.*` actions.
        if (s.view?.fromOutside) {
          throw new ArtifactViewActionError("view.unavailable", "Type actions are disabled for copies from outside a project.");
        }

        // 2. Slides & Present built-in stage actions (scoped strictly to the built-in `slides` type).
        if (s.view?.typeId === "slides") {
          if (action === "slides.goto") {
            const target = resolveSlideTarget(input.slide);
            if (!target) throw new ArtifactViewActionError("view.invalidInput", "Could not resolve target slide.");
            setSelection([`board:${target.id}`]);
            setLastFocusedBoardId(target.id);
            return ok({ slideId: target.id, index: target.index });
          }
          if (action === "slides.notes") {
            if (typeof input.open !== "boolean") throw new ArtifactViewActionError("view.invalidInput", "open must be a boolean.");
            setNotesOpenRequest(prev => ({ open: input.open as boolean, seq: (prev?.seq ?? 0) + 1 }));
            return ok({ open: input.open });
          }
          if (action === "present.displays") {
            const displays = host?.presentDisplays ? await host.presentDisplays() : [];
            return ok({ displays });
          }
          if (action === "present.start") {
            if (!s.presentShow) {
              await s.startPresent();
            }
            const ctrl = await waitForPresenter(2500);
            if (!ctrl) throw new ArtifactViewActionError("view.unavailable", "Presentation could not start.");
            if (input.from !== undefined) {
              const target = resolveSlideTarget(input.from);
              if (target) await ctrl.sendCommand({ cmd: "jump", slideId: target.id, index: target.index, step: 0 });
            }
            if (input.speaker === true) {
              const opened = await ctrl.openSpeaker(typeof input.display === "string" ? input.display : null);
              if (!opened.ok) throw new ArtifactViewActionError("view.unavailable", opened.error || "Could not open speaker audience window.");
            }
            return ok(ctrl.getState());
          }
          if (action === "present.stop") {
            if (!s.presentShow) return ok({ stopped: false, presenting: false });
            s.stopPresent();
            return ok({ stopped: true, presenting: false });
          }
          if (action === "present.restart") {
            s.stopPresent();
            await s.startPresent();
            const ctrl = await waitForPresenter(2500);
            return ok(ctrl?.getState() ?? { restarted: true });
          }
          if (action.startsWith("present.")) {
            const ctrl = presenterControllerRef.current;
            if (!ctrl) {
              throw new ArtifactViewActionError("view.unavailable", "No presentation is currently running. Start one first with `present.start`.");
            }
            if (action === "present.state") return ok(ctrl.getState());
            if (action === "present.next") {
              await ctrl.sendCommand({ cmd: "next" });
              return ok(ctrl.getState());
            }
            if (action === "present.previous") {
              await ctrl.sendCommand({ cmd: "prev" });
              return ok(ctrl.getState());
            }
            if (action === "present.goto") {
              const target = resolveSlideTarget(input.slide);
              if (!target) throw new ArtifactViewActionError("view.invalidInput", "Could not resolve target slide.");
              const step = typeof input.step === "number" && Number.isInteger(input.step) && input.step >= 0 ? input.step : 0;
              await ctrl.sendCommand({ cmd: "jump", slideId: target.id, index: target.index, step });
              return ok(ctrl.getState());
            }
            if (action === "present.blackout") {
              const current = ctrl.getState();
              const on = typeof input.on === "boolean" ? input.on : !current.blackout;
              await ctrl.sendCommand({ cmd: "blackout", on });
              return ok(ctrl.getState());
            }
            if (action === "present.pause") {
              const current = ctrl.getState();
              const paused = typeof input.paused === "boolean" ? input.paused : !current.paused;
              await ctrl.sendCommand({ cmd: "pauseMotion", paused });
              return ok(ctrl.getState());
            }
            if (action === "present.speaker") {
              const opened = await ctrl.openSpeaker(typeof input.display === "string" ? input.display : null);
              if (!opened.ok) throw new ArtifactViewActionError("view.unavailable", opened.error || "Could not open speaker audience window.");
              return ok(ctrl.getState());
            }
            if (action === "present.timer") {
              if (input.action !== "pause" && input.action !== "resume" && input.action !== "reset") {
                throw new ArtifactViewActionError("view.invalidInput", "action must be 'pause', 'resume', or 'reset'.");
              }
              const timerState = ctrl.setTimer(input.action);
              return ok({ ...ctrl.getState(), ...timerState });
            }
          }
        }

        // 3. Editor-script registered actions (via `useArtifactAction` in built-in or third-party plugin editors).
        if (!actionRegistry.has(action) && s.view?.editor) {
          setExporting(false); setTweaking(false); if (s.commenting) s.closeComments(); setEditing(true);
          const ready = await actionRegistry.waitFor(action, 2000);
          if (!ready) {
            throw new ArtifactViewActionError("view.unavailable", `Editor script did not mount a handler for '${action}' within 2 seconds.`);
          }
        }
        try {
          const out = await actionRegistry.invoke(action, input);
          return ok(out);
        } catch (err) {
          if (err instanceof ArtifactViewActionError) throw err;
          throw new ArtifactViewActionError("view.invalidInput", err instanceof Error ? err.message : String(err));
        }
      },
    });
  }, [view, host, actionRegistry, buildLiveViewState]);

  // Report live tab state to DesktopArtifactTabs so `alta artifact open --wait` and `alta artifact view list/show` stay in sync.
  useEffect(() => {
    if (!host?.viewState || !view || view.document) return;
    const timer = window.setTimeout(() => {
      host.viewState!(view, {
        active: visible,
        presenting: Boolean(presentShow),
        stateJson: safeJson(buildLiveViewState()),
        registeredActions: actionRegistry.list(),
      });
    }, 120);
    return () => window.clearTimeout(timer);
  }, [host, view, visible, editing, commenting, tweaking, exporting, viewport, zoom, stageViewMode, activePageId, focusedBoard?.id, selection, presentShow, registeredActionTick, actionRegistry, buildLiveViewState]);

  const submitDraftComment = (body: string) => {
    const currentDraft = draft;
    const keepPointing = commenting && Boolean(currentDraft?.anchor && currentDraft?.box);
    void reviewed(
      current => host!.comment(current, currentDraft?.anchor ?? null, body, currentDraft?.picture ?? null),
      () => {
        setDraft(null);
        if (keepPointing) point(true);
        else unmark();
      },
    );
  };
  const cancelDraftComment = () => {
    const keepPointing = commenting && Boolean(draft?.anchor && draft?.box);
    setDraft(null);
    if (keepPointing) point(true);
    else unmark();
  };
  const selectThreadInPanel = (thread: ArtifactThread) => {
    setActiveThreadId(thread.id);
    if (!board || !thread.page) return;
    const match = board.artboards.find(b => b.file === thread.page);
    if (!match) return;
    setActiveBoardPage(match.page);
    setLastFocusedBoardId(match.id);
    setSelection([`board:${match.id}`]);
  };

  const shownPath = view ? targetOfView(view) : folder;
  const openChatBeside = () => {
    if (!shell || openingChat || plain) return;
    setOpeningChat(true);
    void shell.openArtifactMode({
      folder: view?.folder ?? folder,
      title: name,
      projectId: view?.projectId ?? null,
      typeId: view?.typeId ?? null,
    }).finally(() => setOpeningChat(false));
  };
  return <div className="artifact-tab" data-trust={view?.trust} data-plain={plain || undefined} onPointerDown={onActivate} onKeyDown={onArtifactTabKeyDown}>
    <header className="artifact-bar">
      <span className="artifact-emblem">{busy ? <ActivitySpinner size={16} /> : <AppIcon name="artifact" size={18} />}</span>
      <div className="artifact-title">
        <h2 title={name} onDoubleClick={() => { if (!plain && shell && !view?.fromOutside) setRenaming(true); }}>{name}</h2>
        <p title={shownPath}>{shownPath}</p>
      </div>
      {errors.length > 0 && <Tag minimal intent="danger" icon={<AppIcon name="error" size={14} />} className="artifact-errors"
        title={errors.slice(-5).map(error => `${error.source ? `${error.source}${error.line ? `:${error.line}` : ""}: ` : ""}${error.message}`).join("\n")}>
        {t(errors.length === 1 ? "{count} problem in the page" : "{count} problems in the page", { count: errors.length })}</Tag>}
      {trust && <Tag minimal intent={trust.warning ? "warning" : "none"} icon={<AppIcon name={trust.warning ? "warning" : "shield"} size={14} />} title={t(trust.detail)}>{t(trust.label)}</Tag>}
      {view?.trust === "trusted" && <Button variant="minimal" size="small" disabled={deciding} onClick={() => decide("revoke")}>{t("Stop trusting")}</Button>}
      {!plain && shell && !view?.fromOutside && <Button variant="minimal" size="small" className="artifact-edit-ai-btn" loading={openingChat} disabled={!view}
        icon={<AppIcon name="newSession" size={15} />} aria-label={t("Edit with AI")} title={t("Open AI session side by side in Artifact Mode")}
        onClick={openChatBeside}><span className="artifact-edit-ai-label">{t("Edit with AI")}</span></Button>}
      {!plain && shell?.openArtifactFiles && !view?.fromOutside && <Button variant="minimal" size="small" disabled={!view}
        icon={<AppIcon name="code" size={15} />} aria-label={t("Open files in editor")} title={t("Open files in editor")}
        onClick={() => {
          if (board?.kind === "slides" && focusedBoard) void openSlideInFullEditor(focusedBoard);
          else shell.openArtifactFiles?.(view?.folder ?? folder, name, view?.projectId ?? null, page);
        }} />}
      {!plain && <Button variant="minimal" size="small" active={commenting} disabled={!view} icon={<AppIcon name="chat" size={16} />} title={t("Comment this artifact")}
        onClick={() => commenting ? closeComments() : openComments()}>{threads && openThreads(threads) > 0 ? openThreads(threads) : undefined}</Button>}
      {view?.editor && <Button variant="minimal" size="small" active={editing && !commenting && !tweaking} icon={<AppIcon name="edit" size={16} />} aria-label={t("Editor")} title={t("Editor")}
        onClick={() => { const shown = editing && !commenting && !tweaking; setEditing(!shown); if (!shown) { setTweaking(false); if (commenting) closeComments(); } }} />}
      {view && tweaks.length > 0 && <Button variant="minimal" size="small" active={tweaking} icon={<AppIcon name="filter" size={16} />} aria-label={t("Tweaks")} title={t("Tweaks")}
        onClick={() => { setTweaking(shown => !shown); if (!tweaking && commenting) closeComments(); }} />}
      {board && view ? (
        <SegmentedControl
          className="stage-header-mode"
          size="small"
          value={stageViewMode}
          onValueChange={v => setStageViewMode(v as StageViewMode)}
          options={stageAdapter?.supportsSlideSorter ? [
            { value: "focused", label: "Focus" },
            { value: "grid", label: "Sorter" },
            { value: "board", label: "Board" },
          ] : [
            { value: "board", label: "Board" },
            { value: "focused", label: "Focus" },
            { value: "grid", label: "Grid" },
          ]}
        />
      ) : (
        <>
          <HTMLSelect minimal className="artifact-viewport" aria-label={t("Size of the page")} title={t("Size of the page")} value={viewport} disabled={!view}
            onChange={event => setViewport(event.currentTarget.value as ArtifactViewport["id"])}>
            {artifactViewports.map(candidate => <option key={candidate.id} value={candidate.id}>{t(candidate.label)}</option>)}
          </HTMLSelect>
          <span className="artifact-zoom">
            <Button variant="minimal" size="small" disabled={!view || zoom <= artifactZooms[0]!} icon={<AppIcon name="zoomOut" size={16} />} aria-label={t("Zoom out")} title={t("Zoom out")}
              onClick={() => setZoom(current => nextArtifactZoom(current, -1))} />
            <Button variant="minimal" size="small" disabled={!view || zoom === 1} title={t("Zoom of the page: {percent}%. Click for 100%.", { percent: Math.round(zoom * 100) })} onClick={() => setZoom(1)}>
              {Math.round(zoom * 100)}%</Button>
            <Button variant="minimal" size="small" disabled={!view || zoom >= artifactZooms.at(-1)!} icon={<AppIcon name="zoomIn" size={16} />} aria-label={t("Zoom in")} title={t("Zoom in")}
              onClick={() => setZoom(current => nextArtifactZoom(current, 1))} />
          </span>
        </>
      )}
      {!plain && stageAdapter?.supportsPresent && view && !view.fromOutside && host?.presentStart && (
        <Button variant="minimal" size="small" intent="primary" loading={presentBusy} disabled={busy}
          icon={<AppIcon name="play" size={14} />} aria-label="Present" title="Present the deck from its first slide (F5)"
          onClick={() => { void startPresent(); }}>Present</Button>
      )}
      {!plain && <Button variant="minimal" size="small" active={exporting} disabled={!view} icon={<AppIcon name="download" size={16} />} aria-label={t("Export the artifact")}
        title={t("Export the artifact")} onClick={() => exporting ? setExporting(false) : startExport()} />}
      {!plain && <Button variant="minimal" size="small" disabled={!view || busy || !onOpenLink} icon={<AppIcon name="openExternal" size={16} />} aria-label={t("Open in the browser")}
        title={t("Open in the browser")} onClick={browse} />}
      <Button variant="minimal" size="small" disabled={(!view && !problem) || busy} icon={<AppIcon name="refresh" size={16} />} aria-label={t("Reload the artifact")} title={t("Reload the artifact")}
        onClick={() => reload()} />
      {!plain && (shell || (!view?.fromOutside && !viewHasCustomBanner && (host?.refreshBanner || host?.captureBanner))) && <PopoverNext placement="bottom-end" arrow={false}
        onClosed={() => {
          const token = refreshAfterMenu.current;
          refreshAfterMenu.current = null;
          if (token && token === open.current?.token) void forceRefreshBanner();
        }} content={<Menu>
        {!view?.fromOutside && shell && <MenuItem icon={<AppIcon name="edit" size={14} />} text={t("Rename…")} onClick={() => setRenaming(true)} />}
        {!view?.fromOutside && !viewHasCustomBanner && (host?.refreshBanner || host?.captureBanner) && (
          <MenuItem
            icon={refreshingBanner ? <ActivitySpinner size={14} /> : <AppIcon name="fileImage" size={14} />}
            text={refreshingBanner ? t("Refreshing preview banner…") : t("Refresh preview banner")}
            disabled={refreshingBanner || !view || busy}
            onClick={() => { refreshAfterMenu.current = view?.token ?? null; }}
          />
        )}
        {shell?.openArtifactFiles && <MenuItem icon={<AppIcon name="code" size={14} />} text={t("Open files in editor")}
          onClick={() => {
            if (board?.kind === "slides" && focusedBoard) void openSlideInFullEditor(focusedBoard);
            else shell.openArtifactFiles?.(view?.folder ?? folder, name, view?.projectId ?? null, page);
          }} />}
        {shell && <>
          <MenuDivider />
          <MenuItem icon={<AppIcon name="trash" size={14} />} intent="danger" text={t("Delete…")} onClick={() => setDeleting(true)} />
        </>}
      </Menu>}>
        <Button variant="minimal" size="small" disabled={!view} icon={<AppIcon name="ellipsis" size={16} />} aria-label={t("More actions")} title={t("More actions")} />
      </PopoverNext>}
    </header>
    {renaming && shell && <RenameArtifactDialog initialTitle={name} initialDescription={view?.description ?? ""}
      onSave={async (nextTitle, nextDescription) => {
        const result = await shell.renameArtifact(view?.folder ?? folder, nextTitle, nextDescription);
        if (result.ok) { titled.current?.(nextTitle); reload(); }
        return result;
      }} onClose={() => setRenaming(false)} />}
    {deleting && shell && <DeleteArtifactDialog title={name} folder={view?.folder ?? folder} fromOutside={!!view?.fromOutside}
      onConfirm={deleteFiles => shell.deleteArtifact(view?.folder ?? folder, deleteFiles)} onClose={() => setDeleting(false)} />}
    {view?.asks && (view.trust === "untrusted" || view.trust === "refused") && <section className="artifact-trust" data-refused={view.trust === "refused" || undefined}>
      <AppIcon name={view.trust === "refused" ? "warning" : "shield"} size={18} />
      <div>
        {view.trust === "refused"
          ? <><p>{t("The code of this artifact would build more than its own folder: it does not run.")}</p><ul>{view.asks.problems.map(problem => <li key={problem}>{problem}</li>)}</ul></>
          : <><p>{t("This artifact came from outside your projects. Its page is shown; what follows waits for your decision:")}</p>
            <ul>{asksLines(view.asks).map(line => <li key={line.message}>{t(line.message, line.values)}</li>)}</ul></>}
        {deciding && <p className="artifact-trust-note">{t("Your computer asks you to confirm: nothing is trusted until you do.")}</p>}
      </div>
      {view.trust === "untrusted" && <Button intent="warning" variant="outlined" disabled={deciding || busy} onClick={() => decide("trust")}>{t("Trust this artifact…")}</Button>}
    </section>}
    {trustNote && <p className="artifact-strip" role="alert">{t(trustNote)}</p>}
    {view?.missingLibraries && view.missingLibraries.length > 0 && <p className="artifact-strip" role="status">
      <AppIcon name="warning" size={16} /> {t("This page names libraries that are not here: {libraries}. What it draws with them is missing.", { libraries: view.missingLibraries.join(", ") })}
    </p>}
    {browseNote && <p className="artifact-strip" role="status">{t(browseNote)}</p>}
    {bannerNotice && <p className="artifact-strip" role={bannerNotice.kind === "alert" ? "alert" : "status"}>{t(bannerNotice.message)}</p>}
    {presentNote && <p className="artifact-strip" role="alert">{presentNote}</p>}
    {inputNote && <p className="artifact-strip" role="status">{inputNote}</p>}
    {driftedInputs.length > 0 && view && host?.inputsUpdate && !view.fromOutside && <div className="artifact-strip artifact-link" role="status">
      <AppIcon name="refresh" size={15} />
      <span>{driftedInputs.length === 1
        ? `Upstream input "${driftedInputs[0]!.providerName}" (${driftedInputs[0]!.slot}) changed since this artifact was pinned.`
        : `${driftedInputs.length} bound upstream inputs have updates available.`}</span>
      {driftedInputs.map(binding => (
        <Button
          key={`${binding.slot}:${binding.key}`}
          size="small"
          intent="primary"
          loading={updatingInput === `${binding.slot}:${binding.key}`}
          onClick={() => {
            const keyId = `${binding.slot}:${binding.key}`;
            setUpdatingInput(keyId);
            setInputNote(null);
            void host.inputsUpdate!(view, binding.slot, binding.key === binding.slot ? null : binding.key, revisionOf.current || view.revision).then(res => {
              setUpdatingInput(null);
              if (res.status === "ok") {
                reloadLatest.current(false);
              } else if (res.status === "changed") {
                reloadLatest.current(false);
                setInputNote("The artifact changed on disk and has been reloaded. Click Update pin again to apply.");
              } else {
                setInputNote(res.error || `Could not update input (${res.status}).`);
              }
            });
          }}
        >Update {binding.slot} pin</Button>
      ))}
    </div>}
    {exporting && view && host && <ArtifactExport key={view.token} leaving={leaving} inProject={!!view.projectId && !view.fromOutside} onClose={() => setExporting(false)}
      onExport={(format, includeReview, options, expectedRevision, attemptId) => host.export(view, format, includeReview, options, expectedRevision, attemptId)}
      onPreviewExport={host.previewExport ? (format, includeReview, options) => host.previewExport!(view, format, includeReview, options) : undefined}
      onExportProgress={host.exportProgress ? () => host.exportProgress!(view) : undefined}
      onCancelExport={host.exportCancel ? attemptId => host.exportCancel!(view, attemptId) : undefined}
      onRevealExport={host.exportReveal ? filePath => host.exportReveal!(view, filePath) : undefined}
      onOpenExport={host.exportOpen ? filePath => host.exportOpen!(view, filePath) : undefined}
      onPush={(place, includeReview, attemptId) => host.push(view, place, includeReview, attemptId)}
      onDecide={(exportId, allow) => host.exportDecide(view, exportId, allow)} onRevisions={() => host.revisions(view)} onChanged={readLeaving} />}
    {kept && (broken || !view) && <div className="artifact-strip artifact-link" role="alert">
      <AppIcon name="warning" size={16} />
      <span>{t("The page has a problem since its files changed: the page before is shown.")}</span>
      <Button size="small" onClick={showNew}>{t("Show the new page")}</Button>
    </div>}
    {proposed && <div className="artifact-strip artifact-link">
      <AppIcon name="openExternal" size={16} />
      <span title={proposed}>{t("This page asks to open {url}", { url: proposed })}</span>
      <Button size="small" onClick={() => { const url = proposed; setProposed(null); openLink.current?.(url); }}>{t("Open the link")}</Button>
      <Button size="small" variant="minimal" onClick={() => setProposed(null)}>{t("Not now")}</Button>
    </div>}
    {message && <div className="artifact-strip artifact-link">
      <AppIcon name="chat" size={16} />
      <span title={message.text.slice(0, 2000)}>{t("This page proposes a message for the session: {text}", { text: messagePreview(message.text) })}</span>
      <Button size="small" onClick={() => {
        const proposal = message;
        setMessage(null);
        // Written at the caret of the prompt of the session it was proposed beside; that session is then shown, where
        // the person reads what they send, or not.
        const taken = proposal.sessionId === beside.current && askPluginComposer("text", proposal.sessionId, proposal.text).result;
        setBrowseNote(taken ? null : "The prompt of the session could not take the message.");
        if (taken) onShowSession?.(proposal.sessionId);
      }}>{t("Put it in the prompt")}</Button>
      <Button size="small" variant="minimal" onClick={() => setMessage(null)}>{t("Not now")}</Button>
    </div>}
    {epoch === null ? <p className="artifact-notice">{t("Artifacts are shown once CodeAlta has started.")}</p>
      : problem && !kept ? <p className="artifact-notice" role="alert">{t(openProblem(problem))}</p>
      : !view && !kept ? <p className="artifact-notice"><ActivitySpinner size={16} /> {t("Opening the artifact…")}</p>
      // One frame for each token: a reload is a new document in a new frame, and the page before is gone with its frame.
      : <div ref={bodyRef} className="artifact-body" inert={Boolean(presentShow)} data-resizing={resizingPane || undefined}>
          {board && view && (() => {
            const boundStage = stageAdapter?.bindActions({
              board,
              invokeOperation: (operation, input, expectedRevision) => editorCalls
                ? editorCalls.rpc.invoke("artifact.operate", { operation, input, expectedRevision: expectedRevision ?? revisionOf.current })
                : Promise.resolve(null),
              getRevision: () => revisionOf.current,
              setActivePage: setActiveBoardPage,
              setSelection: ids => setSelection([...ids]),
              startEditArtboard: artboard => { void startEditArtboard(artboard); },
              discardEditArtboard,
              editingBoardId,
              setPendingEditBoardId: id => { pendingEditBoardIdRef.current = id; },
              optimisticMoveArtboards: moves => {
                const moveMap = new Map(moves.map(m => [m.id, m] as const));
                setBoard(prev => prev ? {
                  ...prev,
                  artboards: prev.artboards.map(b => {
                    const moved = moveMap.get(b.id);
                    return moved ? { ...b, x: moved.x, y: moved.y } : b;
                  }),
                } : prev);
              },
            }, Boolean(editorCalls && !view.fromOutside)) ?? {};
            return <>
            <StageNavigatorRail
              board={board}
              activePage={activePageId}
              selectedBoardId={selectedBoardId ?? (stageViewMode === "focused" ? focusedBoard?.id ?? null : null)}
              selectedBoardIds={selectedBoardIds}
              editingBoardId={editingBoardId}
              collapsed={railCollapsed}
              width={railWidth}
              onToggleCollapse={() => { railUserToggledRef.current = true; setRailCollapsed(c => !c); }}
              onSelectPage={pageId => {
                setActiveBoardPage(pageId);
                if (stageViewMode === "focused") {
                  const currentOnPage = selectedBoardId && board.artboards.some(b => b.id === selectedBoardId && b.page === pageId);
                  if (!currentOnPage) {
                    const first = board.artboards.find(b => b.page === pageId);
                    if (first) setSelection([`board:${first.id}`]);
                  }
                }
              }}
              onSelectArtboard={(boardId, pageId, additive) => {
                if (additive && pageId === activePageId) {
                  const next = selectedBoardIds.includes(boardId)
                    ? selectedBoardIds.filter(id => id !== boardId)
                    : [...selectedBoardIds, boardId];
                  setSelection(next.map(id => `board:${id}`));
                  return;
                }
                setActiveBoardPage(pageId);
                setSelection([`board:${boardId}`]);
              }}
              onEditArtboard={boundStage.onEditArtboard}
              onAddPage={boundStage.onAddPage}
              onRenamePage={boundStage.onRenamePage}
              canDeletePage={boundStage.canDeletePage}
              onDeletePage={boundStage.onDeletePage}
              onAddArtboard={boundStage.onAddArtboard}
              onRenameArtboard={boundStage.onRenameArtboard}
              onDeleteArtboard={boundStage.onDeleteArtboard}
              onReorderPages={boundStage.onReorderPages}
              onOrganizeArtboard={boundStage.onOrganizeArtboard}
              previewPrefix={board.railMode === "filmstrip" ? view.prefix : undefined}
              onAddSlide={boundStage.onAddSlide}
              onDuplicateSlide={boundStage.onDuplicateSlide}
              onToggleSkipSlide={boundStage.onToggleSkipSlide}
              onToggleExtractSlide={boundStage.onToggleExtractSlide}
              onDeleteSlide={boundStage.onDeleteSlide}
              onReorderSlide={boundStage.onReorderSlide}
            />
            {!railCollapsed && (
              <div className="artifact-inspector-resizer" role="separator" aria-orientation="vertical" aria-label={board.railMode === "filmstrip" ? "Resize slides rail" : "Resize pages rail"}
                data-dragging={resizingPane === "rail" || undefined}
                onPointerDown={startPaneResize("rail", railWidth, "right", 150, 360, setRailWidth)} title={board.railMode === "filmstrip" ? "Drag to resize slides rail" : "Drag to resize pages rail"} />
            )}
          </>;
          })()}
          <div className="artifact-stage-column">
          <div ref={stageWrapRef} className="artifact-stage-wrap"
            data-slide-drop-target={stageAdapter?.supportsSlideInsertBar && stageViewMode === "focused" && focusedBoard && view && !view.fromOutside && host?.importAsset && editorCalls ? "true" : undefined}
            onDragOver={event => {
              if (!stageAdapter?.supportsSlideInsertBar || stageViewMode !== "focused" || !focusedBoard || !view || view.fromOutside || !host?.importAsset || !editorCalls) return;
              if (event.dataTransfer?.types?.includes("Files")) { event.preventDefault(); event.dataTransfer.dropEffect = "copy"; }
            }}
            onDrop={event => {
              if (!stageAdapter?.supportsSlideInsertBar || stageViewMode !== "focused" || !focusedBoard || !view || view.fromOutside || !host?.importAsset || !editorCalls) return;
              const dropped = Array.from(event.dataTransfer?.files ?? []).filter(f => /\.(?:png|jpe?g|webp|gif|svg|mp4|webm)$/iu.test(f.name));
              if (dropped.length === 0) return;
              event.preventDefault();
              const slideId = focusedBoard.id;
              void (async () => {
                for (const file of dropped) {
                  const buf = await file.arrayBuffer();
                  const bytes = new Uint8Array(buf);
                  let bin = "";
                  for (let i = 0; i < bytes.length; i += 0x8000) bin += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
                  const res = await host.importAsset!(view, { fileName: file.name, contentBase64: btoa(bin) });
                  if (res.status !== "ok" || !res.path) { setEditingError(res.error || `Could not import ${file.name}.`); continue; }
                  if (res.revision) revisionOf.current = res.revision;
                  const kind = /\.(?:mp4|webm)$/iu.test(file.name) ? "video" : "image";
                  const opRes = await editorCalls.rpc.invoke("artifact.operate", { operation: "insert-block", input: { slideId, kind, src: res.path }, expectedRevision: revisionOf.current }).catch(() => null) as { output?: { nodeId?: string } } | null;
                  if (opRes?.output?.nodeId) setSelection([`board:${slideId}`, opRes.output.nodeId]);
                }
              })();
            }}>
            {board && view && stageAdapter?.supportsSlideSorter && stageViewMode === "grid" ? (() => {
              const boundSorter = stageAdapter.bindActions({
                board,
                invokeOperation: (operation, input, expectedRevision) => editorCalls
                  ? editorCalls.rpc.invoke("artifact.operate", { operation, input, expectedRevision: expectedRevision ?? revisionOf.current })
                  : Promise.resolve(null),
                getRevision: () => revisionOf.current,
                setActivePage: setActiveBoardPage,
                setSelection: ids => setSelection([...ids]),
                startEditArtboard: artboard => { void startEditArtboard(artboard); },
                discardEditArtboard,
                editingBoardId,
                setPendingEditBoardId: id => { pendingEditBoardIdRef.current = id; },
                optimisticMoveArtboards: () => undefined,
              }, Boolean(editorCalls && !view.fromOutside));
              return (
                <SlideSorter
                  slides={board.artboards}
                  previewPrefix={view.prefix}
                  selectedSlideIds={selectedBoardIds.length > 0 ? selectedBoardIds : focusedBoard ? [focusedBoard.id] : []}
                  onSelectSlides={ids => setSelection(ids.map(id => `board:${id}`))}
                  onOpenSlide={slideId => {
                    setSelection([`board:${slideId}`]);
                    setStageViewMode("focused");
                  }}
                  onReorderSlide={boundSorter.onReorderSlide}
                  onDuplicateSlides={boundSorter.onDuplicateSlides}
                  onToggleSkipSlide={boundSorter.onToggleSkipSlide}
                  onDeleteSlides={boundSorter.onDeleteSlides}
                  onAddSlide={boundSorter.onAddSlide}
                />
              );
            })() : board && view ? (() => {
              const boundCanvas = stageAdapter?.bindActions({
                board,
                invokeOperation: (operation, input, expectedRevision) => editorCalls
                  ? editorCalls.rpc.invoke("artifact.operate", { operation, input, expectedRevision: expectedRevision ?? revisionOf.current })
                  : Promise.resolve(null),
                getRevision: () => revisionOf.current,
                setActivePage: setActiveBoardPage,
                setSelection: ids => setSelection([...ids]),
                startEditArtboard: artboard => { void startEditArtboard(artboard); },
                discardEditArtboard,
                editingBoardId,
                setPendingEditBoardId: id => { pendingEditBoardIdRef.current = id; },
                optimisticMoveArtboards: moves => {
                  const moveMap = new Map(moves.map(m => [m.id, m] as const));
                  setBoard(prev => prev ? {
                    ...prev,
                    artboards: prev.artboards.map(b => {
                      const moved = moveMap.get(b.id);
                      return moved ? { ...b, x: moved.x, y: moved.y } : b;
                    }),
                  } : prev);
                },
                reloadBoard: async () => {
                  if (!view || !host?.board) return;
                  const fresh = await host.board(view).catch(() => null);
                  const parsed = parseBoardManifest(fresh);
                  if (parsed) setBoard(parsed);
                },
                reportError: message => { setEditingError(message); console.warn("[slides]", message); },
                pickAndImportAsset: onPickFile && host?.importAsset ? async kind => {
                  const isVideo = kind === "video";
                  const picked = await onPickFile({
                    title: isVideo ? "Select a video" : "Select an image",
                    kind: isVideo ? "Video" : "Image",
                    extensions: isVideo ? ["mp4", "webm"] : ["png", "jpg", "jpeg", "webp", "gif", "svg"],
                  });
                  if (picked.status === "canceled") return { status: "canceled" };
                  if (picked.status !== "ok" || !picked.path) {
                    setEditingError(isVideo ? "Could not open the video picker." : "Could not open the image picker.");
                    return { status: "failed" };
                  }
                  const res = await host.importAsset!(view, { sourcePath: picked.path });
                  if (res.status !== "ok" || !res.path) {
                    setEditingError(res.error || `Could not import ${kind} (${res.status}).`);
                    return { status: "failed" };
                  }
                  if (res.revision) revisionOf.current = res.revision;
                  return { status: "ok", path: res.path };
                } : undefined,
              }, Boolean(editorCalls && !view.fromOutside)) ?? {};
              return (
              <>
              <ArtboardCanvas
                board={board}
                viewPrefix={view.prefix}
                viewToken={view.token}
                viewUrl={view.url}
                title={name}
                sandbox={sandbox}
                theme={desktopTheme}
                activePage={activePageId}
                viewMode={stageViewMode}
                tool={pointing ? "comment" : stageTool}
                selection={selection}
                focusedBoardId={lastFocusedBoardId}
                onFocusedBoardHint={boardId => setLastFocusedBoardId(boardId)}
                onToolChange={next => setStageTool(next)}
                onViewModeChange={mode => setStageViewMode(mode)}
                onActivePageChange={pageId => setActiveBoardPage(pageId)}
                onSelect={ids => setSelection([...ids])}
                onArtboardResizeStart={() => { resizeBaseRevRef.current = revisionOf.current; }}
                onArtboardResize={boundCanvas.onArtboardResize ? (id, width, height) => {
                  const baseRev = resizeBaseRevRef.current || revisionOf.current;
                  resizeBaseRevRef.current = null;
                  boundCanvas.onArtboardResize?.(id, width, height, baseRev);
                } : undefined}
                onArtboardMoveStart={() => { moveBaseRevRef.current = revisionOf.current; }}
                onArtboardMove={boundCanvas.onArtboardMove ? moves => {
                  const baseRev = moveBaseRevRef.current || revisionOf.current;
                  moveBaseRevRef.current = null;
                  boundCanvas.onArtboardMove?.(moves, baseRev);
                } : undefined}
                onPreviewApplyBoardOrder={boundCanvas.onPreviewApplyBoardOrder}
                onConfirmApplyBoardOrder={boundCanvas.onConfirmApplyBoardOrder}
                onRegisterPreviewForwarder={fn => { boardPreviewRef.current = fn; }}
                commenting={commenting}
                pointing={pointing}
                pickSeq={pickSeq}
                threads={threads}
                onCommentPick={(pick, iframe, artboard, headerRect) => handleCommentPickRef.current(pick, iframe, artboard, headerRect)}
                onThreadPinClick={(hit, iframe, artboard, headerRect) => handleThreadPinClickRef.current(hit, iframe, artboard, headerRect)}
                editingBoardId={presentShow ? null : editingBoardId}
                editingMarkdown={editingMarkdown}
                editingLoaded={editingLoaded}
                editingDirty={editingDirty}
                editingSaving={editingSaving}
                editingLoading={editingLoading}
                editingError={editingError}
                editingSourceLabel={editingSlideMeta ? `${editingSlideMeta.sourceFile}:${editingSlideMeta.startLine}` : null}
                editingLinkScope={shell?.resolveLinkScope ? shell.resolveLinkScope(view.folder, view.projectId, editingSlideMeta?.sourceFile ?? focusedBoard?.docPath ?? null) : null}
                onOpenFullSource={board.kind === "slides" && shell?.openArtifactFiles && focusedBoard ? () => { void openSlideInFullEditor(focusedBoard); } : undefined}
                artboardEditorRef={artboardEditorRef}
                onStartEditBoard={stageAdapter?.supportsInlineDocEdit && !view.fromOutside ? b => { void startEditArtboard(b); } : undefined}
                onChangeEditMarkdown={next => { editingMarkdownRef.current = next; setEditingMarkdown(next); setEditingDirty(next !== editingSavedMarkdownRef.current); }}
                onSaveEditBoard={() => { void saveEditArtboard(); }}
                onDiscardEditBoard={discardEditArtboard}
                onExitEditBoard={() => { void exitEditArtboard(); }}
                onStepSlide={board.railMode === "filmstrip" ? delta => { deckKeysRef.current?.step(delta); } : undefined}
                onFocusedLoad={setLoadedFrame}
              />
              {stageAdapter?.supportsSlideInsertBar && stageViewMode === "focused" && focusedBoard && !view.fromOutside && boundCanvas.onInsertBlock && (
                <SlideInsertBar
                  slideId={focusedBoard.id}
                  busy={busy}
                  editingMarkdown={editingBoardId === focusedBoard.id}
                  onInsert={kind => boundCanvas.onInsertBlock?.(focusedBoard.id, kind)}
                  onToggleMarkdown={() => {
                    if (editingBoardId === focusedBoard.id) void exitEditArtboard();
                    else void startEditArtboard(focusedBoard);
                  }}
                  onOpenFullMarkdown={shell?.openArtifactFiles ? () => { void openSlideInFullEditor(focusedBoard); } : undefined}
                  onComment={() => { if (!commenting) openComments(); }}
                  onAskAi={shell ? openChatBeside : undefined}
                />
              )}
              </>
              );
            })() : (
              <div className="artifact-stage" data-viewport={viewport} data-pointing={pointing || undefined}>
                <div className="artifact-device" style={box.box}>
                  {/* The page before stays in its frame, in front, until the new one is good: its view is closed, and it loads nothing more. */}
                  {kept && kept.token !== view?.token && <iframe key={kept.token} className="artifact-frame" style={box.frame} src={kept.url} title={t("Page of the artifact {title}", { title: name })}
                    sandbox={sandbox} allow="" referrerPolicy="no-referrer" />}
                  {view && <iframe key={view.token} ref={frame} className="artifact-frame" data-pending={kept ? true : undefined} style={box.frame} src={view.url}
                    title={t("Page of the artifact {title}", { title: name })} sandbox={sandbox} allow="" referrerPolicy="no-referrer" />}
                </div>
              </div>
            )}
            {commenting && draft?.anchor && draft.box && (
              <ArtifactInlineComposer
                anchor={draft.anchor}
                anchorBox={draft.box}
                containerSize={stageWrapSize}
                picture={draft.picture}
                busy={reviewBusy}
                pageTitle={pageTitleOf}
                onSubmit={submitDraftComment}
                onCancel={cancelDraftComment}
              />
            )}
            {commenting && activePin && activePinThreads.length > 0 && !draft && (
              <ArtifactInlineThreadPopover
                threads={activePinThreads}
                anchorBox={activePin.box}
                containerSize={stageWrapSize}
                busy={reviewBusy}
                pageTitle={pageTitleOf}
                onReply={(threadId, body) => reviewed(current => host!.reply(current, threadId, body))}
                onEdit={(threadId, commentId, body) => reviewed(current => host!.editComment(current, threadId, commentId, body))}
                onDelete={(threadId, commentId) => reviewed(current => host!.deleteComment(current, threadId, commentId ?? null))}
                onResolve={threadId => {
                  const remainingOpen = activePinThreads.filter(th => th.status === "open" && th.id !== threadId).length;
                  void reviewed(current => host!.resolve(current, threadId), () => {
                    if (remainingOpen === 0) setActivePin(null);
                  });
                }}
                onAddAnother={() => {
                  const first = activePinThreads[0];
                  setActivePin(null);
                  setDraft({
                    anchor: {
                      page: activePin.hit.page,
                      selector: activePin.hit.selector,
                      text: first?.text ?? "",
                      rect: activePin.hit.rect,
                    },
                    box: activePin.box,
                  });
                }}
                onClose={() => setActivePin(null)}
              />
            )}
          </div>
          {board && view && stageAdapter?.supportsSpeakerNotes && focusedBoard && (
            <NotesDrawer
              presenting={Boolean(presentShow)}
              openRequest={notesOpenRequest}
              slideId={focusedBoard.id}
              slideTitle={focusedBoard.title}
              slideNumber={(focusedBoard.slideIndex ?? board.artboards.findIndex(b => b.id === focusedBoard.id)) + 1}
              hasNotes={Boolean(focusedBoard.hasNotes)}
              revision={view.revision}
              readOnly={Boolean(view.fromOutside || !editorCalls)}
              onResizing={active => setResizingPane(active ? "notes" : null)}
              onLoadNotes={async targetSlideId => {
                if (!editorCalls) return null;
                const raw = await editorCalls.rpc.invoke("artifact.operate", {
                  operation: "inspect",
                  input: { slideId: targetSlideId },
                  expectedRevision: revisionOf.current,
                }).catch(() => null);
                return extractNotesFromInspect(raw);
              }}
              onSaveNotes={async (targetSlideId, markdown) => {
                if (!editorCalls || view.fromOutside) return false;
                try {
                  await editorCalls.rpc.invoke("artifact.operate", {
                    operation: "set-notes",
                    input: { slideId: targetSlideId, markdown },
                    expectedRevision: revisionOf.current,
                  });
                  return true;
                } catch {
                  return false;
                }
              }}
            />
          )}
          </div>
          {view?.editor && editorCalls && editing && !commenting && !tweaking && <>
            <div className="artifact-inspector-resizer" role="separator" aria-orientation="vertical" aria-label="Resize inspector"
              data-dragging={resizingPane === "inspector" || undefined}
              onPointerDown={startPaneResize("inspector", inspectorWidth, "left", 260, 520, setInspectorWidth)} title="Drag to resize inspector" />
            <ArtifactEditor path={view.editor.path} pluginKey={view.editor.pluginKey} rpc={editorCalls.rpc} visible={visible}
              artifactId={view.id ?? null} typeId={view.typeId ?? null} label={t("Editor")} width={inspectorWidth} onClosed={editorCalls.forget} />
          </>}
          {view && tweaking && !commenting && tweaks.length > 0 && <>
            <div className="artifact-inspector-resizer" role="separator" aria-orientation="vertical" aria-label="Resize tweaks"
              data-dragging={resizingPane === "tweaks" || undefined}
              onPointerDown={startPaneResize("tweaks", tweaksWidth, "left", 260, 520, setTweaksWidth)} title="Drag to resize tweaks" />
            <ArtifactTweaks tweaks={tweaks} values={shownTweakValues} problem={tweaksNote} busy={tweaksBusy} width={tweaksWidth} onChange={setTweak}
              onReset={resetTweaks} onSave={saveTweaks} />
          </>}
          {commenting && view && <>
            <div className="artifact-inspector-resizer" role="separator" aria-orientation="vertical" aria-label="Resize comments"
              data-dragging={resizingPane === "comments" || undefined}
              onPointerDown={startPaneResize("comments", commentsWidth, "left", 260, 520, setCommentsWidth)} title="Drag to resize comments" />
            <ArtifactComments threads={threads} problem={reviewProblem} pointing={pointing} draft={draft} busy={reviewBusy} width={commentsWidth}
              pageTitle={pageTitleOf} activeThreadId={activeThreadId} activeArtboardTitle={activeCommentArtboard?.title ?? null}
              sessions={sessionsOf?.(view.projectId ?? null) ?? []} onPoint={point}
              onWhole={() => { unmark(); setActivePin(null); setDraft({ anchor: null }); }}
              onThisArtboard={activeCommentArtboard ? () => {
                setActivePin(null);
                setDraft({
                  anchor: { page: activeCommentArtboard.file, selector: "", text: activeCommentArtboard.title, rect: null },
                  box: { x: 24, y: 24, width: 120, height: 32 },
                });
              } : undefined}
              onCancelDraft={cancelDraftComment}
              onAdd={submitDraftComment}
              onPicture={thread => host!.picture(view, thread)}
              onReply={(thread, body) => reviewed(current => host!.reply(current, thread, body))}
              onEdit={(thread, comment, body) => reviewed(current => host!.editComment(current, thread, comment, body))}
              onDelete={(thread, comment) => reviewed(current => host!.deleteComment(current, thread, comment ?? null))}
              onResolve={thread => void reviewed(current => host!.resolve(current, thread))}
              onSend={sendReview} onSelectThread={selectThreadInPanel} note={reviewNote} />
          </>}
        </div>}
    {presentShow && (
      <PresenterView
        controllerRef={presenterControllerRef}
        title={name}
        show={presentShow}
        currentDraftRevision={view?.revision}
        onListDisplays={host?.presentDisplays}
        onOpenAudienceWindow={host?.presentOpenAudienceWindow}
        onAudienceCommand={host?.presentCommand}
        onRestartShow={() => {
          stopPresent();
          void startPresent();
        }}
        onExit={stopPresent}
      />
    )}
  </div>;
}
