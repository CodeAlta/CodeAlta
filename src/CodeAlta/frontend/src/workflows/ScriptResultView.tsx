import { useMemo, useState, type ReactNode } from "react";
import { Tag } from "@blueprintjs/core";
import { AppIcon } from "../AppIcon";
import { highlightCode } from "../codeHighlight";
import { MarkdownContent } from "../MarkdownContent";
import { useShellLanguage } from "../shellLanguage";
import { CopyButton } from "../ToolCallChrome";
import { plainResult } from "./scriptResult";
import { decodedLineCount, formatJsonText, formatScalarValue, parseJsonResult, partitionObjectFields, structuredArrayPageSize,
  structuredMaxArrayItems } from "./scriptResultFormat";

type ResultViewMode = "formatted" | "raw";

const maxNestingDepth = 3;
const maxFallbackJsonChars = 32 * 1024;
const maxHighlightChars = 64 * 1024;

function isRecord(value: unknown): value is Record<string, unknown> {
  return value !== null && typeof value === "object" && !Array.isArray(value);
}

function isErrorField(key: string): boolean {
  const lower = key.toLowerCase();
  return lower === "stderr" || lower === "error" || lower === "stack";
}

function isExitCodeField(key: string): boolean {
  const lower = key.toLowerCase();
  return lower === "exitcode" || lower === "exit_code";
}

function JsonCodeBlock({ text, className }: { text: string; className?: string }) {
  const html = useMemo(() => text.length <= maxHighlightChars ? highlightCode(text, "json") : null, [text]);
  return <pre className={className ? `tool-code ${className}` : "tool-code"} tabIndex={0}>
    {html !== null ? <code dangerouslySetInnerHTML={{ __html: html }} /> : <code>{text}</code>}
  </pre>;
}

function safeJsonFallback(value: unknown): string {
  try {
    const compact = JSON.stringify(value);
    if (compact === undefined) return "undefined";
    return formatJsonText(compact, maxFallbackJsonChars).text;
  } catch {
    return String(value);
  }
}

function TextFieldBlock({ label, text, tone }: { label?: string; text: string; tone?: "error" }) {
  const { t } = useShellLanguage();
  const lines = decodedLineCount(text);
  const lineLabel = lines === 1 ? t("1 line") : t("{count} lines", { count: lines });
  return <div className="script-result-field" data-tone={tone}>
    <div className="script-result-field-head">
      {label && <span className="script-result-field-name">{label}</span>}
      <span className="script-result-field-meta">{lineLabel}</span>
      <CopyButton text={text} label={t("Copy")} />
    </div>
    <pre className="script-value-text" tabIndex={0}>{text}</pre>
  </div>;
}

function RecordView({ record, depth }: { record: Record<string, unknown>; depth: number }) {
  const { t } = useShellLanguage();
  const { scalars, blocks, omittedCount } = useMemo(() => partitionObjectFields(record), [record]);
  if (scalars.length === 0 && blocks.length === 0) return <span className="script-result-empty">{"{}"}</span>;
  return <div className="script-result-record">
    {scalars.length > 0 && <dl className="script-result-scalars">
      {scalars.map(({ key, value }) => {
        if (isExitCodeField(key) && typeof value === "number") {
          return <div key={key} className="script-result-scalar" data-field={key}>
            <dt>{key}</dt>
            <dd><Tag minimal intent={value === 0 ? "success" : "danger"} className="script-result-exit">{value}</Tag></dd>
          </div>;
        }
        const empty = value === "";
        const emptyArray = Array.isArray(value) && value.length === 0;
        return <div key={key} className="script-result-scalar" data-empty={empty || undefined} data-field={key}>
          <dt>{key}</dt>
          <dd>{empty ? <span className="script-result-empty">{t("(empty)")}</span>
            : emptyArray ? <span className="script-result-empty">[]</span>
            : formatScalarValue(value)}</dd>
        </div>;
      })}
    </dl>}
    {blocks.map(({ key, value }) => {
      if (typeof value === "string") {
        return <TextFieldBlock key={key} label={key} text={value} tone={isErrorField(key) && value.trim() ? "error" : undefined} />;
      }
      return <div key={key} className="script-result-field">
        <div className="script-result-field-head">
          <span className="script-result-field-name">{key}</span>
        </div>
        <StructuredJsonValue value={value} depth={depth + 1} />
      </div>;
    })}
    {omittedCount > 0 && <p className="script-result-truncated">{t("{count} more fields — switch to Raw to view all", { count: omittedCount })}</p>}
  </div>;
}

