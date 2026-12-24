import { createContext, useContext, useEffect, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore, type KeyboardEvent } from "react";
import { showToast } from "./appToaster";
import { DiagramViewer, type ExpandedDiagram } from "./DiagramViewer";
import { diagramAppearance, diagramColors, diagramPicture, diagrams } from "./diagrams";
import { takeKeyContextMenu } from "./keyContextMenu";
import { translate, formatLocale } from "./localization";
import { MarkdownLinkMenu, type LinkMenu } from "./MarkdownLinkMenu";
import { createMarkdownRenderer, equationCopy, expandableDiagram, followFootnote, localImageClass, markdownPending, toggleRenderedSource } from "./markdownBoundary";
import { loadMath } from "./math";
import type { MarkdownImage, MarkdownImages } from "./markdownImages";
import { markdownHrefKind, markdownLinkActivation, maximumMarkdownHrefLength, tooLongMarkdownHref, type MarkdownLinkScope } from "./markdownLinks";
import { isSessionContextKey } from "./sessionRowActions";
import { dressSessionLinks, SessionLinkHostContext, sessionLinkTarget, type SessionLinkInfo } from "./sessionLinks";
import { shellCommandOf } from "./terminal/shellBlocks";
import { appearanceKey, subscribeAppearance } from "./shellColors";
import { useShellLanguage } from "./shellLanguage";
import { inModalDialog, modalDialogOpen } from "./modalDialogs";
import { TimelineImageViewer } from "./TimelineImageStrip";
import { inlineImageSource } from "./timelineImages";
import type { WindowSize } from "./windowGeometry";
import { dressTaskReferences, taskReferenceAt, taskReferenceAttribute, TaskReferencesContext } from "./workItems/taskReferences";
import { dressSkillMentions } from "./skillMentions";
import { charts, vegaLiteAppearance, type ChartData, type ChartFile } from "./vegaLite/vegaLite";
import { TaskReferenceCard, taskReferenceCardId } from "./workItems/TaskReferenceCard";
import type { WorkItem } from "./workItems/workItems";

/**
 * Opens the links of the Markdown that the window shows: a page of the web in the system browser, a file of this
 * computer in the code editor. Null where nothing opens them (a window without a host): every link stays inert.
 */
export const MarkdownLinksContext = createContext<((address: string, scope: MarkdownLinkScope | null) => void) | null>(null);
/** Where the relative links of the texts below start from; null where a relative path names nothing. */
export const MarkdownLinkScopeContext = createContext<MarkdownLinkScope | null>(null);
/**
 * Reads the pictures of the disk that the Markdown names, for the window to draw them in the text. Null where
 * nothing reads them (a window without a host): such a picture stays a link to its file.
 */
export const MarkdownImagesContext = createContext<MarkdownImages | null>(null);
/**
 * Reads a data file that a chart of the Markdown names (`"data": {"url": "out/results.csv"}`), below the folder of the
 * session or of the document of the text (see `markdownLinks.chartData` of the host). Null where nothing reads them: a
 * chart that names a file is refused.
 */
export const MarkdownChartDataContext = createContext<((path: string, scope: MarkdownLinkScope) => Promise<ChartFile>) | null>(null);
/**
 * Pastes the commands of a code block of a shell in a terminal of the session or the project of the text, without running them.
 * Null where the window opens no terminal: the blocks have no such button.
 */
export const TerminalPasteContext = createContext<((commands: string, scope: MarkdownLinkScope) => void) | null>(null);

// A drawn picture opens its window by a click or Enter alone; with a modifier, or by the middle button, its link opens the file.
const opensPicture = (event: MouseEvent | globalThis.KeyboardEvent) => !event.ctrlKey && !event.metaKey && !event.shiftKey
  && (event.type === "click" || event.type === "keydown");

type ViewedPicture = Readonly<{ address: string; title: string; image: MarkdownImage; size: WindowSize | null; origin: HTMLElement; web: boolean }>;

/**
 * A text of Markdown, rendered through the sanitizing boundary. A message breaks its lines where its text does;
 * a `document` (a file, the instructions of a skill) is wrapped in its source, and its lines follow each other.
 */
