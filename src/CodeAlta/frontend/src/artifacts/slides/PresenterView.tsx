import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type CSSProperties, type MutableRefObject } from "react";
import { Button, Callout, Menu, MenuDivider, MenuItem, PopoverNext, PortalProvider, Tag, Tooltip } from "@blueprintjs/core";
import { AppIcon, type IconName } from "../../AppIcon";
import { useShellLanguage } from "../../shellLanguage";
import { SlideThumb } from "../../stage/SlideThumb";
import type { ArtifactPresentAudienceState, ArtifactPresentDisplay, ArtifactPresentShow } from "../artifactHost";
import { SlideOverview, type SlideOverviewSlide } from "./SlideOverview";
import { SpeakerFilmstrip } from "./SpeakerFilmstrip";

/** Live imperative controller exposed to `ArtifactTab` so agents and Code Mode can drive the active show. */
export type PresenterControllerHandle = Readonly<{
  sendCommand(payload: Record<string, unknown>): Promise<ArtifactPresentAudienceState>;
  getState(): Readonly<{
    showId: string;
    slideId: string;
    index: number;
    slideCount: number;
    step: number;
    maxStep: number;
    blackout: boolean;
    paused: boolean;
    speaker: boolean;
    timerRunning: boolean;
    elapsedSec: number;
  }>;
  openSpeaker(displayId?: string | null): Promise<Readonly<{ ok: boolean; displayId?: string | null; error?: string }>>;
  setTimer(action: "pause" | "resume" | "reset"): Readonly<{ timerRunning: boolean; elapsedSec: number }>;
}>;

export type PresenterViewProps = Readonly<{
  title: string;
  show: ArtifactPresentShow;
  currentDraftRevision?: string | null;
  onListDisplays?: () => Promise<readonly ArtifactPresentDisplay[]>;
  onOpenAudienceWindow?: (showId: string, audienceUrl: string, title: string, displayId?: string | null) => Promise<Readonly<{ ok: boolean; displayId?: string | null; error?: string }>>;
  onAudienceCommand?: (showId: string, command: Record<string, unknown>) => Promise<ArtifactPresentAudienceState | null>;
  onRestartShow?: () => void;
  onExit: () => void;
  /** Optional ref populated with the live presenter controller while mounted. */
  controllerRef?: MutableRefObject<PresenterControllerHandle | null>;
}>;

/** Elapsed time as the speaker reads it: minutes and seconds, with hours once the talk passes one. */
export function formatElapsed(seconds: number): string {
  const total = Math.max(0, Math.floor(seconds));
  const h = Math.floor(total / 3600);
  const m = Math.floor((total % 3600) / 60);
  const s = total % 60;
  const mmss = `${String(m).padStart(2, "0")}:${String(s).padStart(2, "0")}`;
  return h > 0 ? `${h}:${mmss}` : mmss;
}

/** Where the show is, in a line: the slide among the slides, and the build step when the slide has steps. */
export function presentPosition(index: number, slideCount: number, step: number, maxStep: number): string {
  if (slideCount <= 0) return "No slides";
  const slide = `${Math.min(slideCount, index + 1)} / ${slideCount}`;
  return maxStep > 0 ? `${slide} · step ${step}/${maxStep}` : slide;
}

/** The counter of the controls: the slide among the slides, as `5/14`. */
export function presentCounter(index: number, slideCount: number): string {
  return slideCount <= 0 ? "0/0" : `${Math.min(slideCount, index + 1)}/${slideCount}`;
}

/** How long the controls stay after the pointer last moved, in milliseconds. */
export const presentHudIdleMilliseconds = 2600;

/** One control of the presentation: an icon, with what it does as its tooltip and accessible name. */
function HudButton({ icon, label, active, warning, disabled, onClick }: Readonly<{
  icon: IconName;
  label: string;
  active?: boolean;
  warning?: boolean;
  disabled?: boolean;
  onClick?: () => void;
}>) {
  return (
    <Tooltip content={label} placement="top" hoverOpenDelay={350}>
      <Button className="slides-present-hud-button" size="small" variant="minimal" intent={warning ? "warning" : "none"} active={active} disabled={disabled}
        icon={<AppIcon name={icon} size={15} />} aria-label={label} aria-pressed={active} onClick={onClick} />
    </Tooltip>
  );
}

