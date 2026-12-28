import { useMemo, useState, type ReactNode } from "react";
import { Tag } from "@blueprintjs/core";
import { highlightCode } from "../codeHighlight";
import { MarkdownContent } from "../MarkdownContent";
import { useShellLanguage } from "../shellLanguage";
import { CopyButton } from "../ToolCallChrome";
import { plainResult } from "./scriptResult";
import { decodedLineCount, parseJsonResult, partitionObjectFields } from "./scriptResultFormat";

type ResultViewMode = "formatted" | "raw";

const maxNestingDepth = 3;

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
  const html = useMemo(() => highlightCode(text, "json"), [text]);
  return <pre className={className ? `tool-code ${className}` : "tool-code"} tabIndex={0}>
    {html !== null ? <code dangerouslySetInnerHTML={{ __html: html }} /> : <code>{text}</code>}
  </pre>;
}

function formatScalar(value: unknown): string {
  if (value === null) return "null";
  if (typeof value === "string") return value;
  if (typeof value === "number" || typeof value === "boolean") return String(value);
  if (Array.isArray(value)) return value.map(item => item === null ? "null" : String(item)).join(", ");
  return JSON.stringify(value);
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
  const { scalars, blocks } = useMemo(() => partitionObjectFields(record), [record]);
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
        return <div key={key} className="script-result-scalar" data-empty={empty || undefined} data-field={key}>
          <dt>{key}</dt>
          <dd>{empty ? <span className="script-result-empty">{t("(empty)")}</span> : formatScalar(value)}</dd>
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
  </div>;
}

function itemCaption(item: unknown, index: number, fallback: string): ReactNode {
  if (isRecord(item)) {
    const exit = typeof item.exitCode === "number" ? item.exitCode : typeof item.exit_code === "number" ? item.exit_code : null;
    const label = typeof item.name === "string" && item.name.trim() ? item.name.trim()
      : typeof item.path === "string" && item.path.trim() ? item.path.trim()
      : typeof item.command === "string" && item.command.trim() ? item.command.trim()
      : typeof item.title === "string" && item.title.trim() ? item.title.trim()
      : null;
    return <>
      <span className="script-result-card-index">#{index + 1}</span>
      {label && <span className="script-result-card-label" title={label}>{label}</span>}
      {exit !== null && <Tag minimal intent={exit === 0 ? "success" : "danger"} className="script-result-exit">exit {exit}</Tag>}
    </>;
  }
  return <span className="script-result-card-index">{fallback}</span>;
}

function StructuredJsonValue({ value, depth = 0 }: { value: unknown; depth?: number }) {
  const { t } = useShellLanguage();
  if (depth >= maxNestingDepth) {
    return <JsonCodeBlock text={JSON.stringify(value, null, 2)} />;
  }
  if (typeof value === "string") {
    return <TextFieldBlock text={value} />;
  }
  if (Array.isArray(value)) {
    if (value.length === 0) return <span className="script-result-empty">[]</span>;
    if (value.length === 1 && isRecord(value[0])) {
      return <div className="script-result-card"><RecordView record={value[0]} depth={depth + 1} /></div>;
    }
    const defaultOpen = value.length <= 10;
    return <div className="script-result-cards">
      {value.map((item, index) => <details key={index} className="script-result-card" open={defaultOpen || index < 3 ? true : undefined}>
        <summary className="script-result-card-summary">{itemCaption(item, index, t("Item {index}", { index: index + 1 }))}</summary>
        <div className="script-result-card-body">
          {isRecord(item) ? <RecordView record={item} depth={depth + 1} />
            : typeof item === "string" ? <TextFieldBlock text={item} />
            : <JsonCodeBlock text={JSON.stringify(item, null, 2)} />}
        </div>
      </details>)}
    </div>;
  }
  if (isRecord(value)) {
    return <div className="script-result-card"><RecordView record={value} depth={depth + 1} /></div>;
  }
  return <JsonCodeBlock text={JSON.stringify(value, null, 2)} />;
}

/**
 * Renders the return value of a Code Mode script in a human-readable way:
 * - For JSON containing multiline strings (like `stdout`, `stderr`, `content`, `source`) or structured objects,
 *   defaults to a clean **Formatted** view with real decoded newlines and a **Raw** toggle showing exact indented JSON.
 * - For simple flat JSON, renders indented syntax-highlighted JSON directly.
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
  const plain = useMemo(() => parsed ? parsed.prettyJson : plainResult(result), [parsed, result]);
  const copyValue = rawCopyText ?? plain;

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
      ? <div className="script-result-structured"><StructuredJsonValue value={parsed.value} /></div>
      : <JsonCodeBlock text={parsed.prettyJson} className="script-result-raw workflow-run-value" />}
  </div>;
}
