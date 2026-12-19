// Pure, DOM-free Markdown blockquote formatting and prompt-editor insertion planning
// for quoting selected text from a conversation message directly into the prompt.

/** Maximum prompt length accepted by the prompt editor, in UTF-16 code units. */
export const maximumPromptLength = 32768;

/** Planned replacement that appends a Markdown blockquote to a prompt draft with the caret below it. */
type PromptQuoteEdit = Readonly<{
  /** Start UTF-16 offset in the current prompt text to replace. */
  start: number;
  /** End UTF-16 offset in the current prompt text to replace. */
  end: number;
  /** Text inserted at `[start, end]`, ending with a blank line ready for the user's reply. */
  insertion: string;
  /** Full resulting prompt text after applying the edit. */
  text: string;
  /** Caret UTF-16 offset in `text`, placed on the empty line below the inserted blockquote. */
  caret: number;
}>;

/**
 * Formats a Markdown passage as a Markdown blockquote (`> ` prefix per line, bare `>` for blank lines).
 * Nested blockquotes (`> ...`) become `> > ...`, and fenced code blocks keep their fences under `> `.
 */
export function quoteMarkdownLines(quote: string): string {
  const normalized = quote.replace(/\r\n?/gu, "\n").replace(/^\n+|\n+$/gu, "");
  if (!normalized.trim()) return "";
  return normalized
    .split("\n")
    .map(line => (line.length === 0 ? ">" : `> ${line}`))
    .join("\n");
}

/**
 * Plans how to append `quote` as a Markdown blockquote into `current`, with clean blank-line separation
 * from any existing text and the caret placed on the blank line below the quote ready to type.
 * Returns `null` when `quote` is blank or the resulting prompt would exceed `maxLength`.
 */
export function planPromptQuoteInsertion(
  current: string,
  quote: string,
  maxLength = maximumPromptLength,
  eol: "\n" | "\r\n" = "\n",
): PromptQuoteEdit | null {
  const quoted = quoteMarkdownLines(quote);
  if (!quoted) return null;

  const formattedQuote = eol === "\n" ? quoted : quoted.replace(/\n/gu, eol);
  const blankLine = `${eol}${eol}`;

  // Inspect only the trailing whitespace. Matching a repeated CRLF-or-CR-or-LF pattern
  // against the whole draft can backtrack exponentially over blank lines in the middle.
  const end = current.length;
  const body = current.trimEnd();
  const trailing = current.slice(body.length);
  const breaks = trailing.match(/\r\n?|\n/gu)?.length ?? 0;
  const start = body ? body.length + Math.max(trailing.lastIndexOf("\n"), trailing.lastIndexOf("\r")) + 1 : 0;
  const prefix = !body || breaks >= 2 ? "" : breaks === 1 ? eol : blankLine;
  const insertion = prefix + formattedQuote + blankLine;
  const text = current.slice(0, start) + insertion;
  if (maxLength > 0 && text.length > maxLength) return null;
  return { start, end, insertion, text, caret: start + insertion.length };
}
