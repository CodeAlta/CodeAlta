/**
 * Lightweight, dependency-free JavaScript pretty-printer for Code Mode `exec` scripts.
 *
 * Models frequently emit compact or single-line JavaScript in `exec` tool calls. This formatter tokenizes JavaScript
 * accurately (preserving strings, template literals with `${...}`, regex literals vs division, and comments), groups
 * matched brackets, and emits clean 2-space indented code. If the input has unbalanced delimiters or exceeds safety
 * limits, it falls back cleanly to the original source without throwing.
 */

type TokenKind = "word" | "number" | "string" | "template" | "regex" | "punct" | "comment" | "newline";

type Token = Readonly<{ kind: TokenKind; text: string }>;

type Node =
  | Readonly<{ kind: "token"; token: Token }>
  | Readonly<{ kind: "group"; open: "(" | "[" | "{"; close: ")" | "]" | "}"; children: readonly Node[]; isBlock: boolean; isForHeader: boolean }>;

const maxFormatLength = 128 * 1024;
const maxLineWidth = 80;
const maxInlineCollectionWidth = 64;

const regexFollowingKeywords = new Set([
  "return", "case", "throw", "in", "of", "typeof", "void", "delete", "await", "yield", "new", "else", "do", "instanceof", "export", "default",
]);

const spaceBeforeParenKeywords = new Set(["if", "for", "while", "switch", "catch", "with"]);

const statementKeywords = new Set([
  "const", "let", "var", "return", "if", "for", "while", "do", "switch", "try", "throw", "break", "continue", "function", "class", "import", "export", "async",
]);

const blockFollowKeywords = new Set(["else", "catch", "finally", "while"]);

const binaryPunct = new Set([
  "=", "+=", "-=", "*=", "/=", "%=", "**=", "<<=", ">>=", ">>>=", "&=", "|=", "^=", "&&=", "||=", "??=",
  "==", "!=", "===", "!==", "<", "<=", ">", ">=", "+", "-", "*", "/", "%", "**",
  "&&", "||", "??", "&", "|", "^", "<<", ">>", ">>>", "=>",
]);

const multiCharPunct = [
  ">>>=", "===", "!==", ">>>", "**=", "<<=", ">>=", "&&=", "||=", "??=", "...",
  "=>", "?.", "??", "&&", "||", "==", "!=", "<=", ">=", "<<", ">>", "**", "++", "--",
  "+=", "-=", "*=", "/=", "%=", "&=", "|=", "^=",
];

const valueEndKeywords = new Set(["this", "true", "false", "null", "undefined", "super"]);

function isIdentStart(ch: string): boolean {
  const code = ch.charCodeAt(0);
  return (code >= 65 && code <= 90) || (code >= 97 && code <= 122) || code === 36 || code === 95 || code >= 128;
}

function isIdentPart(ch: string): boolean {
  const code = ch.charCodeAt(0);
  return isIdentStart(ch) || (code >= 48 && code <= 57);
}

function isDigit(ch: string): boolean {
  const code = ch.charCodeAt(0);
  return code >= 48 && code <= 57;
}

function canStartRegex(prev: Token | null): boolean {
  if (!prev) return true;
  if (prev.kind === "word") return regexFollowingKeywords.has(prev.text);
  if (prev.kind === "punct") return prev.text !== ")" && prev.text !== "]" && prev.text !== "}" && prev.text !== "++" && prev.text !== "--";
  return false;
}

function readString(source: string, start: number, quote: string): number {
  let index = start + 1;
  while (index < source.length) {
    const ch = source[index];
    if (ch === "\\") { index += 2; continue; }
    if (ch === quote) return index + 1;
    if (ch === "\n") return index;
    index++;
  }
  return source.length;
}

