import MarkdownIt from "markdown-it";
import footnote from "markdown-it-footnote";
import { fileMarkdownHref, markdownHrefTarget } from "./markdownLinks";
import { markdownMath } from "./markdownMath";
import { sourceLinesAttribute } from "./markdownSourceLines";

/**
 * What a render writes on each block that it renders, as {@link sourceLinesAttribute}: `mark:S-E`, the lines of the
 * block counted from `firstLine`, the line of the text given to the parser in the whole document.
 */
export type MarkdownSourceLines = Readonly<{ mark: string; firstLine: number }>;

/**
 * The attribute of the footnotes of the parser: `<mark>:ref-N` on the reference to note N, `<mark>:notes` on the list of
 * the notes, `<mark>:note-N` on note N. The boundary keeps it without the mark (a value like `ref:1` would read as an
 * address to the sanitizer, which removes it).
 */
export const footnoteAttribute = "data-footnote";
/**
 * The attributes of a fenced `:::` container (or a `<!-- slide ... -->` divider) produced by the parser:
 * `<mark>:<kind>` on `data-container`, and optionally `<mark>:<info>` on `data-container-info`.
 * The boundary strips the mark and refuses any authored `data-container*` attribute.
 */
export const containerAttribute = "data-container";
export const containerInfoAttribute = "data-container-info";

/**
 * Creates an instance-owned, browser-independent parser. Output is UNSANITIZED HTML:
 * only the MarkdownContent boundary may turn it into DOM, never inject it directly.
 *
 * A message breaks its lines where its text does. A document (a file, the instructions of a skill) is wrapped
 * in its source at any width: with `breaks: false` a line that follows another continues its paragraph.
 */
