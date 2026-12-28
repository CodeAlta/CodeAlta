/**
 * Lightweight, dependency-free JavaScript pretty-printer for Code Mode `exec` scripts.
 *
 * Models frequently emit compact or single-line JavaScript in `exec` tool calls. This formatter tokenizes JavaScript
 * accurately (preserving strings, template literals with `${...}` including nested regex literals, regex literals vs
 * division including after control-flow headers, ASI-significant newlines, token boundaries, and line comments), groups
 * matched brackets with a strict nesting-depth cap, and emits clean 2-space indented code in linear time. If the input
 * exceeds safety limits, has unbalanced delimiters, or cannot be formatted safely, it falls back to the original source.
 */

type TokenKind = "word" | "number" | "string" | "template" | "regex" | "punct" | "comment" | "newline";

type Token = Readonly<{ kind: TokenKind; text: string }>;

type Node =
  | Readonly<{ kind: "token"; token: Token }>
  | Readonly<{ kind: "group"; open: "(" | "[" | "{"; close: ")" | "]" | "}"; children: readonly Node[]; isBlock: boolean; isForHeader: boolean }>;

const maxFormatLength = 128 * 1024;
const maxNestingDepth = 64;
const maxLineWidth = 80;
const maxInlineCollectionWidth = 64;

const regexFollowingKeywords = new Set([
  "return", "case", "throw", "in", "of", "typeof", "void", "delete", "await", "yield", "new", "else", "do", "instanceof", "export", "default",
]);

const controlHeaderKeywords = new Set(["if", "while", "for", "with"]);

const spaceBeforeParenKeywords = new Set(["if", "for", "while", "switch", "catch", "with"]);

const restrictedProductionKeywords = new Set(["return", "throw", "break", "continue", "yield"]);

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

