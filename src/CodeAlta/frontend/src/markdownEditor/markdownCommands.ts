import { syntaxTree } from "@codemirror/language";
import { EditorSelection, type ChangeSpec, type EditorState } from "@codemirror/state";
import type { Command, EditorView } from "@codemirror/view";
import { findMarkdownMathAt } from "./markdownEquation";
import { isHttpUrl } from "./markdownParser";

/** Live formatting state at the current selection, used to highlight toolbar controls. */
export type ActiveFormattingState = Readonly<{
  headingLevel: 0 | 1 | 2 | 3 | 4 | 5 | 6;
  bold: boolean;
  italic: boolean;
  strike: boolean;
  inlineCode: boolean;
  link: boolean;
  bulletList: boolean;
  orderedList: boolean;
  taskList: boolean;
  blockquote: boolean;
  codeBlock: boolean;
  inTable: boolean;
  inMath: boolean;
}>;

/** Computes the active Markdown formatting state at the primary cursor position. */
export function getActiveFormattingState(state: EditorState): ActiveFormattingState {
  const head = state.selection.main.head;
  const line = state.doc.lineAt(head);
  const tree = syntaxTree(state);

  let headingLevel: 0 | 1 | 2 | 3 | 4 | 5 | 6 = 0;
  let bold = false;
  let italic = false;
  let strike = false;
  let inlineCode = false;
  let link = false;
  let bulletList = false;
  let orderedList = false;
  let taskList = false;
  let blockquote = false;
  let codeBlock = false;
  let inTable = false;

  // Walk ancestors at head (and head - 1 when cursor is right at end of an inline span)
  const checkPositions = head > line.from ? [head, head - 1] : [head];
  for (const pos of checkPositions) {
    let node = tree.resolveInner(pos, -1);
    while (node) {
      switch (node.name) {
        case "ATXHeading1": case "SetextHeading1": headingLevel = 1; break;
        case "ATXHeading2": case "SetextHeading2": headingLevel = 2; break;
        case "ATXHeading3": headingLevel = 3; break;
        case "ATXHeading4": headingLevel = 4; break;
        case "ATXHeading5": headingLevel = 5; break;
        case "ATXHeading6": headingLevel = 6; break;
        case "StrongEmphasis": bold = true; break;
        case "Emphasis": italic = true; break;
        case "Strikethrough": strike = true; break;
        case "InlineCode": inlineCode = true; break;
        case "Link": link = true; break;
        case "BulletList": bulletList = true; break;
        case "OrderedList": orderedList = true; break;
        case "Task": taskList = true; break;
        case "Blockquote": blockquote = true; break;
        case "FencedCode": case "CodeBlock": codeBlock = true; break;
        case "Table": inTable = true; break;
      }
      if (!node.parent) break;
      node = node.parent;
    }
  }

  // Fallback regex checks on current line when Lezer hasn't finished parsing or on empty prefixes
  if (headingLevel === 0) {
    const hMatch = /^\s{0,3}(#{1,6})(?:\s|$)/.exec(line.text);
    if (hMatch) headingLevel = hMatch[1]!.length as 1 | 2 | 3 | 4 | 5 | 6;
  }
  if (/^\s*[-*+]\s+\[[ xX]\]/.test(line.text)) {
    taskList = true;
    bulletList = false;
  } else if (/^\s*[-*+]\s/.test(line.text)) {
    bulletList = true;
  } else if (/^\s*\d+[.)]\s/.test(line.text)) {
    orderedList = true;
  }
  if (/^\s*>/.test(line.text)) blockquote = true;

  return {
    headingLevel,
    bold,
    italic,
    strike,
    inlineCode,
    link,
    bulletList: bulletList && !taskList,
    orderedList,
    taskList,
    blockquote,
    codeBlock,
    inTable,
    inMath: findMarkdownMathAt(state, head) !== null,
  };
}

/**
 * Toggles an inline Markdown delimiter (`**`, `*`, `~~`, `` ` ``) around the current selection,
 * or expands to the word under the caret if the selection is empty.
 */