function readTemplate(source: string, start: number): number {
  let index = start + 1;
  while (index < source.length) {
    const ch = source[index];
    if (ch === "\\") { index += 2; continue; }
    if (ch === "`") return index + 1;
    if (ch === "$" && source[index + 1] === "{") {
      index += 2;
      let depth = 1;
      while (index < source.length && depth > 0) {
        const inner = source[index];
        if (inner === "'" || inner === '"') { index = readString(source, index, inner); continue; }
        if (inner === "`") { index = readTemplate(source, index); continue; }
        if (inner === "/" && source[index + 1] === "/") {
          const end = source.indexOf("\n", index + 2);
          index = end < 0 ? source.length : end + 1;
          continue;
        }
        if (inner === "/" && source[index + 1] === "*") {
          const end = source.indexOf("*/", index + 2);
          index = end < 0 ? source.length : end + 2;
          continue;
        }
        if (inner === "{") depth++;
        else if (inner === "}") depth--;
        index++;
      }
      continue;
    }
    index++;
  }
  return source.length;
}

function readRegex(source: string, start: number): number | null {
  let index = start + 1;
  let inClass = false;
  while (index < source.length) {
    const ch = source[index];
    if (ch === "\n" || ch === "\r") return null;
    if (ch === "\\") { index += 2; continue; }
    if (ch === "[") inClass = true;
    else if (ch === "]") inClass = false;
    else if (ch === "/" && !inClass) {
      index++;
      while (index < source.length && /[a-z]/iu.test(source[index])) index++;
      return index;
    }
    index++;
  }
  return null;
}

function tokenize(source: string): Token[] {
  const tokens: Token[] = [];
  let index = 0;
  let prevSig: Token | null = null;
  while (index < source.length) {
    const ch = source[index];
    if (ch === " " || ch === "\t" || ch === "\r") { index++; continue; }
    if (ch === "\n") {
      tokens.push({ kind: "newline", text: "\n" });
      index++;
      continue;
    }
    if (ch === "/" && source[index + 1] === "/") {
      const end = source.indexOf("\n", index + 2);
      const stop = end < 0 ? source.length : end;
      tokens.push({ kind: "comment", text: source.slice(index, stop) });
      index = stop;
      continue;
    }
    if (ch === "/" && source[index + 1] === "*") {
      const end = source.indexOf("*/", index + 2);
      const stop = end < 0 ? source.length : end + 2;
      tokens.push({ kind: "comment", text: source.slice(index, stop) });
      index = stop;
      continue;
    }
    if (ch === "'" || ch === '"') {
      const stop = readString(source, index, ch);
      const token: Token = { kind: "string", text: source.slice(index, stop) };
      tokens.push(token);
      prevSig = token;
      index = stop;
      continue;
    }
    if (ch === "`") {
      const stop = readTemplate(source, index);
      const token: Token = { kind: "template", text: source.slice(index, stop) };
      tokens.push(token);
      prevSig = token;
      index = stop;
      continue;
    }
    if (ch === "/" && canStartRegex(prevSig)) {
      const stop = readRegex(source, index);
      if (stop !== null) {
        const token: Token = { kind: "regex", text: source.slice(index, stop) };
        tokens.push(token);
        prevSig = token;
        index = stop;
        continue;
      }
    }
    if (isDigit(ch) || (ch === "." && index + 1 < source.length && isDigit(source[index + 1]))) {
      let stop = index + 1;
      while (stop < source.length) {
        const c = source[stop];
        if (isIdentPart(c) || c === ".") { stop++; continue; }
        if ((c === "+" || c === "-") && (source[stop - 1] === "e" || source[stop - 1] === "E")) { stop++; continue; }
        break;
      }
      const token: Token = { kind: "number", text: source.slice(index, stop) };
      tokens.push(token);
      prevSig = token;
      index = stop;
      continue;
    }
    if (isIdentStart(ch)) {
      let stop = index + 1;
      while (stop < source.length && isIdentPart(source[stop])) stop++;
      const token: Token = { kind: "word", text: source.slice(index, stop) };
      tokens.push(token);
      prevSig = token;
      index = stop;
      continue;
    }
    let matched: string | null = null;
    for (const op of multiCharPunct) {
      if (source.startsWith(op, index)) { matched = op; break; }
    }
    const text = matched ?? ch;
    const token: Token = { kind: "punct", text };
    tokens.push(token);
    prevSig = token;
    index += text.length;
  }
  return tokens;
}