function canStartRegex(prev: Token | null, prevEndedControlHeader: boolean): boolean {
  if (!prev) return true;
  if (prevEndedControlHeader) return true;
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

// Scans a template literal starting at `start` (pointing at `` ` ``), handling nested `${...}` expressions
// (including strings, comments, nested templates, and regex literals) iteratively with a strict depth bound.
// Returns the end index, or -1 if nesting exceeds maxNestingDepth or delimiters are unbalanced.
function readTemplate(source: string, start: number, templateDepth: number): number {
  if (templateDepth > maxNestingDepth) return -1;
  let index = start + 1;
  while (index < source.length) {
    const ch = source[index];
    if (ch === "\\") { index += 2; continue; }
    if (ch === "`") return index + 1;
    if (ch === "$" && source[index + 1] === "{") {
      index += 2;
      let braceDepth = 1;
      let prevSig: Token | null = null;
      let prevPrevSig: Token | null = null;
      const parenHeaders: boolean[] = [];
      let prevEndedHeader = false;
      while (index < source.length && braceDepth > 0) {
        const inner = source[index];
        if (inner === " " || inner === "\t" || inner === "\r" || inner === "\n") { index++; continue; }
        if (inner === "'" || inner === '"') {
          const stop = readString(source, index, inner);
          prevPrevSig = prevSig;
          prevSig = { kind: "string", text: source.slice(index, stop) };
          prevEndedHeader = false;
          index = stop;
          continue;
        }
        if (inner === "`") {
          const stop = readTemplate(source, index, templateDepth + 1);
          if (stop < 0) return -1;
          prevPrevSig = prevSig;
          prevSig = { kind: "template", text: "" };
          prevEndedHeader = false;
          index = stop;
          continue;
        }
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
        if (inner === "/" && canStartRegex(prevSig, prevEndedHeader)) {
          const stop = readRegex(source, index);
          if (stop !== null) {
            prevPrevSig = prevSig;
            prevSig = { kind: "regex", text: source.slice(index, stop) };
            prevEndedHeader = false;
            index = stop;
            continue;
          }
        }
        if (isDigit(inner)) {
          let stop = index + 1;
          while (stop < source.length && (isIdentPart(source[stop]) || source[stop] === ".")) stop++;
          prevPrevSig = prevSig;
          prevSig = { kind: "number", text: source.slice(index, stop) };
          prevEndedHeader = false;
          index = stop;
          continue;
        }
        if (isIdentStart(inner)) {
          let stop = index + 1;
          while (stop < source.length && isIdentPart(source[stop])) stop++;
          prevPrevSig = prevSig;
          prevSig = { kind: "word", text: source.slice(index, stop) };
          prevEndedHeader = false;
          index = stop;
          continue;
        }
        if (inner === "(") {
          const isControl = (prevSig?.kind === "word" && controlHeaderKeywords.has(prevSig.text))
            || (prevSig?.kind === "word" && prevSig.text === "await" && prevPrevSig?.kind === "word" && prevPrevSig.text === "for");
          parenHeaders.push(isControl);
          if (parenHeaders.length > maxNestingDepth) return -1;
          prevPrevSig = prevSig;
          prevSig = { kind: "punct", text: "(" };
          prevEndedHeader = false;
          index++;
          continue;
        }
        if (inner === ")") {
          prevEndedHeader = parenHeaders.pop() === true;
          prevPrevSig = prevSig;
          prevSig = { kind: "punct", text: ")" };
          index++;
          continue;
        }
        if (inner === "{") {
          braceDepth++;
          if (braceDepth > maxNestingDepth) return -1;
          prevPrevSig = prevSig;
          prevSig = { kind: "punct", text: "{" };
          prevEndedHeader = false;
          index++;
          continue;
        }
        if (inner === "}") {
          braceDepth--;
          prevPrevSig = prevSig;
          prevSig = { kind: "punct", text: "}" };
          prevEndedHeader = false;
          index++;
          continue;
        }
        let matched: string | null = null;
        for (const op of multiCharPunct) {
          if (source.startsWith(op, index)) { matched = op; break; }
        }
        const text = matched ?? inner;
        prevPrevSig = prevSig;
        prevSig = { kind: "punct", text };
        prevEndedHeader = false;
        index += text.length;
      }
      if (braceDepth !== 0) return -1;
      continue;
    }
    index++;
  }
  return -1;
}

function tokenize(source: string): Token[] | null {
  const tokens: Token[] = [];
  let index = 0;
  const state: { prevSig: Token | null; prevPrevSig: Token | null; prevEndedControlHeader: boolean } = {
    prevSig: null,
    prevPrevSig: null,
    prevEndedControlHeader: false,
  };
  const parenHeaders: boolean[] = [];

  const pushSig = (token: Token, endedHeader = false) => {
    tokens.push(token);
    state.prevPrevSig = state.prevSig;
    state.prevSig = token;
    state.prevEndedControlHeader = endedHeader;
  };

  while (index < source.length) {
    const ch = source[index];
    if (ch === " " || ch === "\t" || ch === "\r") { index++; continue; }
    if (ch === "\n") {
      // Collapse consecutive newlines into a single newline token to guarantee O(n) downstream passes.
      if (tokens.length > 0 && tokens[tokens.length - 1].kind !== "newline") {
        tokens.push({ kind: "newline", text: "\n" });
      }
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
      if (end < 0) return null;
      tokens.push({ kind: "comment", text: source.slice(index, end + 2) });
      index = end + 2;
      continue;
    }
    if (ch === "'" || ch === '"') {
      const stop = readString(source, index, ch);
      if (stop <= index + 1 || source[stop - 1] !== ch) return null;
      pushSig({ kind: "string", text: source.slice(index, stop) });
      index = stop;
      continue;
    }
    if (ch === "`") {
      const stop = readTemplate(source, index, 1);
      if (stop < 0) return null;
      pushSig({ kind: "template", text: source.slice(index, stop) });
      index = stop;
      continue;
    }
    if (ch === "/" && canStartRegex(state.prevSig, state.prevEndedControlHeader)) {
      const stop = readRegex(source, index);
      if (stop !== null) {
        pushSig({ kind: "regex", text: source.slice(index, stop) });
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
      pushSig({ kind: "number", text: source.slice(index, stop) });
      index = stop;
      continue;
    }
    if (isIdentStart(ch)) {
      let stop = index + 1;
      while (stop < source.length && isIdentPart(source[stop])) stop++;
      pushSig({ kind: "word", text: source.slice(index, stop) });
      index = stop;
      continue;
    }
    let matched: string | null = null;
    for (const op of multiCharPunct) {
      if (source.startsWith(op, index)) { matched = op; break; }
    }
    const text = matched ?? ch;
    if (text === "(") {
      const isControl = (state.prevSig?.kind === "word" && controlHeaderKeywords.has(state.prevSig.text))
        || (state.prevSig?.kind === "word" && state.prevSig.text === "await" && state.prevPrevSig?.kind === "word" && state.prevPrevSig.text === "for");
      parenHeaders.push(isControl);
      if (parenHeaders.length > maxNestingDepth) return null;
      pushSig({ kind: "punct", text });
    } else if (text === ")") {
      const endedControl = parenHeaders.pop() === true;
      pushSig({ kind: "punct", text }, endedControl);
    } else {
      pushSig({ kind: "punct", text });
    }
    index += text.length;
  }
  return tokens;
}

function closingFor(open: "(" | "[" | "{"): ")" | "]" | "}" {
  return open === "(" ? ")" : open === "[" ? "]" : "}";
}

function nextSignificant(nodes: readonly Node[], from: number): Node | null {
  for (let i = from; i < nodes.length; i++) {
    const node = nodes[i];
    if (node.kind === "token" && (node.token.kind === "newline" || node.token.kind === "comment")) continue;
    return node;
  }
  return null;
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
      if (prevPrevSig?.kind === "token" && prevPrevSig.token.kind === "word" && (prevPrevSig.token.text === "class" || prevPrevSig.token.text === "extends")) return true;
    }
  }
  if (prevSig?.kind === "group" && prevSig.open === "(") return true;
  for (let idx = 0; idx < children.length; idx++) {
    const child = children[idx];
    if (child.kind === "token" && child.token.kind === "punct" && child.token.text === ";") return true;
    if (child.kind === "token" && child.token.kind === "word" && statementKeywords.has(child.token.text)) {
      const next = nextSignificant(children, idx + 1);
      if (!(next?.kind === "token" && next.token.kind === "punct" && (next.token.text === ":" || next.token.text === "," || next.token.text === "("))) return true;
    }
  }
  return false;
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
      if (stack.length >= maxNestingDepth) return null;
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

  if (prev.kind === "group") {
    if (next.kind === "group") return next.open === "{";
    const nt = next.token;
    if (nt.kind === "punct") {
      if (nt.text === "." || nt.text === "?." || nt.text === "," || nt.text === ";" || nt.text === "++" || nt.text === "--") return false;
      if (nt.text === ":") return ternaryDepth > 0;
      return true;
    }
    return true;
  }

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
    if (pt.kind === "punct" && (pt.text === "." || pt.text === "?." || pt.text === "!" || pt.text === "~" || pt.text === "...")) return false;
    return true;
  }

  const pt = prev.token;
  const nt = next.token;

  // Prevent adjacent token merging: `- -x` must not become `--x`, `+ +x` must not become `++x`,
  // `1 .toString()` must not become `1.toString()`, `/ /re/` must not become `//re/`.
  if (pt.kind === "punct" && nt.kind === "punct") {
    if ((pt.text === "-" || pt.text === "--") && (nt.text === "-" || nt.text === "--")) return true;
    if ((pt.text === "+" || pt.text === "++") && (nt.text === "+" || nt.text === "++")) return true;
    if (pt.text === "/" && (nt.text === "/" || nt.text === "*")) return true;
  }
  if (pt.kind === "number" && (nt.kind === "word" || (nt.kind === "punct" && nt.text === "."))) return true;
  if ((pt.kind === "string" || pt.kind === "template" || pt.kind === "regex") && nt.kind === "word") return true;
  if (pt.kind === "punct" && pt.text === "/" && nt.kind === "regex") return true;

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