export function toggleInlineWrap(marker: string): Command {
  return (view: EditorView) => {
    const { state } = view;
    if (state.readOnly) return false;
    const len = marker.length;
    const tr = state.changeByRange(range => {
      let from = range.from;
      let to = range.to;

      if (from === to) {
        const before = state.doc.sliceString(Math.max(0, from - len), from);
        const after = state.doc.sliceString(to, Math.min(state.doc.length, to + len));
        if (before === marker && after === marker) {
          return {
            changes: { from: from - len, to: to + len, insert: "" },
            range: EditorSelection.cursor(from - len),
          };
        }
        const word = state.wordAt(from);
        if (word) {
          from = word.from;
          to = word.to;
        } else {
          return {
            changes: { from, to, insert: `${marker}${marker}` },
            range: EditorSelection.cursor(from + len),
          };
        }
      }

      const selected = state.doc.sliceString(from, to);
      const outerBefore = state.doc.sliceString(Math.max(0, from - len), from);
      const outerAfter = state.doc.sliceString(to, Math.min(state.doc.length, to + len));
      if (outerBefore === marker && outerAfter === marker) {
        return {
          changes: [
            { from: from - len, to: from, insert: "" },
            { from: to, to: to + len, insert: "" },
          ],
          range: EditorSelection.range(from - len, to - len),
        };
      }

      if (selected.length >= len * 2 && selected.startsWith(marker) && selected.endsWith(marker)) {
        const unwrapped = selected.slice(len, -len);
        return {
          changes: { from, to, insert: unwrapped },
          range: EditorSelection.range(from, from + unwrapped.length),
        };
      }

      const wrapped = `${marker}${selected}${marker}`;
      return {
        changes: { from, to, insert: wrapped },
        range: EditorSelection.range(from + len, to + len),
      };
    });

    view.dispatch(tr, { userEvent: "input.format" });
    return true;
  };
}

/** Sets or removes the ATX heading level (`0` = paragraph, `1..6` = `#`..`######`) on the selected line(s). */
export function setHeadingLevel(level: 0 | 1 | 2 | 3 | 4 | 5 | 6): Command {
  return (view: EditorView) => {
    const { state } = view;
    if (state.readOnly) return false;
    const lineNos = selectedLineNumbers(state);
    const changes: ChangeSpec[] = [];
    const desiredPrefix = level === 0 ? "" : `${"#".repeat(level)} `;
    const tree = syntaxTree(state);
    const removedLines = new Set<number>();

    for (const lineNo of lineNos) {
      if (removedLines.has(lineNo)) continue;
      const line = state.doc.line(lineNo);
      // If on a Setext heading, strip its underline line too
      let node = tree.resolveInner(line.from, 1);
      while (node && node.name !== "SetextHeading1" && node.name !== "SetextHeading2") {
        if (!node.parent) break;
        node = node.parent;
      }
      if (node && (node.name === "SetextHeading1" || node.name === "SetextHeading2")) {
        const underlineLine = state.doc.lineAt(node.to);
        if (underlineLine.number > line.number && !removedLines.has(underlineLine.number)) {
          removedLines.add(underlineLine.number);
          const delFrom = Math.max(0, underlineLine.from - 1);
          changes.push({ from: delFrom, to: underlineLine.to, insert: "" });
        }
      }

      const existing = /^(\s{0,3})(#{1,6}[ \t]+)?/.exec(line.text);
      const indent = existing?.[1] ?? "";
      const oldHashes = existing?.[2] ?? "";
      const replaceFrom = line.from + indent.length;
      const replaceTo = replaceFrom + oldHashes.length;
      const insert = oldHashes.trim() === desiredPrefix.trim() && level > 0 ? "" : desiredPrefix;
      changes.push({ from: replaceFrom, to: replaceTo, insert });
    }

    if (changes.length === 0) return false;
    const main = state.selection.main;
    const firstChange = changes[0] as { from: number; to: number; insert: string };
    // Place caret AFTER an inserted heading prefix when toggling on an empty line
    const nextSel = lineNos.length === 1 && main.empty && main.head <= firstChange.to
      ? EditorSelection.cursor(firstChange.from + firstChange.insert.length)
      : undefined;
    view.dispatch({ changes, ...(nextSel ? { selection: nextSel } : {}), userEvent: "input.format" });
    return true;
  };
}

/** Toggles bullet, ordered, or task list markers on the selected line(s). */
export function toggleListType(kind: "bullet" | "ordered" | "task"): Command {
  return (view: EditorView) => {
    const { state } = view;
    if (state.readOnly) return false;
    const lineNos = selectedLineNumbers(state);
    const lines = lineNos.map(n => state.doc.line(n));

    const matchesTarget = (text: string) => {
      if (kind === "task") return /^\s*[-*+]\s+\[[ xX]\]\s/.test(text);
      if (kind === "bullet") return /^\s*[-*+]\s+(?!\[[ xX]\]\s)/.test(text);
      return /^\s*\d+[.)]\s/.test(text);
    };

    const allAlreadyTarget = lines.every(l => matchesTarget(l.text));
    const changes: { from: number; to: number; insert: string }[] = [];

    lines.forEach((line, idx) => {
      const match = /^(\s*)(?:[-*+]\s+\[[ xX]\]\s+|[-*+]\s+|\d+[.)]\s+)?/.exec(line.text);
      const indent = match?.[1] ?? "";
      const prefixLen = (match?.[0].length ?? 0) - indent.length;
      const from = line.from + indent.length;
      const to = from + prefixLen;
      let insert = "";
      if (!allAlreadyTarget) {
        insert = kind === "task" ? "- [ ] " : kind === "bullet" ? "- " : `${idx + 1}. `;
      }
      changes.push({ from, to, insert });
    });

    const main = state.selection.main;
    const first = changes[0]!;
    // Keep caret after the newly inserted list marker when toggling on an empty line or at line start
    const nextSel = lines.length === 1 && main.empty && main.head <= first.to
      ? EditorSelection.cursor(first.from + first.insert.length)
      : undefined;
    view.dispatch({ changes, ...(nextSel ? { selection: nextSel } : {}), userEvent: "input.format" });
    return true;
  };
}

