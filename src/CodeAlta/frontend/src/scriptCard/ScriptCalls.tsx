import { memo, useEffect, useMemo, useState } from "react";
import { Callout, Tag } from "@blueprintjs/core";
import { ActivitySpinner } from "../ActivitySpinner";
import { AppIcon } from "../AppIcon";
import { DiffRows } from "../changes/DiffPreview";
import { SandboxNoteLine } from "../sandbox/SandboxNoteLine";
import { useShellLanguage } from "../shellLanguage";
import type { ScriptCall } from "../timeline";
import { argumentEntries, callDuration, diffFiles, formatDuration, highlightDiffRows, highlightLanguage, parseArguments, parseNumberedLines,
  parseSearchMatches, parseShellResult, toolState, type ToolCallRecord, type ToolText } from "../toolCall";
import { CodeBlock, CodeLines, CommandBlock, CopyButton, shellLanguage } from "../ToolCallChrome";
import type { ToolCallRead, ToolCallReader } from "../toolCallReader";
import { ScriptResultView } from "../workflows/ScriptResultView";

/** The most calls of a script its inline timeline card lists; the others are counted. */
export const shownScriptCalls = 6;

/** The most calls shown by default in the expandable console / run viewer before offering "Show all". */
const expandableInitialCalls = 20;

const inlineSummaryLimit = 88;

function summarize(value: string): string {
  const line = value.trim().replace(/\s+/gu, " ");
  if (line.length <= inlineSummaryLimit) return line;
  const last = line.charCodeAt(inlineSummaryLimit - 2);
  const end = last >= 0xd800 && last <= 0xdbff ? inlineSummaryLimit - 2 : inlineSummaryLimit - 1;
  return line.slice(0, end) + "…";
}

/** How the calls of a script went: how many, and how many ended each way. */
export function scriptCallCounts(calls: ReadonlyArray<ScriptCall>) {
  let running = 0, failed = 0;
  for (const call of calls) {
    const state = toolState(call.phase ?? undefined);
    if (state === "failed") failed++;
    else if (state === "running" || state === "pending") running++;
  }
  return { total: calls.length, running, failed };
}

/**
 * The calls of a script the card lists: at most {@link shownScriptCalls}, the last running and failed ones first, then the
 * last of the others, in the order the script made them.
 */
export function shownScriptCallsOf(calls: ReadonlyArray<ScriptCall>): ScriptCall[] {
  const notable = calls.filter(call => { const state = toolState(call.phase ?? undefined); return state !== "completed" && state !== "canceled"; });
  const kept = new Set(notable.slice(-shownScriptCalls));
  for (let index = calls.length - 1; index >= 0 && kept.size < shownScriptCalls; index--) kept.add(calls[index]);
  return calls.filter(call => kept.has(call));
}

function useNestedCallRecord(reader: ToolCallReader | undefined, scope: string, offset: string | null | undefined, outputOffset: string | null | undefined): { record: ToolCallRecord | null; pending: boolean } {
  const key = reader && offset ? `${offset}|${outputOffset ?? ""}` : null;
  const [loaded, setLoaded] = useState<{ reader: ToolCallReader; scope: string; key: string; read: ToolCallRead } | null>(null);
  useEffect(() => {
    if (!reader || !offset || key === null) return;
    const known = reader.peek(offset, outputOffset ?? null);
    if (known) { setLoaded({ reader, scope, key, read: known }); return; }
    let active = true;
    void reader.read(offset, outputOffset ?? null).then(read => { if (active) setLoaded({ reader, scope, key, read }); },
      () => { if (active) setLoaded({ reader, scope, key, read: { status: "failed" } }); });
    return () => { active = false; };
  }, [reader, scope, offset, outputOffset, key]);
  const read = key === null ? undefined
    : loaded !== null && loaded.reader === reader && loaded.scope === scope && loaded.key === key ? loaded.read
    : reader!.peek(offset!, outputOffset ?? null);
  return { record: read?.status === "ready" ? read.record : null, pending: key !== null && !read };
}

