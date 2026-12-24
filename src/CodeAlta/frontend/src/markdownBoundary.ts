import createDOMPurify from "dompurify";
import { isShellLanguage } from "./terminal/shellBlocks";
import { highlightCode } from "./codeHighlight";
import { diagramAppearance, diagrams, type DiagramAppearance } from "./diagrams";
import { charts, isVegaLiteLanguage, vegaLiteAppearance, type ChartAppearance, type ChartData } from "./vegaLite/vegaLite";
import { loadedMath } from "./math";
import { containerAttribute, containerInfoAttribute, createMarkdownParser, fileName, footnoteAttribute, frontMatterEntries, frontMatterLineCount, splitFrontMatter } from "./markdown";
import { markdownHrefTarget } from "./markdownLinks";
import { sessionLinkTarget } from "./sessionLinks";
import { displayMathAttribute, mathAttribute } from "./markdownMath";
import { sourceLinesAttribute } from "./markdownSourceLines";

/** The alerts of GitHub: a quote whose first line is `[!NOTE]`, `[!TIP]`, `[!IMPORTANT]`, `[!WARNING]` or `[!CAUTION]`. */
export const alertKinds = ["note", "tip", "important", "warning", "caution"] as const;
export type AlertKind = typeof alertKinds[number];
/** The titles of the alerts, in the language of the window. */
export type MarkdownLabels = Readonly<Record<AlertKind, string> & {
  /** What the button of a code block says it does. */ copy?: string;
  /** What the button of a code block of a shell that pastes it in a terminal says it does. */ pasteInTerminal?: string;
  /** What the note under a `mermaid` block that could not be drawn says before its reason. */ notDrawn?: string;
  /** What the note under a `vega-lite` block that could not be drawn says before its reason. */ notCharted?: string;
  /** What the buttons of a displayed equation say they do. */ copyLatex?: string; copyMathMl?: string;
  /** The name of the notes at the end of a text, and what a reference and the way back from a note say before their number. */
  footnotes?: string; footnote?: string; backToReference?: string;
  /** What the button of a drawn block (a diagram, an equation) says: its source, or its drawing again, and what it does. */
  source?: string; preview?: string; showSource?: string;
  /** What the button of a drawn diagram that opens it in a window of its own says it does. */ expandDiagram?: string;
  /** What the button of a drawn chart that opens it in a window of its own says it does. */ expandChart?: string;
}>;
const englishLabels: MarkdownLabels = { note: "Note", tip: "Tip", important: "Important", warning: "Warning", caution: "Caution", copy: "Copy", pasteInTerminal: "Paste in terminal",
  notDrawn: "Not drawn as a diagram:", copyLatex: "Copy LaTeX", copyMathMl: "Copy MathML",
  footnotes: "Footnotes", footnote: "Footnote", backToReference: "Back to reference",
  source: "Source", preview: "Preview", showSource: "Show the source or the drawing", expandDiagram: "Expand the diagram",
  notCharted: "Not drawn as a chart:", expandChart: "Expand the chart" };

/**
 * Shows the source of a drawn block (a diagram, a displayed equation) in place of its drawing, or the drawing again,
 * when the element is in its Source button; false otherwise.
 */
export function toggleRenderedSource(target: Element): boolean {
  const button = target.closest<HTMLElement>("button.markdown-source-toggle");
  const block = button?.parentElement?.parentElement;
  if (!button || !block?.classList.contains("markdown-rendered")) return false;
  const showing = !block.hasAttribute("data-source");
  block.toggleAttribute("data-source", showing);
  for (const child of Array.from(block.children) as HTMLElement[]) {
    if (!child.classList.contains("markdown-block-tools")) child.hidden = child.tagName === "PRE" ? !showing : showing;
  }
  button.setAttribute("aria-pressed", String(showing));
  button.textContent = button.getAttribute(showing ? "data-preview-label" : "data-source-label");
  return true;
}

/**
 * The drawing and the text (Mermaid, or the Vega-Lite spec of a chart) of the diagram whose Expand button holds the element,
 * while it is shown; null otherwise.
 */
export function expandableDiagram(target: Element): Readonly<{ drawing: SVGSVGElement; source: string; chart: boolean }> | null {
  const button = target.closest<HTMLElement>("button.markdown-diagram-expand");
  const block = button?.parentElement?.parentElement;
  if (!button || !block?.classList.contains("markdown-rendered") || block.hasAttribute("data-source")) return null;
  const drawing = block.querySelector<SVGSVGElement>(":scope > .markdown-diagram > svg");
  const source = block.querySelector(":scope > pre > code")?.textContent?.replace(/\n$/, "");
  return drawing && source !== undefined ? { drawing, source, chart: drawing.parentElement!.classList.contains("markdown-chart") } : null;
}

