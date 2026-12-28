/**
 * Helpers for presenting Code Mode script results in a human-readable way: unwrapping JSON blocks, lossless bounded
 * JSON formatting (preserving >53-bit integers and preventing deep-nesting expansion bombs), detecting embedded
 * multiline strings (such as `stdout`, `stderr`, `content`, `diff`), and extracting execution duration from script
 * status lines.
 */

export type ParsedJsonResult = Readonly<{
  value: unknown;
  /** Exact extracted JSON text (unwrapped from an optional ```json fence), preserving >53-bit integer precision. */
  rawText: string;
  /** Losslessly formatted indented JSON for Raw display, bounded in depth and output length. */
  displayJson: string;
  /** True when `displayJson` had to fall back to bounded plain text due to nesting depth or size limits. */
  displayBounded: boolean;
  /** True when structured rendering adds value over raw JSON (multiline strings, long text fields, or object records). */
  hasRichStructure: boolean;
}>;

/** Maximum nesting depth allowed when pretty-printing JSON text losslessly. */
export const maxJsonFormatDepth = 32;

/** Maximum output character length when pretty-printing JSON text losslessly. */
export const maxJsonFormatChars = 256 * 1024;

/** Maximum array items rendered per page in the structured result viewer. */
export const structuredArrayPageSize = 50;

/** Maximum total array items rendered in the structured result viewer before directing the user to Raw view. */
export const structuredMaxArrayItems = 200;

/** Maximum object fields rendered per structured card. */
export const structuredMaxObjectFields = 100;

const maxInspectArrayItems = 64;
const maxInspectNodes = 500;

const textFieldNames = new Set([
  "stdout", "stderr", "content", "output", "diff", "source", "body", "text", "message", "error", "stack", "log", "logs",
]);

/**
 * Pretty-prints valid JSON text with 2-space indentation directly from its raw tokens without calling `JSON.stringify`,
 * so >53-bit integers (e.g. `9007199254740993`) keep their exact digits. If nesting exceeds `maxDepth` or output
 * would exceed `maxChars`, falls back cleanly to a bounded slice of the original text without exponential expansion.
 */
export function formatJsonText(raw: string, maxChars = maxJsonFormatChars, maxDepth = maxJsonFormatDepth): Readonly<{ text: string; bounded: boolean }> {
  const trimmed = raw.trim();
  if (!trimmed) return { text: "", bounded: false };
  if (trimmed.length > maxChars) {
    return { text: boundRawText(trimmed, maxChars), bounded: true };
  }

  let out = "";
  let depth = 0;
  let index = 0;
  const len = trimmed.length;
  const skipWs = () => {
    while (index < len) {
      const c = trimmed.charCodeAt(index);
      if (c === 32 || c === 9 || c === 10 || c === 13) index++;
      else break;
    }
  };
  const append = (chunk: string): boolean => {
    if (out.length + chunk.length > maxChars) return false;
    out += chunk;
    return true;
  };
  const indent = (level: number) => "  ".repeat(level);

  while (index < len) {
    skipWs();
    if (index >= len) break;
    const ch = trimmed[index];

    if (ch === '"') {
      const start = index;
      index++;
      while (index < len) {
        const c = trimmed[index];
        if (c === "\\") { index += 2; continue; }
        if (c === '"') { index++; break; }
        index++;
      }
      if (!append(trimmed.slice(start, index))) return { text: boundRawText(trimmed, maxChars), bounded: true };
      continue;
    }

    if (ch === "{" || ch === "[") {
      const close = ch === "{" ? "}" : "]";
      index++;
      skipWs();
      if (index < len && trimmed[index] === close) {
        index++;
        if (!append(ch + close)) return { text: boundRawText(trimmed, maxChars), bounded: true };
        continue;
      }
      depth++;
      if (depth > maxDepth) return { text: boundRawText(trimmed, maxChars), bounded: true };
      if (!append(`${ch}\n${indent(depth)}`)) return { text: boundRawText(trimmed, maxChars), bounded: true };
      continue;
    }

    if (ch === "}" || ch === "]") {
      depth = Math.max(0, depth - 1);
      index++;
      if (!append(`\n${indent(depth)}${ch}`)) return { text: boundRawText(trimmed, maxChars), bounded: true };
      continue;
    }

    if (ch === ",") {
      index++;
      if (!append(`,\n${indent(depth)}`)) return { text: boundRawText(trimmed, maxChars), bounded: true };
      continue;
    }

    if (ch === ":") {
      index++;
      if (!append(": ")) return { text: boundRawText(trimmed, maxChars), bounded: true };
      continue;
    }

    // Number, true, false, null: copy exact lexeme verbatim.
    const start = index;
    while (index < len) {
      const c = trimmed[index];
      if (c === " " || c === "\t" || c === "\n" || c === "\r" || c === "," || c === "}" || c === "]" || c === ":") break;
      index++;
    }
    if (!append(trimmed.slice(start, index))) return { text: boundRawText(trimmed, maxChars), bounded: true };
  }

  return { text: out, bounded: false };
}

function boundRawText(text: string, maxChars: number): string {
  if (text.length <= maxChars) return text;
  const suffix = "…";
  const keep = Math.max(0, maxChars - suffix.length);
  const end = keep > 0 && isHighSurrogate(text.charCodeAt(keep - 1)) ? keep - 1 : keep;
  return text.slice(0, end) + suffix;
}

function isHighSurrogate(code: number): boolean {
  return code >= 0xd800 && code <= 0xdbff;
}