function closingFor(open: "(" | "[" | "{"): ")" | "]" | "}" {
  return open === "(" ? ")" : open === "[" ? "]" : "}";
}

function looksLikeBlock(prevSig: Node | null, prevPrevSig: Node | null, children: readonly Node[]): boolean {
  if (prevSig?.kind === "token") {
    const t = prevSig.token;
    if (t.kind === "punct") {
      if (t.text === "=>") return true;
      if (t.text === "(" || t.text === "[" || t.text === "," || t.text === ":" || t.text === "?" || binaryPunct.has(t.text) || t.text === "...") return false;
    }
    if (t.kind === "word") {
      if (t.text === "else" || t.text === "try" || t.text === "finally" || t.text === "do" || t.text === "static") return true;
      if (t.text === "return" || t.text === "throw" || t.text === "await" || t.text === "yield" || t.text === "export" || t.text === "import") return false;
      // `class Foo {` or `class Foo extends Bar {`
      if (prevPrevSig?.kind === "token" && prevPrevSig.token.kind === "word" && (prevPrevSig.token.text === "class" || prevPrevSig.token.text === "extends")) return true;
    }
  }
  if (prevSig?.kind === "group" && prevSig.open === "(") return true;
  // Fall back to inspecting direct contents for statement indicators.
  for (const child of children) {
    if (child.kind === "token" && child.token.kind === "punct" && child.token.text === ";") return true;
    if (child.kind === "token" && child.token.kind === "word" && statementKeywords.has(child.token.text)) {
      // Property name like `{ return: 1 }` is followed by `:`, not a statement.
      const idx = children.indexOf(child);
      const next = nextSignificant(children, idx + 1);
      if (!(next?.kind === "token" && next.token.kind === "punct" && (next.token.text === ":" || next.token.text === "," || next.token.text === "("))) return true;
    }
  }
  return false;
}

function nextSignificant(nodes: readonly Node[], from: number): Node | null {
  for (let i = from; i < nodes.length; i++) {
    const node = nodes[i];
    if (node.kind === "token" && (node.token.kind === "newline" || node.token.kind === "comment")) continue;
    return node;
  }
  return null;
}

function parseTree(tokens: readonly Token[]): readonly Node[] | null {
  type Frame = { open: "(" | "[" | "{"; close: ")" | "]" | "}"; children: Node[]; prevSig: Node | null; prevPrevSig: Node | null; isForHeader: boolean };
  const root: Node[] = [];
  const stack: Frame[] = [];
  let prevSig: Node | null = null;
  let prevPrevSig: Node | null = null;

  const target = () => (stack.length > 0 ? stack[stack.length - 1].children : root);

  for (const token of tokens) {
    if (token.kind === "punct" && (token.text === "(" || token.text === "[" || token.text === "{")) {
      const open = token.text;
      const isForHeader = open === "(" && (
        (prevSig?.kind === "token" && prevSig.token.kind === "word" && prevSig.token.text === "for")
        || (prevSig?.kind === "token" && prevSig.token.kind === "word" && prevSig.token.text === "await"
          && prevPrevSig?.kind === "token" && prevPrevSig.token.kind === "word" && prevPrevSig.token.text === "for")
      );
      stack.push({ open, close: closingFor(open), children: [], prevSig, prevPrevSig, isForHeader });
      prevSig = null;
      prevPrevSig = null;
      continue;
    }
    if (token.kind === "punct" && (token.text === ")" || token.text === "]" || token.text === "}")) {
      const frame = stack.pop();
      if (!frame || frame.close !== token.text) return null;
      const isBlock = frame.open === "{" && looksLikeBlock(frame.prevSig, frame.prevPrevSig, frame.children);
      const group: Node = { kind: "group", open: frame.open, close: frame.close, children: frame.children, isBlock, isForHeader: frame.isForHeader };
      target().push(group);
      prevPrevSig = frame.prevSig;
      prevSig = group;
      continue;
    }
    const node: Node = { kind: "token", token };
    target().push(node);
    if (token.kind !== "newline" && token.kind !== "comment") {
      prevPrevSig = prevSig;
      prevSig = node;
    }
  }
  return stack.length === 0 ? root : null;
}