/** Toggles blockquote (`> `) prefix on selected line(s). */
export function toggleBlockquote(): Command {
  return (view: EditorView) => {
    const { state } = view;
    if (state.readOnly) return false;
    const lineNos = selectedLineNumbers(state);
    const lines = lineNos.map(n => state.doc.line(n));
    const allQuoted = lines.every(l => /^\s*>/.test(l.text));
    const changes: { from: number; to: number; insert: string }[] = lines.map(line => {
      if (allQuoted) {
        const match = /^(\s*)>\s?/.exec(line.text);
        if (!match) return { from: line.from, to: line.from, insert: "" };
        return { from: line.from + match[1]!.length, to: line.from + match[0].length, insert: "" };
      }
      return { from: line.from, to: line.from, insert: "> " };
    });

    const main = state.selection.main;
    const first = changes[0]!;
    const nextSel = lines.length === 1 && main.empty && main.head <= first.to
      ? EditorSelection.cursor(first.from + first.insert.length)
      : undefined;
    view.dispatch({ changes, ...(nextSel ? { selection: nextSel } : {}), userEvent: "input.format" });
    return true;
  };
}

/** Inserts or wraps selection in a Markdown link `[label](url)`. */
export function insertLink(url = "https://", label?: string): Command {
  return (view: EditorView) => {
    const { state } = view;
    if (state.readOnly) return false;
    const range = state.selection.main;
    const selected = state.doc.sliceString(range.from, range.to);
    const text = label ?? (selected || "link text");
    const targetUrl = isHttpUrl(selected) ? selected.trim() : url;
    const linkLabel = isHttpUrl(selected) ? (label ?? "link text") : text;
    const snippet = `[${linkLabel}](${targetUrl})`;

    const urlStart = range.from + 1 + linkLabel.length + 2;
    const urlEnd = urlStart + targetUrl.length;
    const labelStart = range.from + 1;
    const labelEnd = labelStart + linkLabel.length;

    view.dispatch({
      changes: { from: range.from, to: range.to, insert: snippet },
      // Select the placeholder part the user needs to type next
      selection: isHttpUrl(selected)
        ? EditorSelection.range(labelStart, labelEnd)
        : selected
          ? EditorSelection.range(urlStart, urlEnd)
          : EditorSelection.range(labelStart, labelEnd),
      userEvent: "input.format",
    });
    return true;
  };
}

