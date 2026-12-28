import { StrictMode, useEffect, useRef, useState } from "react";
import "./selectionComments.css";
import { createRoot } from "react-dom/client";
import { flushSync } from "react-dom";
import { EditMenu } from "../EditMenu";
import { MarkdownContent } from "../MarkdownContent";
import { loadMath } from "../math";
import { planPromptQuoteInsertion } from "./selectionComments";
import { quoteSelectionEvent, SelectionCommentLayer } from "./SelectionCommentLayer";
import { selectedMarkdown } from "./selectionMarkdown";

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
const secondPaneMarkdown = "Second pane message with **pane B text**.";

const state = {
  copied: [] as string[],
  windowEscapes: 0,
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
  const [secondComposerText, setSecondComposerText] = useState("");
  const [activePane, setActivePane] = useState<"a" | "b" | "none">("a");
  const [split, setSplit] = useState(false);
  const [blocked, setBlocked] = useState(false);
  const [readOnly, setReadOnly] = useState(false);
  const scrollRefA = useRef<HTMLDivElement>(null);
  const workspaceRefA = useRef<HTMLDivElement>(null);
  const composerRefA = useRef<HTMLTextAreaElement>(null);
  const scrollRefB = useRef<HTMLDivElement>(null);
  const workspaceRefB = useRef<HTMLDivElement>(null);
  const composerRefB = useRef<HTMLTextAreaElement>(null);

  function insertIntoTextarea(
    ref: React.RefObject<HTMLTextAreaElement | null>,
    setter: React.Dispatch<React.SetStateAction<string>>,
    quote: string,
  ): boolean {
    const el = ref.current;
    if (!el || el.disabled) return false;
    const plan = planPromptQuoteInsertion(el.value, quote);
    if (!plan) return false;
    flushSync(() => setter(plan.text));
    el.focus();
    el.setSelectionRange(plan.caret, plan.caret);
    return true;
  }

  useEffect(() => {
    (window as unknown as Record<string, unknown>).selectionCommentsFixture = {
      setSession: (id: string) => flushSync(() => setSessionId(id)),
      setActivePane: (pane: "a" | "b" | "none") => flushSync(() => setActivePane(pane)),
      setSplit: (value: boolean) => flushSync(() => setSplit(value)),
      setBlocked: (value: boolean) => flushSync(() => setBlocked(value)),
      setReadOnly: (value: boolean) => flushSync(() => setReadOnly(value)),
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
        const markdown = selectedMarkdown(window.getSelection(), scrollRefA.current!);
        return markdown === null ? null : { markdown };
      },
      triggerContextMenuQuote: (pane: "a" | "b" = "a") => {
        (pane === "a" ? workspaceRefA : workspaceRefB).current?.dispatchEvent(new CustomEvent(quoteSelectionEvent));
      },
      snapshot: () => ({
        sessionId,
        composerText,
        secondComposerText,
        caretA: composerRefA.current ? [composerRefA.current.selectionStart, composerRefA.current.selectionEnd] : null,
        caretB: composerRefB.current ? [composerRefB.current.selectionStart, composerRefB.current.selectionEnd] : null,
        focusedId: document.activeElement?.id ?? null,
        pillVisible: !!workspaceRefA.current?.querySelector(".selection-comment-pill"),
        pillHasQuote: !!workspaceRefA.current?.querySelector(".selection-comment-pill-primary"),
        pillHasCopy: !!workspaceRefA.current?.querySelector(".selection-comment-pill-copy"),
        windowEscapes: state.windowEscapes,
        copied: [...state.copied],
      }),
    };
  }, [sessionId, composerText, secondComposerText]);

  return (
    <div style={{ display: "flex", height: "100vh", width: "100vw", background: "var(--bg)" }}>
      <EditMenu quote={workspace => { workspace.dispatchEvent(new CustomEvent(quoteSelectionEvent)); }} />
      <div
        id="pane-a"
        ref={workspaceRefA}
        className="session-workspace"
        data-active={activePane === "a"}
        onPointerDownCapture={() => setActivePane("a")}
        data-quote-target={!blocked && !readOnly ? "true" : undefined}
        style={{ display: "flex", flexDirection: "column", flex: "1 1 0", minWidth: 0, height: "100%" }}
      >
        <div className="session-timeline-area" style={{ position: "relative", flex: "1 1 0", display: "flex", minHeight: 0 }}>
          <div
            ref={scrollRefA}
            className="timeline-scroll"
            tabIndex={-1}
            style={{ flex: "1 1 auto", overflowY: "auto", padding: "24px 36px" }}
          >
            <div className="messages">
              <article className="message timeline-message message-user" data-row-offset="5" data-persisted-message="true">
                <div className="avatar" aria-hidden="true" />
                <div className="message-body">
                  <div className="message-heading"><span><strong>You</strong></span></div>
                  <MarkdownContent source={userMarkdown} timelineCodeBlocks />
                </div>
              </article>
              <article className="message timeline-message message-tool timeline-compact">
                <div className="avatar" aria-hidden="true" />
                <div className="message-body">
                  <div className="message-heading"><span><strong>Tool</strong></span></div>
                  <div className="timeline-inline-preview">
                    <MarkdownContent source="Compact tool output text" onOpenLink={null} />
                  </div>
                </div>
              </article>
              <article className="message timeline-message message-assistant" data-row-offset="10" data-persisted-message="true">
                <div className="avatar" aria-hidden="true" />
                <div className="message-body">
                  <div className="message-heading"><span><strong>Assistant</strong></span></div>
                  <MarkdownContent source={richAssistantMarkdown} timelineCodeBlocks />
                </div>
              </article>
            </div>
          </div>
          <SelectionCommentLayer
            sessionId={sessionId}
            scroll={scrollRefA}
            active={activePane === "a"}
            blocked={blocked}
            onQuote={readOnly ? null : quote => insertIntoTextarea(composerRefA, setComposerText, quote)}
          />
        </div>
        <div className="composer-region" style={{ padding: "8px 16px 12px", borderTop: "1px solid var(--line)" }}>
          <textarea
            id="fixture-composer"
            ref={composerRefA}
            value={composerText}
            onChange={event => setComposerText(event.target.value)}
            style={{ width: "100%", minHeight: 60 }}
          />
        </div>
      </div>
      {split && (
        <div
          id="pane-b"
          ref={workspaceRefB}
          className="session-workspace"
          data-active={activePane === "b"}
          onPointerDownCapture={() => setActivePane("b")}
          data-quote-target={!blocked && !readOnly ? "true" : undefined}
          style={{ display: "flex", flexDirection: "column", flex: "1 1 0", minWidth: 0, height: "100%", borderLeft: "1px solid var(--line)" }}
        >
          <div className="session-timeline-area" style={{ position: "relative", flex: "1 1 0", display: "flex", minHeight: 0 }}>
            <div
              ref={scrollRefB}
              className="timeline-scroll"
              tabIndex={-1}
              style={{ flex: "1 1 auto", overflowY: "auto", padding: "24px 36px" }}
            >
              <div className="messages">
                <article className="message timeline-message message-assistant" data-row-offset="20" data-persisted-message="true">
                  <div className="avatar" aria-hidden="true" />
                  <div className="message-body">
                    <div className="message-heading"><span><strong>Assistant</strong></span></div>
                    <MarkdownContent source={secondPaneMarkdown} timelineCodeBlocks />
                  </div>
                </article>
              </div>
            </div>
            <SelectionCommentLayer
              sessionId="session-b"
              scroll={scrollRefB}
              active={activePane === "b"}
              blocked={blocked}
              onQuote={readOnly ? null : quote => insertIntoTextarea(composerRefB, setSecondComposerText, quote)}
            />
          </div>
          <div className="composer-region" style={{ padding: "8px 16px 12px", borderTop: "1px solid var(--line)" }}>
            <textarea
              id="fixture-composer-b"
              ref={composerRefB}
              value={secondComposerText}
              onChange={event => setSecondComposerText(event.target.value)}
              style={{ width: "100%", minHeight: 60 }}
            />
          </div>
        </div>
      )}
    </div>
  );
}

const root = createRoot(document.getElementById("root")!);
root.render(<StrictMode><FixtureApp /></StrictMode>);
