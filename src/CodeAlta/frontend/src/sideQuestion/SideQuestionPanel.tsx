import { useEffect, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore, type CSSProperties, type PointerEvent } from "react";
import { Button, Tag } from "@blueprintjs/core";
import { ActivitySpinner } from "../ActivitySpinner";
import { AppIcon } from "../AppIcon";
import { isMacPlatform } from "../commandRegistry";
import { dispatchComposerKey } from "../composerKeyboard";
import { modalDialogOpen } from "../modalDialogs";
import { MarkdownPromptEditor, type MarkdownPromptEditorHandle } from "../monaco/MarkdownPromptEditor";
import { sessionTime } from "../sessionTime";
import { useShellLanguage } from "../shellLanguage";
import { TimelineGroupView } from "../TimelineEntryGroup";
import { emphasisProperties } from "../timelineEmphasis/timelineEmphasis";
import { useTimelineEmphasis } from "../timelineEmphasis/useTimelineEmphasis";
import type { TimelineGroup } from "../toolGroups";
import type { MessageKey } from "../localization";
import { answerPreview, type SideQuestionTurn, type SideQuestions } from "./sideQuestions";
import "./sideQuestion.css";

/** Use the same live rows and appearance settings as the session timeline, without journal actions. */
function SideQuestionTimeline({ entry, sessionId }: { entry: SideQuestionTurn; sessionId: string }) {
  const [emphasis] = useTimelineEmphasis();
  const isolation = useMemo(() => ({ sources: new Map(), echoImages: new Map(), canInspect: () => false, noop: () => {} }), []);
  const group = (kind: "User" | "Assistant", text: string): TimelineGroup => {
    const key = `${entry.id}:${kind}`;
    return { key, tools: false, rows: [{ source: "liveText", key, row: { runId: String(entry.id), contentId: kind, kind, text,
      timestamp: null, sequence: null, isComplete: kind === "User" || entry.state !== "running", isTruncated: false, startedWithDelta: kind === "Assistant" } }] };
  };
  return <div className={`messages${emphasis.enabled ? " timeline-appearance-enabled" : ""}`} style={emphasisProperties(emphasis) as CSSProperties}>
    <TimelineGroupView sessionId={sessionId} group={group("User", entry.question)} entryType="prompt" revision={null} {...isolation} onOpenSource={isolation.noop} onOpenTool={isolation.noop} />
    {entry.answer && <TimelineGroupView sessionId={sessionId} group={group("Assistant", entry.answer)} entryType="answer" revision={null} {...isolation} onOpenSource={isolation.noop} onOpenTool={isolation.noop} />}
  </div>;
}

// What a failed answer says, by the status of the host; what the host said goes after it only when nothing more precise does.
const failures: Readonly<Record<string, MessageKey>> = {
  unsupported: "The provider of this session runs an agent of its own and cannot answer side questions.",
  missing_session: "This session can no longer be read.",
  stale_epoch: "CodeAlta restarted since this question was asked: ask it again.",
  closed: "CodeAlta restarted since this question was asked: ask it again.",
  invalid_request: "This question cannot be asked.",
};

/** A question of a thread, its answer, and what is said under them while it runs or when it did not end with an answer. */
function SideQuestionTurnView({ turn, sessionId }: { turn: SideQuestionTurn; sessionId: string }) {
  const { t } = useShellLanguage();
  return <div className="side-question-turn" data-state={turn.state}>
    <SideQuestionTimeline entry={turn} sessionId={sessionId} />
    {/* Until the first words: then the card of the answer says that it streams. */}
    {turn.state === "running" && !turn.answer && <p role="status" className="side-question-status"><ActivitySpinner size={14} />{t("Thinking…")}</p>}
    {turn.state === "stopped" && <p role="status" className="side-question-status">{t("Question stopped.")}</p>}
    {turn.state === "failed" && <p role="alert" className="side-question-status side-question-failure"><AppIcon name="warning" size={14} />
      <span>{turn.failure && failures[turn.failure.status] ? t(failures[turn.failure.status])
        : <>{t("The side question failed.")}{turn.failure?.message && <> {turn.failure.message}</>}</>}</span></p>}
  </div>;
}