/** Inserts a fenced code block (e.g. `ts`, `mermaid`, or empty language) at the cursor. */
export function insertCodeBlock(language = "", defaultBody = ""): Command {
  return (view: EditorView) => {
    const { state } = view;
    if (state.readOnly) return false;
    const range = state.selection.main;
    const selected = state.doc.sliceString(range.from, range.to);
    const body = selected || defaultBody;
    const line = state.doc.lineAt(range.from);
    const needLeadingNewline = range.from > line.from && line.text.slice(0, range.from - line.from).trim().length > 0;
    const prefix = needLeadingNewline ? "\n\n" : "";
    const open = `${prefix}\`\`\`${language}\n`;
    const close = "\n```\n";
    const insert = `${open}${body}${close}`;
    const cursorPos = range.from + open.length + (selected ? selected.length : 0);

    view.dispatch({
      changes: { from: range.from, to: range.to, insert },
      selection: body && !selected
        ? EditorSelection.range(range.from + open.length, range.from + open.length + body.length)
        : EditorSelection.cursor(cursorPos),
      userEvent: "input.format",
    });
    return true;
  };
}

/** Inserts a horizontal rule (`---`) on its own block. */
export function insertHorizontalRule(): Command {
  return (view: EditorView) => {
    const { state } = view;
    if (state.readOnly) return false;
    const pos = state.selection.main.to;
    const line = state.doc.lineAt(pos);
    const prefix = line.text.trim().length > 0 ? "\n\n" : "";
    const insert = `${prefix}---\n\n`;
    view.dispatch({
      changes: { from: pos, to: pos, insert },
      selection: EditorSelection.cursor(pos + insert.length),
      userEvent: "input.format",
    });
    return true;
  };
}

/** Inserts a display math block (`$$\n...\n$$`). */
export function insertMathBlock(defaultFormula = "E = mc^2"): Command {
  return (view: EditorView) => {
    const { state } = view;
    if (state.readOnly) return false;
    const range = state.selection.main;
    const selected = state.doc.sliceString(range.from, range.to);
    const formula = selected || defaultFormula;
    const line = state.doc.lineAt(range.from);
    const prefix = range.from > line.from && line.text.slice(0, range.from - line.from).trim().length > 0 ? "\n\n" : "";
    const open = `${prefix}$$\n`;
    const insert = `${open}${formula}\n$$\n`;
    view.dispatch({
      changes: { from: range.from, to: range.to, insert },
      selection: EditorSelection.range(range.from + open.length, range.from + open.length + formula.length),
      userEvent: "input.format",
    });
    return true;
  };
}

/** Inserts a starter Mermaid diagram fenced block. */
export function insertMermaidBlock(): Command {
  return insertCodeBlock("mermaid", "flowchart LR\n  A[Start] --> B[End]");
}

/** Inserts a GFM alert callout (`> [!NOTE]`). */
export function insertAlertBlock(kind: "NOTE" | "TIP" | "IMPORTANT" | "WARNING" | "CAUTION" = "NOTE"): Command {
  return (view: EditorView) => {
    const { state } = view;
    if (state.readOnly) return false;
    const range = state.selection.main;
    const selected = state.doc.sliceString(range.from, range.to) || "Write your callout note here.";
    const line = state.doc.lineAt(range.from);
    const prefix = line.text.trim().length > 0 && range.from > line.from ? "\n\n" : "";
    const head = `${prefix}> [!${kind}]\n> `;
    const insert = `${head}${selected.replace(/\n/g, "\n> ")}\n`;
    view.dispatch({
      changes: { from: range.from, to: range.to, insert },
      selection: EditorSelection.range(range.from + head.length, range.from + head.length + selected.length),
      userEvent: "input.format",
    });
    return true;
  };
}

