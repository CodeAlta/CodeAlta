import { StrictMode, useEffect, useRef, useState, useSyncExternalStore } from "react";
import "./selectionComments.css";
import { createRoot } from "react-dom/client";
import { flushSync } from "react-dom";
import { EditMenu } from "../EditMenu";
import { MarkdownContent } from "../MarkdownContent";
import { loadMath } from "../math";
import {
  composeSelectionCommentsPrompt,
  createSelectionComments,
  maximumSelectionPromptLength,
} from "./selectionComments";
import { commentSelectionEvent, revealSelectionCommentEvent, SelectionCommentLayer } from "./SelectionCommentLayer";
import { SelectionCommentStrip } from "./SelectionCommentStrip";
import { commentableSelection, markdownOfRange } from "./selectionMarkdown";
import { anchorOfRange, rangeOfAnchor } from "./selectionAnchors";

const richAssistantMarkdown = [
  "## My main concern with E",
  "",
  "After thinking about this, we need **both sides** and *italic text* and ~~old approach~~ and `inlineCode` plus ``code `with` ticks``.",
  "",
  "See [the architecture guide](https://example.com/arch) and `task-42` and <kbd>Ctrl+Enter</kbd> with H<sub>2</sub>O and x<sup>2</sup>.",
  "",
  "First line",
  "Second line after break",
  "",
  "| Information | Generator-generated method | Evaluator |",
  "| :--- | :---: | ---: |",
  "| Caller location | yes | no |",
  "| Pipe \\| test | alpha | beta |",
  "",
  "> [!WARNING]",
  "> Watch out for **nested** edge cases.",
  "",
  "> Plain quote line 1",
  "> Plain quote line 2",
  "",
  "- First bullet",
  "  - Nested bullet",
  "- Second bullet",
  "",
  "3. Third ordered item",
  "4. Fourth ordered item",
  "",
  "- [ ] Open task item",
  "- [x] Done task item",
  "",
  "```csharp",
  "[Assertion]",
  "internal static AssertionFailure? IsInRange<T>(T target) {",
  "    return null;",
  "}",
  "```",
  "",
  "````markdown",
  "```ts",
  "const tick = 1;",
  "```",
  "````",
  "",
  "Inline formula $E = mc^2$ in text.",
  "",
  "$$",
  "\\sum_{i=1}^n i = \\frac{n(n+1)}{2}",
  "$$",
  "",
  "Reference to note[^1].",
  "",
  "[^1]: Footnote body with **emphasis**.",
  "",
  "![Architecture diagram](docs/arch.png)",
  "",
  "::: tip Custom note",
  "Inside container body.",
  ":::",
].join("\n");

const userMarkdown = "Can you compare **option A** and **option B** in detail?";

const store = createSelectionComments();
const state = {
  copied: [] as string[],
  sent: [] as string[],
  windowEscapes: 0,
  wakeRequests: [] as string[],
};

// Stub clipboard cleanly so browser tests observe Copy Markdown deterministically.
Object.defineProperty(navigator, "clipboard", {
  configurable: true,
  value: {
    writeText: async (text: string) => { state.copied.push(text); },
  },
});

window.addEventListener("keydown", event => {
  if (event.key === "Escape") state.windowEscapes++;
});

