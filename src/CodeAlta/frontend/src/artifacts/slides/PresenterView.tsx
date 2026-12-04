import { useCallback, useEffect, useRef, useState } from "react";
import { Button, Callout, HTMLSelect, Tag } from "@blueprintjs/core";
import { AppIcon } from "../../AppIcon";
import type { ArtifactPresentAudienceState, ArtifactPresentDisplay, ArtifactPresentShow } from "../artifactHost";

export type PresenterViewProps = Readonly<{
  title: string;
  show: ArtifactPresentShow;
  currentDraftRevision?: string | null;
  onListDisplays?: () => Promise<readonly ArtifactPresentDisplay[]>;
  onOpenAudienceWindow?: (showId: string, audienceUrl: string, title: string, displayId?: string | null) => Promise<Readonly<{ ok: boolean; displayId?: string | null; error?: string }>>;
  onAudienceCommand?: (showId: string, command: Record<string, unknown>) => Promise<ArtifactPresentAudienceState | null>;
  onRestartShow?: () => void;
  onExit: () => void;
}>;

function formatElapsed(seconds: number): string {
  const m = Math.floor(seconds / 60);
  const s = seconds % 60;
  return `${String(m).padStart(2, "0")}:${String(s).padStart(2, "0")}`;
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
  }, [show.showId]);

  useEffect(() => {
    if (!onListDisplays) return;
    let active = true;
    void onListDisplays().then(list => {
      if (!active) return;
      setDisplays(list);
      const secondary = list.find(d => !d.isPrimary);
      setSelectedDisplayId(secondary?.id ?? list[0]?.id ?? "");
    });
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
      } else if (event.key === "ArrowRight" || event.key === " " || event.key === "PageDown") {
        event.preventDefault();
        void sendCommand({ cmd: "next" });
      } else if (event.key === "ArrowLeft" || event.key === "PageUp") {
        event.preventDefault();
        void sendCommand({ cmd: "prev" });
      } else if (event.key === "Home") {
        event.preventDefault();
        void sendCommand({ cmd: "jump", index: 0, step: 0 });
      } else if (event.key === "End" && slides.length > 0) {
        event.preventDefault();
        void sendCommand({ cmd: "jump", index: slides.length - 1, step: 0 });
      } else if (event.key === "b" || event.key === "B") {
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
    const res = await onOpenAudienceWindow(show.showId, show.audienceUrl, title, selectedDisplayId || null);
    setOpeningWindow(false);
    if (res.ok) {
      setAudienceWindowOpen(true);
    } else {
      setAudienceWindowError(res.error || "Could not open separate audience window.");
    }
  };

  const activeIdx = Math.max(0, slides.findIndex(s => s.id === ackState.slideId));
  const activeSlide = slides[activeIdx] ?? null;
  const nextSlide = slides[activeIdx + 1] ?? null;
  const draftChanged = Boolean(currentDraftRevision && show.frozenRevision && currentDraftRevision !== show.frozenRevision);

  return (
    <div className="slides-present-overlay" role="dialog" aria-modal="true" aria-label={`Presenting ${title}`}>
      <div className="slides-present-bar">
        <div style={{ display: "flex", alignItems: "center", gap: 8 }}>
          <span>
            {ackState.slideCount} {ackState.slideCount === 1 ? "slide" : "slides"}
            {activeSlide ? ` · ${activeIdx + 1}/${slides.length}${ackState.maxStep > 0 ? ` (step ${ackState.step}/${ackState.maxStep})` : ""}` : ""}
            {" · Esc to exit"}
          </span>
          {audienceWindowOpen && <Tag minimal intent="primary">Share audience window only</Tag>}
          <Tag minimal>{formatElapsed(elapsedSec)}</Tag>
          {draftChanged && onRestartShow && (
            <Button size="small" intent="warning" onClick={onRestartShow}>
              New draft saved — restart show
            </Button>
          )}
        </div>
        <div style={{ display: "flex", alignItems: "center", gap: 6 }}>
          <Button
            size="small"
            minimal
            active={ackState.blackout}
            onClick={() => { void sendCommand({ cmd: "blackout", on: !ackState.blackout }); }}
          >
            {ackState.blackout ? "Unblank (B)" : "Blackout (B)"}
          </Button>
          <Button
            size="small"
            minimal
            active={ackState.paused}
            onClick={() => { void sendCommand({ cmd: "pauseMotion", paused: !ackState.paused }); }}
          >
            {ackState.paused ? "Resume motion (P)" : "Pause motion (P)"}
          </Button>
          {!audienceWindowOpen && onOpenAudienceWindow && (
            <>
              {displays.length > 1 && (
                <HTMLSelect
                  minimal
                  value={selectedDisplayId}
                  aria-label="Audience display"
                  onChange={e => setSelectedDisplayId(e.target.value)}
                  options={displays.map(d => ({
                    value: d.id,
                    label: `${d.name}${d.isPrimary ? " (Primary)" : " (External)"}`,
                  }))}
                />
              )}
              <Button
                size="small"
                intent="primary"
                loading={openingWindow}
                onClick={() => { void openDualWindow(); }}
              >
                Open Speaker View (2nd Window)
              </Button>
            </>
          )}
          <Button size="small" minimal icon={<AppIcon name="close" size={14} />} onClick={onExit}>Exit</Button>
        </div>
      </div>

      {audienceWindowError && (
        <Callout intent="warning" compact style={{ margin: "6px 12px" }}>
          {audienceWindowError} — staying in audience-only single-window mode so speaker notes are never exposed.
        </Callout>
      )}

      {/* Security boundary: single-window mode shows ONLY the sandboxed audience iframe (zero speaker notes).
          Speaker Notes & Console appear ONLY in this Desktop window once a separate RPC-free Audience Window is open. */}
      {!audienceWindowOpen ? (
        <div style={{ display: "flex", flex: 1, minHeight: 0, overflow: "hidden" }}>
          <iframe
            key={show.showId}
            ref={frameRef}
            className="slides-present-frame"
            style={{ flex: 1 }}
            src={show.audienceUrl}
            title={`Presentation of ${title}`}
            sandbox="allow-scripts"
            allow=""
            referrerPolicy="no-referrer"
            onLoad={() => { frameRef.current?.focus(); }}
          />
        </div>
      ) : (
        <div
          aria-label="Speaker console"
          style={{
            flex: 1,
            minHeight: 0,
            overflowY: "auto",
            padding: 24,
            display: "grid",
            gridTemplateColumns: "minmax(0, 1.3fr) minmax(300px, 0.9fr)",
            gap: 20,
            background: "var(--bg-surface, #0f172a)",
            color: "var(--text-primary, #f8fafc)",
          }}
        >
          <div style={{ display: "flex", flexDirection: "column", gap: 16 }}>
            <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center" }}>
              <div>
                <div style={{ fontSize: 11, textTransform: "uppercase", opacity: 0.7 }}>
                  Now Showing on Separate RPC-Free Audience Window
                </div>
                <h2 style={{ margin: "4px 0 0", fontSize: 22 }}>
                  Slide {activeIdx + 1}: {activeSlide?.title ?? "Untitled"}
                </h2>
              </div>
              <div style={{ display: "flex", gap: 6 }}>
                <Button size="small" minimal onClick={() => setTimerRunning(r => !r)}>
                  {timerRunning ? "Pause timer" : "Resume timer"}
                </Button>
                <Button size="small" minimal onClick={() => setElapsedSec(0)}>Reset timer</Button>
              </div>
            </div>

            <div style={{ display: "flex", gap: 8 }}>
              <Button fill onClick={() => { void sendCommand({ cmd: "prev" }); }}>
                ← Previous
              </Button>
              <Button fill intent="primary" onClick={() => { void sendCommand({ cmd: "next" }); }}>
                Next →
              </Button>
            </div>

            <div>
              <div style={{ fontSize: 11, textTransform: "uppercase", opacity: 0.7, marginBottom: 6 }}>
                Private Speaker Notes
              </div>
              <Callout style={{ whiteSpace: "pre-wrap", fontSize: 15, lineHeight: 1.6, minHeight: 220, maxHeight: 420, overflowY: "auto" }}>
                {activeSlide?.notesMarkdown?.trim() || "No speaker notes for this slide."}
              </Callout>
            </div>
          </div>

          <div style={{ display: "flex", flexDirection: "column", gap: 16 }}>
            {nextSlide && (
              <div>
                <div style={{ fontSize: 11, textTransform: "uppercase", opacity: 0.7, marginBottom: 6 }}>
                  Up Next — Slide {activeIdx + 2}
                </div>
                <div style={{ padding: "12px 14px", borderRadius: 8, background: "rgba(255,255,255,0.06)", fontSize: 14 }}>
                  <strong>{nextSlide.title}</strong>
                  <div style={{ fontSize: 12, opacity: 0.75, marginTop: 4 }}>
                    Transition: {nextSlide.transition}{nextSlide.stepCount > 0 ? ` · ${nextSlide.stepCount} build step(s)` : ""}
                  </div>
                </div>
              </div>
            )}

            <div>
              <div style={{ fontSize: 11, textTransform: "uppercase", opacity: 0.7, marginBottom: 6 }}>
                Jump to Slide
              </div>
              <div style={{ display: "flex", flexWrap: "wrap", gap: 6 }}>
                {slides.map((s, idx) => (
                  <Button
                    key={s.id}
                    size="small"
                    minimal={s.id !== ackState.slideId}
                    intent={s.id === ackState.slideId ? "primary" : "none"}
                    title={s.title}
                    onClick={() => { void sendCommand({ cmd: "jump", slideId: s.id, step: 0 }); }}
                  >
                    {idx + 1}. {s.title.slice(0, 18)}
                  </Button>
                ))}
              </div>
            </div>
          </div>
        </div>
      )}
    </div>
  );
}