/**
 * Unwraps an optional ```` ```json ... ``` ```` fence and parses JSON. Returns null for non-JSON text or invalid JSON.
 * Preserves exact raw JSON text (no precision loss on >53-bit integers) and bounds pretty-print expansion.
 */
export function parseJsonResult(result: string | null | undefined): ParsedJsonResult | null {
  if (!result) return null;
  const trimmed = result.trim();
  const fenced = /^```(?:json)?\r?\n([\s\S]*?)\r?\n```$/u.exec(trimmed);
  const raw = (fenced ? fenced[1] : trimmed).trim();
  if (!raw || !/^[\[{"-0-9tfn]/u.test(raw)) return null;
  try {
    const value: unknown = JSON.parse(raw);
    const formatted = formatJsonText(raw);
    const budget = { visited: 0 };
    return {
      value,
      rawText: raw,
      displayJson: formatted.text,
      displayBounded: formatted.bounded,
      hasRichStructure: !formatted.bounded && hasRichContent(value, 0, budget),
    };
  } catch {
    return null;
  }
}

/** Whether a string value should be rendered as a decoded multiline text block instead of a single inline scalar. */
export function isBlockTextValue(value: string, key?: string): boolean {
  if (value.includes("\n")) return true;
  if (key && textFieldNames.has(key.toLowerCase()) && value.length > 80) return true;
  return value.length > 160;
}

function hasRichContent(value: unknown, depth: number, budget: { visited: number }): boolean {
  if (depth > 4 || budget.visited >= maxInspectNodes) return false;
  budget.visited++;
  if (typeof value === "string") return value.includes("\n") || value.length > 160;
  if (Array.isArray(value)) {
    const limit = Math.min(value.length, maxInspectArrayItems);
    for (let i = 0; i < limit; i++) {
      if (budget.visited >= maxInspectNodes) return false;
      if (hasRichContent(value[i], depth + 1, budget)) return true;
    }
    return false;
  }
  if (value !== null && typeof value === "object") {
    const entries = Object.entries(value as Record<string, unknown>);
    const limit = Math.min(entries.length, structuredMaxObjectFields);
    for (let i = 0; i < limit; i++) {
      if (budget.visited >= maxInspectNodes) return false;
      const [key, child] = entries[i];
      if ((typeof child === "string" && isBlockTextValue(child, key)) || hasRichContent(child, depth + 1, budget)) {
        return true;
      }
    }
    return false;
  }
  return false;
}

/**
 * Splits an object's properties into compact scalar fields (displayed in a summary strip) and block fields (multiline
 * strings, long text, or nested structures rendered in dedicated sections below), bounded to `maxFields`.
 */
export function partitionObjectFields(record: Readonly<Record<string, unknown>>, maxFields = structuredMaxObjectFields): Readonly<{
  scalars: ReadonlyArray<Readonly<{ key: string; value: unknown }>>;
  blocks: ReadonlyArray<Readonly<{ key: string; value: unknown }>>;
  omittedCount: number;
}> {
  const entries = Object.entries(record);
  const limit = Math.min(entries.length, maxFields);
  const scalars: { key: string; value: unknown }[] = [];
  const blocks: { key: string; value: unknown }[] = [];
  for (let i = 0; i < limit; i++) {
    const [key, value] = entries[i];
    if (typeof value === "string") {
      if (isBlockTextValue(value, key)) blocks.push({ key, value });
      else scalars.push({ key, value });
    } else if (value === null || typeof value === "number" || typeof value === "boolean") {
      scalars.push({ key, value });
    } else if (Array.isArray(value) && value.length <= 6 && value.every(item =>
      item === null || typeof item === "number" || typeof item === "boolean" || (typeof item === "string" && !item.includes("\n") && item.length <= 60))) {
      scalars.push({ key, value });
    } else {
      blocks.push({ key, value });
    }
  }
  return { scalars, blocks, omittedCount: Math.max(0, entries.length - limit) };
}

/** Formats a scalar or short primitive array unambiguously for compact display. */
export function formatScalarValue(value: unknown): string {
  if (value === null) return "null";
  if (typeof value === "string") return value;
  if (typeof value === "number" || typeof value === "boolean") return String(value);
  if (Array.isArray(value)) {
    if (value.length === 0) return "[]";
    const ambiguous = value.some(item => typeof item === "string" && (item === "" || item.includes(",") || item.trim() !== item));
    if (ambiguous) return JSON.stringify(value);
    return value.map(item => item === null ? "null" : String(item)).join(", ");
  }
  return JSON.stringify(value);
}

/**
 * Extracts the script execution duration string from a CodeModeResultFormatter status line, e.g.
 * `"Script completed · 922 ms · 2 calls"` -> `"922 ms"`. Returns null if absent.
 */
export function parseScriptStatusDuration(status: string | null | undefined): string | null {
  if (!status) return null;
  const parts = status.split(" · ");
  if (parts.length < 2) return null;
  const candidate = parts[1].trim();
  return /^\d+(?:\.\d+)?\s*(?:ms|s)$|^\d+m\d{2}s$|^\d+h\d{2}m$/u.test(candidate) ? candidate : null;
}

/** Counts lines in a decoded string (0 for empty). */
export function decodedLineCount(text: string): number {
  if (!text) return 0;
  const normalized = text.replace(/\r\n?/gu, "\n").replace(/\n$/u, "");
  if (!normalized) return 1;
  let count = 1;
  for (let i = 0; i < normalized.length; i++) if (normalized[i] === "\n") count++;
  return count;
}