/** Inserts a well-formatted GFM table with the requested data row and column counts. */
export function insertTableMarkdown(dataRows: number, cols: number): Command {
  return (view: EditorView) => {
    if (view.state.readOnly) return false;
    const safeCols = Math.max(1, Math.min(12, cols));
    const safeRows = Math.max(1, Math.min(20, dataRows));
    const header = `| ${Array.from({ length: safeCols }, (_, i) => `Column ${i + 1}`).join(" | ")} |`;
    const divider = `| ${Array.from({ length: safeCols }, () => "---").join(" | ")} |`;
    const body = Array.from({ length: safeRows }, () =>
      `| ${Array.from({ length: safeCols }, () => "   ").join(" | ")} |`,
    ).join("\n");

    const { state } = view;
    const pos = state.selection.main.to;
    const line = state.doc.lineAt(pos);
    const prefix = line.text.trim().length > 0 ? "\n\n" : "";
    const tableText = `${header}\n${divider}\n${body}`;
    const insert = `${prefix}${tableText}\n\n`;
    const firstCellStart = pos + prefix.length + 2;
    const firstCellEnd = firstCellStart + "Column 1".length;

    view.dispatch({
      changes: { from: pos, to: pos, insert },
      selection: EditorSelection.range(firstCellStart, firstCellEnd),
      userEvent: "input.format",
    });
    return true;
  };
}

/**
 * Context-aware Enter key handler:
 * - Continues bullet, ordered (auto-incremented), task (`- [ ] `), and blockquote lines.
 * - Pressing Enter on an empty list item dedents it if nested, or exits the list cleanly.
 * - Returns `false` outside those constructs so CodeMirror's default newline runs.
 */
export const smartEnterCommand: Command = (view: EditorView) => {
  const { state } = view;
  if (state.readOnly) return false;
  const range = state.selection.main;
  if (!range.empty) return false;

  const line = state.doc.lineAt(range.head);
  // Don't hijack Enter inside a fenced or indented code block
  let node = syntaxTree(state).resolveInner(range.head, -1);
  while (node) {
    if (node.name === "FencedCode" || node.name === "CodeBlock") return false;
    if (!node.parent) break;
    node = node.parent;
  }

  const textBeforeCaret = line.text.slice(0, range.head - line.from);
  const textAfterCaret = line.text.slice(range.head - line.from);

  // 1. Task list item: `  - [x] text`
  const taskMatch = /^(\s*)([-*+])(\s+)\[[ xX]\](\s+)(.*)$/.exec(line.text);
  if (taskMatch && range.head >= line.from + taskMatch[1]!.length + taskMatch[2]!.length + taskMatch[3]!.length + 3) {
    const [, indent, bullet, gap, afterBox, rest] = taskMatch;
    if (rest!.trim().length === 0 && textAfterCaret.trim().length === 0) {
      // Empty task item: dedent if nested, otherwise clear marker
      if (indent!.length >= 2) {
        view.dispatch({
          changes: { from: line.from, to: line.from + 2, insert: "" },
          userEvent: "input.enter",
        });
      } else {
        view.dispatch({
          changes: { from: line.from, to: line.to, insert: "" },
          userEvent: "input.enter",
        });
      }
      return true;
    }
    const nextPrefix = `\n${indent}${bullet}${gap}[ ]${afterBox}`;
    view.dispatch({
      changes: { from: range.head, to: range.head, insert: nextPrefix },
      selection: EditorSelection.cursor(range.head + nextPrefix.length),
      userEvent: "input.enter",
    });
    return true;
  }

  // 2. Bullet list item: `  - text`
  const bulletMatch = /^(\s*)([-*+])(\s+)(.*)$/.exec(line.text);
  if (bulletMatch && textBeforeCaret.length >= bulletMatch[1]!.length + bulletMatch[2]!.length + bulletMatch[3]!.length) {
    const [, indent, bullet, gap, rest] = bulletMatch;
    if (rest!.trim().length === 0 && textAfterCaret.trim().length === 0) {
      if (indent!.length >= 2) {
        view.dispatch({
          changes: { from: line.from, to: line.from + 2, insert: "" },
          userEvent: "input.enter",
        });
      } else {
        view.dispatch({
          changes: { from: line.from, to: line.to, insert: "" },
          userEvent: "input.enter",
        });
      }
      return true;
    }
    const nextPrefix = `\n${indent}${bullet}${gap}`;
    view.dispatch({
      changes: { from: range.head, to: range.head, insert: nextPrefix },
      selection: EditorSelection.cursor(range.head + nextPrefix.length),
      userEvent: "input.enter",
    });
    return true;
  }

  // 3. Ordered list item: `  1. text`
  const orderedMatch = /^(\s*)(\d+)([.)])(\s+)(.*)$/.exec(line.text);
  if (orderedMatch && textBeforeCaret.length >= orderedMatch[1]!.length + orderedMatch[2]!.length + orderedMatch[3]!.length + orderedMatch[4]!.length) {
    const [, indent, numStr, delim, gap, rest] = orderedMatch;
    if (rest!.trim().length === 0 && textAfterCaret.trim().length === 0) {
      if (indent!.length >= 3) {
        view.dispatch({
          changes: { from: line.from, to: line.from + 3, insert: "" },
          userEvent: "input.enter",
        });
      } else if (indent!.length >= 2) {
        view.dispatch({
          changes: { from: line.from, to: line.from + 2, insert: "" },
          userEvent: "input.enter",
        });
      } else {
        view.dispatch({
          changes: { from: line.from, to: line.to, insert: "" },
          userEvent: "input.enter",
        });
      }
      return true;
    }
    const nextNum = Number.parseInt(numStr!, 10) + 1;
    const nextPrefix = `\n${indent}${nextNum}${delim}${gap}`;
    view.dispatch({
      changes: { from: range.head, to: range.head, insert: nextPrefix },
      selection: EditorSelection.cursor(range.head + nextPrefix.length),
      userEvent: "input.enter",
    });
    return true;
  }

  // 4. Blockquote line: `> text`
  const quoteMatch = /^(\s*(?:>\s?)+)(.*)$/.exec(line.text);
  if (quoteMatch && textBeforeCaret.length >= quoteMatch[1]!.length) {
    const [, prefix, rest] = quoteMatch;
    if (rest!.trim().length === 0 && textAfterCaret.trim().length === 0) {
      view.dispatch({
        changes: { from: line.from, to: line.to, insert: "" },
        userEvent: "input.enter",
      });
      return true;
    }
    const nextPrefix = `\n${prefix}`;
    view.dispatch({
      changes: { from: range.head, to: range.head, insert: nextPrefix },
      selection: EditorSelection.cursor(range.head + nextPrefix.length),
      userEvent: "input.enter",
    });
    return true;
  }

  return false;
};