export function MarkdownContent({ source, timelineCodeBlocks = false, document: asDocument = false, userMessage = false, sourceLines = false, onOpenLink, webImages = null, skillMentions }: {
  source: string; timelineCodeBlocks?: boolean; document?: boolean;
  /** Preserve literal HTML in a user's message without changing its Markdown or source. */
  userMessage?: boolean;
  /**
   * What draws the images of the web the text shows (the text of a tracker, whose host reads them with its sign-in):
   * they are links marked as pictures, drawn once read. Without it an image of the web is its alternative text.
   */
  webImages?: MarkdownImages | null;
  /** Each block says which lines of `source` it comes from, in `data-source-lines` (read with `sourceBlocks` of `markdownSourceLines`). */
  sourceLines?: boolean;
  /** What opens a link, instead of the opener of the window ({@link MarkdownLinksContext}); null leaves every link inert. */
  onOpenLink?: ((address: string) => void) | null;
  /** The skills the host gave the model with this prompt: their `/name` in the text are shown as skills. */
  skillMentions?: readonly string[];
}) {
  const opener = useContext(MarkdownLinksContext);
  const scope = useContext(MarkdownLinkScopeContext);
  const openLink = onOpenLink !== undefined ? onOpenLink : opener && ((address: string) => opener(address, scope));
  // The blocks of a shell paste their commands in a terminal of the session or the project of the text; a text whose links are inert
  // (the preview of a folded row) has no such button.
  const pasteInTerminal = useContext(TerminalPasteContext);
  const terminalScope = pasteInTerminal && onOpenLink !== null && scope && (scope.sessionId || scope.projectId) ? scope : null;
  const terminalBlocks = terminalScope !== null;
  // The renderer is made once for a language: the titles of the alerts are in it.
  const { locale } = useShellLanguage();
  const render = useMemo(() => createMarkdownRenderer(window, { note: translate(locale, "Note"), tip: translate(locale, "Tip"),
    important: translate(locale, "Important"), warning: translate(locale, "Warning"), caution: translate(locale, "Caution"), copy: translate(locale, "Copy"), pasteInTerminal: translate(locale, "Paste in terminal"),
    notDrawn: translate(locale, "Not drawn as a diagram:"), copyLatex: translate(locale, "Copy LaTeX"), copyMathMl: translate(locale, "Copy MathML"),
    footnotes: translate(locale, "Footnotes"), footnote: translate(locale, "Footnote"), backToReference: translate(locale, "Back to reference"),
    source: translate(locale, "Source"), preview: translate(locale, "Preview"), showSource: translate(locale, "Show the source or the drawing"),
    expandDiagram: translate(locale, "Expand the diagram"), notCharted: translate(locale, "Not drawn as a chart:"), expandChart: translate(locale, "Expand the chart") }), [locale]);
  // A drawn diagram opens in a window of its own, where it can be zoomed; not from a text whose links are inert (the preview of a folded row).
  const expandableDiagrams = onOpenLink !== null;
  // Diagrams are drawn on the side, in the window's font, then found by the next render; they take the colors of the theme from the stylesheet.
  const appearance = useSyncExternalStore(subscribeAppearance, appearanceKey);
  // The charts read their data files below the folder of the session or of the document of the text, and nowhere else.
  const readChartData = useContext(MarkdownChartDataContext);
  const chartScope = scope && (scope.sessionId || scope.projectId) ? scope : null;
  const chartScopeKey = chartScope ? JSON.stringify([chartScope.sessionId ?? null, chartScope.projectId ?? null, chartScope.directory ?? null]) : null;
  const chartData = useMemo<ChartData | null>(() => readChartData && chartScope && chartScopeKey
    ? { key: chartScopeKey, read: path => readChartData(path, chartScope) } : null, [readChartData, chartScopeKey]);
  const [drawn, setDrawn] = useState(0);
  const rendered = useMemo(() => {
    const pending = markdownPending();
    return { html: render(source, timelineCodeBlocks, pending, { document: asDocument, userMessage, sourceLines, webImages: !!webImages, terminalBlocks, expandableDiagrams, chartData }), pending };
  }, [render, source, timelineCodeBlocks, asDocument, userMessage, sourceLines, !!webImages, terminalBlocks, expandableDiagrams, chartData, appearance, drawn]);
  const html = rendered.html;
  useEffect(() => {
    const { diagrams: undrawn, charts: uncharted, math } = rendered.pending;
    if (!undrawn.length && !uncharted.length && !math) return;
    let current = true;
    // Formulas wait only for KaTeX, which loads once for the whole window.
    if (math) void loadMath().then(() => { if (current) setDrawn(value => value + 1); }, () => { /* Not loaded: the formulas stay as written. */ });
    // Text still being written changes before this fires, so only settled text is drawn.
    const timer = undrawn.length || uncharted.length ? setTimeout(() => {
      const look = diagramAppearance(), chartLook = uncharted.length ? vegaLiteAppearance() : null;
      void Promise.all([...undrawn.map(text => diagrams.draw(text, look)), ...uncharted.map(text => charts.draw(text, chartLook!, chartData))])
        .then(() => { if (current) setDrawn(value => value + 1); });
    }, 200) : undefined;
    return () => { current = false; clearTimeout(timer); };
  }, [rendered]);
  // React compares this prop by identity. Equivalent persisted refreshes must not
  // replace focused code DOM, its selection or its inner scroll position.
  const codeMarkup = useMemo(() => ({ __html: html }), [html]);
  // The pictures of the disk are drawn in the links the renderer made for them, once read; a text rendered again
  // draws the ones already read before it is painted. A picture that cannot be read stays a link to its file, and
  // a text whose links are inert (the preview of a folded row) draws none.
  const windowImages = useContext(MarkdownImagesContext);
  const images = onOpenLink === null ? null : windowImages;
  const content = useRef<HTMLDivElement>(null);
  const drawnPictures = useRef(new WeakMap<HTMLImageElement, MarkdownImage>());
  const [viewing, setViewing] = useState<ViewedPicture | null>(null);
  const [diagram, setDiagram] = useState<Readonly<{ diagram: ExpandedDiagram; origin: HTMLElement }> | null>(null);
  useLayoutEffect(() => {
    const element = content.current;
    const web = onOpenLink === null ? null : webImages;
    if (!images && !web || !element) return;
    let current = true;
    for (const picture of Array.from(element.querySelectorAll<HTMLImageElement>(`a[href] > img.${localImageClass}`))) {
      const address = picture.parentElement!.getAttribute("href")!;
      const kind = markdownHrefKind(address);
      const reader = kind === "file" ? images : kind === "web" ? web : null;
      if (!reader) continue;
      const draw = (image: MarkdownImage | null) => {
        if (!current || !image || !picture.isConnected) return;
        drawnPictures.current.set(picture, image);
        // An image the browser cannot decode leaves its link as it was.
        picture.onerror = () => { picture.removeAttribute("src"); drawnPictures.current.delete(picture); };
        picture.src = image.url;
      };
      const known = reader.peek(address, scope);
      if (known !== undefined) draw(known);
      else void reader.load(address, scope).then(draw, () => { /* Not drawn: the link stays. */ });
    }
    return () => { current = false; };
  }, [codeMarkup, images, webImages, onOpenLink, scope]);
  // The code spans that name a task of the project of the text are chips: a card says what the task is while the
  // pointer or the focus is on one, and a click or Enter opens it in the Work items page. Not in a text whose links
  // are inert (the preview of a folded row).
  const windowTasks = useContext(TaskReferencesContext);
  const tasks = onOpenLink === null ? null : windowTasks;
  const [taskCard, setTaskCard] = useState<Readonly<{ item: WorkItem; anchor: HTMLElement }> | null>(null);
  useLayoutEffect(() => {
    const element = content.current;
    if (!element) return;
    dressTaskReferences(element, tasks && (text => tasks.find(scope, text)),
      item => translate(locale, "Task {id}: {title}", { id: item.shortId ?? item.id, title: item.title }));
    // A card stays while its chip does: a text written again replaces its chips.
    setTaskCard(current => current && current.anchor.isConnected && current.anchor.hasAttribute(taskReferenceAttribute) ? current : null);
  }, [codeMarkup, tasks, scope, locale]);
  const shownSkills = skillMentions?.join("\n") ?? "";
  useLayoutEffect(() => {
    const element = content.current;
    if (element && (shownSkills || element.querySelector("[data-skill-mention]")))
      dressSkillMentions(element, new Set(shownSkills ? shownSkills.toLowerCase().split("\n") : []));
  }, [codeMarkup, shownSkills]);
  // The links to a session are chips that say what it is doing (`[title](session:<id>)`), and open it, at the message
  // they name. Not in a text whose links are inert.
  const windowSessions = useContext(SessionLinkHostContext);
  const sessions = onOpenLink === null ? null : windowSessions;
  useLayoutEffect(() => {
    const element = content.current;
    if (!element) return;
    const state = (info: SessionLinkInfo) => translate(locale, info.state === "running" ? "Running" : info.state === "archived" ? "Archived" : "Idle");
    const time = (value: string | null) => {
      const date = value ? new Date(value) : null;
      return date && !Number.isNaN(date.getTime()) ? date.toLocaleString(formatLocale(locale), { dateStyle: "medium", timeStyle: "short" }) : "—";
    };
    dressSessionLinks(element, sessions && (id => sessions.describe(id)), (target, info) => !info
      ? translate(locale, "Unknown session {id}", { id: target.sessionId })
      : info.scope ? translate(locale, "Session {title}: {state}, in {scope}, last active {time}", { title: info.title, state: state(info), scope: info.scope, time: time(info.updatedAt) })
      : translate(locale, "Session {title}: {state}, last active {time}", { title: info.title, state: state(info), time: time(info.updatedAt) }));
  }, [codeMarkup, sessions, locale]);
  // Follows a link of the text: a session in the window, anything else with the opener of the links.
  const follow = (address: string) => {
    const session = sessionLinkTarget(address);
    if (session) sessions?.open(session);
    else openLink?.(address);
  };
  useEffect(() => {
    if (!taskCard) return;
    const { anchor } = taskCard;
    anchor.setAttribute("aria-describedby", taskReferenceCardId);
    // The card stays where it was placed: a scroll puts it away.
    const hide = () => setTaskCard(null);
    window.addEventListener("scroll", hide, true);
    window.addEventListener("resize", hide);
    return () => { anchor.removeAttribute("aria-describedby"); window.removeEventListener("scroll", hide, true); window.removeEventListener("resize", hide); };
  }, [taskCard]);
  function showTaskCard(target: EventTarget | null) {
    const anchor = tasks ? taskReferenceAt(target, content.current) : null;
    const item = anchor && tasks!.find(scope, anchor.textContent ?? "");
    setTaskCard(current => !anchor || !item ? null : current?.anchor === anchor && current.item === item ? current : { item, anchor });
  }
  function hideTaskCard(next: EventTarget | null) {
    if (!(next instanceof Node) || !taskCard?.anchor.contains(next)) setTaskCard(null);
  }
  function openTask(target: EventTarget): boolean {
    const anchor = tasks ? taskReferenceAt(target, content.current) : null;
    const item = anchor && tasks!.find(scope, anchor.textContent ?? "");
    if (!item || anchor.closest("[inert], [hidden]") || modalDialogOpen() && !inModalDialog(anchor)) return false;
    setTaskCard(null);
    tasks!.open(item);
    return true;
  }
  const focusAgain = (origin: HTMLElement | undefined) => {
    if (origin) requestAnimationFrame(() => { if (origin.isConnected && !origin.closest("[inert], [hidden]")) origin.focus(); });
  };
  function closeViewer() {
    const origin = viewing?.origin;
    setViewing(null);
    focusAgain(origin);
  }
  function closeDiagram() {
    const origin = diagram?.origin;
    setDiagram(null);
    focusAgain(origin);
  }
  // The Expand button of a drawn diagram opens it in its window.
  function expandDiagram(target: Element): boolean {
    const found = expandableDiagrams ? expandableDiagram(target) : null;
    if (!found) return false;
    const { drawing, source, chart } = found;
    // A chart draws the color behind it; a diagram takes it from the page.
    const background = diagramColors(drawing).variables["--pele-bg"] ?? getComputedStyle(drawing.parentElement!).backgroundColor;
    setDiagram({ diagram: { picture: diagramPicture(drawing), source, background, chart },
      origin: target.closest<HTMLElement>("button") ?? drawing.parentElement! });
    return true;
  }

  function scrollCode(event: KeyboardEvent<HTMLDivElement>) {
    if (event.defaultPrevented || event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
    const code = (event.target as Element).closest<HTMLElement>("pre.timeline-code");
    if (!code || !event.currentTarget.contains(code)) return;
    const line = parseFloat(getComputedStyle(code).lineHeight);
    const page = Math.max(line, code.clientHeight - line);
    const maximum = code.scrollHeight - code.clientHeight;
    let top = code.scrollTop;
    switch (event.key) {
      case "ArrowUp": top -= line; break;
      case "ArrowDown": top += line; break;
      case "ArrowLeft": case "ArrowRight": break; // Wrapped code has no horizontal viewport to move.
      case "PageUp": top -= page; break;
      case "PageDown": case " ": top += page; break;
      case "Home": top = 0; break;
      case "End": top = maximum; break;
      default: return;
    }
    // Keyboard navigation belongs to the focused code region even at its boundary.
    // Tab and selection/Copy modifiers retain their native behavior.
    event.preventDefault();
    code.scrollTop = Math.max(0, Math.min(maximum, top));
  }

  function activateLink(event: { target: EventTarget; currentTarget: HTMLDivElement; nativeEvent: MouseEvent | globalThis.KeyboardEvent;
    preventDefault(): void; defaultPrevented: boolean }) {
    const target = event.target instanceof Element ? event.target : null;
    // Enter on the renderer's Copy button must still produce its native click, even inside an authored anchor.
    if (event.nativeEvent.type === "keydown" && target?.closest("button.markdown-copy, button.markdown-terminal")) return;
    const link = target?.closest("a");
    if (!link || !event.currentTarget.contains(link)) return;
    const activate = !event.defaultPrevented && markdownLinkActivation(event.nativeEvent);
    event.preventDefault(); // Never navigate the WebView, including ungranted and unsupported gestures.
    // A link of the page under a modal dialog is not followed; one of the dialog is.
    if (!activate || !link.isConnected || link.closest('[inert], [hidden]')
      || target?.closest("button") || modalDialogOpen() && !inModalDialog(link)) return;
    const address = link.getAttribute("href"); // Read the sanitized literal, not the browser-resolved property.
    if (!address) return;
    const session = sessionLinkTarget(address);
    if (session) { sessions?.open(session); return; }
    if (!markdownHrefKind(address)) {
      const length = openLink ? tooLongMarkdownHref(address) : null;
      if (length !== null) showToast({ intent: "warning", icon: "warning-sign", timeout: 12_000,
        message: translate(locale, "This link is too long to open: it has {length} characters, and the limit is {limit}.", { length, limit: maximumMarkdownHrefLength }),
        action: { text: translate(locale, "Copy address"), onClick: () => void navigator.clipboard?.writeText(address).catch(() => { /* The clipboard is unavailable: nothing was copied. */ }) } }, "markdown-link-too-long");
      return;
    }
    const picture = link.querySelector<HTMLImageElement>(`:scope > img.${localImageClass}[src]`);
    const image = picture && drawnPictures.current.get(picture);
    if (picture && image && opensPicture(event.nativeEvent)) {
      setViewing({ address, title: picture.alt || image.path, image, origin: link, web: markdownHrefKind(address) === "web",
        size: picture.naturalWidth ? { width: picture.naturalWidth, height: picture.naturalHeight } : null });
      return;
    }
    openLink?.(address);
  }
  // The menu of a link that can be followed. A link in a selected text keeps the menu of the system, which copies the text.
  const [linkMenu, setLinkMenu] = useState<LinkMenu | null>(null);
  // Whether a text was selected as the button that opens a menu went down: WebKit on macOS selects the word or the link
  // under the pointer itself before the menu opens, which is no selection of the user's.
  const selectedBeforeMenu = useRef<boolean | null>(null);
  function openLinkMenu(target: EventTarget, at?: LinkMenu["at"]): boolean {
    const link = target instanceof Element ? target.closest("a") : null;
    if (!link || !content.current?.contains(link) || link.closest("[inert], [hidden]") || modalDialogOpen() && !inModalDialog(link)) return false;
    const selection = window.getSelection();
    const selected = selectedBeforeMenu.current ?? (selection && !selection.isCollapsed);
    selectedBeforeMenu.current = null;
    if (selected && selection && !selection.isCollapsed && selection.containsNode(link, true)) return false;
    const address = link.getAttribute("href");
    if (!address || (sessionLinkTarget(address) ? !sessions : !openLink || !markdownHrefKind(address))) return false;
    setLinkMenu({ address, anchor: link, at });
    return true;
  }
  // The button of a code block copies the text of that block, as it is written, and says so for a moment.
  // The buttons of a displayed equation copy its LaTeX or its MathML.
  function copyCode(event: { target: EventTarget }) {
    const equation = (event.target as Element).closest<HTMLElement>("button.markdown-math-copy");
    const button = equation ?? (event.target as Element).closest<HTMLElement>("button.markdown-copy");
    const code = equation ? equationCopy(equation) : button?.parentElement?.querySelector(":scope > code")?.textContent?.replace(/\n$/, "");
    if (!button || code === null || code === undefined) return;
    void navigator.clipboard?.writeText(code).then(() => {
      button.setAttribute("data-copied", "true");
      window.setTimeout(() => button.removeAttribute("data-copied"), 1400);
    }, () => { /* The clipboard is unavailable: nothing was copied and nothing changes. */ });
  }
  // The button of a block of a shell pastes its commands, without the prompts of a transcript, and says so for a moment.
  function pasteCode(event: { target: EventTarget }): boolean {
    const button = event.target instanceof Element ? event.target.closest<HTMLElement>("button.markdown-terminal") : null;
    const pre = button?.parentElement;
    const code = pre?.querySelector(":scope > code")?.textContent;
    if (!button || !pre || code === null || code === undefined || !pasteInTerminal || !terminalScope) return false;
    const commands = shellCommandOf(pre.getAttribute("data-language"), code);
    if (!commands.trim()) return true;
    pasteInTerminal(commands, terminalScope);
    button.setAttribute("data-pasted", "true");
    window.setTimeout(() => button.removeAttribute("data-pasted"), 1400);
    return true;
  }
  return <><div className="markdown-content" ref={content} onClick={event => {
    const handled = event.defaultPrevented;
    // A chip is opened by a click alone: a click that ends a selection of its text keeps the selection.
    if (!handled && window.getSelection()?.isCollapsed !== false && openTask(event.target)) return;
    activateLink(event);
    if (!handled && event.target instanceof Element && (followFootnote(event.target) || expandDiagram(event.target) || toggleRenderedSource(event.target))) return;
    if (!handled && !pasteCode(event)) copyCode(event); // Our navigation suppression must not swallow Copy inside an anchor.
  }} onAuxClick={activateLink}
    onPointerDownCapture={event => { if (event.button === 2) selectedBeforeMenu.current = window.getSelection()?.isCollapsed === false; }}
    onContextMenu={event => { if (!event.defaultPrevented && openLinkMenu(event.target, { x: event.clientX, y: event.clientY })) event.preventDefault(); }}
    onPointerOver={event => showTaskCard(event.target)} onPointerOut={event => hideTaskCard(event.relatedTarget)}
    onFocus={event => showTaskCard(event.target)} onBlur={event => hideTaskCard(event.relatedTarget)}
    onKeyDown={event => {
      if (event.key === "Escape" && taskCard) setTaskCard(null);
      if (event.key === "Enter" && !event.defaultPrevented && openTask(event.target)) { event.preventDefault(); return; }
      if (event.key === "Enter") activateLink(event);
      if (isSessionContextKey(event.key, event.shiftKey, event.nativeEvent.isComposing || event.nativeEvent.keyCode === 229, false) && openLinkMenu(event.target)) {
        event.preventDefault();
        takeKeyContextMenu();
      }
      if (timelineCodeBlocks) scrollCode(event);
    }} dangerouslySetInnerHTML={codeMarkup} />
    {linkMenu && (openLink || sessions) && <MarkdownLinkMenu key={linkMenu.address} menu={linkMenu} scope={scope} onOpen={follow}
      onClose={() => queueMicrotask(() => setLinkMenu(value => value === linkMenu ? null : value))} />}
    {viewing && <TimelineImageViewer images={[{ index: 0, title: viewing.title, mediaType: null }]}
      source={inlineImageSource(viewing.image.path, [viewing.image])} index={0} initialSize={viewing.size} onIndex={() => { /* One picture. */ }}
      onClose={closeViewer} file={viewing.web ? undefined : { path: viewing.image.path, platform: images?.platform ?? null,
        onReveal: images ? () => images.reveal(viewing.address, scope) : undefined }} />}
    {diagram && <DiagramViewer diagram={diagram.diagram} onClose={closeDiagram} />}
    {taskCard && <TaskReferenceCard item={taskCard.item} anchor={taskCard.anchor} />}
  </>;
}