function FixtureApp() {
  const [sessionId, setSessionId] = useState("session-1");
  const [composerText, setComposerText] = useState("");
  const [renderTick, setRenderTick] = useState(0);
  const [restedOffset, setRestedOffset] = useState<string | null>(null);
  const [assistantSource, setAssistantSource] = useState(richAssistantMarkdown);
  const [active, setActive] = useState(true);
  const [blocked, setBlocked] = useState(false);
  const [readOnly, setReadOnly] = useState(false);
  const scrollRef = useRef<HTMLDivElement>(null);
  const workspaceRef = useRef<HTMLDivElement>(null);

  useSyncExternalStore(store.subscribe, store.getSnapshot);
  const comments = store.list(sessionId);
  const composed = composeSelectionCommentsPrompt(comments, composerText);
  const canSend = !!composed.trim() && composed.length <= maximumSelectionPromptLength;

  useEffect(() => {
    const messages = scrollRef.current?.querySelector(".messages");
    if (!messages) return;
    const onWake = (event: Event) => {
      const detail = (event as CustomEvent<{ selector?: string }>).detail;
      state.wakeRequests.push(detail.selector ?? "*");
      flushSync(() => setRestedOffset(null));
    };
    messages.addEventListener("codealta:wake-rows", onWake);
    return () => messages.removeEventListener("codealta:wake-rows", onWake);
  }, [sessionId]);

  useEffect(() => {
    (window as unknown as Record<string, unknown>).selectionCommentsFixture = {
      state,
      store,
      setSession: (id: string) => flushSync(() => setSessionId(id)),
      setComposerText: (text: string) => flushSync(() => setComposerText(text)),
      setActive: (value: boolean) => flushSync(() => setActive(value)),
      setBlocked: (value: boolean) => flushSync(() => setBlocked(value)),
      setReadOnly: (value: boolean) => flushSync(() => setReadOnly(value)),
      setRestedOffset: (offset: string | null) => flushSync(() => setRestedOffset(offset)),
      rerenderMarkdown: () => flushSync(() => {
        setRenderTick(v => v + 1);
        setAssistantSource(src => src + " ");
        setAssistantSource(richAssistantMarkdown);
      }),
      loadMath: () => loadMath(),
      injectMermaidBlock: () => {
        const content = document.querySelector<HTMLElement>('article[data-row-offset="10"] .markdown-content');
        if (!content || content.querySelector(".markdown-rendered[data-fixture-mermaid]")) return;
        const block = document.createElement("div");
        block.className = "markdown-rendered";
        block.setAttribute("data-fixture-mermaid", "true");
        block.innerHTML =
          '<span class="markdown-block-tools"><button type="button" class="markdown-diagram-expand">Expand</button><button type="button" class="markdown-source-toggle">Source</button></span>'
          + '<div class="markdown-diagram"><svg viewBox="0 0 100 40"><text x="5" y="20">A to B</text></svg></div>'
          + '<pre data-language="mermaid" hidden><code class="language-mermaid">graph TD\n  A --&gt; B\n</code></pre>';
        content.append(block);
      },
      markdownForSelection: () => {
        const scroller = scrollRef.current!;
        const found = commentableSelection(window.getSelection(), scroller);
        if (!found) return null;
        return {
          messageKey: found.messageKey,
          messageRole: found.messageRole,
          messageTitle: found.messageTitle,
          markdown: markdownOfRange(found.range, found.content),
          anchor: anchorOfRange(found.range, found.content),
        };
      },
      roundTripAnchor: (messageKey: string) => {
        const content = document.querySelector<HTMLElement>(`article[data-row-offset="${messageKey}"] .markdown-content`);
        const selection = window.getSelection();
        if (!content || !selection || selection.rangeCount === 0) return null;
        const range = selection.getRangeAt(0);
        const anchor = anchorOfRange(range, content);
        if (!anchor) return null;
        const rebuilt = rangeOfAnchor(anchor, content);
        return { anchor, original: range.toString(), rebuilt: rebuilt?.toString() ?? null };
      },
      triggerContextMenuComment: () => {
        workspaceRef.current?.dispatchEvent(new CustomEvent(commentSelectionEvent));
      },
      snapshot: () => ({
        sessionId,
        composerText,
        composed,
        commentCount: store.list(sessionId).length,
        comments: store.list(sessionId),
        pillVisible: !!document.querySelector(".selection-comment-pill"),
        popoverVisible: !!document.querySelector(".selection-comment-popover"),
        stripVisible: !!document.querySelector(".selection-comment-strip"),
        sendDisabled: (document.querySelector<HTMLButtonElement>("#fixture-send"))?.disabled ?? true,
        savedHighlightCount: (CSS.highlights.get("selection-comment") as { size?: number } | undefined)?.size ?? 0,
        draftHighlightCount: (CSS.highlights.get("selection-comment-draft") as { size?: number } | undefined)?.size ?? 0,
        windowEscapes: state.windowEscapes,
        copied: [...state.copied],
        sent: [...state.sent],
        wakeRequests: [...state.wakeRequests],
        renderTick,
      }),
    };
  }, [sessionId, composerText, composed, renderTick]);

  function handleSend() {
    if (!canSend) return;
    const current = store.list(sessionId);
    const payload = composeSelectionCommentsPrompt(current, composerText);
    state.sent.push(payload);
    setComposerText("");
    if (current.length) store.removeIds(sessionId, current.map(c => c.id));
  }

  return (
    <div
      ref={workspaceRef}
      className="session-workspace"
      data-active={active}
      onPointerDownCapture={() => setActive(true)}
      data-comment-target={active && !blocked && !readOnly ? "true" : undefined}
      style={{ display: "flex", flexDirection: "column", height: "100vh", width: "100vw", background: "var(--bg)" }}
    >
      <EditMenu comment={workspace => { workspace.dispatchEvent(new CustomEvent(commentSelectionEvent)); }} />
      <div className="session-timeline-area" style={{ position: "relative", flex: "1 1 0", display: "flex", minHeight: 0 }}>
        <div
          ref={scrollRef}
          className="timeline-scroll"
          tabIndex={-1}
          style={{ flex: "1 1 auto", overflowY: "auto", padding: "24px 36px" }}
        >
          <div className="messages">
            {restedOffset === "5" ? (
              <div className="timeline-rest" style={{ height: 120 }}>
                <i className="timeline-rest-stub" data-row-offset="5" />
              </div>
            ) : (
              <article className="message timeline-message message-user" data-row-offset="5" data-persisted-message="true">
                <div className="message-body">
                  <div className="message-heading"><span><strong>You</strong></span></div>
                  <MarkdownContent source={userMarkdown} timelineCodeBlocks />
                </div>
              </article>
            )}
            <article className="message timeline-message message-tool timeline-compact">
              <div className="message-body">
                <div className="message-heading"><span><strong>Tool</strong></span></div>
                <div className="timeline-inline-preview">
                  <MarkdownContent source="Compact tool output text" onOpenLink={null} />
                </div>
              </div>
            </article>
            <article className="message timeline-message message-assistant" data-row-offset="10" data-persisted-message="true" data-render-tick={renderTick}>
              <div className="message-body">
                <div className="message-heading"><span><strong>Assistant</strong></span></div>
                <MarkdownContent source={assistantSource} timelineCodeBlocks />
              </div>
            </article>
          </div>
        </div>
        <SelectionCommentLayer
          sessionId={sessionId}
          store={readOnly ? null : store}
          scroll={scrollRef}
          active={active}
          blocked={blocked}
        />
      </div>
      <div className="composer-region" style={{ padding: "8px 16px 12px", borderTop: "1px solid var(--line)" }}>
        <SelectionCommentStrip
          store={store}
          sessionId={sessionId}
          composedLength={composed.length}
          onJump={comment => workspaceRef.current?.dispatchEvent(new CustomEvent(revealSelectionCommentEvent, { detail: comment }))}
        />
        <div style={{ display: "flex", gap: 8, alignItems: "center" }}>
          <textarea
            id="fixture-composer"
            value={composerText}
            onChange={event => setComposerText(event.target.value)}
            style={{ flex: "1 1 auto", minHeight: 36 }}
          />
          <button id="fixture-send" type="button" disabled={!canSend} onClick={handleSend}>
            Send
          </button>
        </div>
      </div>
    </div>
  );
}

const root = createRoot(document.getElementById("root")!);
root.render(<StrictMode><FixtureApp /></StrictMode>);