/**
 * Indents list items using CommonMark-compliant nesting width:
 * - Ordered parent (`1. ` -> 3 spaces, `10. ` -> 4 spaces), restarting nested ordered items at `1.`
 * - Bullet/task parent (`- ` -> 2 spaces)
 */
export const smartTabCommand: Command = (view: EditorView) => {
  const { state } = view;
  if (state.readOnly) return false;
  const lineNos = selectedLineNumbers(state);
  const lines = lineNos.map(n => state.doc.line(n));
  const anyList = lines.some(l => /^\s*(?:[-*+]|\d+[.)])\s/.test(l.text));

  if (anyList || lineNos.length > 1) {
    const changes: ChangeSpec[] = [];
    for (const l of lines) {
      const orderedSelf = /^(\s*)(\d+)([.)]\s+)(.*)$/.exec(l.text);
      let indentStep = 2;
      let restartNumber = false;
      if (l.number > 1) {
        const prevText = state.doc.line(l.number - 1).text;
        const prevOrdered = /^(\s*)(\d+[.)]\s+)/.exec(prevText);
        if (prevOrdered) {
          indentStep = Math.max(3, prevOrdered[2]!.length);
          const curIndentLen = orderedSelf?.[1]?.length ?? (/^(\s*)/.exec(l.text)?.[1]?.length ?? 0);
          if (orderedSelf && curIndentLen <= prevOrdered[1]!.length) {
            restartNumber = true;
          }
        }
      } else if (orderedSelf) {
        indentStep = Math.max(3, orderedSelf[2]!.length + orderedSelf[3]!.length);
      }

      const spaces = " ".repeat(indentStep);
      if (orderedSelf && restartNumber) {
        const numFrom = l.from + orderedSelf[1]!.length;
        const numTo = numFrom + orderedSelf[2]!.length;
        changes.push({ from: l.from, to: l.from, insert: spaces });
        if (orderedSelf[2] !== "1") {
          changes.push({ from: numFrom, to: numTo, insert: "1" });
        }
      } else {
        changes.push({ from: l.from, to: l.from, insert: spaces });
      }
    }
    view.dispatch({ changes, userEvent: "input.indent" });
    return true;
  }

  const range = state.selection.main;
  view.dispatch({
    changes: { from: range.from, to: range.to, insert: "  " },
    selection: EditorSelection.cursor(range.from + 2),
    userEvent: "input.indent",
  });
  return true;
};