function isUnaryPosition(prev: Node | null): boolean {
  if (!prev) return true;
  if (prev.kind === "group") return prev.open === "{" && prev.isBlock;
  const t = prev.token;
  if (t.kind === "word") return !valueEndKeywords.has(t.text) && regexFollowingKeywords.has(t.text);
  if (t.kind === "punct") return t.text !== ")" && t.text !== "]" && t.text !== "}" && t.text !== "++" && t.text !== "--";
  return false;
}

function needsSpaceBetween(prev: Node, next: Node, prevPrev: Node | null, ternaryDepth: number): boolean {
  if (prev.kind === "token" && prev.token.kind === "comment") return true;
  if (next.kind === "token" && next.token.kind === "comment") return true;

  // Group followed by something
  if (prev.kind === "group") {
    if (next.kind === "group") {
      if (next.open === "{") return true;
      return false;
    }
    const nt = next.token;
    if (nt.kind === "punct") {
      if (nt.text === "." || nt.text === "?." || nt.text === "," || nt.text === ";" || nt.text === "++" || nt.text === "--") return false;
      if (nt.text === ":") return ternaryDepth > 0;
      return true;
    }
    // `) foo` or `} else`
    return true;
  }

  // Something followed by a group
  if (next.kind === "group") {
    const pt = prev.token;
    if (next.open === "(") {
      if (pt.kind === "word") return spaceBeforeParenKeywords.has(pt.text) || regexFollowingKeywords.has(pt.text);
      if (pt.kind === "punct") return binaryPunct.has(pt.text) || pt.text === "," || pt.text === ";" || pt.text === ":" || pt.text === "?";
      return false;
    }
    if (next.open === "[") {
      if (pt.kind === "word") return regexFollowingKeywords.has(pt.text) || statementKeywords.has(pt.text);
      if (pt.kind === "punct") return binaryPunct.has(pt.text) || pt.text === "," || pt.text === ";" || pt.text === ":" || pt.text === "?" || pt.text === "...";
      return false;
    }
    // `{`
    if (pt.kind === "punct" && (pt.text === "." || pt.text === "?." || pt.text === "!" || pt.text === "~" || pt.text === "...")) return false;
    return true;
  }

  // Token followed by token
  const pt = prev.token;
  const nt = next.token;

  if (pt.kind === "punct" && (pt.text === "." || pt.text === "?.")) return false;
  if (nt.kind === "punct" && (nt.text === "." || nt.text === "?." || nt.text === "," || nt.text === ";")) return false;
  if (pt.kind === "punct" && (pt.text === "!" || pt.text === "~" || pt.text === "...")) return false;
  if (pt.kind === "punct" && (pt.text === "+" || pt.text === "-") && isUnaryPosition(prevPrev)) return false;
  if (pt.kind === "punct" && (pt.text === "++" || pt.text === "--") && isUnaryPosition(prevPrev)) return false;
  if (nt.kind === "punct" && (nt.text === "++" || nt.text === "--") && !isUnaryPosition(prev)) return false;
  if (pt.kind === "punct" && (pt.text === "," || pt.text === ";" || pt.text === ":")) return true;
  if (nt.kind === "punct" && nt.text === ":") return ternaryDepth > 0;
  if (pt.kind === "punct" && pt.text === "?") return true;
  if (nt.kind === "punct" && nt.text === "?") return true;
  if (pt.kind === "punct" && binaryPunct.has(pt.text)) return true;
  if (nt.kind === "punct" && binaryPunct.has(nt.text)) return true;
  if (pt.kind === "word" && (nt.kind === "word" || nt.kind === "number" || nt.kind === "string" || nt.kind === "template" || nt.kind === "regex")) return true;
  return false;
}

function stripNewlines(nodes: readonly Node[]): Node[] {
  return nodes.filter(node => !(node.kind === "token" && node.token.kind === "newline"));
}