/** Collapsible card that lazily mounts its inner body only while expanded, keeping large arrays fast. */
function ResultArrayCard({ item, index, depth, defaultOpen }: { item: unknown; index: number; depth: number; defaultOpen: boolean }) {
  const { t } = useShellLanguage();
  const [open, setOpen] = useState(defaultOpen);
  const exit = isRecord(item)
    ? (typeof item.exitCode === "number" ? item.exitCode : typeof item.exit_code === "number" ? item.exit_code : null)
    : null;
  const label = isRecord(item)
    ? (typeof item.name === "string" && item.name.trim() ? item.name.trim()
      : typeof item.path === "string" && item.path.trim() ? item.path.trim()
      : typeof item.command === "string" && item.command.trim() ? item.command.trim()
      : typeof item.title === "string" && item.title.trim() ? item.title.trim()
      : null)
    : null;
  const caption: ReactNode = isRecord(item) ? <>
    <span className="script-result-card-index">#{index + 1}</span>
    {label && <span className="script-result-card-label" title={label}>{label}</span>}
    {exit !== null && <Tag minimal intent={exit === 0 ? "success" : "danger"} className="script-result-exit">{t("Exit code {code}", { code: exit })}</Tag>}
  </> : <span className="script-result-card-index">{t("Item {index}", { index: index + 1 })}</span>;

  return <div className="script-result-card" data-expanded={open || undefined}>
    <button type="button" className="script-result-card-summary" aria-expanded={open} onClick={() => setOpen(current => !current)}>
      <AppIcon name="chevronRight" size={12} className="script-result-card-chevron" />
      {caption}
    </button>
    {open && <div className="script-result-card-body">
      {isRecord(item) ? <RecordView record={item} depth={depth + 1} />
        : typeof item === "string" ? <TextFieldBlock text={item} />
        : <JsonCodeBlock text={safeJsonFallback(item)} />}
    </div>}
  </div>;
}

function StructuredArrayValue({ items, depth }: { items: readonly unknown[]; depth: number }) {
  const { t } = useShellLanguage();
  const [limit, setLimit] = useState(structuredArrayPageSize);
  if (items.length === 0) return <span className="script-result-empty">[]</span>;
  if (items.length === 1 && isRecord(items[0])) {
    return <div className="script-result-card"><RecordView record={items[0]} depth={depth + 1} /></div>;
  }
  const cappedLimit = Math.min(limit, structuredMaxArrayItems, items.length);
  const visible = items.slice(0, cappedLimit);
  const defaultOpenAll = items.length <= 10;
  const remainingRenderable = Math.min(items.length, structuredMaxArrayItems) - cappedLimit;
  const remainingBeyondCap = items.length - cappedLimit;

  return <div className="script-result-cards">
    {visible.map((item, index) => <ResultArrayCard key={index} item={item} index={index} depth={depth} defaultOpen={defaultOpenAll || index < 3} />)}
    {remainingBeyondCap > 0 && <div className="script-result-more">
      <span>{t("Showing {shown} of {total} items", { shown: cappedLimit, total: items.length })}</span>
      {remainingRenderable > 0 && <button type="button" className="quiet-button script-calls-toggle-all"
        onClick={() => setLimit(current => Math.min(structuredMaxArrayItems, current + structuredArrayPageSize))}>
        {t("Show {count} more", { count: Math.min(structuredArrayPageSize, remainingRenderable) })}
      </button>}
      {remainingRenderable === 0 && <span className="script-result-truncated">{t("Switch to Raw to view all")}</span>}
    </div>}
  </div>;
}