/** Outdents selected lines (3 spaces for CommonMark-nested ordered lists, 2 spaces for bullets/paragraphs, or 1 tab). */
export const smartShiftTabCommand: Command = (view: EditorView) => {
  const { state } = view;
  if (state.readOnly) return false;
  const lineNos = selectedLineNumbers(state);
  const changes: ChangeSpec[] = [];
  for (const lineNo of lineNos) {
    const line = state.doc.line(lineNo);
    const isOrdered = /^\s+\d+[.)]\s/.test(line.text);
    if (line.text.startsWith("\t")) {
      changes.push({ from: line.from, to: line.from + 1, insert: "" });
    } else if (isOrdered && line.text.startsWith("   ")) {
      changes.push({ from: line.from, to: line.from + 3, insert: "" });
    } else if (line.text.startsWith("  ")) {
      changes.push({ from: line.from, to: line.from + 2, insert: "" });
    } else if (line.text.startsWith(" ")) {
      changes.push({ from: line.from, to: line.from + 1, insert: "" });
    }
  }
  if (changes.length === 0) return false;
  view.dispatch({ changes, userEvent: "input.dedent" });
  return true;
};

/**
 * Handles pasting an HTTP(S) URL over a non-empty inline selection by converting it to `[selection](url)`.
 * Returns true if the paste was handled.
 */
export function tryPasteUrlAsLink(view: EditorView, pastedText: string): boolean {
  const { state } = view;
  if (state.readOnly) return false;
  const range = state.selection.main;
  if (range.empty || !isHttpUrl(pastedText)) return false;
  const selected = state.doc.sliceString(range.from, range.to);
  if (selected.includes("\n") || isHttpUrl(selected)) return false;

  // Do not wrap inside code blocks or inline code
  let node = syntaxTree(state).resolveInner(range.from, 1);
  while (node) {
    if (node.name === "FencedCode" || node.name === "InlineCode" || node.name === "Link") return false;
    if (!node.parent) break;
    node = node.parent;
  }

  const url = pastedText.trim();
  const insert = `[${selected}](${url})`;
  view.dispatch({
    changes: { from: range.from, to: range.to, insert },
    selection: EditorSelection.range(range.from + 1, range.from + 1 + selected.length),
    userEvent: "input.paste",
  });
  return true;
}

/**
 * Auto-closes a new fenced code block when the user types the 3rd backtick on an empty/indented line,
 * leaving the caret right after ```` ``` ```` so they can immediately type a language name.
 */
export function tryAutoCloseFence(view: EditorView, from: number, to: number, text: string): boolean {
  if (text !== "`" || from !== to) return false;
  const { state } = view;
  if (state.readOnly) return false;
  const line = state.doc.lineAt(from);
  const before = line.text.slice(0, from - line.from);
  const after = line.text.slice(from - line.from);
  if (after.length > 0) return false;
  const match = /^([ ]{0,3})``$/.exec(before);
  if (!match) return false;

  // Do not auto-close if we are already inside an unclosed fenced code block
  let node = syntaxTree(state).resolveInner(from, -1);
  while (node) {
    if (node.name === "FencedCode") return false;
    if (!node.parent) break;
    node = node.parent;
  }

  const indent = match[1]!;
  const insert = `\`\n\n${indent}\`\`\``;
  view.dispatch({
    changes: { from, to, insert },
    selection: EditorSelection.cursor(from + 1),
    userEvent: "input.type",
  });
  return true;
}

function selectedLineNumbers(state: EditorState): number[] {
  const seen = new Set<number>();
  for (const range of state.selection.ranges) {
    const startLine = state.doc.lineAt(range.from).number;
    const endPos = range.to > range.from && state.doc.lineAt(range.to).from === range.to ? range.to - 1 : range.to;
    const endLine = state.doc.lineAt(endPos).number;
    for (let n = startLine; n <= endLine; n++) seen.add(n);
  }
  return [...seen].sort((a, b) => a - b);
}