/**
 * A side conversation over this session's timeline; the composer and running turn remain in place. It fits
 * what it shows, up to half the timeline, until its edge is dragged; a field at its foot asks a follow-up in the thread
 * it shows, New starts another thread, and its list shows the threads of the session, the latest first, with how long
 * ago and how each ended.
 */
export function SideQuestionPanel({ store, sessionId, active }: { store: SideQuestions; sessionId: string; active: boolean }) {
  const { t, locale } = useShellLanguage();
  // Null: the panel fits what it shows; a drag gives it a height of its own, in percent of the timeline, until a reset.
  const [height, setHeight] = useState<number | null>(null);
  const [draft, setDraft] = useState("");
  const [failed, setFailed] = useState<number | null>(null);
  const panel = useRef<HTMLElement>(null);
  const body = useRef<HTMLDivElement>(null);
  const field = useRef<MarkdownPromptEditorHandle>(null);
  const grip = useRef<HTMLDivElement>(null);
  const drag = useRef<{ id: number; y: number; height: number } | null>(null);
  const view = useSyncExternalStore(store.subscribe, () => store.view(sessionId));
  const visible = view.listing || view.composing || view.shown !== null;
  const thread = view.shown === null ? undefined : view.threads.find(item => item.id === view.shown);
  const turns = thread?.turns.length ?? 0;
  const busy = !!thread?.finishing;
  useEffect(() => { if (active) void store.load(sessionId); }, [active, store, sessionId]);
  useLayoutEffect(() => {
    setFailed(null);
    field.current?.reset();
    setDraft("");
    if (view.composing) field.current?.focus();
  }, [sessionId, view.revision, view.composing, view.listing, view.shown]);
  async function finish(id: number, action: "delete" | "show") {
    setFailed(null);
    try { await store.finish(sessionId, id, action); }
    catch { if (store.view(sessionId).shown === id) setFailed(id); }
  }
  // A new question of the thread shown, or another thread: the panel scrolls to where it starts.
  useEffect(() => {
    const last = body.current?.querySelector<HTMLElement>(".side-question-turn:last-child");
    if (body.current && last) body.current.scrollTop = Math.max(0, last.offsetTop - body.current.offsetTop - 8);
  }, [thread?.id, turns]);
  useEffect(() => {
    const stop = () => {
      const id = drag.current?.id;
      drag.current = null;
      if (id !== undefined && grip.current?.hasPointerCapture(id)) grip.current.releasePointerCapture(id);
    };
    window.addEventListener("blur", stop);
    return () => { window.removeEventListener("blur", stop); stop(); };
  }, []);
  useEffect(() => {
    if (!active || !visible) return;
    const escape = (event: KeyboardEvent) => {
      if (event.key !== "Escape" || event.defaultPrevented || event.isComposing || event.keyCode === 229 || event.ctrlKey || event.altKey || event.metaKey || event.shiftKey || modalDialogOpen()) return;
      event.preventDefault(); event.stopPropagation();
      store.close(sessionId);
    };
    window.addEventListener("keydown", escape, true);
    return () => window.removeEventListener("keydown", escape, true);
  }, [active, visible, store, sessionId]);
  if (!visible) return null;
  function resize(pixels: number) {
    const available = panel.current?.parentElement?.clientHeight ?? 0;
    if (available <= 8) return;
    const max = available - 8;
    setHeight(100 * Math.max(Math.min(120, max), Math.min(max, pixels)) / available);
  }
  function end(event: PointerEvent<HTMLDivElement>) {
    if (drag.current?.id !== event.pointerId) return;
    drag.current = null;
    if (event.currentTarget.hasPointerCapture(event.pointerId)) event.currentTarget.releasePointerCapture(event.pointerId);
  }
  // A thread that holds as many questions as it may takes no follow-up: the field starts another thread.
  const followsUp = thread !== undefined && !store.isFull(sessionId, thread.id);
  const running = thread?.turns.at(-1)?.state === "running";
  const quote = view.composing ? view.quote : undefined;
  const tooLong = draft.length + (quote ? quote.length + 2 : 0) > 16_384;
  const canAsk = !busy && !running && !tooLong && (!followsUp || store.canFollowUp(sessionId, thread.id));
  function ask() {
    const raw = field.current?.value ?? draft;
    const question = raw.trim();
    const exceeds = raw.length + (quote ? quote.length + 2 : 0) > 16_384;
    if (!question || !canAsk || exceeds || store.view(sessionId) !== view) return;
    const sent = followsUp ? store.followUp(sessionId, thread.id, question) : store.ask(sessionId, question);
    if (sent !== null) {
      // Text and Enter can arrive before React ever renders a nonempty draft.
      field.current?.reset();
      setDraft("");
    }
  }
  const count = view.threads.length;
  const placeholder = t(followsUp ? "Follow up…" : count ? "Ask another side question…" : "Ask a side question…");
  return <section ref={panel} className="side-question" aria-label={t("Side question")} data-fit={height === null || undefined}
    style={height === null ? undefined : { height: `${height}%` }}>
    <div ref={grip} className="side-question-grip" role="separator" aria-label={t("Resize side question")} aria-orientation="horizontal"
      aria-valuemin={0} aria-valuemax={100} aria-valuenow={height === null ? undefined : Math.round(height)} tabIndex={0}
      title={t("Drag to resize; Arrow Up enlarges; Arrow Down shrinks; Home resets")}
      onPointerDown={event => {
        if (!event.isPrimary || event.button !== 0 || event.ctrlKey || event.altKey || event.metaKey || event.shiftKey) return;
        drag.current = { id: event.pointerId, y: event.clientY, height: panel.current?.getBoundingClientRect().height ?? 0 };
        event.currentTarget.focus(); event.currentTarget.setPointerCapture(event.pointerId); event.preventDefault();
      }}
      onPointerMove={event => {
        if (drag.current?.id === event.pointerId && event.currentTarget.hasPointerCapture(event.pointerId))
          resize(drag.current.height + drag.current.y - event.clientY);
      }} onPointerUp={end} onPointerCancel={end} onLostPointerCapture={() => { drag.current = null; }}
      onDoubleClick={() => setHeight(null)} onKeyDown={event => {
        if (event.key !== "ArrowUp" && event.key !== "ArrowDown" && event.key !== "Home") return;
        if (event.defaultPrevented || event.repeat || event.nativeEvent.isComposing || event.ctrlKey || event.altKey || event.metaKey || event.shiftKey) return;
        event.preventDefault(); event.stopPropagation();
        if (event.key === "Home") setHeight(null);
        else resize((panel.current?.getBoundingClientRect().height ?? 0) + (event.key === "ArrowUp" ? 16 : -16));
      }}><span /></div>
    <header>
      <AppIcon name="chat" size={15} className="side-question-icon" />
      <strong>{t(view.listing ? "Recent side questions" : "Side question")}</strong>
      {view.listing && count > 0 && <Tag minimal round>{count}</Tag>}
      <span className="side-question-hint">{t("Not added to the conversation")}</span>
      {!view.composing && <Button className="side-question-new" variant="minimal" size="small" icon={<AppIcon name="plus" size={14} />}
        title={t("New side question")} onClick={() => { store.compose(sessionId); field.current?.focus(); }}>{t("New thread")}</Button>}
      {!view.listing && count > (thread ? 1 : 0) && <Button className="side-question-recent" variant="minimal" size="small" icon={<AppIcon name="history" size={14} />}
        title={t("Recent side questions")} onClick={() => store.list(sessionId)}>{t("Recent")}<Tag minimal round>{count}</Tag></Button>}
      <Button variant="minimal" size="small" icon={<AppIcon name="close" size={14} />} aria-label={t("Close")} title={t("Close (Esc)")} onClick={() => store.close(sessionId)} />
    </header>
    <div className="side-question-content">
      <div ref={body} className="side-question-body">
        {view.listing ? count ? <ul className="side-question-list">{[...view.threads].reverse().map(item => {
          const first = item.turns[0], latest = item.turns.at(-1)!;
          const asked = sessionTime(latest.askedAt, locale);
          const preview = answerPreview(latest.answer);
          return <li key={item.id} data-state={latest.state}><button type="button" onClick={() => store.show(sessionId, item.id)}>
            <span className="side-question-row-head"><strong>{first.question}</strong>
              {item.turns.length > 1 && <Tag minimal round>{t("{count} turns", { count: item.turns.length })}</Tag>}
              <time dateTime={asked.dateTime} title={asked.title}>{asked.label}</time></span>
            <span className="side-question-row-answer">
              {latest.state === "running" ? <><ActivitySpinner size={12} />{t("Thinking…")}</>
                : latest.state === "failed" ? <><AppIcon name="warning" size={12} />{t("Failed")}</>
                : latest.state === "stopped" && !preview ? t("Stopped")
                : preview}
            </span>
          </button></li>;
        })}</ul>
          : <div className="side-question-empty"><AppIcon name="chat" size={26} /><strong>{t("No side questions yet.")}</strong>
            <span>{t("Ask one below: the session goes on, and nothing is added to its conversation.")}</span></div>
        : thread ? thread.turns.map(turn => <SideQuestionTurnView key={turn.id} turn={turn} sessionId={sessionId} />)
        : quote ? <blockquote>{quote}</blockquote>
        : <div className="side-question-empty"><AppIcon name="chat" size={26} /><strong>{t("New side question")}</strong>
          <span>{t("Ask one below: the session goes on, and nothing is added to its conversation.")}</span></div>}
      </div>
      {thread && <div className="side-question-actions">
        <Button className="side-question-delete" variant="minimal" size="small" icon={<AppIcon name="trash" size={13} />} disabled={busy || running} onClick={() => void finish(thread.id, "delete")}>{t("Delete thread")}</Button>
        <Button className="side-question-fork" variant="outlined" size="small" icon={<AppIcon name="branch" size={13} />} disabled={busy || running} onClick={() => void finish(thread.id, "show")}>{t("Continue in a fork")}</Button>
      </div>}
      {failed === thread?.id && <p role="alert" className="side-question-alert"><AppIcon name="warning" size={13} /><span>{t("The side question failed.")}</span></p>}
      {tooLong && <p role="alert" className="side-question-alert"><AppIcon name="warning" size={13} /><span>{t("A side question can have at most 16384 characters.")}</span></p>}
    </div>
    {/* A follow-up in the thread shown, sent once its latest answer has come, or the first question of another thread: the panel stays. */}
    <form className="side-question-ask" onSubmit={event => { event.preventDefault(); ask(); }}>
      <div className="side-question-composer">
        <MarkdownPromptEditor
          ref={field}
          className="side-question-editor"
          value={draft}
          onChange={setDraft}
          disabled={busy}
          label={placeholder}
          placeholder={placeholder}
          minHeight={32}
          maxHeight={160}
          padding={6}
          maxLength={16_384}
          onKeyDown={event => {
            const handled = dispatchComposerKey({
              key: event.key,
              ctrlKey: event.ctrlKey,
              shiftKey: event.shiftKey,
              altKey: event.altKey,
              metaKey: event.metaKey,
              repeat: event.repeat,
              isComposing: event.nativeEvent.isComposing,
              keyCode: event.nativeEvent.keyCode,
              defaultPrevented: event.defaultPrevented,
            }, ask, ask, isMacPlatform());
            // Holding a send key must not start inserting newlines in the next question.
            if (handled || event.repeat && event.key === "Enter" && !event.shiftKey && !event.altKey
              && !event.nativeEvent.isComposing && event.nativeEvent.keyCode !== 229) {
              event.preventDefault();
              event.stopPropagation();
            }
          }}
        />
        <div className="side-question-composer-actions">
          {running
            ? <Button type="button" className="side-question-stop" size="small" intent="danger" variant="outlined" icon={<AppIcon name="stop" size={13} />}
              aria-label={t("Stop")} title={t("Stop")} onClick={() => store.stop(sessionId)} />
            : <Button type="submit" className="side-question-send" size="small" intent="primary" icon={<AppIcon name="send" size={14} />}
              disabled={!draft.trim() || !canAsk} aria-label={t("Ask")} title={t("Ask (Enter; Shift+Enter for a new line)")} />}
        </div>
      </div>
    </form>
  </section>;
}
