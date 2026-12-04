import { useEffect, useMemo, useRef, useState } from "react";
import { Button, Callout, Tag } from "@blueprintjs/core";
import { AppIcon } from "../../AppIcon";
import type { ArtifactPresentShow } from "../artifactHost";
import { createMotionState, reduceMotionState } from "./motionReducer";

export type PresenterViewProps = Readonly<{
  title: string;
  show: ArtifactPresentShow;
  currentDraftRevision?: string | null;
  onRestartShow?: () => void;
  onExit: () => void;
}>;

function formatElapsed(seconds: number): string {
  const m = Math.floor(seconds / 60);
  const s = seconds % 60;
  return `${String(m).padStart(2, "0")}:${String(s).padStart(2, "0")}`;
}

/**
 * Isolated presentation overlay with a single-monitor safe Audience Fullscreen default and an opt-in Speaker Console
 * (current slide/step, next slide preview, private speaker notes, elapsed timer, blackout, pause motion, and draft-changed banner).
 * The audience iframe remains strictly `sandbox="allow-scripts"` on `/p/<token>/index.html` with zero RPC or notes.
 */
export function PresenterView({
  title,
  show,
  currentDraftRevision,
  onRestartShow,
  onExit,
}: PresenterViewProps) {
  const slides = show.slides ?? [];
  const visibleIds = useMemo(() => slides.map(s => s.id), [slides]);
  const stepCounts = useMemo(() => {
    const map: Record<string, number> = {};
    for (const s of slides) map[s.id] = s.stepCount;
    return map;
  }, [slides]);

  const [consoleOpen, setConsoleOpen] = useState(false);
  const [motion, setMotion] = useState(() => createMotionState(show.frozenRevision, visibleIds, stepCounts, "present"));
  const [elapsedSec, setElapsedSec] = useState(0);
  const [timerRunning, setTimerRunning] = useState(true);
  const frameRef = useRef<HTMLIFrameElement>(null);

  useEffect(() => {
    setMotion(createMotionState(show.frozenRevision, visibleIds, stepCounts, "present"));
    setElapsedSec(0);
    setTimerRunning(true);
  }, [show.showId, show.frozenRevision, visibleIds, stepCounts]);

  useEffect(() => {
    if (!timerRunning) return;
    const id = setInterval(() => setElapsedSec(s => s + 1), 1000);
    return () => clearInterval(id);
  }, [timerRunning]);

  // Listen for exit and slide/step sync reports from the isolated audience iframe.
  useEffect(() => {
    const onMessage = (event: MessageEvent) => {
      if (event.source !== frameRef.current?.contentWindow) return;
      const data = event.data as { type?: unknown; slideId?: unknown; step?: unknown } | null;
      if (!data) return;
      if (data.type === "codealta.slides.present.exit") {
        onExit();
      } else if (data.type === "codealta.slides.present.state" && typeof data.slideId === "string") {
        setMotion(prev => reduceMotionState(prev, { type: "jump", slideId: data.slideId as string, step: typeof data.step === "number" ? data.step : 0 }));
      }
    };
    const onKey = (event: KeyboardEvent) => {
      if (event.key === "Escape") {
        event.preventDefault();
        onExit();
      }
    };
    window.addEventListener("message", onMessage);
    window.addEventListener("keydown", onKey);
    return () => {
      window.removeEventListener("message", onMessage);
      window.removeEventListener("keydown", onKey);
    };
  }, [onExit]);

  const sendAudienceCommand = (payload: Record<string, unknown>) => {
    try {
      frameRef.current?.contentWindow?.postMessage({ type: "codealta.slides.present.command", ...payload }, "*");
    } catch {
      // Best-effort one-way command to sandboxed audience iframe.
    }
  };

  const activeIdx = Math.max(0, slides.findIndex(s => s.id === motion.slideId));
  const activeSlide = slides[activeIdx] ?? null;
  const nextSlide = slides[activeIdx + 1] ?? null;
  const draftChanged = Boolean(currentDraftRevision && show.frozenRevision && currentDraftRevision !== show.frozenRevision);

  return (
    <div className="slides-present-overlay" role="dialog" aria-modal="true" aria-label={`Presenting ${title}`}>
      <div className="slides-present-bar">
        <div style={{ display: "flex", alignItems: "center", gap: 8 }}>
          <span>
            {show.slideCount} {show.slideCount === 1 ? "slide" : "slides"}
            {activeSlide ? ` · ${activeIdx + 1}/${slides.length}${motion.maxStep > 0 ? ` (step ${motion.step}/${motion.maxStep})` : ""}` : ""}
            {" · Esc to exit"}
          </span>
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
            active={motion.blackout}
            onClick={() => {
              const next = !motion.blackout;
              setMotion(prev => reduceMotionState(prev, { type: "toggleBlackout", on: next }));
              sendAudienceCommand({ cmd: "blackout", on: next });
            }}
          >
            {motion.blackout ? "Unblank (B)" : "Blackout (B)"}
          </Button>
          <Button
            size="small"
            minimal
            active={motion.motionPaused}
            onClick={() => {
              const next = !motion.motionPaused;
              setMotion(prev => reduceMotionState(prev, { type: "toggleMotionPaused", paused: next }));
              sendAudienceCommand({ cmd: "pauseMotion", paused: next });
            }}
          >
            {motion.motionPaused ? "Resume motion (P)" : "Pause motion (P)"}
          </Button>
          {slides.length > 0 && (
            <Button size="small" minimal active={consoleOpen} onClick={() => setConsoleOpen(v => !v)}>
              {consoleOpen ? "Audience Only" : "Speaker Console"}
            </Button>
          )}
          <Button size="small" minimal icon={<AppIcon name="close" size={14} />} onClick={onExit}>Exit</Button>
        </div>
      </div>

      <div style={{ display: "flex", flex: 1, minHeight: 0, overflow: "hidden" }}>
        <iframe
          key={show.showId}
          ref={frameRef}
          className="slides-present-frame"
          style={consoleOpen ? { flex: "1 1 68%", minWidth: 0 } : { flex: 1 }}
          src={show.audienceUrl}
          title={`Presentation of ${title}`}
          sandbox="allow-scripts"
          allow=""
          referrerPolicy="no-referrer"
          onLoad={() => { frameRef.current?.focus(); }}
        />

        {consoleOpen && (
          <aside
            aria-label="Speaker console"
            style={{
              flex: "0 0 340px",
              display: "flex",
              flexDirection: "column",
              gap: 12,
              padding: 14,
              background: "var(--surface-panel, #111827)",
              color: "var(--text-primary, #f8fafc)",
              borderLeft: "1px solid var(--border-subtle, rgba(255,255,255,0.12))",
              overflowY: "auto",
            }}
          >
            <div style={{ display: "flex", alignItems: "center", justifyContent: "space-between", gap: 6 }}>
              <Tag minimal intent="primary">Audience window isolated</Tag>
              <div style={{ display: "flex", gap: 4 }}>
                <Button size="small" minimal onClick={() => setTimerRunning(r => !r)}>{timerRunning ? "Pause timer" : "Resume"}</Button>
                <Button size="small" minimal onClick={() => setElapsedSec(0)}>Reset</Button>
              </div>
            </div>

            <div style={{ display: "flex", gap: 6 }}>
              <Button
                fill
                size="small"
                onClick={() => {
                  setMotion(prev => reduceMotionState(prev, { type: "prev" }));
                  sendAudienceCommand({ cmd: "prev" });
                }}
              >
                ← Previous
              </Button>
              <Button
                fill
                size="small"
                intent="primary"
                onClick={() => {
                  setMotion(prev => reduceMotionState(prev, { type: "next" }));
                  sendAudienceCommand({ cmd: "next" });
                }}
              >
                Next →
              </Button>
            </div>

            {activeSlide && (
              <div>
                <div style={{ fontSize: 11, textTransform: "uppercase", opacity: 0.7, marginBottom: 4 }}>
                  Speaker Notes — Slide {activeIdx + 1}: {activeSlide.title}
                </div>
                <Callout style={{ whiteSpace: "pre-wrap", fontSize: 13, lineHeight: 1.5, maxHeight: 280, overflowY: "auto" }}>
                  {activeSlide.notesMarkdown?.trim() || "No speaker notes for this slide."}
                </Callout>
              </div>
            )}

            {nextSlide && (
              <div>
                <div style={{ fontSize: 11, textTransform: "uppercase", opacity: 0.7, marginBottom: 4 }}>
                  Up Next — Slide {activeIdx + 2}
                </div>
                <div style={{ padding: "8px 10px", borderRadius: 6, background: "rgba(255,255,255,0.06)", fontSize: 13 }}>
                  <strong>{nextSlide.title}</strong>
                  <div style={{ fontSize: 11, opacity: 0.75, marginTop: 2 }}>
                    Transition: {nextSlide.transition}{nextSlide.stepCount > 0 ? ` · ${nextSlide.stepCount} build step(s)` : ""}
                  </div>
                </div>
              </div>
            )}

            <div>
              <div style={{ fontSize: 11, textTransform: "uppercase", opacity: 0.7, marginBottom: 4 }}>Jump to Slide</div>
              <div style={{ display: "flex", flexWrap: "wrap", gap: 4 }}>
                {slides.map((s, idx) => (
                  <Button
                    key={s.id}
                    size="small"
                    minimal={s.id !== motion.slideId}
                    intent={s.id === motion.slideId ? "primary" : "none"}
                    title={s.title}
                    onClick={() => {
                      setMotion(prev => reduceMotionState(prev, { type: "jump", slideId: s.id, step: 0 }));
                      sendAudienceCommand({ cmd: "jump", slideId: s.id, step: 0 });
                    }}
                  >
                    {idx + 1}
                  </Button>
                ))}
              </div>
            </div>
          </aside>
        )}
      </div>
    </div>
  );
}