function StructuredJsonValue({ value, depth = 0 }: { value: unknown; depth?: number }) {
  if (depth >= maxNestingDepth) {
    return <JsonCodeBlock text={safeJsonFallback(value)} />;
  }
  if (typeof value === "string") {
    return <TextFieldBlock text={value} />;
  }
  if (Array.isArray(value)) {
    return <StructuredArrayValue items={value} depth={depth} />;
  }
  if (isRecord(value)) {
    return <div className="script-result-card"><RecordView record={value} depth={depth + 1} /></div>;
  }
  return <JsonCodeBlock text={safeJsonFallback(value)} />;
}

/**
 * Renders the return value of a Code Mode script in a human-readable way:
 * - For JSON containing multiline strings (like `stdout`, `stderr`, `content`, `source`) or structured objects,
 *   defaults to a clean **Formatted** view with real decoded newlines and a **Raw** toggle showing lossless indented JSON.
 * - For simple flat JSON or deeply nested/oversized JSON, renders bounded syntax-highlighted JSON directly.
 * - For user-initiated library runs (`forUser`) returning Markdown text, renders Markdown; for agent runs, keeps plain
 *   text verbatim so characters like `<summary>` or `*not*` are never interpreted as Markdown.
 */
export function ScriptResultView({ result, forUser = false, onOpenLink = null, className, showCopy = false, rawCopyText }: {
  result: string;
  forUser?: boolean;
  onOpenLink?: ((address: string) => void) | null;
  className?: string;
  showCopy?: boolean;
  rawCopyText?: string;
}) {
  const { t } = useShellLanguage();
  const parsed = useMemo(() => parseJsonResult(result), [result]);
  const [override, setOverride] = useState<{ result: string; mode: ResultViewMode } | null>(null);
  const canToggle = !!parsed?.hasRichStructure;
  const mode: ResultViewMode = !canToggle ? "raw" : override?.result === result ? override.mode : "formatted";
  const plain = useMemo(() => plainResult(result), [result]);
  // Copy always copies the exact lossless result value (preserving >53-bit integers), unless explicitly overridden.
  const copyValue = rawCopyText ?? (parsed ? parsed.rawText : plain);

  if (!parsed) {
    if (forUser) {
      return <div className={className ? `workflow-run-result ${className}` : "workflow-run-result"}>
        <MarkdownContent source={result} timelineCodeBlocks onOpenLink={onOpenLink} />
      </div>;
    }
    return <div className={className ? `script-result-viewer ${className}` : "script-result-viewer"}>
      {showCopy && <div className="script-result-toolbar"><span /><CopyButton text={copyValue} label={t("Copy")} /></div>}
      <pre className="script-value-text workflow-run-value" tabIndex={0}>{plain}</pre>
    </div>;
  }

  return <div className={className ? `script-result-viewer ${className}` : "script-result-viewer"} data-mode={mode}>
    {(canToggle || showCopy) && <div className="script-result-toolbar">
      {canToggle ? <div className="script-view-toggle" role="group" aria-label={t("Result")}>
        <button type="button" aria-pressed={mode === "formatted"} onClick={() => setOverride({ result, mode: "formatted" })}>{t("Formatted")}</button>
        <button type="button" aria-pressed={mode === "raw"} onClick={() => setOverride({ result, mode: "raw" })}>{t("Raw")}</button>
      </div> : <span />}
      {showCopy && <CopyButton text={copyValue} label={t("Copy")} />}
    </div>}
    {mode === "formatted"
      ? <div className="script-result-structured"><StructuredJsonValue key={result} value={parsed.value} /></div>
      : <JsonCodeBlock text={parsed.displayJson} className="script-result-raw workflow-run-value" />}
  </div>;
}