/**
 * Moves from a reference to its note, or from a note back to its reference, in the same text, and shows where it
 * arrived for a moment. False when the element is in no footnote button.
 */
export function followFootnote(target: Element): boolean {
  const button = target.closest("button.markdown-footnote-ref, button.markdown-footnote-back");
  const content = button?.closest(".markdown-content");
  const number = button?.getAttribute(footnoteAttribute);
  if (!button || !content || !number || !/^\d{1,4}$/.test(number)) return false;
  const toNote = button.classList.contains("markdown-footnote-ref");
  const destination = toNote ? content.querySelector<HTMLElement>(`li[${footnoteAttribute}="note-${number}"]`)
    : content.querySelector<HTMLElement>(`button.markdown-footnote-ref[${footnoteAttribute}="${number}"]`);
  if (!destination) return true;
  destination.scrollIntoView({ block: "nearest" });
  const shown = toNote ? destination : destination.parentElement ?? destination;
  shown.setAttribute("data-flash", "");
  shown.ownerDocument.defaultView?.setTimeout(() => shown.removeAttribute("data-flash"), 1200);
  (toNote ? destination.querySelector<HTMLElement>("button.markdown-footnote-back") : destination)?.focus({ preventScroll: true });
  return true;
}

/**
 * What a render could not draw yet: the texts of the `mermaid` blocks to draw, the texts of the `vega-lite` blocks to draw
 * (or whose files to read again), and whether its formulas wait for the math library (`loadMath`). The owner draws or
 * loads them, then renders again.
 */
export type MarkdownPending = { diagrams: string[]; charts: string[]; math: boolean };

/** A new, empty {@link MarkdownPending}. */
export const markdownPending = (): MarkdownPending => ({ diagrams: [], charts: [], math: false });

/**
 * What a button of a displayed equation copies: its LaTeX between `$$` lines, or its MathML (which Word pastes as an
 * equation); null when the element is no such button or the equation is not drawn.
 */
export function equationCopy(button: Element): string | null {
  const block = button.closest(".markdown-math-block");
  const kind = button.closest("button.markdown-math-copy")?.getAttribute("data-copy");
  if (!block || !kind) return null;
  if (kind === "mathml") return block.querySelector(".katex-mathml math")?.outerHTML ?? null;
  const tex = block.querySelector('annotation[encoding="application/x-tex"]')?.textContent;
  return tex ? `$$\n${tex.trim()}\n$$` : null;
}

// A text whose formulas define macros is drawn whole each time: a formula depends on the ones before it.
const definesMacros = /\\(?:newcommand|renewcommand|providecommand|def|gdef|edef|xdef|let|DeclareMathOperator)(?![a-zA-Z])/;
// The formulas a renderer keeps drawn, so that a message being written draws only its new one.
const formulaCapacity = 512;

/** The image of the renderer in a link to a picture of the disk, without a source until the window draws it. */
export const localImageClass = "markdown-local-image";
/** What such a link shows while its picture is not drawn: the alternative text of the picture. */
export const localImageAltClass = "markdown-local-image-alt";
// What the parser writes on a link to a picture of the disk (see `createMarkdownParser`).
const fileImageAttribute = "data-file-image";

/**
 * How a text is rendered: a document is a file or a text written as one, whose lines are wrapped in its source.
 * With `sourceLines`, each block says which lines of the text it comes from, in `data-source-lines` (see `markdownSourceLines`).
 */
export type MarkdownRenderOptions = Readonly<{ document?: boolean; sourceLines?: boolean;
  /** A user's message keeps HTML and generic type arguments as text, while still rendering Markdown. */
  userMessage?: boolean;
  /** Whether a code block of a shell has a button that pastes its commands in a terminal: where the window can open one. */
  terminalBlocks?: boolean;
  /** Whether the images of the web are links marked as pictures, as those of the disk: the text of a tracker, whose host reads its images. */
  webImages?: boolean;
  /** Whether a drawn diagram has a button that opens it in a window of its own (`expandableDiagram`): where the window can open one. */
  expandableDiagrams?: boolean;
  /** Where the charts of the text read the data files they name; without it, a chart that names a file is refused. */
  chartData?: ChartData | null }>;

/**
 * Instance-owned browser boundary; parser output must never bypass this sanitizer. Its diagrams are those drawn
 * for `appearance`, and its charts those drawn for `chartAppearance`: the window's, or one no wider than a phone.
 */
