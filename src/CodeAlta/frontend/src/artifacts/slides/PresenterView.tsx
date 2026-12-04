import { useCallback, useEffect, useRef, useState } from "react";
import { Button, Callout, HTMLSelect, Tag } from "@blueprintjs/core";
import { AppIcon } from "../../AppIcon";
import { SlideThumb } from "../../stage/SlideThumb";
import type { ArtifactPresentAudienceState, ArtifactPresentDisplay, ArtifactPresentShow } from "../artifactHost";

/** What the speaker console needs to draw a slide: the compiled document of the draft and its size. */
export type PresenterSlidePreview = Readonly<{ src: string; width: number; height: number; mode?: string | null }>;

export type PresenterViewProps = Readonly<{
  title: string;
  show: ArtifactPresentShow;
  currentDraftRevision?: string | null;
  /** The compiled slide of the deck as the tab shows it, for the pictures of the speaker console; null when there is none. */
  previewOf?: (slideId: string) => PresenterSlidePreview | null;
  onListDisplays?: () => Promise<readonly ArtifactPresentDisplay[]>;
  onOpenAudienceWindow?: (showId: string, audienceUrl: string, title: string, displayId?: string | null) => Promise<Readonly<{ ok: boolean; displayId?: string | null; error?: string }>>;
  onAudienceCommand?: (showId: string, command: Record<string, unknown>) => Promise<ArtifactPresentAudienceState | null>;
  onRestartShow?: () => void;
  onExit: () => void;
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

/**
 * Audience-safe presentation view.
 *
 * Security boundary:
 * - Single-window mode is STRICTLY audience-only (sandbox="allow-scripts", no allow-same-origin, zero speaker notes).
 * - Private Speaker Notes and the Speaker Console are ONLY shown in this Desktop window AFTER a separate,
 *   explicitly RPC-free OS Audience Window has been opened on a target display. Closing that audience window
 *   or disconnecting its external display revokes the frozen show token immediately.
 */
export function PresenterView({
  title,
  show,
  currentDraftRevision,
  previewOf,
  onListDisplays,
  onOpenAudienceWindow,
  onAudienceCommand,
  onRestartShow,
  onExit,
}: PresenterViewProps) {
  const frameRef = useRef<HTMLIFrameElement | null>(null);
  const slides = show.slides ?? [];
  const [audienceWindowOpen, setAudienceWindowOpen] = useState(false);
  const [audienceWindowError, setAudienceWindowError] = useState<string | null>(null);
  const [openingWindow, setOpeningWindow] = useState(false);
  const [displays, setDisplays] = useState<readonly ArtifactPresentDisplay[]>([]);
  const [selectedDisplayId, setSelectedDisplayId] = useState<string>("");
  const [elapsedSec, setElapsedSec] = useState(0);
  const [timerRunning, setTimerRunning] = useState(true);
  // The bar of the single window shows when the show starts, then only while the pointer is at the top of the slide.
  const [barIntro, setBarIntro] = useState(true);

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

  useEffect(() => {
    setAckState({
      slideId: slides[0]?.id ?? "",
      index: 0,
      step: 0,
      maxStep: slides[0]?.stepCount ?? 0,
      slideCount: show.slideCount,
      blackout: false,
      paused: false,
    });
    setAudienceWindowOpen(false);
    setAudienceWindowError(null);
    setElapsedSec(0);
    setTimerRunning(true);
    setBarIntro(true);
    const hide = window.setTimeout(() => setBarIntro(false), 3200);
    return () => window.clearTimeout(hide);
  }, [show.showId]);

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
    if (!next) return;
    setAckState(prev => ({
      slideId: typeof next.slideId === "string" ? next.slideId : prev.slideId,
      index: typeof next.index === "number" && Number.isFinite(next.index) ? next.index : prev.index,
      step: typeof next.step === "number" && Number.isFinite(next.step) ? next.step : prev.step,
      maxStep: typeof next.maxStep === "number" && Number.isFinite(next.maxStep) ? next.maxStep : prev.maxStep,
      slideCount: typeof next.slideCount === "number" && Number.isFinite(next.slideCount) ? next.slideCount : prev.slideCount,
      blackout: typeof next.blackout === "boolean" ? next.blackout : prev.blackout,
      paused: typeof next.paused === "boolean" ? next.paused : prev.paused,
    }));
  }, []);

  // Poll the separate audience window lightly while in Dual-Window Speaker View so audience-side close/disconnect or
  // direct keyboard navigation stays synchronized with the Speaker Console.
  useEffect(() => {
    if (!audienceWindowOpen || !onAudienceCommand) return;
    const id = window.setInterval(() => {
      void onAudienceCommand(show.showId, { cmd: "state" }).then(state => {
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
  useEffect(() => {
    const onMessage = (event: MessageEvent) => {
      if (event.source !== frameRef.current?.contentWindow) return;
      const data = event.data as Record<string, unknown> | null;
      if (!data) return;
      if (data.type === "codealta.slides.present.exit") {
        onExit();
      } else if (data.type === "codealta.slides.present.state") {
        applyAcknowledgedState(data as Partial<ArtifactPresentAudienceState>);
      }
    };
    window.addEventListener("message", onMessage);
    return () => {
      window.removeEventListener("message", onMessage);
    };
  }, [onExit, applyAcknowledgedState]);

  const sendCommand = useCallback(async (payload: Record<string, unknown>) => {
    if (audienceWindowOpen && onAudienceCommand) {
      const next = await onAudienceCommand(show.showId, payload);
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
      const target = event.target as HTMLElement | null;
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
      }
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onExit, sendCommand, slides.length, ackState.blackout, ackState.paused]);

  const openDualWindow = async () => {
    if (!onOpenAudienceWindow || openingWindow) return;
    setOpeningWindow(true);
    setAudienceWindowError(null);
    try {
      const res = await onOpenAudienceWindow(show.showId, show.audienceUrl, title, selectedDisplayId || null);
      if (res.ok) setAudienceWindowOpen(true);
      else setAudienceWindowError(res.error || "The audience window could not be opened.");
    } catch {
      setAudienceWindowError("The audience window could not be opened.");
    } finally {
      setOpeningWindow(false);
    }
  };

  const foundIdx = slides.findIndex(s => s.id === ackState.slideId);
  const activeIdx = foundIdx >= 0 ? foundIdx : Math.max(0, Math.min(slides.length - 1, ackState.index));
  const activeSlide = slides[activeIdx] ?? null;
  const nextSlide = slides[activeIdx + 1] ?? null;
  const draftChanged = Boolean(currentDraftRevision && show.frozenRevision && currentDraftRevision !== show.frozenRevision);
  const position = presentPosition(activeIdx, Math.max(slides.length, ackState.slideCount), ackState.step, ackState.maxStep);
  const activePreview = activeSlide ? previewOf?.(activeSlide.id) ?? null : null;
  const nextPreview = nextSlide ? previewOf?.(nextSlide.id) ?? null : null;
  const notes = activeSlide?.notesMarkdown?.trim() ?? "";

  const bar = (
    <div className="slides-present-bar" role="toolbar" aria-label="Presentation controls">
      <span className="slides-present-position">{position}</span>
      <Tag minimal className="slides-present-clock" title="Time since the show started">{formatElapsed(elapsedSec)}</Tag>
      {audienceWindowOpen && <Tag minimal intent="primary" title="Share the audience window in a call: this window holds your notes">Notes are private to this window</Tag>}
      {draftChanged && onRestartShow && (
        <Button size="small" intent="warning" onClick={onRestartShow} title="The deck changed since the show started: the audience still sees the deck as it was">
          Deck changed — restart
        </Button>
      )}
      <span className="slides-present-bar-space" />
      <Button size="small" variant="minimal" active={ackState.blackout} title="Blank the audience screen (B)"
        onClick={() => { void sendCommand({ cmd: "blackout", on: !ackState.blackout }); }}>
        {ackState.blackout ? "Show slide" : "Blackout"}
      </Button>
      <Button size="small" variant="minimal" active={ackState.paused} title="Pause animations and animated backgrounds (P)"
        onClick={() => { void sendCommand({ cmd: "pauseMotion", paused: !ackState.paused }); }}>
        {ackState.paused ? "Resume motion" : "Pause motion"}
      </Button>
      {!audienceWindowOpen && onOpenAudienceWindow && (
        <>
          {displays.length > 1 && (
            <HTMLSelect
              minimal
              value={selectedDisplayId}
              aria-label="Audience display"
              title="The display the audience window opens on"
              onChange={e => setSelectedDisplayId(e.target.value)}
              options={displays.map(d => ({ value: d.id, label: `${d.name}${d.isPrimary ? " (this display)" : ""}` }))}
            />
          )}
          <Button size="small" intent="primary" loading={openingWindow}
            title="Open the slides in a second window for the audience, and keep notes, timer and the next slide here"
            onClick={() => { void openDualWindow(); }}>
            Speaker view
          </Button>
        </>
      )}
      <Button size="small" variant="minimal" icon={<AppIcon name="close" size={14} />} title="End the show (Esc)" onClick={onExit}>Exit</Button>
    </div>
  );

  return (
    <div className="slides-present-overlay" role="dialog" aria-modal="true" aria-label={`Presenting ${title}`} data-speaker={audienceWindowOpen || undefined}>
      {/* Security boundary: single-window mode shows ONLY the sandboxed audience iframe (zero speaker notes).
          Speaker Notes & Console appear ONLY in this Desktop window once a separate RPC-free Audience Window is open. */}
      {!audienceWindowOpen ? (
        <>
          <div className="slides-present-hotzone" data-intro={barIntro || undefined}>{bar}</div>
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
            onLoad={() => { frameRef.current?.focus(); }}
          />
        </>
      ) : (
        <>
          {bar}
          <div className="slides-speaker" aria-label="Speaker console">
            <section className="slides-speaker-now" aria-label="Current slide">
              <header className="slides-speaker-label">
                <span>Now · slide {activeIdx + 1}</span>
                {ackState.blackout && <Tag minimal intent="warning">Audience screen is blank</Tag>}
              </header>
              {activePreview
                ? <SlideThumb slide={{ title: activeSlide?.title ?? "", ...activePreview }} src={activePreview.src} className="slides-speaker-preview" />
                : <div className="slides-speaker-preview slides-speaker-preview-empty">{activeSlide?.title ?? "No slide"}</div>}
              <h2 className="slides-speaker-title">{activeSlide?.title ?? "No slide"}</h2>
              <div className="slides-speaker-nav">
                <Button size="large" icon={<AppIcon name="arrowLeft" size={16} />} disabled={activeIdx === 0 && ackState.step === 0} onClick={() => { void sendCommand({ cmd: "prev" }); }}>Previous</Button>
                <Button size="large" intent="primary" endIcon={<AppIcon name="arrowRight" size={16} />} onClick={() => { void sendCommand({ cmd: "next" }); }}>
                  {ackState.step < ackState.maxStep ? "Next step" : "Next"}
                </Button>
              </div>
            </section>

            <section className="slides-speaker-side">
              <div className="slides-speaker-timer">
                <span className="slides-speaker-elapsed" data-paused={!timerRunning || undefined}>{formatElapsed(elapsedSec)}</span>
                <Button size="small" variant="minimal" onClick={() => setTimerRunning(r => !r)}>{timerRunning ? "Pause" : "Resume"}</Button>
                <Button size="small" variant="minimal" onClick={() => setElapsedSec(0)}>Reset</Button>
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
            </section>

            <section className="slides-speaker-notes" aria-label="Speaker notes">
              <header className="slides-speaker-label">Notes</header>
              <div className="slides-speaker-notes-text" data-empty={!notes || undefined}>{notes || "No notes for this slide."}</div>
            </section>

            <nav className="slides-speaker-jump" aria-label="Jump to slide">
              {slides.map((s, idx) => (
                <button
                  key={s.id}
                  type="button"
                  className="slides-speaker-jump-item"
                  data-active={idx === activeIdx || undefined}
                  title={s.title}
                  onClick={() => { void sendCommand({ cmd: "jump", slideId: s.id, step: 0 }); }}
                >
                  <span className="slides-speaker-jump-num">{idx + 1}</span>
                  <span className="slides-speaker-jump-title">{s.title}</span>
                </button>
              ))}
            </nav>
          </div>
        </>
      )}
    </div>
  );
}