function stripNonSignificantNewlines(nodes: readonly Node[]): Node[] {
  const result: Node[] = [];
  for (let i = 0; i < nodes.length; i++) {
    const node = nodes[i];
    if (node.kind === "token" && node.token.kind === "newline") continue;
    result.push(node);
  }
  return result;
}

// Renders a node slice flat on one line, aborting immediately if the output would exceed `budget` chars.
function renderFlatSlice(nodes: readonly Node[], startIndex: number, budget: number): string | null {
  let out = "";
  let prev: Node | null = null;
  let prevPrev: Node | null = null;
  let ternary = 0;

  for (let i = startIndex; i < nodes.length; i++) {
    const node = nodes[i];
    if (node.kind === "token") {
      if (node.token.kind === "newline") {
        // Never collapse an ASI-significant newline after return/throw/break/continue/yield.
        if (prev?.kind === "token" && prev.token.kind === "word" && restrictedProductionKeywords.has(prev.token.text)) return null;
        continue;
      }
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
      const inner = renderFlatGroup(node, budget - out.length);
      if (inner === null) return null;
      out += inner;
    }
    if (out.length > budget) return null;
    prevPrev = prev;
    prev = node;
  }
  return out;
}

function renderFlatGroup(group: Extract<Node, { kind: "group" }>, budget: number): string | null {
  if (group.isBlock || budget < 2) return null;
  if (group.isForHeader) {
    let out = "";
    let prev: Node | null = null;
    let prevPrev: Node | null = null;
    let ternary = 0;
    for (const node of group.children) {
      if (node.kind === "token" && node.token.kind === "newline") continue;
      if (node.kind === "token" && node.token.kind === "comment") return null;
      if (node.kind === "token" && node.token.kind === "template" && node.token.text.includes("\n")) return null;
      if (prev && needsSpaceBetween(prev, node, prevPrev, ternary)) out += " ";
      if (node.kind === "token") {
        if (node.token.kind === "punct" && node.token.text === "?") ternary++;
        else if (node.token.kind === "punct" && node.token.text === ":" && ternary > 0) ternary--;
        out += node.token.text;
      } else {
        const inner = renderFlatGroup(node, budget - out.length - 2);
        if (inner === null) return null;
        out += inner;
      }
      if (out.length + 2 > budget) return null;
      prevPrev = prev;
      prev = node;
    }
    return `(${out})`;
  }
  const inner = renderFlatSlice(group.children, 0, budget - 2);
  if (inner === null) return null;
  if (!inner) return group.open + group.close;
  const result = group.open === "{" ? `{ ${inner} }` : `${group.open}${inner}${group.close}`;
  return result.length <= budget ? result : null;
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
  for (const node of nodes) {
    if (node.kind === "token" && node.token.kind === "punct" && node.token.text === ",") return true;
  }
  return false;
}