function ScriptCallDetail({ call, reader }: { call: ScriptCall; reader?: ToolCallReader }) {
  const { t } = useShellLanguage();
  const { record, pending } = useNestedCallRecord(reader, call.activityId, call.offset, call.outputOffset);
  const command = record?.command ?? call.command ?? null;
  const argumentsText = useMemo<ToolText | null>(
    () => record?.arguments ?? (call.arguments ? { text: call.arguments, partial: call.argumentsPartial === true } : null),
    [record?.arguments, call.arguments, call.argumentsPartial],
  );
  const outputText = useMemo<ToolText | null>(
    () => record?.output ?? (call.output ? { text: call.output, partial: call.outputPartial === true } : null),
    [record?.output, call.output, call.outputPartial],
  );
  const diffText = record?.diff?.text ?? call.diff ?? null;
  const parsedArgs = useMemo(() => parseArguments(argumentsText), [argumentsText]);
  const shell = useMemo(() => outputText ? parseShellResult(outputText.text) : null, [outputText]);
  const workingDirectory = record?.workingDirectory ?? call.workingDirectory ?? shell?.workingDirectory ?? null;
  const numbered = useMemo(() => !shell && outputText ? parseNumberedLines(outputText.text, outputText.partial) : null, [shell, outputText]);
  const matches = useMemo(() => !shell && !numbered && call.name.toLowerCase() === "grep" && outputText && !outputText.partial
    ? parseSearchMatches(outputText.text) : null, [shell, numbered, call.name, outputText]);
  const looksLikeJsonOutput = !shell && !numbered && !matches && !!outputText && !outputText.partial && /^[\[{"-0-9tfn]/u.test(outputText.text.trimStart());
  const diffList = useMemo(() => diffText?.trim() ? diffFiles(diffText) : [], [diffText]);
  const exitCode = record?.exitCode ?? call.exitCode ?? shell?.exitCode ?? null;
  const error = record?.error ?? call.error ?? null;
  const isAlta = call.name === "alta" && command !== null;
  const argEntries = useMemo(() => parsedArgs ? argumentEntries(parsedArgs, isAlta ? ["args"] : command !== null ? ["command"] : []) : [],
    [parsedArgs, isAlta, command]);
  const showError = error && !(exitCode !== null && /exited with code/u.test(error)) && !(outputText?.text.includes(error));
  const readPath = typeof parsedArgs?.path === "string" ? parsedArgs.path : record?.readFiles[0] ?? call.summary ?? "";
  const argumentsOmitted = !record?.arguments && !call.arguments && call.argumentsPartial === true;
  const outputOmitted = !record?.output && !call.output && call.outputPartial === true;
  const hasAnyContent = !!(command || argEntries.length || (!parsedArgs && argumentsText) || outputText || diffList.length || showError || argumentsOmitted || outputOmitted);

  return <div className="script-call-detail">
    {pending && !hasAnyContent && <div className="script-call-detail-loading"><ActivitySpinner size={11} /><span>{t("Loading…")}</span></div>}
    {(exitCode !== null || workingDirectory) && <div className="script-call-detail-facts">
      {exitCode !== null && <Tag minimal intent={exitCode === 0 ? "success" : "danger"} className="script-result-exit">{t("Exit code {code}", { code: exitCode })}</Tag>}
      {workingDirectory && <span className="script-call-detail-dir" title={`${t("Working directory")}: ${workingDirectory}`}><AppIcon name="folder" size={12} /><bdi>{workingDirectory}</bdi></span>}
    </div>}
    {command && <CommandBlock command={command} language={isAlta ? "bash" : shellLanguage} />}
    {!parsedArgs && argumentsText && !command && <CodeBlock text={argumentsText.text} />}
    {argumentsOmitted && !command && <p className="tool-partial">{t("Arguments omitted due to size limit.")}</p>}
    {argEntries.some(entry => !entry.block) && <dl className="tool-arguments script-call-args">
      {argEntries.filter(entry => !entry.block).map(entry => <div key={entry.name}><dt>{entry.name}</dt><dd>{entry.value}</dd></div>)}
    </dl>}
    {argEntries.filter(entry => entry.block).map(entry => <div key={entry.name} className="script-result-field">
      <div className="script-result-field-head"><span className="script-result-field-name">{entry.name}</span><CopyButton text={entry.value} label={t("Copy")} /></div>
      <CodeBlock text={entry.value} language={entry.language} />
    </div>)}
    {showError && <Callout compact intent="danger" className="tool-error">{error}</Callout>}
    {shell ? <div className="script-call-shell-output">
      {shell.stdout && <div className="script-result-field">
        <div className="script-result-field-head"><span className="script-result-field-name">stdout</span><CopyButton text={shell.stdout} label={t("Copy")} /></div>
        <pre className="script-value-text" tabIndex={0}>{shell.stdout}</pre>
      </div>}
      {shell.stderr && <div className="script-result-field" data-tone="error">
        <div className="script-result-field-head"><span className="script-result-field-name">stderr</span><CopyButton text={shell.stderr} label={t("Copy")} /></div>
        <pre className="script-value-text" tabIndex={0}>{shell.stderr}</pre>
      </div>}
      {!shell.stdout && !shell.stderr && !outputText?.partial && <p className="tool-empty">{t("No output")}</p>}
      {shell.sandbox && <SandboxNoteLine note={shell.sandbox} />}
    </div>
      : numbered ? <div className="script-call-code-output"><CodeLines lines={numbered.lines} start={numbered.start} language={highlightLanguage(readPath)} /></div>
      : matches ? <div className="script-call-matches">{matches.length === 0 ? <p className="tool-empty">{t("No matches")}</p>
        : matches.map(file => <div key={file.path} className="script-call-match-file">
          <div className="script-call-match-path">{file.path}</div>
          <pre className="script-value-text">{file.matches.map(m => `${m.line}: ${m.text}`).join("\n")}</pre>
        </div>)}</div>
      : looksLikeJsonOutput && outputText ? <ScriptResultView result={outputText.text} showCopy />
      : outputText?.text.trim() ? <div className="script-result-field">
        <div className="script-result-field-head"><span className="script-result-field-name">{t("Output")}</span><CopyButton text={outputText.text} label={t("Copy")} /></div>
        <pre className="script-value-text" tabIndex={0}>{outputText.text}</pre>
      </div>
      : outputOmitted ? <p className="tool-partial">{t("Output omitted due to size limit.")}</p>
      : null}
    {outputText?.partial && outputText.text.trim() && <p className="tool-partial">{t("Output truncated due to size limit.")}</p>}
    {diffList.map((file, index) => <div key={index} className="diff-preview script-call-diff" data-file-diff role="group">
      <DiffRows rows={file.rows} html={highlightDiffRows(file.rows, highlightLanguage(file.movedTo ?? file.path))} />
    </div>)}
    {!pending && !hasAnyContent && <p className="tool-empty">{t("No output")}</p>}
  </div>;
}

/**
 * The calls the script of a call made (Code Mode's `exec`), under its tile or inside the Console / Run viewer:
 * their counts, then each call with its state, tool name, concise target/argument summary, step, exit code and duration.
 * When `expandable` is true, each call expands to inspect its arguments and decoded output.
 */
export const ScriptCalls = memo(function ScriptCalls({ calls, totalCalls, expandable = false, reader }: {
  calls: ReadonlyArray<ScriptCall>;
  /** Total distinct calls when the host capped `calls` (e.g. `Showing 200 of 450 calls`). */
  totalCalls?: number;
  expandable?: boolean;
  reader?: ToolCallReader;
}) {
  const { t } = useShellLanguage();
  const counts = scriptCallCounts(calls);
  const [showAll, setShowAll] = useState(false);
  const [expanded, setExpanded] = useState<ReadonlySet<string>>(() => new Set());
  const shown = expandable
    ? (showAll || calls.length <= expandableInitialCalls ? calls : calls.slice(0, expandableInitialCalls))
    : shownScriptCallsOf(calls);

  const toggle = (key: string) => setExpanded(current => {
    const next = new Set(current);
    if (!next.delete(key)) next.add(key);
    return next;
  });

  const serverTruncated = totalCalls !== undefined && totalCalls > calls.length;

  return <div className={expandable ? "script-calls script-calls-expandable" : "script-calls"} role="group" aria-label={t("Calls of the script")}>
    <div className="script-calls-counts">
      <span>{serverTruncated
        ? t("Showing {shown} of {total} calls", { shown: calls.length, total: totalCalls })
        : t("{count} call(s)", { count: counts.total })}</span>
      {counts.running > 0 && <span className="script-calls-running"><ActivitySpinner size={9} />{t("{count} running", { count: counts.running })}</span>}
      {counts.failed > 0 && <span className="script-calls-failed">{t("{count} failed", { count: counts.failed })}</span>}
      {!expandable && calls.length > shown.length && <span>{t("{count} more", { count: calls.length - shown.length })}</span>}
      {expandable && calls.length > expandableInitialCalls && <button type="button" className="quiet-button script-calls-toggle-all"
        aria-expanded={showAll}
        onClick={() => setShowAll(current => !current)}>{showAll ? t("Show fewer") : t("Show all {count}", { count: calls.length })}</button>}
    </div>
    <ol className="script-calls-list">
      {shown.map(call => {
        const state = toolState(call.phase ?? undefined);
        const duration = callDuration(call.startedAt, call.endedAt);
        const detailSummary = call.summary ? summarize(call.summary) : null;
        const rowTitle = [call.summary, call.error].filter(Boolean).join(" — ") || undefined;
        const open = expandable && expanded.has(call.activityId);

        const mark = state === "running" || state === "pending"
          ? <ActivitySpinner size={9} className="script-call-spinner" />
          : <span className="script-call-dot" aria-hidden="true" />;

        if (!expandable) {
          return <li key={call.activityId} data-state={state} title={rowTitle}>
            {mark}
            <strong>{call.name}</strong>
            {call.stepId && <span className="script-call-step">{call.stepId}</span>}
            {call.error ? <span className="script-call-error">{call.error}</span>
              : detailSummary ? (call.isCommand ? <code className="script-call-summary">{detailSummary}</code>
                : <span className="script-call-summary">{detailSummary}</span>)
              : <span />}
            {duration !== null && <span className="script-call-duration">{formatDuration(duration)}</span>}
          </li>;
        }

        return <li key={call.activityId} className="script-call-item" data-state={state} data-expanded={open || undefined}>
          <button type="button" className="script-call-toggle" aria-expanded={open} title={rowTitle} onClick={() => toggle(call.activityId)}>
            <AppIcon name="chevronRight" size={12} className="script-call-chevron" />
            {mark}
            <strong>{call.name}</strong>
            {call.stepId && <span className="script-call-step">{call.stepId}</span>}
            {detailSummary ? (call.isCommand ? <code className="script-call-summary">{detailSummary}</code>
              : <span className="script-call-summary">{detailSummary}</span>)
              : call.error ? <span className="script-call-error">{call.error}</span> : <span />}
            {call.exitCode != null && call.exitCode !== 0 && <Tag minimal intent="danger" className="script-call-exit">{t("Exit code {code}", { code: call.exitCode })}</Tag>}
            {duration !== null && <span className="script-call-duration">{formatDuration(duration)}</span>}
          </button>
          {open && <ScriptCallDetail call={call} reader={reader} />}
        </li>;
      })}
    </ol>
  </div>;
});