function renderFlatNodes(nodes: readonly Node[]): string | null {
  const clean = stripNewlines(nodes);
  let out = "";
  let prev: Node | null = null;
  let prevPrev: Node | null = null;
  let ternary = 0;

  for (const node of clean) {
    if (node.kind === "token") {
      if (node.token.kind === "comment" && (node.token.text.startsWith("//") || node.token.text.includes("\n"))) return null;
      if (node.token.kind === "template" && node.token.text.includes("\n")) return null;
      if (node.token.kind === "punct" && node.token.text === ";") return null;
    } else if (node.isBlock) {
      return null;
    }

    if (prev && needsSpaceBetween(prev, node, prevPrev, ternary)) out += " ";
    if (node.kind === "token") {
      if (node.token.kind === "punct" && node.token.text === "?") ternary++;
      else if (node.token.kind === "punct" && node.token.text === ":" && ternary > 0) ternary--;
      out += node.token.text;
    } else {
      const inner = renderFlatGroup(node);
      if (inner === null) return null;
      out += inner;
    }
    prevPrev = prev;
    prev = node;
  }
  return out;
}

function renderFlatGroup(group: Extract<Node, { kind: "group" }>): string | null {
  if (group.isBlock) return null;
  if (group.isForHeader) {
    // Allow `;` inside `for (let i = 0; i < n; i++)`
    const clean = stripNewlines(group.children);
    let out = "";
    let prev: Node | null = null;
    let prevPrev: Node | null = null;
    let ternary = 0;
    for (const node of clean) {
      if (node.kind === "token" && node.token.kind === "comment") return null;
      if (node.kind === "token" && node.token.kind === "template" && node.token.text.includes("\n")) return null;
      if (prev && needsSpaceBetween(prev, node, prevPrev, ternary)) out += " ";
      if (node.kind === "token") {
        if (node.token.kind === "punct" && node.token.text === "?") ternary++;
        else if (node.token.kind === "punct" && node.token.text === ":" && ternary > 0) ternary--;
        out += node.token.text;
      } else {
        const inner = renderFlatGroup(node);
        if (inner === null) return null;
        out += inner;
      }
      prevPrev = prev;
      prev = node;
    }
    return `(${out})`;
  }
  const inner = renderFlatNodes(group.children);
  if (inner === null) return null;
  if (!inner) return group.open + group.close;
  if (group.open === "{") return `{ ${inner} }`;
  return `${group.open}${inner}${group.close}`;
}

function splitByComma(nodes: readonly Node[]): Node[][] {
  const parts: Node[][] = [];
  let current: Node[] = [];
  for (const node of nodes) {
    if (node.kind === "token" && node.token.kind === "newline") continue;
    if (node.kind === "token" && node.token.kind === "punct" && node.token.text === ",") {
      parts.push(current);
      current = [];
    } else {
      current.push(node);
    }
  }
  if (current.length > 0) parts.push(current);
  return parts;
}

function hasTopLevelComma(nodes: readonly Node[]): boolean {
  return nodes.some(node => node.kind === "token" && node.token.kind === "punct" && node.token.text === ",");
}