export function createMarkdownRenderer(view: Window & typeof globalThis, labels: MarkdownLabels = englishLabels,
  appearance: () => DiagramAppearance = () => diagramAppearance(), chartAppearance: () => ChartAppearance = () => vegaLiteAppearance()) {
  // A link to a file is one that the Markdown of the text wrote (`[name](path)`): the parsers mark theirs with
  // a value that no text knows. An `<a>` written in HTML opens a page of the web, and nothing else.
  const fileLinkMark = view.crypto?.randomUUID?.() ?? `${Math.random()}${Math.random()}`;
  const fileLinks = new WeakSet<Node>();
  // The placeholders of the parser (formulas) carry a mark of their own, which no text knows either.
  const placeholderMark = view.crypto?.randomUUID?.() ?? `${Math.random()}${Math.random()}`;
  // Most rows use only one mode. Create just the parsers this renderer needs.
  const parsers: Partial<Record<"message" | "userMessage" | "document", ReturnType<typeof createMarkdownParser>>> = {};
  // The formulas drawn by this renderer, most recently used last.
  const drawnFormulas = new Map<string, string>();
  // The lines of a block are the parser's when they carry the mark of the render being sanitized, which no text knows:
  // they are kept without it. Any other `data-source-lines`, written in HTML, is removed.
  const randomMark = () => view.crypto?.randomUUID?.() ?? `${Math.random()}${Math.random()}`;
  let sourceLinesMark: string | null = null;
  const ownSourceLines = (value: string) => {
    const lines = sourceLinesMark !== null && value.startsWith(`${sourceLinesMark}:`) ? value.slice(sourceLinesMark.length + 1) : null;
    return lines !== null && /^\d{1,9}-\d{1,9}$/.test(lines) ? lines : null;
  };
  const purifier = createDOMPurify(view);
  const tags = ["p", "br", "hr", "h1", "h2", "h3", "h4", "h5", "h6", "blockquote", "pre", "code",
    "ul", "ol", "li", "dl", "dt", "dd", "strong", "em", "s", "del", "b", "i", "u", "sub", "sup", "kbd", "samp", "var",
    "abbr", "a", "span", "div", "table", "caption", "thead", "tbody", "tfoot", "tr", "th", "td", "details", "summary"];
  purifier.addHook("uponSanitizeElement", node => {
    if (node.nodeName === "A" && (node as Element).getAttribute("data-file-link") === fileLinkMark) fileLinks.add(node);
  });
  // A picture of the disk that the Markdown names is such a link, marked as a picture too: it keeps `data-file-image`
  // without the mark, for `dressFileImages` alone. An `<img>` and a `data-file-image` written in HTML are removed.
  purifier.addHook("uponSanitizeAttribute", (node, data) => {
    const tag = node.nodeName.toLowerCase();
    const { attrName: name, attrValue: value } = data;
    // The target of a link is a page of the web or, for a link of the Markdown, a file of this computer. The
    // sanitizer has a rule of its own for an address, which knows neither a drive nor `file:`: what this
    // boundary accepts is kept as it is. A target too long to open stays a link too: following it says why it
    // does not open, and offers the address, which the text may show nowhere else. A link to a session
    // (`session:<id>`) is kept too: the window opens that session, never the WebView.
    const kind = name === "href" && tag === "a" ? markdownHrefTarget(value) : null;
    const link = kind === "web" || kind === "file" && fileLinks.has(node) || name === "href" && tag === "a" && sessionLinkTarget(value) !== null;
    if (link) data.forceKeepAttr = true;
    const lines = name === sourceLinesAttribute ? ownSourceLines(value) : null;
    if (lines !== null) data.attrValue = lines;
    // The mark is the parser's, which no text knows: a picture of the disk, or of the web where the render asks for it.
    const image = name === fileImageAttribute && tag === "a" && value === fileLinkMark;
    if (image) data.attrValue = "";
    // A formula of the parser keeps its attribute, without the mark: one written in HTML is text.
    const formula = (name === mathAttribute || name === displayMathAttribute) && (tag === "span" || tag === "div") && value === placeholderMark;
    if (formula) data.attrValue = "";
    // A footnote of the parser keeps what it is (`ref-N`, `notes`, `note-N`), without the mark.
    const footnote = name === footnoteAttribute && value.startsWith(`${placeholderMark}:`) ? value.slice(placeholderMark.length + 1) : null;
    const ownFootnote = footnote !== null && (tag === "sup" && /^ref-\d{1,4}$/.test(footnote) || tag === "div" && footnote === "notes"
      || tag === "li" && /^note-\d{1,4}$/.test(footnote));
    if (ownFootnote) data.attrValue = footnote!;
    // A fenced `:::` container or `<!-- slide -->` divider keeps its kind and info without the mark.
    const containerKind = name === containerAttribute && tag === "div" && value.startsWith(`${placeholderMark}:`) ? value.slice(placeholderMark.length + 1) : null;
    const ownContainer = containerKind !== null && /^[a-zA-Z0-9_-]{1,32}$/.test(containerKind);
    if (ownContainer) data.attrValue = containerKind!;
    const containerInfo = name === containerInfoAttribute && tag === "div" && value.startsWith(`${placeholderMark}:`) ? value.slice(placeholderMark.length + 1).slice(0, 200) : null;
    if (containerInfo !== null) { data.attrValue = containerInfo; data.forceKeepAttr = true; }
    data.keepAttr = name === "title"
      || link
      || lines !== null
      || image
      || formula
      || ownFootnote
      || ownContainer
      || containerInfo !== null
      || name === "class" && tag === "code" && /^language-[a-zA-Z0-9_-]{1,32}$/.test(value)
      || name === "open" && tag === "details"
      || name === "scope" && tag === "th" && /^(col|row|colgroup|rowgroup)$/.test(value)
      || name === "align" && (tag === "td" || tag === "th") && /^(left|right|center)$/.test(value)
      || (name === "colspan" || name === "rowspan") && (tag === "td" || tag === "th") && /^(?:[1-9]|[1-9][0-9]|100)$/.test(value)
      || name === "start" && tag === "ol" && /^-?\d{1,6}$/.test(value)
      || name === "value" && tag === "li" && /^-?\d{1,6}$/.test(value)
      || name === "reversed" && tag === "ol";
  });
  // A drawn block (a diagram, a chart) with its Expand button where the window can open one.
  function drawnFigure(pre: HTMLElement, className: string, svg: string, expandable: boolean, expandLabel: string) {
    const figure = view.document.createElement("div");
    figure.className = className;
    figure.innerHTML = svg;
    const block = renderedBlock(figure, pre);
    if (expandable) {
      const expand = view.document.createElement("button");
      expand.type = "button";
      expand.className = "markdown-diagram-expand";
      expand.title = expandLabel;
      expand.setAttribute("aria-label", expand.title);
      block.querySelector(":scope > .markdown-block-tools")!.prepend(expand);
    }
    pre.replaceWith(block);
    block.append(pre);
  }
  // A block that could not be drawn says why under it, or it reads as a drawing that failed to show.
  function refusalNote(pre: HTMLElement, label: string, refused: string) {
    const note = view.document.createElement("p");
    note.className = "markdown-diagram-refused";
    note.textContent = `${label} ${refused}`;
    pre.after(note);
  }
  // Fenced blocks are dressed after sanitization, from their text alone: the sanitizer keeps accepting no
  // authored class, style or SVG. A `mermaid` block that has been drawn becomes its diagram; one that has
  // not is reported in `pending` and stays a code block. A `vega-lite` block becomes its chart the same way, its SVG
  // drawn by Vega in a worker and sanitized (`vegaLite.ts`). A `math` block is drawn by `dressMath`. Any other known
  // language is highlighted.
  function dressFences(fragment: DocumentFragment, pending: MarkdownPending | undefined, expandable: boolean, chartData: ChartData | null) {
    let chartLook: ChartAppearance | undefined;
    for (const code of Array.from(fragment.querySelectorAll<HTMLElement>("pre > code[class^='language-']"))) {
      const pre = code.parentElement!;
      if (pre.children.length !== 1) continue;
      const language = code.className.slice("language-".length);
      const text = code.textContent ?? "";
      if (isVegaLiteLanguage(language)) {
        pre.setAttribute("data-language", language.toLowerCase());
        const found = charts.lookup(text, chartLook ??= chartAppearance(), chartData);
        if (found.pending) pending?.charts.push(text);
        if (found.svg !== null) drawnFigure(pre, "markdown-diagram markdown-chart", found.svg, expandable, labels.expandChart ?? englishLabels.expandChart!);
        else if (found.refused !== null) refusalNote(pre, labels.notCharted ?? englishLabels.notCharted!, found.refused);
        continue;
      }
      if (language === "mermaid") {
        const look = appearance();
        const svg = diagrams.get(text, look);
        pre.setAttribute("data-language", "mermaid");
        if (typeof svg === "string") drawnFigure(pre, "markdown-diagram", svg, expandable, labels.expandDiagram ?? englishLabels.expandDiagram!);
        else {
          if (svg === undefined) pending?.diagrams.push(text);
          const refused = svg === null ? diagrams.refusal(text, look) : null;
          if (refused !== null) refusalNote(pre, labels.notDrawn ?? englishLabels.notDrawn!, refused);
        }
        continue;
      }
      const highlighted = highlightCode(text, language);
      if (highlighted !== null) code.innerHTML = highlighted;
      // The block names its language in a corner (drawn by the stylesheet, so never selected or copied).
      pre.setAttribute("data-language", language.toLowerCase());
    }
  }
  // The formulas of the parser, and the `math` fenced blocks, are drawn with KaTeX once it is loaded; before, they show
  // their source and the render says it waits for it (`pending.math`). A displayed equation has buttons that copy its
  // LaTeX and its MathML: elements of the renderer, like the copy button of a code block.
  function dressMath(fragment: DocumentFragment, pending: MarkdownPending | undefined) {
    const placeholders = Array.from(fragment.querySelectorAll<HTMLElement>(`[${mathAttribute}], [${displayMathAttribute}], pre > code.language-math`));
    if (!placeholders.length) return;
    const library = loadedMath();
    const formulas = placeholders.map(element => ({ element, display: !element.hasAttribute(mathAttribute),
      block: element.tagName !== "SPAN", tex: element.tagName === "CODE" ? (element.textContent ?? "").replace(/\n$/, "") : element.textContent ?? "" }));
    if (!library) {
      if (pending) pending.math = true;
      for (const { element, display, block, tex } of formulas) {
        if (element.tagName === "CODE") continue; // A `math` block stays a code block until it is drawn.
        element.removeAttribute(mathAttribute); element.removeAttribute(displayMathAttribute);
        element.className = block ? "markdown-math-source markdown-math-source-block" : "markdown-math-source";
        element.textContent = display ? `$$${tex}$$` : `$${tex}$`;
      }
      return;
    }
    const drawing = library.formulas();
    const fresh = formulas.some(({ tex }) => definesMacros.test(tex));
    const draw = (tex: string, display: boolean) => {
      if (fresh) return drawing.render(tex, display);
      const key = `${display ? "d" : "i"}${tex}`;
      let html = drawnFormulas.get(key);
      if (html === undefined) html = drawing.render(tex, display);
      else drawnFormulas.delete(key);
      drawnFormulas.set(key, html);
      while (drawnFormulas.size > formulaCapacity) drawnFormulas.delete(drawnFormulas.keys().next().value!);
      return html;
    };
    for (const { element, display, block, tex } of formulas) {
      const html = draw(tex, display);
      if (!block) {
        const formula = view.document.createElement("span");
        formula.className = display ? "markdown-math markdown-math-display" : "markdown-math";
        formula.innerHTML = html;
        element.replaceWith(formula);
        continue;
      }
      const host = element.tagName === "CODE" ? element.parentElement! : element;
      // Its source, highlighted, which the Source button shows in its place.
      const source = view.document.createElement("pre"), code = view.document.createElement("code");
      code.className = "language-latex";
      const highlighted = highlightCode(tex, "latex");
      if (highlighted !== null) code.innerHTML = highlighted; else code.textContent = tex;
      source.setAttribute("data-language", "latex");
      source.append(code);
      const lines = host.getAttribute(sourceLinesAttribute);
      if (lines !== null) source.setAttribute(sourceLinesAttribute, lines);
      const formula = view.document.createElement("div");
      formula.className = "markdown-math-display";
      formula.innerHTML = html;
      const figure = renderedBlock(formula, source);
      figure.classList.add("markdown-math-block");
      const tools = figure.querySelector(":scope > .markdown-block-tools")!;
      for (const [kind, label, text] of [["latex", labels.copyLatex ?? englishLabels.copyLatex!, "LaTeX"], ["mathml", labels.copyMathMl ?? englishLabels.copyMathMl!, "MathML"]]) {
        const button = view.document.createElement("button");
        button.type = "button";
        button.className = "markdown-math-copy";
        button.setAttribute("data-copy", kind);
        button.title = label;
        button.setAttribute("aria-label", label);
        button.textContent = text;
        tools.append(button);
      }
      host.replaceWith(figure);
      figure.append(source);
    }
  }
  // A block the renderer draws (a diagram, a displayed equation) keeps its source beside the drawing, hidden: a button
  // of the renderer shows one or the other (`toggleRenderedSource`). The block carries the lines of its source.
  function renderedBlock(drawing: HTMLElement, source: HTMLElement): HTMLElement {
    const block = view.document.createElement("div");
    block.className = "markdown-rendered";
    const lines = source.getAttribute(sourceLinesAttribute);
    if (lines !== null) { block.setAttribute(sourceLinesAttribute, lines); source.removeAttribute(sourceLinesAttribute); }
    const tools = view.document.createElement("span");
    tools.className = "markdown-block-tools";
    const toggle = view.document.createElement("button");
    toggle.type = "button";
    toggle.className = "markdown-source-toggle";
    toggle.setAttribute("aria-pressed", "false");
    toggle.setAttribute("data-source-label", labels.source ?? englishLabels.source!);
    toggle.setAttribute("data-preview-label", labels.preview ?? englishLabels.preview!);
    toggle.title = labels.showSource ?? englishLabels.showSource!;
    toggle.textContent = labels.source ?? englishLabels.source!;
    tools.append(toggle);
    source.hidden = true;
    block.append(tools, drawing);
    return block;
  }
  // A footnote reference becomes a button with its number, whose title is the text of its note; the notes end the text,
  // each with a button back to its reference. Elements of the renderer, from the marked placeholders of the parser.
  function dressFootnotes(fragment: DocumentFragment) {
    const button = (className: string, number: string, label: string, text: string) => {
      const element = view.document.createElement("button");
      element.type = "button";
      element.className = className;
      element.setAttribute(footnoteAttribute, number);
      element.setAttribute("aria-label", label);
      element.textContent = text;
      return element;
    };
    const notes = new Map<string, string>();
    for (const note of Array.from(fragment.querySelectorAll<HTMLElement>(`li[${footnoteAttribute}^="note-"]`))) {
      const number = note.getAttribute(footnoteAttribute)!.slice("note-".length);
      const text = (note.textContent ?? "").replace(/\s+/g, " ").trim();
      notes.set(number, text.length > 300 ? `${text.slice(0, 299)}…` : text);
      note.className = "markdown-footnote-note";
      // In the last paragraph of the note, where the text ends.
      const host = note.lastElementChild?.tagName === "P" ? note.lastElementChild : note;
      host.append(" ", button("markdown-footnote-back", number, `${labels.backToReference ?? englishLabels.backToReference!} ${number}`, "↩︎"));
    }
    for (const list of Array.from(fragment.querySelectorAll<HTMLElement>(`div[${footnoteAttribute}="notes"]`))) {
      list.className = "markdown-footnotes";
      list.setAttribute("role", "note");
      list.setAttribute("aria-label", labels.footnotes ?? englishLabels.footnotes!);
    }
    for (const reference of Array.from(fragment.querySelectorAll<HTMLElement>(`sup[${footnoteAttribute}^="ref-"]`))) {
      const number = reference.getAttribute(footnoteAttribute)!.slice("ref-".length);
      const control = button("markdown-footnote-ref", number, `${labels.footnote ?? englishLabels.footnote!} ${number}`, number);
      const note = notes.get(number);
      if (note) control.title = note;
      reference.className = "markdown-footnote";
      reference.replaceChildren(control);
    }
  }
  // The front matter of a document is shown as what it is, a few named values: a table of its entries, built
  // from its text alone (never parsed as Markdown or HTML). A front matter that is no list of keys is shown as
  // the YAML it is written in.
  function frontMatterBlock(frontMatter: string) {
    const document = view.document;
    const yaml = (text: string) => {
      const pre = document.createElement("pre"), code = document.createElement("code");
      code.className = "language-yaml";
      code.textContent = `${text}\n`;
      pre.append(code);
      return pre;
    };
    const entries = frontMatterEntries(frontMatter);
    if (!entries?.length) {
      const block = document.createElement("div");
      block.className = "markdown-front-matter";
      block.append(yaml(frontMatter));
      return block;
    }
    const table = document.createElement("table");
    table.className = "markdown-front-matter";
    const body = table.createTBody();
    for (const entry of entries) {
      const row = body.insertRow();
      const name = document.createElement("th");
      name.scope = "row";
      name.textContent = entry.key;
      const value = document.createElement("td");
      if ("text" in entry) value.textContent = entry.text;
      else if ("yaml" in entry) value.append(yaml(entry.yaml));
      else {
        const list = document.createElement("ul");
        for (const item of entry.items) list.appendChild(document.createElement("li")).textContent = item;
        value.append(list);
      }
      row.append(name, value);
    }
    return table;
  }
  // An item of a list that starts with `[ ]` or `[x]` is a task, as on GitHub. Its mark becomes a box that shows
  // whether the task is done: an element of the renderer, which is no form control and takes no input.
  function dressTasks(fragment: DocumentFragment) {
    for (const item of Array.from(fragment.querySelectorAll("li"))) {
      let first = item.firstChild;
      while (first?.nodeType === 3 && !first.nodeValue?.trim()) first = first.nextSibling;
      // A list with blank lines between its items wraps the text of each in a paragraph.
      const host = first instanceof view.Element && first.tagName === "P" ? first : item;
      const text = host === item ? first : host.firstChild;
      if (text?.nodeType !== 3) continue;
      const mark = /^\s*\[([ xX])\](?:\s+|$)/.exec(text.nodeValue ?? "");
      if (!mark) continue;
      text.nodeValue = text.nodeValue!.slice(mark[0].length);
      const box = view.document.createElement("span");
      box.className = "markdown-task";
      box.setAttribute("role", "checkbox");
      box.setAttribute("aria-checked", mark[1] === " " ? "false" : "true");
      box.setAttribute("aria-disabled", "true");
      host.insertBefore(box, text);
      item.className = "markdown-task-item";
      if (item.parentElement) item.parentElement.className = "markdown-task-list";
    }
  }
  // A quote whose first line is `[!NOTE]`, `[!TIP]`, `[!IMPORTANT]`, `[!WARNING]` or `[!CAUTION]` is an alert, as
  // on GitHub: the mark becomes the title of the quote, in the language of the window.
  function dressAlerts(fragment: DocumentFragment) {
    for (const quote of Array.from(fragment.querySelectorAll("blockquote"))) {
      const paragraph = quote.firstElementChild;
      const text = paragraph?.tagName === "P" ? paragraph.firstChild : null;
      if (!paragraph || text?.nodeType !== 3) continue;
      const mark = /^\[!(NOTE|TIP|IMPORTANT|WARNING|CAUTION)\][ \t]*(?:\n|$)/i.exec(text.nodeValue ?? "");
      if (!mark) continue;
      const kind = mark[1].toLowerCase() as AlertKind;
      text.nodeValue = text.nodeValue!.slice(mark[0].length);
      if (!text.nodeValue) {
        // A message breaks its lines: the break after the mark goes with it.
        const next = text.nextSibling;
        text.remove();
        if (next?.nodeName === "BR") next.remove();
        const lead = paragraph.firstChild;
        if (lead?.nodeType === 3) lead.nodeValue = lead.nodeValue!.replace(/^\n/, "");
      }
      if (!paragraph.firstChild) paragraph.remove();
      const title = view.document.createElement("p");
      title.className = "markdown-alert-title";
      title.textContent = labels[kind];
      quote.prepend(title);
      quote.className = "markdown-alert";
      quote.setAttribute("data-alert", kind);
    }
  }
  // Fenced `:::` containers and `<!-- slide ... -->` dividers produced by the parser become styled cards/banners.
  function dressContainers(fragment: DocumentFragment) {
    const infoPrefix = `${placeholderMark}:`;
    for (const block of Array.from(fragment.querySelectorAll<HTMLElement>(`div[${containerAttribute}]`))) {
      const kind = block.getAttribute(containerAttribute) ?? "container";
      const rawInfo = block.getAttribute(containerInfoAttribute);
      block.removeAttribute(containerInfoAttribute);
      const info = rawInfo && rawInfo.startsWith(infoPrefix)
        ? rawInfo.slice(infoPrefix.length).slice(0, 200)
        : rawInfo;
      if (kind === "slide" && block.childNodes.length === 0) {
        block.className = "markdown-slide-divider";
        const badge = view.document.createElement("span");
        badge.className = "markdown-slide-divider-badge";
        badge.textContent = "SLIDE";
        block.append(badge);
        if (info) {
          const meta = view.document.createElement("span");
          meta.className = "markdown-slide-divider-meta";
          meta.textContent = info;
          block.append(meta);
        }
        continue;
      }
      block.className = "markdown-container";
      const header = view.document.createElement("div");
      header.className = "markdown-container-header";
      const badge = view.document.createElement("span");
      badge.className = "markdown-container-kind";
      badge.textContent = kind;
      header.append(badge);
      if (info) {
        const meta = view.document.createElement("span");
        meta.className = "markdown-container-info";
        meta.textContent = info;
        header.append(meta);
      }
      block.prepend(header);
    }
  }
  // The text of a tracker writes its images in HTML too (the work items of Azure DevOps): an `<img>` of the web becomes
  // the link of a picture, as the parser writes one for Markdown, before the sanitizer, which removes every `<img>`.
  // A link around the image gives way to it: links do not nest.
  function webImageLinks(html: string): string {
    if (!/<img\b/i.test(html)) return html;
    const parsed = new view.DOMParser().parseFromString(html, "text/html");
    for (const picture of Array.from(parsed.body.querySelectorAll("img[src]"))) {
      const src = picture.getAttribute("src")!;
      if (markdownHrefTarget(src) !== "web") continue;
      const link = parsed.createElement("a");
      link.setAttribute("href", src);
      link.setAttribute(fileImageAttribute, fileLinkMark);
      link.textContent = picture.getAttribute("alt")?.trim() || fileName(src.split("?", 1)[0]);
      (picture.closest("a") ?? picture).replaceWith(link);
    }
    return parsed.body.innerHTML;
  }
  // A picture of the disk stays a link to its file, which shows its alternative text, with an image of the renderer
  // in it that has no source: the window that can read the file draws it there (`MarkdownContent`). Authored HTML keeps
  // no `<img>` and no class, so such an image is always the renderer's.
  function dressFileImages(fragment: DocumentFragment) {
    for (const link of Array.from(fragment.querySelectorAll(`a[${fileImageAttribute}]`))) {
      link.removeAttribute(fileImageAttribute);
      if (!link.hasAttribute("href")) continue;
      const alt = view.document.createElement("span");
      alt.className = localImageAltClass;
      alt.append(...Array.from(link.childNodes));
      const image = view.document.createElement("img");
      image.className = localImageClass;
      image.alt = alt.textContent ?? "";
      image.draggable = false;
      link.append(alt, image);
    }
  }
  // A code block has a button that copies its text: an element of the renderer, with constant attributes and no
  // content of its own. Authored HTML keeps no button and no class, so this one is always the renderer's. It names
  // the language of the block, which it shows beside its icon. A block of a shell can also have, before it, a button
  // that pastes its commands in a terminal.
  function dressCopy(fragment: DocumentFragment, terminalBlocks: boolean) {
    for (const pre of Array.from(fragment.querySelectorAll("pre"))) {
      if (pre.children.length !== 1 || pre.firstElementChild?.tagName !== "CODE" || pre.closest(".markdown-front-matter")) continue;
      const button = view.document.createElement("button");
      button.type = "button";
      button.className = "markdown-copy";
      button.title = labels.copy ?? englishLabels.copy!;
      button.setAttribute("aria-label", button.title);
      const language = pre.getAttribute("data-language");
      if (language) button.setAttribute("data-language", language);
      pre.prepend(button);
      if (terminalBlocks && isShellLanguage(language)) {
        const paste = view.document.createElement("button");
        paste.type = "button";
        paste.className = "markdown-terminal";
        paste.title = labels.pasteInTerminal ?? englishLabels.pasteInTerminal!;
        paste.setAttribute("aria-label", paste.title);
        pre.prepend(paste);
      }
    }
  }
  return (source: string, timelineCodeBlocks: boolean, pending?: MarkdownPending, options: MarkdownRenderOptions = {}) => {
    try {
      const { frontMatter, body } = splitFrontMatter(source);
      // The body of a document keeps the lines it has in the whole text, after its front matter.
      const frontMatterLines = frontMatterLineCount(source, body);
      const mark = options.sourceLines ? randomMark() : null;
      const mode = options.userMessage ? "userMessage" : options.document ? "document" : "message";
      const parse = parsers[mode] ??= createMarkdownParser({ html: mode !== "userMessage", breaks: mode !== "document", fileLinkMark, placeholderMark });
      const parsed = mark === null ? parse(body, undefined, options.webImages) : parse(body, { mark, firstLine: frontMatterLines + 1 }, options.webImages);
      const html = options.webImages ? webImageLinks(parsed) : parsed;
      let fragment: DocumentFragment;
      sourceLinesMark = mark;
      try {
        fragment = purifier.sanitize(html, {
          ALLOWED_TAGS: tags,
          ALLOWED_ATTR: ["href", "title", "class", "open", "scope", "align", "colspan", "rowspan", "start", "value", "reversed", sourceLinesAttribute, fileImageAttribute,
            mathAttribute, displayMathAttribute, footnoteAttribute, containerAttribute, containerInfoAttribute],
          ALLOW_ARIA_ATTR: false, ALLOW_DATA_ATTR: false, RETURN_DOM_FRAGMENT: true,
        }) ?? view.document.createDocumentFragment();
      } finally { sourceLinesMark = null; }
      // What follows only adds elements and constant attributes of the renderer to sanitized nodes, from text.
      if (frontMatter !== null) {
        const block = frontMatterBlock(frontMatter);
        if (mark !== null) block.setAttribute(sourceLinesAttribute, `1-${frontMatterLines}`);
        fragment.prepend(block);
      }
      dressFileImages(fragment);
      dressFences(fragment, pending, options.expandableDiagrams === true, options.chartData ?? null);
      dressFootnotes(fragment);
      dressMath(fragment, pending);
      dressTasks(fragment);
      dressAlerts(fragment);
      dressContainers(fragment);
      // Authored pre/code and fenced code share a harmless region, never app controls.
      if (timelineCodeBlocks) for (const pre of Array.from(fragment.querySelectorAll("pre"))) {
        if (pre.children.length !== 1 || pre.firstElementChild?.tagName !== "CODE") continue;
        pre.className = "timeline-code"; pre.tabIndex = 0;
        pre.setAttribute("role", "region"); pre.setAttribute("aria-label", "Code block");
      }
      dressCopy(fragment, options.terminalBlocks === true);
      const container = view.document.createElement("div");
      container.append(fragment);
      return container.innerHTML;
    } catch {
      const pre = view.document.createElement("pre");
      pre.textContent = source;
      return pre.outerHTML; // Inert original source, never exception details or active HTML.
    }
  };
}