/**
 * Audience-safe presentation view.
 *
 * Security boundary:
 * - Single-window mode is STRICTLY audience-only (sandbox="allow-scripts", no allow-same-origin, zero speaker notes).
 *   The board of all slides and the filmstrip get the number, the title and the audience picture of a slide, nothing else.
 * - Private Speaker Notes and the Speaker Console are ONLY shown in this Desktop window AFTER a separate,
 *   explicitly RPC-free OS Audience Window has been opened on a target display. Closing that audience window
 *   or disconnecting its external display revokes the frozen show token immediately.
 */
export function PresenterView(props: PresenterViewProps) {
  // A new show must never render with the previous show's speaker privileges, even for one frame.
  return <PresentShow key={props.show.showId} {...props} />;
}

function PresentShow({
  title,
  show,
  currentDraftRevision,
  onListDisplays,
  onOpenAudienceWindow,
  onAudienceCommand,
  onRestartShow,
  onExit,
  controllerRef,
}: PresenterViewProps) {
  const { t } = useShellLanguage();
  const frameRef = useRef<HTMLIFrameElement | null>(null);
  const slides = show.slides ?? [];
  const [audienceWindowOpen, setAudienceWindowOpen] = useState(false);
  const [audienceWindowError, setAudienceWindowError] = useState<string | null>(null);
  const [openingWindow, setOpeningWindow] = useState(false);
  const [displays, setDisplays] = useState<readonly ArtifactPresentDisplay[]>([]);
  const [selectedDisplayId, setSelectedDisplayId] = useState<string>("");
  const [elapsedSec, setElapsedSec] = useState(0);
  const [timerRunning, setTimerRunning] = useState(true);
  // The controls show when the show starts and while the pointer moves, then leave the slide alone.
  const [hudVisible, setHudVisible] = useState(true);
  const [displayMenuOpen, setDisplayMenuOpen] = useState(false);
  // The board of all slides, over the slide or the speaker console: it keeps the controls shown while it is open.
  const [overviewOpen, setOverviewOpen] = useState(false);
  const hudTimer = useRef(0);
  // Tooltips and the menu of the controls are drawn inside the overlay, which covers the layer they are drawn in otherwise.
  const [overlay, setOverlay] = useState<HTMLDivElement | null>(null);
  const wakeHud = useCallback(() => {
    setHudVisible(true);
    window.clearTimeout(hudTimer.current);
    hudTimer.current = window.setTimeout(() => setHudVisible(false), presentHudIdleMilliseconds);
  }, []);
  useEffect(() => () => window.clearTimeout(hudTimer.current), []);

  // Authoritative audience state acknowledged by either the single-window iframe or the separate RPC-free audience window.
  const [ackState, setAckState] = useState<ArtifactPresentAudienceState>({
    slideId: slides[0]?.id ?? "",
    index: 0,
    step: 0,
    maxStep: slides[0]?.stepCount ?? 0,
    slideCount: show.slideCount,
    blackout: false,
    paused: false,
  });

  const mounted = useRef(false);
  useLayoutEffect(() => {
    mounted.current = true;
    wakeHud();
    return () => { mounted.current = false; };
  }, [wakeHud]);

  const overviewOpener = useRef<HTMLElement | null>(null);
  const openOverview = useCallback(() => {
    if (!slides.length || (!audienceWindowOpen && ackState.blackout)) return;
    overviewOpener.current = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    setOverviewOpen(true);
  }, [slides.length, audienceWindowOpen, ackState.blackout]);
  const closeOverview = useCallback(() => {
    setOverviewOpen(false);
    wakeHud();
    const opener = overviewOpener.current;
    overviewOpener.current = null;
    const target = frameRef.current ?? (opener?.isConnected ? opener : null);
    target?.focus({ preventScroll: true });
  }, [wakeHud]);

  useEffect(() => {
    if (!onListDisplays) return;
    let active = true;
    void onListDisplays().then(list => {
      if (!active) return;
      setDisplays(list);
      const secondary = list.find(d => !d.isPrimary);
      setSelectedDisplayId(secondary?.id ?? list[0]?.id ?? "");
    }).catch(() => undefined);
    return () => { active = false; };
  }, [onListDisplays, show.showId]);

  useEffect(() => {
    if (!timerRunning) return;
    const id = window.setInterval(() => setElapsedSec(s => s + 1), 1000);
    return () => window.clearInterval(id);
  }, [timerRunning]);

  const applyAcknowledgedState = useCallback((next: Partial<ArtifactPresentAudienceState> | null | undefined) => {
    if (!mounted.current || !next) return;
    const prev = ackStateRef.current;
    const merged: ArtifactPresentAudienceState = {
      slideId: typeof next.slideId === "string" ? next.slideId : prev.slideId,
      index: typeof next.index === "number" && Number.isFinite(next.index) ? next.index : prev.index,
      step: typeof next.step === "number" && Number.isFinite(next.step) ? next.step : prev.step,
      maxStep: typeof next.maxStep === "number" && Number.isFinite(next.maxStep) ? next.maxStep : prev.maxStep,
      slideCount: typeof next.slideCount === "number" && Number.isFinite(next.slideCount) ? next.slideCount : prev.slideCount,
      blackout: typeof next.blackout === "boolean" ? next.blackout : prev.blackout,
      paused: typeof next.paused === "boolean" ? next.paused : prev.paused,
    };
    ackStateRef.current = merged;
    setAckState(merged);
    for (const resolve of ackWaitersRef.current.splice(0)) resolve(merged);
  }, []);

  // Poll the separate audience window lightly while in Dual-Window Speaker View so audience-side close/disconnect or
  // direct keyboard navigation stays synchronized with the Speaker Console.
  useEffect(() => {
    if (!audienceWindowOpen || !onAudienceCommand) return;
    const id = window.setInterval(() => {
      void onAudienceCommand(show.showId, { cmd: "state" }).then(state => {
        if (!mounted.current) return;
        if (!state) {
          setAudienceWindowOpen(false);
          onExit();
          return;
        }
        applyAcknowledgedState(state);
      });
    }, 1000);
    return () => window.clearInterval(id);
  }, [audienceWindowOpen, onAudienceCommand, show.showId, onExit, applyAcknowledgedState]);

  // Listen strictly to messages from our isolated single-window audience iframe.
  useLayoutEffect(() => {
    const onMessage = (event: MessageEvent) => {
      // The sandboxed player has an opaque origin; only this exact frame may drive the show.
      const frame = frameRef.current?.contentWindow;
      if (!frame || event.source !== frame || event.origin !== "null") return;
      const data = event.data as Record<string, unknown> | null;
      if (!data) return;
      if (data.type === "codealta.slides.present.exit") {
        if (overviewOpen) closeOverview();
        else onExit();
      } else if (data.type === "codealta.slides.present.activity") {
        // The pointer moves over the slide, which is another document: the player says so.
        wakeHud();
      } else if (data.type === "codealta.slides.present.overview") {
        // G pressed on the slide, which has the focus of the keys.
        if (!overviewOpen) openOverview();
        wakeHud();
      } else if (data.type === "codealta.slides.present.state") {
        if (!frameReadyRef.current) {
          frameReadyRef.current = true;
          // The board of all slides is this window's: the player gives it the key instead of opening its own.
          try {
            frameRef.current?.contentWindow?.postMessage({ type: "codealta.slides.present.command", cmd: "host", overview: true }, "*");
          } catch {
            // Best-effort one-way command to sandboxed audience iframe.
          }
          if (frameReadyWaitersRef.current.length > 0) {
            const readyWaiters = frameReadyWaitersRef.current.splice(0, frameReadyWaitersRef.current.length);
            for (const fn of readyWaiters) fn();
          }
        }
        applyAcknowledgedState(data as Partial<ArtifactPresentAudienceState>);
      }
    };
    window.addEventListener("message", onMessage);
    return () => {
      window.removeEventListener("message", onMessage);
    };
  }, [onExit, applyAcknowledgedState, wakeHud, overviewOpen, openOverview, closeOverview]);

  const sendCommand = useCallback(async (payload: Record<string, unknown>) => {
    if (audienceWindowOpen && onAudienceCommand) {
      const next = await onAudienceCommand(show.showId, payload);
      if (!mounted.current) return;
      if (!next) {
        setAudienceWindowOpen(false);
        onExit();
        return;
      }
      applyAcknowledgedState(next);
      return;
    }
    try {
      frameRef.current?.contentWindow?.postMessage({ type: "codealta.slides.present.command", ...payload }, "*");
    } catch {
      // Best-effort one-way command to sandboxed audience iframe.
    }
  }, [audienceWindowOpen, onAudienceCommand, show.showId, onExit, applyAcknowledgedState]);

  // Forward presentation keyboard shortcuts even when parent Desktop window holds focus (both single-window & Speaker Console).
  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      // The board of all slides has the keys while it is open.
      if (overviewOpen || displayMenuOpen || event.defaultPrevented || event.isComposing || event.keyCode === 229 ||
          event.ctrlKey || event.metaKey || event.altKey || (event.shiftKey && event.key.length > 1)) return;
      if (event.repeat && ["Escape", "g", "G", "b", "B", "p", "P", "."].includes(event.key)) return;
      const target = event.target instanceof HTMLElement ? event.target : null;
      if (event.key === " " && target?.closest("button, a")) return;
      if (target && (target.tagName === "INPUT" || target.tagName === "TEXTAREA" || target.tagName === "SELECT" || target.isContentEditable)) {
        if (event.key !== "Escape") return;
      }
      if (event.key === "Escape") {
        event.preventDefault();
        onExit();
      } else if (event.key === "ArrowRight" || event.key === "ArrowDown" || event.key === " " || event.key === "PageDown") {
        event.preventDefault();
        void sendCommand({ cmd: "next" });
      } else if (event.key === "ArrowLeft" || event.key === "ArrowUp" || event.key === "PageUp" || event.key === "Backspace") {
        event.preventDefault();
        void sendCommand({ cmd: "prev" });
      } else if (event.key === "Home") {
        event.preventDefault();
        void sendCommand({ cmd: "jump", index: 0, step: 0 });
      } else if (event.key === "End" && slides.length > 0) {
        event.preventDefault();
        void sendCommand({ cmd: "jump", index: slides.length - 1, step: 0 });
      } else if (event.key === "b" || event.key === "B" || event.key === ".") {
        event.preventDefault();
        void sendCommand({ cmd: "blackout", on: !ackState.blackout });
      } else if (event.key === "p" || event.key === "P") {
        event.preventDefault();
        void sendCommand({ cmd: "pauseMotion", paused: !ackState.paused });
      } else if (event.key === "g" || event.key === "G") {
        event.preventDefault();
        openOverview();
      }
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onExit, sendCommand, slides.length, ackState.blackout, ackState.paused, overviewOpen, displayMenuOpen, openOverview]);

  const ackWaitersRef = useRef<Array<(state: ArtifactPresentAudienceState) => void>>([]);
  const ackStateRef = useRef(ackState);
  const frameReadyRef = useRef(false);
  const frameReadyWaitersRef = useRef<Array<() => void>>([]);
  const audienceWindowOpenRef = useRef(audienceWindowOpen);
  audienceWindowOpenRef.current = audienceWindowOpen;
  const timerRunningRef = useRef(timerRunning);
  timerRunningRef.current = timerRunning;
  const elapsedSecRef = useRef(elapsedSec);
  elapsedSecRef.current = elapsedSec;
  const selectedDisplayIdRef = useRef(selectedDisplayId);
  selectedDisplayIdRef.current = selectedDisplayId;
  const slidesCountRef = useRef(slides.length);
  slidesCountRef.current = slides.length;

  const waitForFrameReady = useCallback((timeoutMs = 2000): Promise<void> => {
    if (frameReadyRef.current || audienceWindowOpenRef.current) return Promise.resolve();
    return new Promise<void>(resolve => {
      let done = false;
      const finish = () => {
        if (done) return;
        done = true;
        window.clearTimeout(timer);
        frameReadyWaitersRef.current = frameReadyWaitersRef.current.filter(fn => fn !== finish);
        resolve();
      };
      const timer = window.setTimeout(finish, timeoutMs);
      frameReadyWaitersRef.current.push(finish);
    });
  }, []);

  const openDualWindow = useCallback(async (displayId: string | null): Promise<Readonly<{ ok: boolean; displayId?: string | null; error?: string }>> => {
    if (!onOpenAudienceWindow) return { ok: false, error: "Dual-window speaker view is unavailable in this host." };
    if (openingWindow) return { ok: false, error: "Audience window is already opening." };
    setOpeningWindow(true);
    setAudienceWindowError(null);
    try {
      // A fresh player would otherwise show slide one, even when the presenter has already blanked the screen.
      const { index, step, blackout, paused } = ackStateRef.current;
      const url = `${show.audienceUrl}#index=${index}&step=${step}&blackout=${blackout}&paused=${paused}`;
      const res = await onOpenAudienceWindow(show.showId, url, title, displayId);
      if (!mounted.current) return { ok: false, error: "The show has ended." };
      if (res.ok) {
        audienceWindowOpenRef.current = true;
        setAudienceWindowOpen(true);
      } else {
        setAudienceWindowError(res.error || "The audience window could not be opened.");
      }
      return res;
    } catch {
      setAudienceWindowError("The audience window could not be opened.");
      return { ok: false, error: "The audience window could not be opened." };
    } finally {
      setOpeningWindow(false);
    }
  }, [onOpenAudienceWindow, openingWindow, show.showId, show.audienceUrl, title]);

  const openDualWindowRef = useRef(openDualWindow);
  openDualWindowRef.current = openDualWindow;

  const sendCommandWithAck = useCallback(async (payload: Record<string, unknown>): Promise<ArtifactPresentAudienceState> => {
    if (overviewOpen && (payload.cmd === "jump" || payload.cmd === "next" || payload.cmd === "prev")) closeOverview();
    if (audienceWindowOpenRef.current && onAudienceCommand) {
      const next = await onAudienceCommand(show.showId, payload);
      if (!mounted.current) return ackStateRef.current;
      if (!next) {
        audienceWindowOpenRef.current = false;
        setAudienceWindowOpen(false);
        onExit();
        return ackStateRef.current;
      }
      applyAcknowledgedState(next);
      return next;
    }
    if (!frameReadyRef.current) {
      await waitForFrameReady(2000);
    }
    const wait = new Promise<ArtifactPresentAudienceState>(resolve => {
      const timer = window.setTimeout(() => {
        ackWaitersRef.current = ackWaitersRef.current.filter(fn => fn !== finish);
        resolve(ackStateRef.current);
      }, 450);
      const finish = (s: ArtifactPresentAudienceState) => {
        window.clearTimeout(timer);
        resolve(s);
      };
      ackWaitersRef.current.push(finish);
    });
    try {
      frameRef.current?.contentWindow?.postMessage({ type: "codealta.slides.present.command", ...payload }, "*");
    } catch {
      return ackStateRef.current;
    }
    return await wait;
  }, [onAudienceCommand, show.showId, onExit, applyAcknowledgedState, waitForFrameReady, overviewOpen, closeOverview]);

  useEffect(() => {
    if (!controllerRef) return;
    controllerRef.current = {
      sendCommand: sendCommandWithAck,
      getState: () => ({
        showId: show.showId,
        slideId: ackStateRef.current.slideId,
        index: ackStateRef.current.index,
        slideCount: Math.max(slidesCountRef.current, ackStateRef.current.slideCount),
        step: ackStateRef.current.step,
        maxStep: ackStateRef.current.maxStep,
        blackout: ackStateRef.current.blackout,
        paused: ackStateRef.current.paused,
        speaker: audienceWindowOpenRef.current,
        timerRunning: timerRunningRef.current,
        elapsedSec: elapsedSecRef.current,
      }),
      openSpeaker: displayId => openDualWindowRef.current(displayId ?? (selectedDisplayIdRef.current || null)),
      setTimer: action => {
        if (action === "pause") {
          timerRunningRef.current = false;
          setTimerRunning(false);
          return { timerRunning: false, elapsedSec: elapsedSecRef.current };
        }
        if (action === "resume") {
          timerRunningRef.current = true;
          setTimerRunning(true);
          return { timerRunning: true, elapsedSec: elapsedSecRef.current };
        }
        elapsedSecRef.current = 0;
        setElapsedSec(0);
        return { timerRunning: timerRunningRef.current, elapsedSec: 0 };
      },
    };
    return () => {
      if (controllerRef) controllerRef.current = null;
    };
  }, [controllerRef, sendCommandWithAck, show.showId]);

  const foundIdx = slides.findIndex(s => s.id === ackState.slideId);
  const activeIdx = foundIdx >= 0 ? foundIdx : Math.max(0, Math.min(slides.length - 1, ackState.index));
  const activeSlide = slides[activeIdx] ?? null;
  const nextSlide = slides[activeIdx + 1] ?? null;
  const draftChanged = Boolean(currentDraftRevision && show.frozenRevision && currentDraftRevision !== show.frozenRevision);
  const position = presentPosition(activeIdx, Math.max(slides.length, ackState.slideCount), ackState.step, ackState.maxStep);
  // Only public metadata and the snapshot's script-free pictures go to the board and filmstrip.
  const audienceSlides = useMemo<readonly SlideOverviewSlide[]>(() => slides.map(({ id, title, previewUrl, width, height, mode }) => ({
    id, title, preview: previewUrl ? { src: previewUrl, width, height, mode } : null,
  })), [slides]);
  const activePreview = audienceSlides[activeIdx]?.preview;
  const nextPreview = audienceSlides[activeIdx + 1]?.preview;
  const notes = audienceWindowOpen ? activeSlide?.notesMarkdown?.trim() ?? "" : "";

  const slideCount = Math.max(slides.length, ackState.slideCount);
  const atStart = activeIdx === 0 && ackState.step === 0;
  const atEnd = activeIdx >= slideCount - 1 && ackState.step >= ackState.maxStep;
  const speaker = audienceWindowOpen;

  useLayoutEffect(() => {
    if (overviewOpen && !speaker && ackState.blackout) closeOverview();
  }, [overviewOpen, speaker, ackState.blackout, closeOverview]);
  const pickSlide = useCallback((index: number) => {
    const slide = slides[index];
    // The slide that already shows keeps its build step.
    if (slide && index !== activeIdx) void sendCommand({ cmd: "jump", slideId: slide.id, step: 0 });
    closeOverview();
  }, [slides, activeIdx, sendCommand, closeOverview]);

  // The controls: a counter and icons, at the bottom center, away from the buttons of the window.
  const hud = (
    <div
      className="slides-present-hud"
      role="toolbar"
      aria-label="Presentation controls"
      data-visible={speaker || hudVisible || displayMenuOpen || overviewOpen || undefined}
      onPointerMove={wakeHud}
      onFocus={wakeHud}
    >
      <HudButton icon="chevronLeft" label="Previous (←)" disabled={atStart} onClick={() => { void sendCommand({ cmd: "prev" }); }} />
      {/* The button is the target itself: a tooltip takes `aria-expanded` and `aria-haspopup` away from a child it wraps. */}
      <Tooltip content={t("All slides (G)")} placement="top" hoverOpenDelay={350} disabled={overviewOpen}
        renderTarget={({ isOpen: _open, ref, className, ...target }) => (
          <button {...target} ref={ref} type="button" className={`${className ?? ""} slides-present-counter`} aria-label={t("Slide {position} — all slides", { position })} aria-haspopup="dialog" aria-expanded={overviewOpen}
            data-active={overviewOpen || undefined} disabled={slides.length === 0 || (!speaker && ackState.blackout)} onClick={() => { if (overviewOpen) closeOverview(); else openOverview(); }}>
            <AppIcon name="grid" size={13} />
            <span>{presentCounter(activeIdx, slideCount)}</span>
            {ackState.maxStep > 0 && <span className="slides-present-step">· {ackState.step}/{ackState.maxStep}</span>}
          </button>
        )} />
      <HudButton icon="chevronRight" label={ackState.step < ackState.maxStep ? "Next step (→ or Space)" : "Next (→ or Space)"} disabled={atEnd} onClick={() => { void sendCommand({ cmd: "next" }); }} />
      <span className="slides-present-hud-sep" aria-hidden="true" />
      <HudButton icon={ackState.blackout ? "eye" : "hide"} active={ackState.blackout} label={ackState.blackout ? "End blackout (B)" : "Blackout (B)"}
        onClick={() => { void sendCommand({ cmd: "blackout", on: !ackState.blackout }); }} />
      <HudButton icon={ackState.paused ? "play" : "pause"} active={ackState.paused} label={ackState.paused ? "Resume motion (P)" : "Pause motion (P)"}
        onClick={() => { void sendCommand({ cmd: "pauseMotion", paused: !ackState.paused }); }} />
      {draftChanged && onRestartShow && (
        <HudButton icon="refresh" warning label="The deck changed since the show started — restart the show" onClick={onRestartShow} />
      )}
      {!speaker && onOpenAudienceWindow && (
        <PopoverNext
          isOpen={displayMenuOpen}
          onInteraction={next => { setDisplayMenuOpen(next); wakeHud(); }}
          placement="top"
          content={
            <Menu aria-label="Speaker view">
              <MenuDivider title="Speaker view — audience window on" />
              {displays.length === 0 && <MenuItem icon={<AppIcon name="window" size={14} />} text="A second window" disabled={openingWindow}
                onClick={() => { void openDualWindow(null); }} />}
              {displays.map(display => (
                <MenuItem
                  key={display.id}
                  roleStructure="listoption"
                  selected={display.id === selectedDisplayId}
                  disabled={openingWindow}
                  icon={<AppIcon name="computer" size={14} />}
                  text={display.name}
                  label={display.isPrimary ? "This display" : undefined}
                  onClick={() => { setSelectedDisplayId(display.id); void openDualWindow(display.id); }}
                />
              ))}
            </Menu>
          }
        >
          <Tooltip content="Speaker view — choose the display of the audience" placement="top" hoverOpenDelay={350} disabled={displayMenuOpen}>
            <Button className="slides-present-hud-button" size="small" variant="minimal" loading={openingWindow}
              icon={<AppIcon name="computer" size={15} />} aria-label="Speaker view" aria-haspopup="menu" />
          </Tooltip>
        </PopoverNext>
      )}
      <HudButton icon="close" label="Exit presentation (Esc)" onClick={onExit} />
    </div>
  );

  return (
    <div ref={setOverlay} className="slides-present-overlay bp6-dark" role="dialog" aria-modal="true" aria-label={`Presenting ${title}`} data-speaker={speaker || undefined}
      onPointerMove={wakeHud}>
      <PortalProvider portalContainer={overlay ?? undefined}>
        {/* Security boundary: single-window mode shows ONLY the sandboxed audience iframe (zero speaker notes).
            Speaker Notes & Console appear ONLY in this Desktop window once a separate RPC-free Audience Window is open. */}
        {!speaker ? (
          <>
            {audienceWindowError && (
              <Callout intent="warning" compact className="slides-present-error">
                {audienceWindowError} The show stays in this window, where notes are never shown.
              </Callout>
            )}
            <iframe
              key={show.showId}
              ref={frameRef}
              className="slides-present-frame"
              src={show.audienceUrl}
              title={`Presentation of ${title}`}
              sandbox="allow-scripts"
              allow=""
              referrerPolicy="no-referrer"
              onLoad={() => { if (!overviewOpen) frameRef.current?.focus(); }}
            />
          </>
        ) : (
          <div className="slides-speaker" aria-label="Speaker console"
            style={{ "--slides-speaker-ratio": activePreview ? activePreview.width / Math.max(1, activePreview.height) : 16 / 9 } as CSSProperties}>
            <section className="slides-speaker-now" aria-label="Current slide">
              <header className="slides-speaker-label">
                <span>Now · slide {activeIdx + 1}</span>
                <Tag minimal intent="primary" title="Share the audience window in a call: this window holds your notes">Notes are private to this window</Tag>
                {ackState.blackout && <Tag minimal intent="warning">Audience screen is blank</Tag>}
              </header>
              <h2 className="slides-speaker-title">{activeSlide?.title ?? "No slide"}</h2>
              {/* The slide takes the room of the column, as wide and as high as it leaves. */}
              <div className="slides-speaker-stage">
                {activePreview
                  ? <SlideThumb slide={{ title: activeSlide?.title ?? "", ...activePreview }} src={activePreview.src} className="slides-speaker-preview" />
                  : <div className="slides-speaker-preview slides-speaker-preview-empty">{activeSlide?.title ?? "No slide"}</div>}
              </div>
            </section>

            <section className="slides-speaker-side">
              <div className="slides-speaker-timer">
                <span className="slides-speaker-elapsed" data-paused={!timerRunning || undefined}>{formatElapsed(elapsedSec)}</span>
                <Tooltip content={timerRunning ? "Pause the timer" : "Resume the timer"} placement="top">
                  <Button className="slides-present-hud-button" size="small" variant="minimal" icon={<AppIcon name={timerRunning ? "pause" : "play"} size={14} />} aria-label={timerRunning ? "Pause the timer" : "Resume the timer"}
                    onClick={() => setTimerRunning(running => !running)} />
                </Tooltip>
                <Tooltip content="Reset the timer" placement="top">
                  <Button className="slides-present-hud-button" size="small" variant="minimal" icon={<AppIcon name="reset" size={14} />} aria-label="Reset the timer" onClick={() => setElapsedSec(0)} />
                </Tooltip>
              </div>

              <div className="slides-speaker-next" aria-label="Next slide">
                <header className="slides-speaker-label">{nextSlide ? `Next · slide ${activeIdx + 2}` : "Next"}</header>
                {nextSlide ? (
                  <>
                    {nextPreview
                      ? <SlideThumb slide={{ title: nextSlide.title, ...nextPreview }} src={nextPreview.src} className="slides-speaker-preview" />
                      : <div className="slides-speaker-preview slides-speaker-preview-empty">{nextSlide.title}</div>}
                    <span className="slides-speaker-next-title">{nextSlide.title}{nextSlide.stepCount > 0 ? ` · ${nextSlide.stepCount} ${nextSlide.stepCount === 1 ? "step" : "steps"}` : ""}</span>
                  </>
                ) : <span className="slides-speaker-next-title">End of the deck</span>}
              </div>

              <div className="slides-speaker-notes" role="region" aria-label="Speaker notes">
                <header className="slides-speaker-label">Notes</header>
                <div className="slides-speaker-notes-text" data-empty={!notes || undefined}>{notes || "No notes for this slide."}</div>
              </div>
            </section>

            <SpeakerFilmstrip slides={audienceSlides} activeIndex={activeIdx}
              onPick={pickSlide} onOpenOverview={openOverview} />
          </div>
        )}
        {overviewOpen && <SlideOverview slides={audienceSlides} activeIndex={activeIdx} onPick={pickSlide} onClose={closeOverview} />}
        {hud}
      </PortalProvider>
    </div>
  );
}