// Split a statement list (top-level or block body) into individual statements / comments.
function splitStatements(nodes: readonly Node[]): Node[][] {
  const statements: Node[][] = [];
  let current: Node[] = [];

  const flush = () => {
    if (current.length > 0) { statements.push(current); current = []; }
  };

  for (let i = 0; i < nodes.length; i++) {
    const node = nodes[i];
    if (node.kind === "token" && node.token.kind === "newline") {
      // If the previous token ended a complete line (comment, block, or ASI statement with an explicit newline)
      // only break when current ends with a comment or a statement-ending token followed by a statement starter.
      const last = current[current.length - 1];
      const next = nextSignificant(nodes, i + 1);
      if (!last) continue;
      if (last.kind === "token" && last.token.kind === "comment") { flush(); continue; }
      if (last.kind === "group" && last.isBlock) {
        if (!(next?.kind === "token" && next.token.kind === "word" && blockFollowKeywords.has(next.token.text))) flush();
        continue;
      }
      if (next?.kind === "token" && next.token.kind === "comment") { flush(); continue; }
      // ASI: if the next line starts with a statement keyword and the previous token isn't an operator/comma/dot.
      if (next?.kind === "token" && next.token.kind === "word" && statementKeywords.has(next.token.text)
        && !(last.kind === "token" && last.token.kind === "punct" && (binaryPunct.has(last.token.text) || last.token.text === "," || last.token.text === "." || last.token.text === "?." || last.token.text === "?" || last.token.text === ":"))) {
        flush();
      }
      continue;
    }

    if (node.kind === "token" && node.token.kind === "comment") {
      if (current.length === 0) {
        statements.push([node]);
      } else {
        // Inline comment on the same line vs standalone comment after a newline.
        const prevRaw = nodes[i - 1];
        if (prevRaw?.kind === "token" && prevRaw.token.kind === "newline") {
          flush();
          statements.push([node]);
        } else {
          current.push(node);
          if (node.token.text.startsWith("//")) flush();
        }
      }
      continue;
    }

    current.push(node);

    if (node.kind === "token" && node.token.kind === "punct" && node.token.text === ";") {
      // Keep a trailing `//` comment on the same line if immediately following `;` without newline.
      const nextRaw = nodes[i + 1];
      if (nextRaw?.kind === "token" && nextRaw.token.kind === "comment" && nextRaw.token.text.startsWith("//")) {
        current.push(nextRaw);
        i++;
      }
      flush();
      continue;
    }

    if (node.kind === "group" && node.isBlock) {
      const next = nextSignificant(nodes, i + 1);
      const continues = (next?.kind === "token" && next.token.kind === "word" && blockFollowKeywords.has(next.token.text))
        || (next?.kind === "token" && next.token.kind === "punct" && (next.token.text === ";" || next.token.text === "," || next.token.text === "." || next.token.text === "?."));
      if (!continues) flush();
    }
  }
  flush();
  return statements;
}

function pad(level: number): string {
  return "  ".repeat(level);
}

function renderSequence(nodes: readonly Node[], indent: number, startCol: number): string {
  const clean = stripNewlines(nodes);
  let out = "";
  let col = startCol;
  let prev: Node | null = null;
  let prevPrev: Node | null = null;
  let ternary = 0;

  const append = (text: string) => {
    out += text;
    const nl = text.lastIndexOf("\n");
    col = nl < 0 ? col + text.length : text.length - nl - 1;
  };

  for (let i = 0; i < clean.length; i++) {
    const node = clean[i];
    // Break long method chains cleanly before `.` when the line is already wide.
    if (node.kind === "token" && node.token.kind === "punct" && (node.token.text === "." || node.token.text === "?.")
      && prev?.kind === "group" && prev.open === "(" && col > maxLineWidth - 16) {
      const rest = renderFlatNodes(clean.slice(i));
      if (rest === null || col + rest.length > maxLineWidth) {
        append(`\n${pad(indent + 1)}${node.token.text}`);
        prevPrev = prev;
        prev = node;
        continue;
      }
    }

    if (prev && needsSpaceBetween(prev, node, prevPrev, ternary)) append(" ");

    if (node.kind === "token") {
      if (node.token.kind === "punct" && node.token.text === "?") ternary++;
      else if (node.token.kind === "punct" && node.token.text === ":" && ternary > 0) ternary--;
      append(node.token.text);
    } else {
      append(renderGroup(node, indent, col));
    }

    prevPrev = prev;
    prev = node;
  }
  return out;
}