export function createMarkdownParser(options: Readonly<{ breaks?: boolean;
  /** False for user prompts: tags and generic type arguments are literal text, not authored HTML. */
  html?: boolean;
  /** Written on each link of the Markdown that names a file, as `data-file-link`: what tells it from an `<a>` that the text wrote in HTML. */
  fileLinkMark?: string;
  /** Written on the placeholders of the formulas and the footnotes: what tells them from HTML that the text wrote. */
  placeholderMark?: string }> = {}) {
  const md = new MarkdownIt("commonmark", { html: options.html ?? true, breaks: options.breaks ?? true, linkify: true, typographer: false })
    .enable(["table", "strikethrough", "linkify"]);
  const placeholderMark = options.placeholderMark ?? "";
  markdownMath(md, placeholderMark);
  // Fenced `:::` containers (`::: notes`, `::: slot {name=media}`, `::: tip`, etc.), with nesting support.
  md.block.ruler.before("fence", "colon_container", (state, startLine, endLine, silent) => {
    const startPos = state.bMarks[startLine] + state.tShift[startLine];
    const startMax = state.eMarks[startLine];
    if (state.sCount[startLine] - state.blkIndent >= 4) return false;
    const firstLine = state.src.slice(startPos, startMax);
    const openMatch = /^(:{3,})[ \t]*([^\s:][^\n]*?)[ \t]*$/.exec(firstLine);
    if (!openMatch) return false;
    const openLen = openMatch[1].length;
    // O(N) guard: if a previous scan already proved no bare closing fence of length >= openLen exists at or after startLine, skip rescanning.
    const envObj = (state.env ??= {}) as { _noColonCloseByLen?: Map<number, number> };
    const noCloseFrom = envObj._noColonCloseByLen?.get(openLen);
    if (noCloseFrom !== undefined && startLine >= noCloseFrom) return false;
    const rawHeader = openMatch[2].trim();
    const headerParts = /^([a-zA-Z0-9_-]{1,32})(?:\s+(.*))?$/.exec(rawHeader);
    const kind = (headerParts?.[1] ?? "container").toLowerCase();
    const rest = (headerParts ? (headerParts[2] ?? "") : rawHeader).trim().slice(0, 200);
    // Find matching closing fence, tracking nested openers and fenced code blocks.
    let closeLine = -1;
    let lastClosingSeen = -1;
    let depth = 0;
    let codeFenceChar = "";
    let codeFenceLen = 0;
    for (let line = startLine + 1; line < endLine; line++) {
      const pos = state.bMarks[line] + state.tShift[line];
      const max = state.eMarks[line];
      const text = state.src.slice(pos, max);
      if (state.sCount[line] - state.blkIndent < 4) {
        if (codeFenceChar) {
          const cfClose = new RegExp(`^${codeFenceChar}{${codeFenceLen},}[ \\t]*$`);
          if (cfClose.test(text)) { codeFenceChar = ""; codeFenceLen = 0; }
          continue;
        }
        const cfOpen = /^(`{3,}|~{3,})/.exec(text);
        if (cfOpen) {
          codeFenceChar = cfOpen[1][0];
          codeFenceLen = cfOpen[1].length;
          continue;
        }
        if (/^(:{3,})[ \t]*([^\s:][^\n]*?)[ \t]*$/.test(text)) {
          depth++;
          continue;
        }
        const closeMatch = /^(:{3,})[ \t]*$/.exec(text);
        if (closeMatch) {
          if (closeMatch[1].length >= openLen) lastClosingSeen = line;
          if (depth > 0) {
            depth--;
          } else if (closeMatch[1].length >= openLen) {
            closeLine = line;
            break;
          }
        }
      }
    }
    if (closeLine < 0) {
      if (lastClosingSeen < 0) {
        envObj._noColonCloseByLen ??= new Map();
        const prev = envObj._noColonCloseByLen.get(openLen);
        if (prev === undefined || startLine < prev) envObj._noColonCloseByLen.set(openLen, startLine);
      }
      return false;
    }
    if (silent) return true;
    const oldParent = state.parentType;
    const oldLineMax = state.lineMax;
    state.parentType = "container" as typeof state.parentType;
    state.lineMax = closeLine;
    const openToken = state.push("colon_container_open", "div", 1);
    openToken.block = true;
    openToken.map = [startLine, closeLine + 1];
    openToken.attrSet(containerAttribute, `${placeholderMark}:${kind}`);
    if (rest) openToken.attrSet(containerInfoAttribute, `${placeholderMark}:${rest}`);
    state.md.block.tokenize(state, startLine + 1, closeLine);
    const closeToken = state.push("colon_container_close", "div", -1);
    closeToken.block = true;
    state.parentType = oldParent;
    state.lineMax = oldLineMax;
    state.line = closeLine + 1;
    return true;
  }, { alt: ["paragraph", "reference", "blockquote", "list"] });
  // Slide directive comments (`<!-- slide ... -->` and `<!-- include: ... -->`) render as clean visual dividers in Preview.
  md.block.ruler.before("html_block", "slide_directive", (state, startLine, _endLine, silent) => {
    if (!md.options.html) return false;
    const pos = state.bMarks[startLine] + state.tShift[startLine];
    const max = state.eMarks[startLine];
    if (state.sCount[startLine] - state.blkIndent >= 4) return false;
    const line = state.src.slice(pos, max).trim();
    const slideMatch = /^<!--\s*slide\b(.*?)-->$/i.exec(line);
    const incSrcMatch = !slideMatch ? /^<!--\s*include\b[^>]*\bsrc\s*=\s*(?:"([^"]+)"|'([^']+)'|([^\s"'>]+))[^>]*-->$/i.exec(line) : null;
    const incColonMatch = !slideMatch && !incSrcMatch ? /^<!--\s*include\s*:\s*([^\s>]+)\s*-->$/i.exec(line) : null;
    const incPath = incSrcMatch ? (incSrcMatch[1] ?? incSrcMatch[2] ?? incSrcMatch[3] ?? "") : (incColonMatch?.[1] ?? "");
    if (!slideMatch && !incPath) return false;
    if (silent) return true;
    let summary = "";
    if (slideMatch) {
      let id = "", layout = "", section = "";
      const attrRe = /([a-zA-Z0-9_-]+)\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"']+))/g;
      let m: RegExpExecArray | null;
      while ((m = attrRe.exec(slideMatch[1])) !== null) {
        const k = m[1].toLowerCase();
        const v = (m[2] ?? m[3] ?? m[4] ?? "").trim();
        if (!v) continue;
        if (k === "section") section = v;
        else if (k === "id") id = v;
        else if (k === "layout") layout = v;
      }
      summary = [section, id, layout].filter(Boolean).join(" · ") || "slide";
    } else if (incPath) {
      summary = `include ${incPath}`;
    }
    const openToken = state.push("slide_directive_open", "div", 1);
    openToken.block = true;
    openToken.map = [startLine, startLine + 1];
    openToken.attrSet(containerAttribute, `${placeholderMark}:slide`);
    openToken.attrSet(containerInfoAttribute, `${placeholderMark}:${summary.slice(0, 200)}`);
    const closeToken = state.push("slide_directive_close", "div", -1);
    closeToken.block = true;
    state.line = startLine + 1;
    return true;
  });
  // Footnotes are placeholders too, numbered as the plugin numbers them: a reference, the list of the notes and each
  // note, with no id and no link. The boundary makes buttons of them that move between a reference and its note.
  md.use(footnote);
  const footnoteMark = (value: string) => ` ${footnoteAttribute}="${md.utils.escapeHtml(`${placeholderMark}:${value}`)}"`;
  const footnoteNumber = (token: { meta: Record<string, unknown> | null }) => Number(token.meta?.id ?? 0) + 1;
  md.renderer.rules.footnote_ref = (tokens, index) => `<sup${footnoteMark(`ref-${footnoteNumber(tokens[index])}`)}>${footnoteNumber(tokens[index])}</sup>`;
  md.renderer.rules.footnote_block_open = () => `<div${footnoteMark("notes")}><ol>\n`;
  md.renderer.rules.footnote_block_close = () => "</ol></div>\n";
  md.renderer.rules.footnote_open = (tokens, index) => `<li${footnoteMark(`note-${footnoteNumber(tokens[index])}`)}>`;
  md.renderer.rules.footnote_close = () => "</li>\n";
  md.renderer.rules.footnote_anchor = () => "";
  md.linkify.set({ fuzzyLink: false, fuzzyEmail: false, fuzzyIP: false });
  // A `file:` address is a link too, written as a link or alone in the text: markdown-it refuses the scheme, and
  // the boundary decides what a link may name.
  const validateLink = md.validateLink.bind(md);
  md.validateLink = url => /^file:/i.test(url.trim()) || validateLink(url);
  md.linkify.add("file:", { validate: (text, position) => /^\/\/\/?[^\s<>"'`]*[^\s<>"'`.,;:!?)\]}]/.exec(text.slice(position))?.[0].length ?? 0 });
  const escape = md.utils.escapeHtml;
  const code = (text: string, info: string, lines: string | number | null) => {
    const language = md.utils.unescapeAll(info).trim().split(/\s+/)[0];
    const attr = /^[a-zA-Z0-9_-]{1,32}$/.test(language) ? ` class="language-${language}"` : "";
    const linesAttr = typeof lines === "string" ? ` ${sourceLinesAttribute}="${escape(lines)}"` : "";
    // markdown-it includes the syntax-terminating LF unlike the previous token.text.
    // Preserve the existing one-LF trimming/display convention after removing it.
    const tokenText = text.replace(/\n$/, "");
    return `<pre${linesAttr}><code${attr}>${escape(tokenText.replace(/\n$/, ""))}\n</code></pre>\n`;
  };
  md.renderer.rules.fence = (tokens, index) => code(tokens[index].content, tokens[index].info, tokens[index].attrGet(sourceLinesAttribute));
  md.renderer.rules.code_block = (tokens, index) => code(tokens[index].content, "", tokens[index].attrGet(sourceLinesAttribute));
  // Asked for, each block says which lines of the document it comes from: a paragraph, a heading, an item of a list, a
  // row of a table, a code block, a quote, a rule, a display formula. A block of HTML says nothing: its elements are the text's own.
  const sourceBlock = /^(?:paragraph_open|heading_open|list_item_open|tr_open|blockquote_open|colon_container_open|slide_directive_open|hr|fence|code_block|math_block)$/;
  md.core.ruler.push("source_lines", state => {
    const sourceLines = (state.env as { sourceLines?: MarkdownSourceLines } | undefined)?.sourceLines;
    if (!sourceLines) return;
    // The text is normalized: its lines end with LF alone.
    const lines = state.src.split("\n");
    for (const token of state.tokens) {
      if (!token.map || !sourceBlock.test(token.type)) continue;
      // An item of a list ends where the next one starts: the blank lines between them are no part of it.
      let [start, end] = token.map;
      while (end > start + 1 && /^[ \t]*$/.test(lines[end - 1] ?? "")) end--;
      token.attrSet(sourceLinesAttribute, `${sourceLines.mark}:${sourceLines.firstLine + start}-${sourceLines.firstLine + end - 1}`);
    }
  });
  for (const rule of ["th_open", "td_open"]) md.renderer.rules[rule] = (tokens, index, options, _env, renderer) => {
    const token = tokens[index];
    const style = token.attrGet("style");
    const alignment = typeof style === "string" ? style.match(/^text-align:(left|right|center)$/)?.[1] : undefined;
    token.attrs = token.attrs?.filter(([name]) => name !== "style") ?? null;
    if (alignment) token.attrSet("align", alignment);
    return renderer.renderToken(tokens, index, options);
  };
  // The parser draws no picture. One of the disk, such as a chart a script made, is a link to its file, marked as a
  // picture as well: the window may draw it there (see `markdownBoundary`), or open the file. One of the web is such
  // a link too when the text asks for it (`webImages`: the text of a tracker, whose images its host reads). Another is
  // its alternative text.
  md.renderer.rules.image = (tokens, index, _options, env) => {
    const token = tokens[index];
    const src = token.attrGet("src");
    if (!options.fileLinkMark || typeof src !== "string") return escape(token.content);
    const mark = escape(options.fileLinkMark);
    if ((env as { webImages?: boolean } | undefined)?.webImages && markdownHrefTarget(src) === "web") return `<a href="${escape(src)}" data-file-image="${mark}">${escape(token.content || fileName(src))}</a>`;
    if (!fileMarkdownHref(src)) return escape(token.content);
    return `<a href="${escape(src)}" data-file-link="${mark}" data-file-image="${mark}">${escape(token.content || fileName(src))}</a>`;
  };
  if (options.fileLinkMark) md.renderer.rules.link_open = (tokens, index, rendering, _env, renderer) => {
    const token = tokens[index];
    const href = token.attrGet("href");
    if (typeof href === "string" && markdownHrefTarget(href) === "file") token.attrSet("data-file-link", options.fileLinkMark!);
    return renderer.renderToken(tokens, index, rendering);
  };
  return (source: string, sourceLines?: MarkdownSourceLines, webImages?: boolean) => md.render(source, { ...(sourceLines ? { sourceLines } : {}), ...(webImages ? { webImages } : {}) });
}

// The name of the file a target names, without its folder and the place in the file; the target itself when it has none.
export function fileName(target: string): string {
  let path = target.split("#", 1)[0];
  try { path = decodeURIComponent(path); } catch { /* Not escapes: the path is as it is written. */ }
  return path.replaceAll("\\", "/").split("/").filter(Boolean).at(-1) || target;
}

/**
 * The lines that the front matter of a document takes, its two delimiters included.
 * @param source The document.
 * @param body The rest of the document after its front matter, as {@link splitFrontMatter} returns it.
 * @returns The number of lines, 0 when the document has no front matter; its body starts on the next line.
 */
export function frontMatterLineCount(source: string, body: string): number {
  const prefix = source.slice(0, source.length - body.length);
  if (!prefix) return 0;
  const breaks = prefix.split("\n").length - 1;
  return prefix.endsWith("\n") ? breaks : breaks + 1;
}

/** The longest front matter that is taken out of a document, in UTF-16 units; a longer one stays in its text. */
export const maximumFrontMatterLength = 16 * 1024;

const delimiter = /^---[ \t]*$/;
const closing = /^(?:---|\.\.\.)[ \t]*$/;
// A key of a mapping at the start of a line: a plain or a quoted name, then a colon that ends the line or is followed by a space.
const key = /^(?:"((?:[^"\\]|\\.)*)"|'((?:[^']|'')*)'|([^\s#:&*!|>'"%@`,[\]{}-][^:#]*?|-[^\s:#][^:#]*?))[ \t]*:(?:[ \t]+(.*))?$/;

/**
 * Takes the front matter off a document: the lines between a first line `---` and the next line `---` or `...`,
 * when they start with a key as a YAML mapping does. A text that only starts with a rule keeps it.
 * @returns The front matter without its two delimiters (null when the document has none), and the rest of the text.
 */
export function splitFrontMatter(source: string): Readonly<{ frontMatter: string | null; body: string }> {
  const none = { frontMatter: null, body: source };
  const text = source.charCodeAt(0) === 0xfeff ? source.slice(1) : source;
  const first = text.indexOf("\n");
  if (first < 0 || !delimiter.test(text.slice(0, first).replace(/\r$/, ""))) return none;
  let at = first + 1, started = false;
  while (at <= text.length && at - first <= maximumFrontMatterLength) {
    const end = text.indexOf("\n", at);
    const line = (end < 0 ? text.slice(at) : text.slice(at, end)).replace(/\r$/, "");
    if (closing.test(line)) {
      if (!started) return none;
      return { frontMatter: text.slice(first + 1, at).replace(/\r?\n$/, ""), body: end < 0 ? "" : text.slice(end + 1) };
    }
    // The first line that says something has to be a key: this is what tells a mapping from a paragraph under a rule.
    if (!started && line.trim() && !line.trimStart().startsWith("#")) {
      if (!key.test(line)) return none;
      started = true;
    }
    if (end < 0) break;
    at = end + 1;
  }
  return none;
}

/** One entry of a front matter: its key, and its value as a text, as the items of a list, or as the YAML it is written in. */
export type FrontMatterEntry = Readonly<{ key: string; text: string } | { key: string; items: readonly string[] } | { key: string; yaml: string }>;

const unquote = (value: string) => {
  const text = value.trim();
  if (text.length >= 2 && text.startsWith('"') && text.endsWith('"')) {
    try { const parsed: unknown = JSON.parse(text); if (typeof parsed === "string") return parsed; } catch { /* Not the escapes of JSON: shown as written. */ }
    return text.slice(1, -1);
  }
  if (text.length >= 2 && text.startsWith("'") && text.endsWith("'")) return text.slice(1, -1).replaceAll("''", "'");
  // A comment after a plain value is not part of it.
  return text.replace(/\s+#.*$/, "");
};

/**
 * Reads the entries of a front matter, in their order: each key at the start of a line, with what follows it.
 * A value on one line is a text; a block scalar (`|`, `>`) is its text; a list of plain items is its items; anything
 * else (a mapping, a list of mappings) is kept as the YAML it is written in.
 * @returns The entries, or null when a line is neither a key, nor a part of the value above it.
 */
export function frontMatterEntries(frontMatter: string): readonly FrontMatterEntry[] | null {
  const entries: { key: string; value: string; lines: string[] }[] = [];
  for (const raw of frontMatter.split(/\r?\n/)) {
    const line = raw.replace(/\s+$/, "");
    const current = entries.at(-1);
    // A line that is indented, empty, or an item of a list at the start of a line belongs to the key above it.
    if (current && (line === "" || /^[ \t]/.test(line) || /^-(?:[ \t]|$)/.test(line))) { current.lines.push(line); continue; }
    if (line === "" || line.startsWith("#")) continue;
    const match = key.exec(line);
    if (!match) return null;
    const name = match[1] !== undefined ? unquote(`"${match[1]}"`) : match[2] !== undefined ? match[2].replaceAll("''", "'") : match[3].trim();
    entries.push({ key: name, value: match[4] ?? "", lines: [] });
  }
  return entries.map(({ key: name, value, lines }): FrontMatterEntry => {
    while (lines.length && lines.at(-1) === "") lines.pop();
    const inline = value.trim();
    if (!lines.length) return { key: name, text: unquote(inline) };
    const indent = Math.min(...lines.filter(line => line !== "").map(line => /^[ \t]*/.exec(line)![0].length));
    const block = lines.map(line => line.slice(indent));
    // A block scalar: its lines are its text, folded into one line each paragraph when it is written with `>`.
    if (/^[|>][+-]?\d?$/.test(inline)) {
      return { key: name, text: inline.startsWith(">") ? block.join("\n").replace(/([^\n])\n(?=[^\n])/g, "$1 ") : block.join("\n") };
    }
    if (inline === "" && block.every(line => /^-[ \t]+\S/.test(line) && !/^-[ \t]+[^'"\s][^:]*:(?:[ \t]|$)/.test(line))) {
      return { key: name, items: block.map(line => unquote(line.replace(/^-[ \t]+/, ""))) };
    }
    // A plain value that continues on the next lines is one text.
    if (inline !== "" && !/^[[{&*!|>]/.test(inline) && block.every(line => line !== "" && !/^-[ \t]/.test(line) && !key.test(line))) {
      return { key: name, text: unquote([inline, ...block.map(line => line.trim())].join(" ")) };
    }
    return { key: name, yaml: (inline ? [inline, ...lines] : block).join("\n") };
  });
}
