/**
 * Helpers for presenting Code Mode script results in a human-readable way: unwrapping JSON blocks, detecting embedded
 * multiline strings (such as `stdout`, `stderr`, `content`, `diff`), and extracting execution duration from script
 * status lines.
 */

export type ParsedJsonResult = Readonly<{
  value: unknown;
  prettyJson: string;
  /** True when structured rendering adds value over raw JSON (multiline strings, long text fields, or object records). */
  hasRichStructure: boolean;
}>;

const textFieldNames = new Set([
  "stdout", "stderr", "content", "output", "diff", "source", "body", "text", "message", "error", "stack", "log", "logs",
]);

/**
 * Unwraps an optional ```` ```json ... ``` ```` fence and parses JSON. Returns null for non-JSON text or invalid JSON.
 */
export function parseJsonResult(result: string | null | undefined): ParsedJsonResult | null {
  if (!result) return null;
  const trimmed = result.trim();
  const fenced = /^```(?:json)?\r?\n([\s\S]*?)\r?\n```$/u.exec(trimmed);
  const raw = (fenced ? fenced[1] : trimmed).trim();
  if (!raw || !/^[\[{"-0-9tfn]/u.test(raw)) return null;
  try {
    const value: unknown = JSON.parse(raw);
    const prettyJson = JSON.stringify(value, null, 2);
    return {
      value,
      prettyJson,
      hasRichStructure: hasRichContent(value, 0),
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

function hasRichContent(value: unknown, depth: number): boolean {
  if (depth > 4) return false;
  if (typeof value === "string") return value.includes("\n") || value.length > 160;
  if (Array.isArray(value)) {
    if (value.length === 0) return false;
    return value.some(item => hasRichContent(item, depth + 1));
  }
  if (value !== null && typeof value === "object") {
    const entries = Object.entries(value as Record<string, unknown>);
    if (entries.length === 0) return false;
    return entries.some(([key, child]) =>
      (typeof child === "string" && isBlockTextValue(child, key)) || hasRichContent(child, depth + 1));
  }
  return false;
}

/**
 * Splits an object's properties into compact scalar fields (displayed in a summary strip) and block fields (multiline
 * strings, long text, or nested structures rendered in dedicated sections below).
 */
export function partitionObjectFields(record: Readonly<Record<string, unknown>>): Readonly<{
  scalars: ReadonlyArray<Readonly<{ key: string; value: unknown }>>;
  blocks: ReadonlyArray<Readonly<{ key: string; value: unknown }>>;
}> {
  const scalars: { key: string; value: unknown }[] = [];
  const blocks: { key: string; value: unknown }[] = [];
  for (const [key, value] of Object.entries(record)) {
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
  return { scalars, blocks };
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