function renderGroup(group: Extract<Node, { kind: "group" }>, indent: number, col: number): string {
  if (group.isBlock) {
    const statements = splitStatements(group.children);
    if (statements.length === 0) return "{}";
    const lines = statements.map(stmt => pad(indent + 1) + renderSequence(stmt, indent + 1, (indent + 1) * 2));
    return `{\n${lines.join("\n")}\n${pad(indent)}}`;
  }

  const flat = renderFlatGroup(group);
  if (flat !== null) {
    const widthLimit = group.open === "(" ? maxLineWidth : Math.min(maxLineWidth, col + maxInlineCollectionWidth);
    if (col + flat.length <= widthLimit && (group.open === "(" || flat.length <= maxInlineCollectionWidth)) {
      return flat;
    }
  }

  if (group.isForHeader) {
    return flat ?? `(${renderSequence(group.children, indent, col + 1)})`;
  }

  if (group.open === "[" || group.open === "{") {
    const items = splitByComma(group.children);
    if (items.length === 0) return group.open + group.close;
    const lines = items.map(item => `${pad(indent + 1)}${renderSequence(item, indent + 1, (indent + 1) * 2)},`);
    return `${group.open}\n${lines.join("\n")}\n${pad(indent)}${group.close}`;
  }

  // `(...)` that did not fit flat
  const clean = stripNewlines(group.children);
  if (clean.length === 0) return "()";
  if (hasTopLevelComma(clean)) {
    const args = splitByComma(clean);
    const lines = args.map((arg, index) => `${pad(indent + 1)}${renderSequence(arg, indent + 1, (indent + 1) * 2)}${index < args.length - 1 ? "," : ""}`);
    return `(\n${lines.join("\n")}\n${pad(indent)})`;
  }
  // Single argument/expression inside `(...)`: if it begins with `[` or `{` or is a call expression wrapping one,
  // format inline without extra outer blank wrap unless it's a long compound expression like `(await ...)`.
  if (clean.length === 1 && clean[0].kind === "group" && (clean[0].open === "[" || clean[0].open === "{")) {
    return `(${renderGroup(clean[0], indent, col + 1)})`;
  }
  return `(\n${pad(indent + 1)}${renderSequence(clean, indent + 1, (indent + 1) * 2)}\n${pad(indent)})`;
}

/** Normalizes CRLF/CR line endings and strips a single trailing newline. */
function normalizeSource(source: string): string {
  return source.replace(/\r\n?/gu, "\n").replace(/\n$/u, "");
}

/**
 * Formats JavaScript source code with 2-space indentation and clean line breaks.
 * Returns the original normalized source unchanged if formatting is not applicable or parsing fails.
 */
export function formatJavaScript(source: string): string {
  const normalized = normalizeSource(source);
  if (!normalized.trim() || normalized.length > maxFormatLength) return normalized;
  const tokens = tokenize(normalized);
  const tree = parseTree(tokens);
  if (!tree) return normalized;
  const statements = splitStatements(tree);
  if (statements.length === 0) return normalized;
  return statements.map(stmt => renderSequence(stmt, 0, 0)).join("\n");
}

/**
 * Heuristic: returns true when a script looks compact/minified (e.g. long lines or multiple statements packed onto one
 * line) and formatting meaningfully improves its readability. Already-clean multiline scripts return false so their
 * original line numbers remain visible by default.
 */
export function isCompactJavaScript(source: string): boolean {
  const normalized = normalizeSource(source);
  if (!normalized.trim() || normalized.length > maxFormatLength) return false;
  const lines = normalized.split("\n");
  const hasLongLine = lines.some(line => {
    const trimmed = line.trim();
    if (!trimmed || trimmed.startsWith("//")) return false;
    return line.length > 100;
  });
  const hasPackedStatements = lines.some(line => {
    const trimmed = line.trim();
    if (!trimmed || trimmed.startsWith("//") || /\bfor\s*\(/u.test(trimmed)) return false;
    // Two or more `;` with code after the first one on a single line.
    const semi = trimmed.indexOf(";");
    return semi >= 0 && semi < trimmed.length - 1 && !/^;\s*\/\//u.test(trimmed.slice(semi));
  });
  const hasCrampedArrows = lines.some(line => {
    const trimmed = line.trim();
    if (!trimmed || trimmed.startsWith("//")) return false;
    return line.length > 72 && /\w=>\w|\?\?\w|","/.test(trimmed);
  });
  if (!hasLongLine && !hasPackedStatements && !hasCrampedArrows) return false;
  return formatJavaScript(normalized) !== normalized;
}