function startsWithRestElement(nodes: readonly Node[]): boolean {
  const first = nextSignificant(nodes, 0);
  return first?.kind === "token" && first.token.kind === "punct" && first.token.text === "...";
}

function endsWithLineComment(nodes: readonly Node[]): boolean {
  for (let i = nodes.length - 1; i >= 0; i--) {
    const node = nodes[i];
    if (node.kind === "token" && node.token.kind === "newline") continue;
    return node.kind === "token" && node.token.kind === "comment" && node.token.text.startsWith("//");
  }
  return false;
}

function splitStatements(nodes: readonly Node[]): Node[][] {
  const statements: Node[][] = [];
  let current: Node[] = [];

  const flush = () => {
    if (current.length > 0) { statements.push(current); current = []; }
  };

  for (let i = 0; i < nodes.length; i++) {
    const node = nodes[i];
    if (node.kind === "token" && node.token.kind === "newline") {
      const last = current[current.length - 1];
      if (!last) continue;
      // Restricted productions: a newline immediately after return/throw/break/continue/yield ends the statement (ASI).
      if (last.kind === "token" && last.token.kind === "word" && restrictedProductionKeywords.has(last.token.text)) {
        flush();
        continue;
      }
      const next = nextSignificant(nodes, i + 1);
      if (last.kind === "token" && last.token.kind === "comment") { flush(); continue; }
      if (last.kind === "group" && last.isBlock) {
        if (!(next?.kind === "token" && next.token.kind === "word" && blockFollowKeywords.has(next.token.text))) flush();
        continue;
      }
      if (next?.kind === "token" && next.token.kind === "comment") { flush(); continue; }
      // ASI before prefix `++` / `--` on a new line.
      if (next?.kind === "token" && next.token.kind === "punct" && (next.token.text === "++" || next.token.text === "--")) {
        flush();
        continue;
      }
      // ASI when the next line starts with a statement keyword and the previous token does not continue an expression.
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
        const prevRaw = nodes[i - 1];
        if (prevRaw?.kind === "token" && prevRaw.token.kind === "newline") {
          flush();
          statements.push([node]);
        } else {
          const last = current[current.length - 1];
          current.push(node);
          if (node.token.text.startsWith("//")
            || (node.token.text.includes("\n") && last?.kind === "token" && last.token.kind === "word" && restrictedProductionKeywords.has(last.token.text))) {
            flush();
          }
        }
      }
      continue;
    }

    current.push(node);

    if (node.kind === "token" && node.token.kind === "punct" && node.token.text === ";") {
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
  const clean = stripNonSignificantNewlines(nodes);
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

    // A `//` line comment MUST terminate with a newline before any subsequent token so code is never commented out.
    if (prev?.kind === "token" && prev.token.kind === "comment" && prev.token.text.startsWith("//")) {
      append(`\n${pad(indent)}`);
      prevPrev = prev;
      prev = null;
    } else if (node.kind === "token" && node.token.kind === "punct" && (node.token.text === "." || node.token.text === "?.")
      && prev?.kind === "group" && prev.open === "(" && col > maxLineWidth - 16) {
      // Break long method chains cleanly before `.` when the remaining line exceeds maxLineWidth (O(1) bounded check).
      const remainingBudget = Math.max(0, maxLineWidth - col);
      if (renderFlatSlice(clean, i, remainingBudget) === null) {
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

  const flatBudget = group.open === "(" ? Math.max(0, maxLineWidth - col) : Math.min(maxInlineCollectionWidth, Math.max(0, maxLineWidth - col));
  const flat = renderFlatGroup(group, flatBudget);
  if (flat !== null) return flat;

  if (group.isForHeader) {
    const headerFlat = renderFlatGroup(group, maxFormatLength);
    return headerFlat ?? `(${renderSequence(group.children, indent, col + 1)})`;
  }

  if (group.open === "[" || group.open === "{") {
    const items = splitByComma(group.children);
    if (items.length === 0) return group.open + group.close;
    const lines = items.map((item, index) => {
      const rendered = renderSequence(item, indent + 1, (indent + 1) * 2);
      const isLast = index === items.length - 1;
      // Never emit a trailing comma after a rest element (`...rest`), and never put a comma on the same line after a `//` comment.
      const omitComma = isLast && startsWithRestElement(item);
      if (omitComma) return `${pad(indent + 1)}${rendered}`;
      if (endsWithLineComment(item)) return `${pad(indent + 1)}${rendered}${isLast ? "" : `\n${pad(indent + 1)},`}`;
      return `${pad(indent + 1)}${rendered},`;
    });
    return `${group.open}\n${lines.join("\n")}\n${pad(indent)}${group.close}`;
  }

  const clean = stripNonSignificantNewlines(group.children);
  if (clean.length === 0) return "()";
  if (hasTopLevelComma(clean)) {
    const args = splitByComma(group.children);
    const lines = args.map((arg, index) => {
      const rendered = renderSequence(arg, indent + 1, (indent + 1) * 2);
      if (index === args.length - 1) return `${pad(indent + 1)}${rendered}`;
      if (endsWithLineComment(arg)) return `${pad(indent + 1)}${rendered}\n${pad(indent + 1)},`;
      return `${pad(indent + 1)}${rendered},`;
    });
    return `(\n${lines.join("\n")}\n${pad(indent)})`;
  }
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
 * Returns the original normalized source unchanged if formatting is not applicable, exceeds depth/length limits,
 * or cannot be parsed safely.
 */
export function formatJavaScript(source: string): string {
  const normalized = normalizeSource(source);
  if (!normalized.trim() || normalized.length > maxFormatLength) return normalized;
  try {
    const tokens = tokenize(normalized);
    if (!tokens) return normalized;
    const tree = parseTree(tokens);
    if (!tree) return normalized;
    const statements = splitStatements(tree);
    if (statements.length === 0) return normalized;
    return statements.map(stmt => renderSequence(stmt, 0, 0)).join("\n");
  } catch {
    return normalized;
  }
}

/**
 * Heuristic: returns true when a script looks compact/minified (e.g. long lines or multiple statements packed onto one
 * line) and formatting meaningfully improves its readability. Pass `preformatted` to avoid formatting twice.
 */
export function isCompactJavaScript(source: string, preformatted?: string): boolean {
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
    const semi = trimmed.indexOf(";");
    return semi >= 0 && semi < trimmed.length - 1 && !/^;\s*\/\//u.test(trimmed.slice(semi));
  });
  const hasCrampedArrows = lines.some(line => {
    const trimmed = line.trim();
    if (!trimmed || trimmed.startsWith("//")) return false;
    return line.length > 72 && /\w=>\w|\?\?\w|","/.test(trimmed);
  });
  if (!hasLongLine && !hasPackedStatements && !hasCrampedArrows) return false;
  return (preformatted ?? formatJavaScript(normalized)) !== normalized;
}
